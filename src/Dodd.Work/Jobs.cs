namespace Dodd.Work;

public sealed class JobBoard
{
    readonly object _gate = new();
    readonly List<string> _lines = new();
    public string Kind { get; private set; } = "";
    public string State { get; private set; } = "空闲";
    public string Phase { get; private set; } = "";
    public string By { get; private set; } = "";
    /// <summary>当前做到第几步。0 表示还没开始报进度。</summary>
    public int Step { get; private set; }
    public int Steps { get; private set; }
    /// <summary>按已经做完的步骤估的剩余秒数。-1 表示还估不出来。</summary>
    public int EtaSeconds { get; private set; } = -1;
    public long SinceUnix { get; private set; }

    public bool Busy
    {
        get { lock (_gate) return State is "进行中" or "AI 修复中"; }
    }

    public bool TryStart(string kind, string by)
    {
        lock (_gate)
        {
            if (State is "进行中" or "AI 修复中")
                return false;
            Kind = kind ?? "";
            By = by ?? "";
            State = "进行中";
            Phase = "";
            Step = 0;
            Steps = 0;
            EtaSeconds = -1;
            SinceUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _lines.Clear();
            return true;
        }
    }

    public void PhaseTo(string phase)
    {
        lock (_gate)
        {
            Phase = phase ?? "";
            Add(phase);
        }
    }

    /// <summary>理解项目、起草需求用。记下做到第几步、这一步在干什么、还要多久。明细仍用 Line 往日志里写。</summary>
    public void Pace(int step, int steps, string phase, int? etaSeconds)
    {
        lock (_gate)
        {
            Step = step < 0 ? 0 : step;
            Steps = steps < 0 ? 0 : steps;
            Phase = phase ?? "";
            EtaSeconds = etaSeconds ?? -1;
        }
    }

    public void Fixing()
    {
        lock (_gate) State = "AI 修复中";
    }

    public void Running()
    {
        lock (_gate)
        {
            if (State == "AI 修复中")
                State = "进行中";
        }
    }

    public void Line(string text)
    {
        lock (_gate) Add(text);
    }

    public void Finish(string state)
    {
        lock (_gate)
        {
            State = string.IsNullOrEmpty(state) ? "完成" : state;
            Add("状态：" + State);
        }
    }

    public string[] Lines()
    {
        lock (_gate) return _lines.ToArray();
    }

    public object Snapshot()
    {
        lock (_gate)
            return new
            {
                busy = State is "进行中" or "AI 修复中",
                kind = Kind,
                by = By,
                state = State,
                phase = Phase,
                step = Step,
                steps = Steps,
                since = SinceUnix,
                eta = EtaSeconds,
            };
    }

    public void Save(string repo)
    {
        if (string.IsNullOrEmpty(repo))
            return;
        try
        {
            string dir = Path.Combine(repo, ".dodd");
            Directory.CreateDirectory(dir);
            string json = System.Text.Json.JsonSerializer.Serialize(Snapshot());
            File.WriteAllText(Path.Combine(dir, "job.json"), json);
        }
        catch (IOException)
        {
        }
    }

    public static void MarkInterrupted(string repo)
    {
        if (string.IsNullOrEmpty(repo))
            return;
        string file = Path.Combine(repo, ".dodd", "job.json");
        if (!File.Exists(file))
            return;
        try
        {
            string json = File.ReadAllText(file);
            if (json.Contains("\"进行中\"", StringComparison.Ordinal) || json.Contains("\"AI 修复中\"", StringComparison.Ordinal))
                File.WriteAllText(file, json.Replace("\"进行中\"", "\"中断\"").Replace("\"AI 修复中\"", "\"中断\""));
        }
        catch (IOException)
        {
        }
    }

    void Add(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Length == 0)
                continue;
            _lines.Add(line);
            if (_lines.Count > 4000)
                _lines.RemoveAt(0);
        }
    }
}

public sealed class ReleaseOptionPick
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string VersionFile { get; set; } = "";
    public List<string> Package { get; set; } = new();
}

public sealed class ReleaseRequest
{
    public string Actor { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string VersionFile { get; set; } = "VERSION";
    public int FixLimit { get; set; } = 2;
    public List<string> FixDirs { get; set; } = new();
    public List<string> Build { get; set; } = new();
    public List<string> Deploy { get; set; } = new();
    /// <summary>发布提交只提交这些路径（目录或文件）。其余改动留在工作区，不会被顺手提交。</summary>
    public List<string> Commit { get; set; } = new();
    public List<ReleaseOptionPick> Options { get; set; } = new();
}

public static class ReleaseRun
{
    public static async Task Run(string repo, JobBoard board, ReleaseRequest req, Func<string, string, CancellationToken, Task<string>> fix, CancellationToken ct)
    {
        req ??= new ReleaseRequest();
        var fixedFiles = new List<string>();
        var record = new ReleaseRecord
        {
            Id = DateTimeOffset.Now.ToString("yyyyMMddHHmmss"),
            Kind = "编译发布",
            By = string.IsNullOrWhiteSpace(req.Actor) ? "未命名" : req.Actor.Trim(),
            Started = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK"),
            Options = (req.Options ?? new()).Select(o => string.IsNullOrWhiteSpace(o.Title) ? o.Id : o.Title).ToList(),
            Version = OneCommit.ReadVersion(repo, req.VersionFile),
        };
        try
        {
            await RunInner(repo, board, req, fix, fixedFiles, record, ct);
        }
        finally
        {
            record.Ended = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK");
            record.State = StateOf(board);
            record.Fixed = fixedFiles.ToList();
            string[] lines = board.Lines();
            record.Tail = lines.Skip(Math.Max(0, lines.Length - 30)).ToList();
            record.Save(repo);
        }
    }

    static string StateOf(JobBoard board) => board.State;

    static async Task RunInner(string repo, JobBoard board, ReleaseRequest req, Func<string, string, CancellationToken, Task<string>> fix, List<string> fixedFiles, ReleaseRecord record, CancellationToken ct)
    {
        try
        {
            board.PhaseTo("编译");
            StepResult built = await Step(repo, board, "编译", req.Build, req.FixLimit, fix, fixedFiles, ct);
            if (built != StepResult.Ok)
            {
                board.Finish(built == StepResult.Stopped ? "已停止" : "失败");
                return;
            }
            board.PhaseTo("按选项改版本");
            string main = Kinds.Clean(string.IsNullOrWhiteSpace(req.VersionFile) ? "VERSION" : req.VersionFile);
            foreach (ReleaseOptionPick opt in req.Options ?? new List<ReleaseOptionPick>())
            {
                string file = Kinds.Clean(opt.VersionFile);
                if (file.Length == 0 || file == main)
                {
                    board.Line((opt.Title ?? opt.Id) + " 没有单独的版本文件，跳过");
                    continue;
                }
                if (file.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
                {
                    board.Line("版本文件路径不合法，跳过");
                    continue;
                }
                string full = Path.Combine(repo, file.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                string next = OneCommit.Bump(full);
                board.Line((opt.Title ?? opt.Id) + " 版本改为 " + next);
            }
            if (ct.IsCancellationRequested)
            {
                board.Line("已停止，不提交，不部署");
                board.Finish("已停止");
                return;
            }
            board.PhaseTo("同步文档");
            board.Line("网页上的文档已经在仓库里");
            string version = OneCommit.ReadVersion(repo, req.VersionFile);
            record.Version = version;
            board.PhaseTo("提交并推送");
            string who = string.IsNullOrWhiteSpace(req.Actor) ? "未命名" : req.Actor.Trim();
            string when = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK");
            string fixedLine = fixedFiles.Count == 0 ? "" : "\nAI 修过的文件：" + string.Join("、", fixedFiles);
            string message = "发布：版本 " + version + "\n\n操作人：" + who + "\n时间：" + when + fixedLine + "\n";
            var paths = CommitPaths(req, fixedFiles);
            string commit = OneCommit.CommitPaths(repo, who, req.ActorId, message, paths);
            if (commit != null)
            {
                board.Line("提交失败：" + commit);
                board.Finish("失败");
                return;
            }
            board.Line("已提交 发布：版本 " + version);
            record.Commit = OneCommit.Head(repo);
            bool pushed = false;
            var push = await OneCommit.Push(repo, ct);
            if (push.ok)
            {
                pushed = true;
                board.Line("已推送当前分支");
            }
            else
            {
                board.Line("推送失败：" + push.error + "。仍然部署，下次发布成功时再一起推送");
            }
            board.PhaseTo("安装包");
            foreach (ReleaseOptionPick opt in req.Options ?? new List<ReleaseOptionPick>())
            {
                if (opt.Package == null || opt.Package.Count == 0)
                    continue;
                if (!pushed)
                {
                    board.Line((opt.Title ?? opt.Id) + " 跳过，因为这一步还没推送成功");
                    continue;
                }
                StepResult packed = await Step(repo, board, opt.Title ?? "安装包", opt.Package, req.FixLimit, fix, fixedFiles, ct);
                if (packed == StepResult.Stopped)
                {
                    board.Line("已停止，不部署");
                    board.Finish("已停止");
                    return;
                }
                if (packed == StepResult.Failed)
                    board.Line((opt.Title ?? opt.Id) + " 没打成，继续部署");
            }
            if (ct.IsCancellationRequested)
            {
                board.Line("已停止，不部署");
                board.Finish("已停止");
                return;
            }
            board.PhaseTo("部署");
            int before = fixedFiles.Count;
            StepResult deployed = await Step(repo, board, "部署", req.Deploy, req.FixLimit, fix, fixedFiles, ct);
            if (deployed == StepResult.Stopped)
            {
                board.Finish("已停止");
                return;
            }
            if (deployed == StepResult.Failed)
            {
                board.Finish("失败");
                return;
            }
            if (fixedFiles.Count > before)
            {
                string again = "发布：版本 " + version + " 的修复\n\n操作人：" + who + "\n时间：" + DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK")
                    + "\nAI 修过的文件：" + string.Join("、", fixedFiles) + "\n";
                string extra = OneCommit.CommitPaths(repo, who, req.ActorId, again, CommitPaths(req, fixedFiles));
                board.Line(extra == null ? "部署阶段的修复已另行提交" : "修复提交没做成：" + extra);
            }
            board.Finish("完成");
        }
        catch (OperationCanceledException)
        {
            board.Line("已停止，不部署");
            board.Finish("已停止");
        }
    }

    public static async Task RunSummary(string repo, JobBoard board, string actor, List<List<string>> steps, CancellationToken ct)
    {
        try
        {
            if (steps == null || steps.Count == 0)
            {
                board.Line("没有配置工作总结");
                board.Finish("失败");
                return;
            }
            int n = 1;
            foreach (List<string> step in steps)
            {
                board.PhaseTo("步骤 " + n.ToString());
                var run = await OneCommit.Exec(repo, step, ct);
                board.Line(run.text);
                if (run.code != 0)
                {
                    board.Line("停下：这一步退出码 " + run.code.ToString());
                    board.Finish("失败");
                    return;
                }
                n++;
            }
            board.Line(string.IsNullOrWhiteSpace(actor) ? "工作总结做完" : actor.Trim() + " 的工作总结做完");
            board.Finish("完成");
        }
        catch (OperationCanceledException)
        {
            board.Finish("已停止");
        }
    }

    /// <summary>发布提交的范围：配置里写的、版本文件、AI 修过的文件。工作区里别的改动不碰。</summary>
    static List<string> CommitPaths(ReleaseRequest req, List<string> fixedFiles)
    {
        var list = new List<string>();
        void Add(string p)
        {
            if (RepoFiles.CleanRel(p, out string clean) && !RepoFiles.Secret(clean) && !list.Contains(clean))
                list.Add(clean);
        }
        foreach (string p in req.Commit ?? new())
            Add(p);
        Add(string.IsNullOrWhiteSpace(req.VersionFile) ? "VERSION" : req.VersionFile);
        foreach (ReleaseOptionPick opt in req.Options ?? new())
            Add(opt.VersionFile);
        foreach (string note in fixedFiles)
        {
            foreach (string p in note.Split('、'))
                Add(p);
        }
        return list;
    }

    enum StepResult { Ok, Failed, Stopped }

    static async Task<StepResult> Step(string repo, JobBoard board, string name, IReadOnlyList<string> argv, int limit, Func<string, string, CancellationToken, Task<string>> fix, List<string> fixedFiles, CancellationToken ct)
    {
        if (argv == null || argv.Count == 0)
        {
            board.Line(name + " 没有命令，跳过");
            return StepResult.Ok;
        }
        if (limit < 0)
            limit = 0;
        int fixes = 0;
        bool retried = false;
        while (true)
        {
            if (ct.IsCancellationRequested)
                return StepResult.Stopped;
            var run = await OneCommit.Exec(repo, argv, ct);
            if (!string.IsNullOrWhiteSpace(run.text))
                board.Line(run.text.Trim());
            if (run.code == 0)
                return StepResult.Ok;
            if (ct.IsCancellationRequested)
                return StepResult.Stopped;
            if (!retried && Network(run.text))
            {
                retried = true;
                board.Line("网络抖动，不改代码，重跑这一步");
                continue;
            }
            if (fixes >= limit || fix == null)
            {
                board.Line("停下：" + name + " 失败。自动修复" + (limit == 0 ? "已关闭" : "已经用完") + "。");
                return StepResult.Failed;
            }
            board.Fixing();
            board.Line("AI 修复中");
            string note;
            try { note = await fix(name, run.text ?? "", ct); }
            finally { board.Running(); }
            if (string.IsNullOrWhiteSpace(note))
            {
                board.Line("停下：这一步要改业务行为，或者问题在脚本和远程机器上，不自动改");
                return StepResult.Failed;
            }
            fixes++;
            if (!fixedFiles.Contains(note))
                fixedFiles.Add(note);
            board.Line("已做最小修改：" + note);
        }
    }

    static bool Network(string text)
    {
        string s = text ?? "";
        return s.Contains("Could not resolve", StringComparison.OrdinalIgnoreCase)
            || s.Contains("Connection reset", StringComparison.OrdinalIgnoreCase)
            || s.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
            || s.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || s.Contains("Temporary failure", StringComparison.OrdinalIgnoreCase)
            || s.Contains("网络", StringComparison.Ordinal);
    }
}
