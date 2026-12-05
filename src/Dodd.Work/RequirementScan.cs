using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Dodd.Work;

/// <summary>
/// 理解项目：让模型把整个仓库读一遍，倒推出现在实现了哪些业务需求。
/// 一条需求是一件业务上能确认的事，可以横跨很多文件；不是一个文件一条。
/// 仓库大时分批读：每批先列出看到的需求，最后合并去重，并对上已经有的文档。
/// 从零起草也在这里：读项目说明，列出第一批需求。
/// </summary>
public static class RequirementScan
{
    const int BatchChars = 60000;
    const int PerFileChars = 16000;
    const int TotalChars = 1_500_000;
    const int MergeChars = 120000;

    public static async Task<ScanOutcome> Understand(string repo, string docsRoot, AskModel ask, Action<string> log, CancellationToken ct, Action<ScanPace> pace = null)
    {
        docsRoot = Kinds.Clean(docsRoot);
        var outcome = new ScanOutcome();
        List<RepoFile> files = RepoFiles.List(repo, new[] { docsRoot });
        if (files.Count == 0)
        {
            outcome.Error = "仓库里没有可读的代码。空仓库请走「起草需求」。";
            return outcome;
        }
        List<Batch> batches = Batches(repo, files, out int skipped);
        int steps = batches.Count + 1;
        var took = new List<double>();
        log("共 " + files.Count.ToString() + " 个文件，分 " + batches.Count.ToString() + " 批读" + (skipped > 0 ? "，太多了，后面 " + skipped.ToString() + " 个没读" : ""));
        string existing = ExistingDocs(repo, docsRoot);
        var found = new List<Candidate>();
        for (int i = 0; i < batches.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string names = NameList(batches[i].Files);
            string head = "读第 " + (i + 1).ToString() + "/" + batches.Count.ToString() + " 批，这一批 " + batches[i].Files.Count.ToString() + " 个文件"
                + (names.Length > 0 ? "：" + names : "") + "。正在请模型读";
            int? eta = Eta(took, steps - i);
            log(head);
            Mark(pace, i + 1, steps, head, eta);
            var sw = Stopwatch.StartNew();
            ModelReply reply = await WaitAsk(ask, new ModelRequest
            {
                System = BatchPrompt(),
                Turns = new List<ModelTurn> { new() { Role = "user", Text = "仓库的完整文件列表：\n" + RepoFiles.Tree(files, 1500) + "\n\n这一批文件的内容：\n" + batches[i].Text } },
            }, "理解项目", log, "仍在等模型读第 " + (i + 1).ToString() + "/" + batches.Count.ToString() + " 批", ct);
            took.Add(sw.Elapsed.TotalSeconds);
            outcome.Input += reply.Input;
            outcome.Output += reply.Output;
            if (!string.IsNullOrEmpty(reply.Error))
            {
                outcome.Error = "模型没有回应：" + reply.Error;
                return outcome;
            }
            List<Candidate> part = ParseItems(reply.Text);
            string done = "第 " + (i + 1).ToString() + " 批读完，用了 " + Dur(sw.Elapsed)
                + (part == null ? "，回复读不懂，跳过" : "，得到 " + part.Count.ToString() + " 条")
                + Tokens(reply);
            int? left = Eta(took, steps - (i + 1));
            if (left is int sec && sec > 0)
                done += "。大约还要 " + Dur(TimeSpan.FromSeconds(sec));
            log(done);
            Mark(pace, i + 1, steps, done, left);
            if (part != null)
                found.AddRange(part);
        }
        if (found.Count == 0)
        {
            outcome.Error = "模型没有从代码里找出需求。";
            return outcome;
        }
        log("合并去重，共 " + found.Count.ToString() + " 条候选");
        List<Candidate> merged = await Merge(found, existing, ask, outcome, log, pace, batches.Count, took, ct);
        if (merged == null)
            return outcome;
        outcome.Items = ToFindings(repo, docsRoot, merged, false);
        log("得到 " + outcome.Items.Count.ToString() + " 条需求");
        Mark(pace, steps, steps, "得到 " + outcome.Items.Count.ToString() + " 条需求", 0);
        return outcome;
    }

    public static async Task<ScanOutcome> Draft(string repo, string docsRoot, AskModel ask, Action<string> log, CancellationToken ct, Action<ScanPace> pace = null)
    {
        docsRoot = Kinds.Clean(docsRoot);
        var outcome = new ScanOutcome();
        string brief = Drafts.FindBrief(repo, docsRoot);
        if (brief == null)
        {
            outcome.Error = "先写好项目说明并保存";
            return outcome;
        }
        string text = File.ReadAllText(Path.Combine(repo, brief.Replace('/', Path.DirectorySeparatorChar)));
        string head = "读项目说明 " + brief + "，正在请模型列需求";
        log(head);
        Mark(pace, 1, 1, head, null);
        var sw = Stopwatch.StartNew();
        ModelReply reply = await WaitAsk(ask, new ModelRequest
        {
            System = DraftPrompt(),
            Turns = new List<ModelTurn> { new() { Role = "user", Text = "项目说明：\n" + text + "\n\n已经有的文档：\n" + ExistingDocs(repo, docsRoot) } },
        }, "起草需求", log, "仍在等模型读项目说明", ct);
        log("项目说明读完，用了 " + Dur(sw.Elapsed) + Tokens(reply));
        outcome.Input += reply.Input;
        outcome.Output += reply.Output;
        if (!string.IsNullOrEmpty(reply.Error))
        {
            outcome.Error = "模型没有回应：" + reply.Error;
            return outcome;
        }
        List<Candidate> items = ParseItems(reply.Text);
        if (items == null || items.Count == 0)
        {
            outcome.Error = "模型没有从项目说明里列出需求。可以把项目说明写具体一些再试。";
            return outcome;
        }
        foreach (Candidate c in items)
            c.Evidence = new List<string> { brief };
        outcome.Items = ToFindings(repo, docsRoot, items, true);
        log("列出 " + outcome.Items.Count.ToString() + " 条需求");
        return outcome;
    }

    static string BatchPrompt() => """
        你在读一个已有软件仓库的一部分代码，目的是倒推出它现在实现了哪些需求，写成给人确认的需求清单。
        规则：
        1. 一条需求是一件业务上能确认的事（用户能做什么、系统按什么规则处理、给谁看什么结果），往往横跨多个文件。不要按文件、类或函数列。一个文件也可能属于多条需求。
        2. 写现在的行为，不写建议。没看懂的不要编。
        3. 业务人员能确认的行为 audience 写 business。只和实现有关的（构建、部署、打包、接口协议、数据表结构、缓存、测试、代码组织）audience 写 engineering，也按「一件事一条」合并。
        4. code 写实现这条需求的主要位置，格式「路径」或「路径#类或函数名」。evidence 写你读过、能证明这条需求的文件。
        5. 只看这一批里的代码；文件列表只用来认路。这批里看不出需求就给空列表。
        回复最后用 dodd-scan 围栏给出 JSON：
        ```dodd-scan
        {"items":[{"title":"需求名称，短，像文档标题","audience":"business","summary":"一句话说明现在做什么","behavior":["具体行为要点"],"code":["src/a.cs#Foo"],"evidence":["src/a.cs"]}]}
        ```
        """;

    static string MergePrompt() => """
        下面是分批读同一个仓库得到的需求候选，里面有重复、有拆得太碎的，也有同一件事在不同批里各看到一部分。
        把它们合并成最终的需求清单：每条对应一件真实的业务需求，同一件事只留一条，把各批看到的行为要点、代码位置、依据合在一起。研发类（engineering）也按一件事一条合并，不要按文件留。
        如果某条已经在「已经有的文档」里写过，在 existing 里写那篇文档的路径。
        回复最后用 dodd-scan 围栏给出 JSON，字段同候选，多一个可选的 existing：
        ```dodd-scan
        {"items":[{"title":"","audience":"business","summary":"","behavior":[],"code":[],"evidence":[],"existing":""}]}
        ```
        """;

    static string DraftPrompt() => """
        这是一个还没有代码的新项目。根据项目说明，列出第一批需求，每条是一件业务上能确认的事，以后各写成一篇文档。
        只列项目说明里有依据的，不要发挥。业务人员能确认的 audience 写 business；纯技术上的约定（部署环境、技术栈、接口协议）写 engineering。
        summary 写这条需求要做什么，一两句话。已经有文档的不要再列。
        回复最后用 dodd-scan 围栏给出 JSON：
        ```dodd-scan
        {"items":[{"title":"需求名称","audience":"business","summary":"要做什么"}]}
        ```
        """;

    static async Task<List<Candidate>> Merge(List<Candidate> found, string existing, AskModel ask, ScanOutcome outcome, Action<string> log, Action<ScanPace> pace, int readSteps, List<double> took, CancellationToken ct)
    {
        List<Candidate> current = found;
        for (int pass = 0; pass < 4; pass++)
        {
            var groups = new List<List<Candidate>>();
            var group = new List<Candidate>();
            int size = 0;
            foreach (Candidate c in current)
            {
                int len = JsonSerializer.Serialize(c, Pretty).Length;
                if (size + len > MergeChars && group.Count > 0)
                {
                    groups.Add(group);
                    group = new List<Candidate>();
                    size = 0;
                }
                group.Add(c);
                size += len;
            }
            if (group.Count > 0)
                groups.Add(group);
            var next = new List<Candidate>();
            for (int i = 0; i < groups.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                int steps = readSteps + groups.Count;
                string head = groups.Count > 1
                    ? "合并第 " + (pass + 1).ToString() + " 轮 " + (i + 1).ToString() + "/" + groups.Count.ToString() + "，正在请模型把这一组收成需求"
                    : "正在请模型合并去重，共 " + current.Count.ToString() + " 条候选";
                int? eta = Eta(took, groups.Count - i);
                log(head);
                Mark(pace, readSteps + i + 1, steps, head, eta);
                var sw = Stopwatch.StartNew();
                ModelReply reply = await WaitAsk(ask, new ModelRequest
                {
                    System = MergePrompt(),
                    Turns = new List<ModelTurn> { new() { Role = "user", Text = "已经有的文档：\n" + existing + "\n\n候选：\n" + JsonSerializer.Serialize(new { items = groups[i] }, Pretty) } },
                }, "理解项目", log, groups.Count > 1 ? "仍在等模型合并第 " + (i + 1).ToString() + "/" + groups.Count.ToString() + " 组" : "仍在等模型合并去重", ct);
                took.Add(sw.Elapsed.TotalSeconds);
                outcome.Input += reply.Input;
                outcome.Output += reply.Output;
                if (!string.IsNullOrEmpty(reply.Error))
                {
                    outcome.Error = "模型没有回应：" + reply.Error;
                    return null;
                }
                List<Candidate> part = ParseItems(reply.Text);
                next.AddRange(part ?? groups[i]);
            }
            current = next;
            if (groups.Count == 1)
                return current;
        }
        return current;
    }

    static List<Batch> Batches(string repo, List<RepoFile> files, out int skipped)
    {
        var batches = new List<Batch>();
        var sb = new StringBuilder();
        var names = new List<string>();
        int total = 0;
        skipped = 0;
        foreach (RepoFile file in Order(files))
        {
            if (total > TotalChars)
            {
                skipped++;
                continue;
            }
            string text = RepoFiles.Read(repo, file.Path, out _);
            if (text == null || text.Trim().Length == 0)
                continue;
            if (text.Length > PerFileChars)
                text = text.Substring(0, PerFileChars) + "\n……（后面截断了）";
            string piece = "\n### " + file.Path + "\n```\n" + text + "\n```\n";
            if (sb.Length + piece.Length > BatchChars && sb.Length > 0)
            {
                batches.Add(new Batch { Text = sb.ToString(), Files = names });
                sb.Clear();
                names = new List<string>();
            }
            sb.Append(piece);
            names.Add(file.Path);
            total += piece.Length;
        }
        if (sb.Length > 0)
            batches.Add(new Batch { Text = sb.ToString(), Files = names });
        return batches;
    }

    /// <summary>模型一次要等很久。每 20 秒记一行，页面上能看出还在等，不是卡住了。</summary>
    static async Task<ModelReply> WaitAsk(AskModel ask, ModelRequest req, string purpose, Action<string> log, string waiting, CancellationToken ct)
    {
        Task<ModelReply> call = ask(req, purpose, ct);
        var sw = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        while (!call.IsCompleted)
        {
            Task<bool> tick = timer.WaitForNextTickAsync(ct).AsTask();
            if (await Task.WhenAny(call, tick) == call)
            {
                _ = tick.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                break;
            }
            try
            {
                if (!await tick)
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            log(waiting + "，已等 " + Dur(sw.Elapsed));
        }
        return await call;
    }

    static void Mark(Action<ScanPace> pace, int step, int steps, string text, int? eta) =>
        pace?.Invoke(new ScanPace { Step = step, Steps = steps, Text = text, EtaSeconds = eta });

    static int? Eta(List<double> took, int remaining)
    {
        if (remaining <= 0)
            return 0;
        if (took == null || took.Count == 0)
            return null;
        return (int)Math.Round(took.Average() * remaining);
    }

    static string NameList(List<string> files)
    {
        if (files == null || files.Count == 0)
            return "";
        int show = Math.Min(6, files.Count);
        string names = string.Join("、", files.Take(show));
        if (files.Count > show)
            names += " 等 " + files.Count.ToString() + " 个";
        return names;
    }

    static string Tokens(ModelReply reply)
    {
        if (reply == null || (reply.Input <= 0 && reply.Output <= 0))
            return "";
        return "（读入 " + reply.Input.ToString() + "，写出 " + reply.Output.ToString() + "）";
    }

    static string Dur(TimeSpan t)
    {
        int s = (int)Math.Round(t.TotalSeconds);
        if (s < 60)
            return s.ToString() + " 秒";
        int m = s / 60;
        int r = s % 60;
        if (m < 60)
            return r == 0 ? m.ToString() + " 分钟" : m.ToString() + " 分 " + r.ToString() + " 秒";
        int h = m / 60;
        m %= 60;
        return m == 0 ? h.ToString() + " 小时" : h.ToString() + " 小时 " + m.ToString() + " 分";
    }

    sealed class Batch
    {
        public string Text = "";
        public List<string> Files = new();
    }

    /// <summary>说明文档和入口放前面，测试放后面。同一个目录的文件挨在一起，模型更容易看出是一件事。</summary>
    static IEnumerable<RepoFile> Order(List<RepoFile> files)
    {
        int Rank(string p)
        {
            string l = p.ToLowerInvariant();
            if (l.EndsWith(".md") || l.EndsWith(".txt"))
                return 0;
            if (l.Contains("test") || l.Contains("spec"))
                return 3;
            if (l.EndsWith(".json") || l.EndsWith(".yaml") || l.EndsWith(".yml") || l.EndsWith(".xml") || l.EndsWith(".csproj") || l.EndsWith(".toml"))
                return 2;
            return 1;
        }
        return files.OrderBy(f => Rank(f.Path)).ThenBy(f => f.Path, StringComparer.Ordinal);
    }

    static string ExistingDocs(string repo, string docsRoot)
    {
        string root = Path.Combine(repo, docsRoot.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(root))
            return "（没有）";
        var sb = new StringBuilder();
        foreach (string file in Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            string rel = Path.GetRelativePath(repo, file).Replace('\\', '/');
            if (rel.Split('/').Any(p => p.StartsWith('.')))
                continue;
            string head = "";
            try { head = string.Join(" ", File.ReadLines(file).Take(6)).Trim(); }
            catch (IOException) { }
            if (head.Length > 200)
                head = head.Substring(0, 200);
            sb.Append("- ").Append(rel).Append("：").Append(head).Append('\n');
            if (sb.Length > 30000)
                break;
        }
        return sb.Length == 0 ? "（没有）" : sb.ToString();
    }

    static List<Candidate> ParseItems(string reply)
    {
        string text = reply ?? "";
        int at = text.LastIndexOf("```dodd-scan", StringComparison.OrdinalIgnoreCase);
        string raw;
        if (at >= 0)
        {
            int start = text.IndexOf('\n', at);
            int end = start < 0 ? -1 : text.IndexOf("```", start + 1, StringComparison.Ordinal);
            if (start < 0 || end < 0)
                return null;
            raw = text.Substring(start + 1, end - start - 1);
        }
        else
        {
            int brace = text.IndexOf('{');
            if (brace < 0)
                return null;
            raw = text.Substring(brace);
        }
        try
        {
            var shape = JsonSerializer.Deserialize<CandidateList>(raw.Trim(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return (shape?.Items ?? new List<Candidate>()).Where(c => !string.IsNullOrWhiteSpace(c?.Title)).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static List<Finding> ToFindings(string repo, string docsRoot, List<Candidate> items, bool draft)
    {
        var list = new List<Finding>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int n = 1;
        foreach (Candidate c in items)
        {
            string kind = string.Equals(c.Audience, "engineering", StringComparison.OrdinalIgnoreCase) ? Kinds.Engineering : Kinds.Business;
            string path = Kinds.SuggestPath(docsRoot, kind, c.Title);
            string state = "new";
            string existing = Kinds.Clean(c.Existing);
            if (existing.Length > 0 && Kinds.SafeDoc(docsRoot, existing) && File.Exists(Path.Combine(repo, existing.Replace('/', Path.DirectorySeparatorChar))))
            {
                path = existing;
                state = "existing";
            }
            else
            {
                int dup = 2;
                while (!used.Add(path))
                {
                    string stem = path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? path.Substring(0, path.Length - 3) : path;
                    path = stem + "-" + dup.ToString() + ".md";
                    dup++;
                }
                if (File.Exists(Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar))))
                    state = "existing";
            }
            list.Add(new Finding
            {
                Id = (draft ? "d" : "f") + n.ToString(),
                Title = c.Title.Trim(),
                Summary = (c.Summary ?? "").Trim(),
                Behavior = (c.Behavior ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToList(),
                Kind = kind,
                Audience = Kinds.AudienceOf(kind),
                Path = path,
                Code = (c.Code ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToList(),
                Evidence = (c.Evidence ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToList(),
                State = state,
            });
            n++;
        }
        return list;
    }

    static readonly JsonSerializerOptions Pretty = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    sealed class CandidateList
    {
        public List<Candidate> Items { get; set; }
    }

    sealed class Candidate
    {
        public string Title { get; set; } = "";
        public string Audience { get; set; } = "business";
        public string Summary { get; set; } = "";
        public List<string> Behavior { get; set; } = new();
        public List<string> Code { get; set; } = new();
        public List<string> Evidence { get; set; } = new();
        public string Existing { get; set; }
    }
}

public sealed class ScanOutcome
{
    public List<Finding> Items { get; set; } = new();
    public string Error { get; set; }
    public long Input { get; set; }
    public long Output { get; set; }
}

/// <summary>理解项目做到哪一步。EtaSeconds 为 null 表示还估不出剩余时间。</summary>
public sealed class ScanPace
{
    public int Step { get; set; }
    public int Steps { get; set; }
    public string Text { get; set; } = "";
    public int? EtaSeconds { get; set; }
}
