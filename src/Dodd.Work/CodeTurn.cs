using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dodd.Work;

/// <summary>问模型。平台算力时由协作服务代问，本公司密钥时在开发机上直接问。</summary>
public delegate Task<ModelReply> AskModel(ModelRequest request, string purpose, CancellationToken ct);

public sealed class TurnInput
{
    /// <summary>当前文档，相对仓库。</summary>
    public string DocPath { get; set; } = "";
    public string Doc { get; set; } = "";
    public string Text { get; set; } = "";
    public string Model { get; set; } = "";
    public List<string> Write { get; set; } = new();
    public bool CodeAllowed { get; set; } = true;
    /// <summary>之前的对话，不含这一句。</summary>
    public List<ModelTurn> History { get; set; } = new();
    public List<ModelImage> Images { get; set; } = new();
    /// <summary>额外的要求，比如发布修复时「只做让命令通过的最小修改」。</summary>
    public string Extra { get; set; } = "";
    public string Purpose { get; set; } = "对话";
    /// <summary>谁让 AI 改的。记在撤销记录里，同步回协作服务时作为提交人。</summary>
    public string Actor { get; set; } = "";
}

public sealed class TurnResult
{
    public string Text { get; set; } = "";
    public ChoiceCard Choice { get; set; }
    public List<string> Files { get; set; } = new();
    public string TurnId { get; set; } = "";
    public string Error { get; set; }
    public List<string> Notes { get; set; } = new();
    public long Input { get; set; }
    public long Output { get; set; }
}

/// <summary>
/// 一轮对话。模型先看文档、目录树和文档里写到的代码，不够再用 dodd-read 要文件。
/// 改已有文件用补丁（原文片段换成新片段，原文必须在文件里恰好出现一次），只有读过的文件才能改；新文件给全文。
/// 每轮改动先把原样留在 .dodd/undo，人可以看差异、一键撤销。
/// </summary>
public static class CodeTurn
{
    const int MaxRounds = 8;
    const int ContextBudget = 60000;
    const int ReadBudget = 90000;

    public static async Task<TurnResult> Run(string repo, TurnInput input, AskModel ask, CancellationToken ct)
    {
        var result = new TurnResult();
        List<RepoFile> files = RepoFiles.List(repo);
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        string context = Referenced(repo, input.Doc, seen);
        string system = SystemPrompt(input, RepoFiles.Tree(files), context);
        var turns = new List<ModelTurn>(input.History ?? new List<ModelTurn>());
        turns.Add(new ModelTurn { Role = "user", Text = input.Text ?? "", Images = input.Images?.Count > 0 ? input.Images : null });
        for (int round = 0; round < MaxRounds; round++)
        {
            ModelReply reply = await ask(new ModelRequest { Model = input.Model ?? "", System = system, Turns = turns }, input.Purpose, ct);
            result.Input += reply.Input;
            result.Output += reply.Output;
            if (!string.IsNullOrEmpty(reply.Error))
            {
                result.Error = reply.Error;
                return result;
            }
            string text = reply.Text ?? "";
            turns.Add(new ModelTurn { Role = "assistant", Text = text });
            List<string> wanted = Take(ref text, "dodd-read", ReadPaths);
            List<Patch> patches = Take(ref text, "dodd-edit", ReadPatches);
            if (reply.Truncated && patches == null && wanted == null && text.Contains("```dodd-edit", StringComparison.Ordinal))
            {
                turns.Add(new ModelTurn { Role = "user", Text = "上一条回复写到上限被截断了，改动没有落下。请把改动分小一些，每次只改几个文件，用补丁不要给全文。" });
                continue;
            }
            if (wanted != null && wanted.Count > 0)
            {
                turns.Add(new ModelTurn { Role = "user", Text = ReadFor(repo, wanted, seen) });
                continue;
            }
            if (patches != null && patches.Count > 0)
            {
                List<string> problems = Check(repo, patches, input, seen, out List<Planned> plan);
                if (problems.Count > 0)
                {
                    if (round < MaxRounds - 1)
                    {
                        turns.Add(new ModelTurn { Role = "user", Text = "这些改动没有落下，原因如下。请先用 dodd-read 读最新的文件，再按原文重新给补丁：\n- " + string.Join("\n- ", problems) });
                        continue;
                    }
                    result.Notes.AddRange(problems);
                }
                else
                {
                    result.TurnId = Commit(repo, plan, input.Actor);
                    result.Files = plan.Select(p => p.Path).ToList();
                }
            }
            ParsedReply parsed = Marks.Parse(text);
            result.Text = parsed.Text;
            result.Choice = parsed.Choice;
            return result;
        }
        result.Error = "模型来回读了太多次还没有结论，先停下。可以把要求说得更具体一些。";
        return result;
    }

    static string SystemPrompt(TurnInput input, string tree, string context)
    {
        string dirs = input.Write == null || input.Write.Count == 0 ? "（没有可写目录，只能回答，不能改文件）" : string.Join("、", input.Write);
        string gate = input.CodeAllowed
            ? "可以按文档改允许的目录。"
            : "这篇文档还有「待补充」。不要生成或修改业务代码，只可以改文档，或请人先写清楚做什么、不做什么、怎样算完成。";
        var sb = new StringBuilder();
        sb.Append("你在开发机上按文档改这一个仓库。只改这些目录：").Append(dirs).Append("。不要改目录以外的文件，不要扩大需求，不要碰密钥和本机配置文件。").Append(gate).Append('\n');
        if (!string.IsNullOrWhiteSpace(input.Extra))
            sb.Append(input.Extra.Trim()).Append('\n');
        sb.Append("""

            工具，都放在回复最后单独的围栏里，围栏里是 JSON：
            - 要看文件：```dodd-read
            {"paths":["相对仓库的路径"]}
            ```。一次最多 10 个。看到文件内容之前不要改它。
            - 要改文件：```dodd-edit
            {"files":[{"path":"已有文件","edits":[{"old":"文件里原样的一段","new":"换成的内容"}]},{"path":"新文件","content":"全文"}]}
            ```。改已有文件只给补丁，old 必须和文件里的原文一字不差、在文件里只出现一次，带上足够的上下文行。只有新文件才给全文。
            - 需要人选择：```dodd-ask
            {"questions":[{"question":"问题","header":"短标题","multi":false,"options":[{"label":"选项","description":"说明"}]}]}
            ```
            - 检查文档时：```dodd-issues
            {"issues":[{"kind":"conflict","title":"标题","quote":"文档原句","detail":"说明"}]}
            ```，kind 用 conflict、inconsistent 或 omission。
            改完用一两句话说明改了什么，正文里不要再贴全文。

            """);
        sb.Append("仓库里的文件：\n").Append(tree).Append('\n');
        sb.Append("当前文档 ").Append(input.DocPath ?? "").Append("：\n").Append(Trim(input.Doc, 20000)).Append('\n');
        if (context.Length > 0)
            sb.Append("\n文档里写到的代码，已经读好：\n").Append(context);
        return sb.ToString();
    }

    /// <summary>把文档「代码位置」「依据」里写到的、仓库里确实有的文件先读进来。</summary>
    static string Referenced(string repo, string doc, Dictionary<string, string> seen)
    {
        var sb = new StringBuilder();
        foreach (string rel in PathsIn(doc))
        {
            if (sb.Length > ContextBudget || seen.ContainsKey(rel))
                continue;
            string text = RepoFiles.Read(repo, rel, out _);
            if (text == null)
                continue;
            seen[rel] = text;
            sb.Append(Fence(rel, text, ContextBudget - sb.Length));
        }
        return sb.ToString();
    }

    public static List<string> PathsIn(string doc)
    {
        var list = new List<string>();
        foreach (string raw in (doc ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = line.Substring(2).Trim();
            foreach (string piece in line.Split(new[] { '`', ' ', '，', ',', '（', '(' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = piece.Trim().Trim('`', '：', ':', '。', ')', '）');
                int hash = candidate.IndexOf('#');
                if (hash > 0)
                    candidate = candidate.Substring(0, hash);
                int colon = candidate.LastIndexOf(':');
                if (colon > 0 && candidate.Substring(colon + 1).All(char.IsDigit))
                    candidate = candidate.Substring(0, colon);
                if (candidate.Contains('/') || candidate.Contains('.'))
                {
                    if (RepoFiles.CleanRel(candidate, out string clean) && !list.Contains(clean))
                        list.Add(clean);
                }
            }
        }
        return list;
    }

    static string ReadFor(string repo, List<string> wanted, Dictionary<string, string> seen)
    {
        var sb = new StringBuilder("你要的文件：\n");
        int budget = ReadBudget;
        foreach (string raw in wanted.Take(10))
        {
            if (!RepoFiles.CleanRel(raw, out string rel))
            {
                sb.Append("\n").Append(raw).Append("：路径不合法\n");
                continue;
            }
            string text = RepoFiles.Read(repo, rel, out string why);
            if (text == null)
            {
                sb.Append("\n").Append(rel).Append("：").Append(why).Append('\n');
                continue;
            }
            seen[rel] = text;
            string piece = Fence(rel, text, budget);
            budget -= piece.Length;
            sb.Append(piece);
            if (budget <= 0)
            {
                sb.Append("\n（读的内容太多，后面的没给。需要的话分几次读。）\n");
                break;
            }
        }
        return sb.ToString();
    }

    static string Fence(string rel, string text, int budget)
    {
        string body = text.Length > Math.Max(2000, budget) ? text.Substring(0, Math.Max(2000, budget)) + "\n……（后面截断了）" : text;
        return "\n### " + rel + "\n```\n" + body + "\n```\n";
    }

    sealed class Planned
    {
        public string Path;
        public bool Existed;
        public string Before;
        public string After;
    }

    static List<string> Check(string repo, List<Patch> patches, TurnInput input, Dictionary<string, string> seen, out List<Planned> plan)
    {
        var problems = new List<string>();
        plan = new List<Planned>();
        foreach (Patch patch in patches)
        {
            if (!RepoFiles.CleanRel(patch.Path, out string rel) || !RepoFiles.Inside(repo, rel, out string full))
            {
                problems.Add(patch.Path + "：路径不合法");
                continue;
            }
            if (!Marks.Writable(rel, input.Write))
            {
                problems.Add(rel + "：不在允许改的目录里");
                continue;
            }
            if (RepoFiles.Secret(rel))
            {
                problems.Add(rel + "：密钥类文件不能改");
                continue;
            }
            bool doc = rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            if (!input.CodeAllowed && !doc)
            {
                problems.Add(rel + "：文档还有待补充，不能改代码");
                continue;
            }
            bool exists = File.Exists(full);
            string before = exists ? File.ReadAllText(full) : null;
            string after;
            if (patch.Edits != null && patch.Edits.Count > 0)
            {
                if (!exists)
                {
                    problems.Add(rel + "：文件不存在，新文件要给全文");
                    continue;
                }
                if (!seen.ContainsKey(rel))
                {
                    problems.Add(rel + "：还没读过这个文件");
                    continue;
                }
                after = before;
                string bad = null;
                foreach (Edit edit in patch.Edits)
                {
                    string old = edit.Old ?? "";
                    if (old.Length == 0)
                    {
                        bad = "有一处补丁的原文是空的";
                        break;
                    }
                    int at = after.IndexOf(old, StringComparison.Ordinal);
                    if (at < 0)
                    {
                        bad = "找不到原文「" + Short(old) + "」";
                        break;
                    }
                    if (after.IndexOf(old, at + 1, StringComparison.Ordinal) >= 0)
                    {
                        bad = "原文「" + Short(old) + "」出现了不止一次，多带几行上下文";
                        break;
                    }
                    after = after.Substring(0, at) + (edit.New ?? "") + after.Substring(at + old.Length);
                }
                if (bad != null)
                {
                    problems.Add(rel + "：" + bad);
                    continue;
                }
            }
            else if (patch.Content != null)
            {
                if (exists && !seen.ContainsKey(rel))
                {
                    problems.Add(rel + "：文件已存在，要先读，再用补丁改");
                    continue;
                }
                after = patch.Content;
            }
            else
            {
                problems.Add(rel + "：没有给出改动");
                continue;
            }
            if (after == before)
                continue;
            plan.Add(new Planned { Path = rel, Existed = exists, Before = before, After = after });
        }
        return problems;
    }

    /// <summary>落下改动。原样先留到 .dodd/undo/轮次，撤销时用。</summary>
    static string Commit(string repo, List<Planned> plan, string actor)
    {
        if (plan.Count == 0)
            return "";
        string id = DateTimeOffset.Now.ToString("yyyyMMddHHmmss") + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
        string dir = Path.Combine(repo, ".dodd", "undo", id);
        Directory.CreateDirectory(dir);
        var manifest = new UndoManifest { Id = id, Actor = actor ?? "", At = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK") };
        int n = 0;
        foreach (Planned p in plan)
        {
            string keep = "f" + n.ToString();
            n++;
            if (p.Existed)
                File.WriteAllText(Path.Combine(dir, keep + ".before"), p.Before);
            File.WriteAllText(Path.Combine(dir, keep + ".after"), p.After);
            manifest.Files.Add(new UndoFile { Path = p.Path, Existed = p.Existed, Keep = keep, AfterHash = Hash(p.After) });
            RepoFiles.Inside(repo, p.Path, out string full);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, p.After);
        }
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest));
        return id;
    }

    /// <summary>这一轮改了什么：每个文件改之前、改之后的全文。</summary>
    public static List<TurnDiff> Diff(string repo, string turnId)
    {
        var list = new List<TurnDiff>();
        UndoManifest manifest = LoadManifest(repo, turnId, out string dir);
        if (manifest == null)
            return list;
        foreach (UndoFile f in manifest.Files)
        {
            string before = f.Existed && File.Exists(Path.Combine(dir, f.Keep + ".before")) ? File.ReadAllText(Path.Combine(dir, f.Keep + ".before")) : "";
            string after = File.Exists(Path.Combine(dir, f.Keep + ".after")) ? File.ReadAllText(Path.Combine(dir, f.Keep + ".after")) : "";
            list.Add(new TurnDiff { Path = f.Path, Created = !f.Existed, Before = before, After = after, Undone = manifest.Undone });
        }
        return list;
    }

    /// <summary>撤销一轮改动。文件在那之后又被改过的不动，告诉人哪些没撤。</summary>
    public static UndoResult Undo(string repo, string turnId)
    {
        var result = new UndoResult();
        UndoManifest manifest = LoadManifest(repo, turnId, out string dir);
        if (manifest == null)
        {
            result.Error = "没有这一轮改动的记录";
            return result;
        }
        if (manifest.Undone)
        {
            result.Error = "这一轮已经撤销过了";
            return result;
        }
        foreach (UndoFile f in manifest.Files)
        {
            if (!RepoFiles.Inside(repo, f.Path, out string full))
                continue;
            string now = File.Exists(full) ? File.ReadAllText(full) : null;
            if (now == null || Hash(now) != f.AfterHash)
            {
                result.Skipped.Add(f.Path);
                continue;
            }
            if (f.Existed)
                File.WriteAllText(full, File.ReadAllText(Path.Combine(dir, f.Keep + ".before")));
            else
                File.Delete(full);
            result.Restored.Add(f.Path);
        }
        manifest.Undone = true;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest));
        return result;
    }

    static UndoManifest LoadManifest(string repo, string turnId, out string dir)
    {
        dir = null;
        if (string.IsNullOrEmpty(turnId) || turnId.Any(c => !(char.IsLetterOrDigit(c) || c == '-')))
            return null;
        dir = Path.Combine(repo, ".dodd", "undo", turnId);
        string file = Path.Combine(dir, "manifest.json");
        if (!File.Exists(file))
            return null;
        try { return JsonSerializer.Deserialize<UndoManifest>(File.ReadAllText(file)); }
        catch (JsonException) { return null; }
    }

    static List<string> ReadPaths(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("paths", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        list.Add(item.GetString().Trim());
                }
            }
            return list;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static List<Patch> ReadPatches(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var list = new List<Patch>();
            if (!doc.RootElement.TryGetProperty("files", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
                return list;
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var patch = new Patch { Path = item.TryGetProperty("path", out JsonElement p) ? p.GetString() ?? "" : "" };
                if (item.TryGetProperty("content", out JsonElement c) && c.ValueKind == JsonValueKind.String)
                    patch.Content = c.GetString();
                if (item.TryGetProperty("edits", out JsonElement edits) && edits.ValueKind == JsonValueKind.Array)
                {
                    patch.Edits = new List<Edit>();
                    foreach (JsonElement e in edits.EnumerateArray())
                    {
                        if (e.ValueKind != JsonValueKind.Object)
                            continue;
                        patch.Edits.Add(new Edit
                        {
                            Old = e.TryGetProperty("old", out JsonElement o) ? o.GetString() : null,
                            New = e.TryGetProperty("new", out JsonElement n) ? n.GetString() : "",
                        });
                    }
                }
                if (patch.Path.Length > 0)
                    list.Add(patch);
            }
            return list;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static T Take<T>(ref string text, string lang, Func<string, T> read) where T : class
    {
        string open = "```" + lang;
        int at = text.LastIndexOf(open, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return null;
        int start = text.IndexOf('\n', at);
        if (start < 0)
            return null;
        int end = text.IndexOf("\n```", start, StringComparison.Ordinal);
        if (end < 0)
            return null;
        string raw = text.Substring(start + 1, end - start - 1).Trim();
        T value = read(raw);
        if (value == null)
            return null;
        text = (text.Substring(0, at) + text.Substring(end + 4)).Trim();
        return value;
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""))).ToLowerInvariant();

    static string Short(string s)
    {
        s = (s ?? "").Replace("\n", "⏎");
        return s.Length > 40 ? s.Substring(0, 40) + "…" : s;
    }

    static string Trim(string text, int max)
    {
        text ??= "";
        return text.Length <= max ? text : text.Substring(0, max) + "\n……（后面截断了）";
    }

    sealed class Patch
    {
        public string Path;
        public string Content;
        public List<Edit> Edits;
    }

    sealed class Edit
    {
        public string Old;
        public string New;
    }
}

public sealed class TurnDiff
{
    public string Path { get; set; }
    public bool Created { get; set; }
    public string Before { get; set; }
    public string After { get; set; }
    public bool Undone { get; set; }
}

public sealed class UndoResult
{
    public string Error { get; set; }
    public List<string> Restored { get; set; } = new();
    public List<string> Skipped { get; set; } = new();
}

public sealed class UndoManifest
{
    public string Id { get; set; }
    public string Actor { get; set; }
    public string At { get; set; }
    public bool Undone { get; set; }
    public List<UndoFile> Files { get; set; } = new();
}

public sealed class UndoFile
{
    public string Path { get; set; }
    public bool Existed { get; set; }
    public string Keep { get; set; }
    public string AfterHash { get; set; }
}
