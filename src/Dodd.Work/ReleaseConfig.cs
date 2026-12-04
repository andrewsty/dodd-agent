using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dodd.Work;

/// <summary>
/// 编译发布怎么做，写在仓库根目录的 dodd.release.json 里，随代码一起提交。
/// 代理只跑这个文件里写的命令；网页上的管理员可以改这个文件，但不能临时塞别的命令进来。
/// </summary>
public sealed class ReleaseConfig
{
    public const string FileName = "dodd.release.json";

    [JsonPropertyName("versionFile")] public string VersionFile { get; set; } = "VERSION";
    /// <summary>编译或部署失败时，AI 可以改的目录。空表示不自动修复。</summary>
    [JsonPropertyName("fixDirs")] public List<string> FixDirs { get; set; } = new();
    [JsonPropertyName("fixLimit")] public int FixLimit { get; set; } = 2;
    [JsonPropertyName("build")] public List<string> Build { get; set; } = new();
    [JsonPropertyName("deploy")] public List<string> Deploy { get; set; } = new();
    /// <summary>发布时一并提交的目录或文件。文档目录、AI 可写目录、版本文件会自动加上。</summary>
    [JsonPropertyName("commit")] public List<string> Commit { get; set; } = new();
    [JsonPropertyName("options")] public List<ReleaseOptionPick> Options { get; set; } = new();
    /// <summary>工作总结的命令，一行一个步骤。</summary>
    [JsonPropertyName("summary")] public List<List<string>> Summary { get; set; } = new();

    static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string PathOf(string repo) => Path.Combine(repo, FileName);

    /// <summary>读仓库里的发布配置。没有文件返回 null；写坏了返回 null 并给出原因。</summary>
    public static ReleaseConfig Load(string repo, out string error)
    {
        error = null;
        if (string.IsNullOrEmpty(repo))
        {
            error = "开发机上还没有仓库";
            return null;
        }
        string file = PathOf(repo);
        if (!File.Exists(file))
        {
            error = "仓库里还没有 " + FileName;
            return null;
        }
        try
        {
            ReleaseConfig cfg = JsonSerializer.Deserialize<ReleaseConfig>(File.ReadAllText(file), Opts) ?? new ReleaseConfig();
            error = cfg.Check();
            return error == null ? cfg : null;
        }
        catch (JsonException ex)
        {
            error = FileName + " 写得不对：" + ex.Message;
            return null;
        }
    }

    public static string Text(string repo)
    {
        string file = PathOf(repo);
        return File.Exists(file) ? File.ReadAllText(file) : "";
    }

    /// <summary>网页上改配置。先检查能读懂、路径合法再写。</summary>
    public static string Save(string repo, string text)
    {
        ReleaseConfig cfg;
        try { cfg = JsonSerializer.Deserialize<ReleaseConfig>(text ?? "", Opts); }
        catch (JsonException ex) { return "写得不对：" + ex.Message; }
        if (cfg == null)
            return "内容是空的";
        string bad = cfg.Check();
        if (bad != null)
            return bad;
        File.WriteAllText(PathOf(repo), JsonSerializer.Serialize(cfg, Opts) + "\n");
        return null;
    }

    public string Check()
    {
        foreach (string dir in (FixDirs ?? new()).Concat(Commit ?? new()).Append(VersionFile ?? "VERSION"))
        {
            if (!RepoFiles.CleanRel(dir, out _))
                return "路径不合法：" + dir;
        }
        foreach (ReleaseOptionPick opt in Options ?? new())
        {
            if (string.IsNullOrWhiteSpace(opt.Id))
                return "选项要有 id";
            if (!string.IsNullOrWhiteSpace(opt.VersionFile) && !RepoFiles.CleanRel(opt.VersionFile, out _))
                return "路径不合法：" + opt.VersionFile;
        }
        if (FixLimit < 0 || FixLimit > 5)
            return "fixLimit 只能是 0 到 5";
        return null;
    }

    /// <summary>给网页看的摘要：有没有配置、有哪些选项、会跑什么。</summary>
    public object Sight() => new
    {
        enabled = (Build?.Count ?? 0) > 0 || (Deploy?.Count ?? 0) > 0,
        summary = (Summary?.Count ?? 0) > 0,
        build = string.Join(" ", Build ?? new()),
        deploy = string.Join(" ", Deploy ?? new()),
        options = (Options ?? new()).Select(o => new { id = o.Id, title = string.IsNullOrWhiteSpace(o.Title) ? o.Id : o.Title }).ToList(),
    };
}

/// <summary>每次发布留一条记录在 .dodd/releases，谁、什么时候、哪个版本、结果、AI 改了什么。</summary>
public sealed class ReleaseRecord
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string By { get; set; } = "";
    public string Started { get; set; } = "";
    public string Ended { get; set; } = "";
    public string Version { get; set; } = "";
    public string State { get; set; } = "";
    public string Commit { get; set; } = "";
    public List<string> Options { get; set; } = new();
    public List<string> Fixed { get; set; } = new();
    public List<string> Tail { get; set; } = new();

    static string Dir(string repo) => Path.Combine(repo, ".dodd", "releases");

    public void Save(string repo)
    {
        try
        {
            Directory.CreateDirectory(Dir(repo));
            File.WriteAllText(Path.Combine(Dir(repo), Id + ".json"), JsonSerializer.Serialize(this));
        }
        catch (IOException)
        {
        }
    }

    public static List<ReleaseRecord> List(string repo, int max = 50)
    {
        var list = new List<ReleaseRecord>();
        if (string.IsNullOrEmpty(repo) || !Directory.Exists(Dir(repo)))
            return list;
        foreach (string file in Directory.EnumerateFiles(Dir(repo), "*.json").OrderByDescending(f => f, StringComparer.Ordinal).Take(max))
        {
            try
            {
                ReleaseRecord rec = JsonSerializer.Deserialize<ReleaseRecord>(File.ReadAllText(file));
                if (rec != null)
                    list.Add(rec);
            }
            catch (JsonException)
            {
            }
            catch (IOException)
            {
            }
        }
        return list;
    }
}
