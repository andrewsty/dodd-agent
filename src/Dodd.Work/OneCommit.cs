using System.Diagnostics;
using System.Text;

namespace Dodd.Work;

public static class OneCommit
{
    public static string Commit(string repo, string rel, string by, string byId, IReadOnlyList<string> authors, string note)
    {
        rel = Kinds.Clean(rel);
        if (rel.Length == 0 || rel.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
            return "路径不合法";
        string full = Path.Combine(repo, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            return null;
        var st = Git(repo, "status", "--porcelain=v1", "--", rel);
        if (st.code != 0)
            return st.text.Length == 0 ? "git status 失败" : st.text;
        if (st.text.Trim().Length == 0)
            return null;
        by = CleanName(string.IsNullOrEmpty(by) ? "未命名" : by);
        var who = new List<string>();
        foreach (string a in authors ?? Array.Empty<string>())
        {
            string n = CleanName(a);
            if (n.Length > 0 && !who.Contains(n))
                who.Add(n);
        }
        if (!who.Contains(by))
            who.Add(by);
        string kind = note == "新建" ? "新建" : "保存";
        string msg = "文档：" + kind + " " + rel + "\n\n保存人：" + by + "\n修改：" + string.Join("、", who) + "\n";
        var add = Git(repo, Env(by, byId), "add", "--", rel);
        if (add.code != 0)
            return add.text.Length == 0 ? "git add 失败" : add.text;
        var commit = Git(repo, Env(by, byId), "commit", "-m", msg, "--", rel);
        if (commit.code == 0)
            return null;
        if (commit.text.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
            return null;
        return commit.text.Length == 0 ? "提交失败" : commit.text;
    }

    /// <summary>只提交给定的路径。密钥类文件即使在路径里也不提交。</summary>
    public static string CommitPaths(string repo, string by, string byId, string message, IReadOnlyList<string> paths)
    {
        var take = new List<string>();
        foreach (string raw in paths ?? Array.Empty<string>())
        {
            if (!RepoFiles.CleanRel(raw, out string rel))
                continue;
            string full = Path.Combine(repo, rel.Replace('/', Path.DirectorySeparatorChar));
            var tracked = Git(repo, "ls-files", "--", rel);
            if (File.Exists(full) || Directory.Exists(full) || tracked.text.Trim().Length > 0)
                take.Add(rel);
        }
        if (take.Count == 0)
            return null;
        var args = new List<string> { "add", "-A", "--" };
        args.AddRange(take);
        var add = Git(repo, Env(by, byId), args.ToArray());
        if (add.code != 0)
            return add.text.Length == 0 ? "git add 失败" : add.text;
        var staged = Git(repo, "diff", "--cached", "--name-only");
        if (staged.code != 0)
            return staged.text.Length == 0 ? "git diff 失败" : staged.text;
        foreach (string line in staged.text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (RepoFiles.Secret(line) || line.StartsWith(".dodd/", StringComparison.Ordinal) || line.StartsWith(".dodd-backup/", StringComparison.Ordinal))
                Git(repo, "reset", "-q", "--", line);
        }
        staged = Git(repo, "diff", "--cached", "--name-only");
        if (staged.text.Trim().Length == 0)
            return null;
        var commitArgs = new List<string> { "commit", "-m", message, "--" };
        commitArgs.AddRange(take);
        var commit = Git(repo, Env(by, byId), commitArgs.ToArray());
        if (commit.code == 0)
            return null;
        if (commit.text.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
            return null;
        return commit.text.Length == 0 ? "提交失败" : commit.text;
    }

    public static string Head(string repo)
    {
        var r = Git(repo, "rev-parse", "--short", "HEAD");
        return r.code == 0 ? r.text.Trim() : "";
    }

    public static async Task<(bool ok, string error)> Push(string repo, CancellationToken ct)
    {
        var remote = Git(repo, "remote");
        if (remote.code != 0)
            return (false, remote.text.Length == 0 ? "git remote 失败" : remote.text.Trim());
        if (remote.text.Trim().Length == 0)
            return (false, "没有远程");
        var push = await Exec(repo, new[] { "git", "push", "-u", "origin", "HEAD" }, ct);
        if (push.code == 0)
            return (true, "");
        string err = push.text.Trim();
        return (false, err.Length == 0 ? "推送失败" : err);
    }

    public static string ReadVersion(string repo, string versionFile)
    {
        string rel = Kinds.Clean(string.IsNullOrWhiteSpace(versionFile) ? "VERSION" : versionFile);
        string full = Path.Combine(repo, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            return "0";
        string text = File.ReadAllText(full).Trim();
        int nl = text.IndexOfAny(new[] { '\r', '\n', ' ' });
        if (nl > 0)
            text = text.Substring(0, nl);
        return text.Length == 0 ? "0" : text;
    }

    public static string Bump(string path)
    {
        string text = File.Exists(path) ? File.ReadAllText(path) : "0.0.0";
        string next = BumpText(text);
        File.WriteAllText(path, next + "\n");
        return next;
    }

    public static string BumpText(string text)
    {
        string raw = (text ?? "").Trim();
        int start = -1;
        for (int i = 0; i < raw.Length; i++)
        {
            if (char.IsDigit(raw[i]))
            {
                start = i;
                break;
            }
        }
        if (start < 0)
            return "1";
        int end = start;
        while (end < raw.Length && (char.IsDigit(raw[end]) || raw[end] == '.'))
            end++;
        string token = raw.Substring(start, end - start).Trim('.');
        string[] parts = token.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !int.TryParse(parts[^1], out int last))
            return "1";
        parts[^1] = (last + 1).ToString();
        return string.Join('.', parts);
    }

    static Dictionary<string, string> Env(string by, string byId)
    {
        string email = Email(byId);
        return new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = by,
            ["GIT_AUTHOR_EMAIL"] = email,
            ["GIT_COMMITTER_NAME"] = by,
            ["GIT_COMMITTER_EMAIL"] = email,
        };
    }

    static string Email(string id)
    {
        var sb = new StringBuilder();
        foreach (char c in id ?? "")
        {
            if (c < 128 && (char.IsLetterOrDigit(c) || c is '.' or '_' or '-'))
                sb.Append(c);
        }
        string s = sb.ToString();
        return (s.Length == 0 ? "user" : s) + "@users.dodd";
    }

    static string CleanName(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name ?? "")
        {
            if (c == '\n' || c == '\r')
                continue;
            sb.Append(c);
        }
        string s = sb.ToString().Trim();
        return s.Length > 64 ? s.Substring(0, 64) : s;
    }

    static (int code, string text) Git(string repo, params string[] args) => Git(repo, null, args);

    static (int code, string text) Git(string repo, Dictionary<string, string> env, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);
        if (env != null)
        {
            foreach (var kv in env)
                psi.Environment[kv.Key] = kv.Value;
        }
        using var p = Process.Start(psi);
        string text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, text);
    }

    public static async Task<(int code, string text)> Exec(string repo, IReadOnlyList<string> argv, CancellationToken ct)
    {
        if (argv == null || argv.Count == 0)
            return (0, "");
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        string file = argv[0];
        if (file.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) || file.StartsWith("./", StringComparison.Ordinal) && file.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = "bash";
            psi.ArgumentList.Add(file);
        }
        else
        {
            psi.FileName = file;
        }
        for (int i = 1; i < argv.Count; i++)
            psi.ArgumentList.Add(argv[i]);
        using var p = new Process { StartInfo = psi };
        p.Start();
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        try
        {
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            throw;
        }
        string text = await stdout + await stderr;
        if (text.Length > 100000)
            text = text.Substring(text.Length - 100000);
        return (p.ExitCode, text);
    }
}
