using System.Security.Cryptography;

namespace Dodd.Work;

public sealed class SyncFile
{
    public string Path { get; set; } = "";
    public long Mtime { get; set; }
    public string Text { get; set; }
    public string Base64 { get; set; }
    public bool Deleted { get; set; }
}

/// <summary>一个文件现在的样子：内容哈希。By 是最近一次由 AI 改它时的提交人，没有就空。</summary>
public sealed class FileState
{
    public string Path { get; set; } = "";
    public string Hash { get; set; } = "";
    public long Size { get; set; }
    public string By { get; set; }
}

/// <summary>
/// 开放目录在协作服务和开发机之间的同步，按内容哈希比较，不看修改时间。
/// 这里只管列出、读出、写入和删除；谁新谁旧、有没有冲突，由协作服务对照上次同步时的基线来定。
/// </summary>
public static class TreeSync
{
    public const long MaxBytes = 50L * 1024 * 1024;

    public static List<FileState> State(string repo, IEnumerable<string> roots)
    {
        var list = new List<FileState>();
        foreach (string full in Walk(repo, roots))
        {
            string rel = Path.GetRelativePath(repo, full).Replace('\\', '/');
            var info = new FileInfo(full);
            if (info.Length > MaxBytes)
                continue;
            string hash;
            try { hash = HashFile(full); }
            catch (IOException) { continue; }
            list.Add(new FileState { Path = rel, Hash = hash, Size = info.Length });
        }
        return list;
    }

    public static List<SyncFile> Get(string repo, IEnumerable<string> paths, IEnumerable<string> roots)
    {
        var allowed = NormRoots(roots);
        var list = new List<SyncFile>();
        foreach (string raw in paths ?? Array.Empty<string>())
        {
            string rel = Kinds.Clean(raw);
            if (!Allowed(rel, allowed) || !RepoFiles.Inside(repo, rel, out string full) || !File.Exists(full))
                continue;
            var info = new FileInfo(full);
            if (info.Length > MaxBytes)
                continue;
            list.Add(Read(full, rel, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds()));
        }
        return list;
    }

    /// <summary>写入和删除。被盖掉的旧内容先留到 .dodd-backup。</summary>
    public static List<string> Put(string repo, IEnumerable<SyncFile> files, IEnumerable<string> deletes, IEnumerable<string> roots)
    {
        var allowed = NormRoots(roots);
        var done = new List<string>();
        string stamp = DateTimeOffset.Now.ToString("yyyyMMddHHmmss");
        Directory.CreateDirectory(repo);
        foreach (SyncFile item in files ?? Array.Empty<SyncFile>())
        {
            string rel = Kinds.Clean(item?.Path);
            if (item == null || !Allowed(rel, allowed) || !RepoFiles.Inside(repo, rel, out string full))
                continue;
            byte[] data = Bytes(item);
            if (data == null || data.Length > MaxBytes)
                continue;
            if (File.Exists(full))
            {
                byte[] have = File.ReadAllBytes(full);
                if (have.AsSpan().SequenceEqual(data))
                    continue;
                Backup(repo, rel, have, stamp);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            string tmp = full + ".dodd-tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, full, true);
            done.Add(rel);
        }
        foreach (string raw in deletes ?? Array.Empty<string>())
        {
            string rel = Kinds.Clean(raw);
            if (!Allowed(rel, allowed) || !RepoFiles.Inside(repo, rel, out string full) || !File.Exists(full))
                continue;
            Backup(repo, rel, File.ReadAllBytes(full), stamp);
            File.Delete(full);
            done.Add(rel);
            PruneEmpty(repo, Path.GetDirectoryName(full), allowed);
        }
        return done;
    }

    public static string HashBytes(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string HashFile(string full)
    {
        using var stream = File.OpenRead(full);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static SyncFile Read(string full, string rel, long mtime)
    {
        byte[] data = File.ReadAllBytes(full);
        var row = new SyncFile { Path = rel, Mtime = mtime };
        if (RepoFiles.LooksText(data) && IsUtf8(data))
            row.Text = System.Text.Encoding.UTF8.GetString(data);
        else
            row.Base64 = Convert.ToBase64String(data);
        return row;
    }

    public static byte[] Bytes(SyncFile item)
    {
        if (!string.IsNullOrEmpty(item.Base64))
        {
            try { return Convert.FromBase64String(item.Base64); }
            catch (FormatException) { return null; }
        }
        if (item.Text == null)
            return null;
        return System.Text.Encoding.UTF8.GetBytes(item.Text);
    }

    public static bool Allowed(string rel, List<string> roots)
    {
        if (rel.Length == 0 || rel.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
            return false;
        if (Skip(rel))
            return false;
        return roots.Any(r => rel.Equals(r, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase));
    }

    public static List<string> NormRoots(IEnumerable<string> roots)
    {
        var list = new List<string>();
        foreach (string root in roots ?? Array.Empty<string>())
        {
            string clean = Kinds.Clean(root);
            if (clean.Length > 0 && clean.Split('/').All(p => p.Length > 0 && p != "." && p != ".."))
                list.Add(clean);
        }
        return list;
    }

    static IEnumerable<string> Walk(string repo, IEnumerable<string> roots)
    {
        if (string.IsNullOrEmpty(repo) || !Directory.Exists(repo))
            yield break;
        foreach (string root in NormRoots(roots))
        {
            if (!RepoFiles.Inside(repo, root, out string dir) || !Directory.Exists(dir))
                continue;
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(repo, file).Replace('\\', '/');
                if (Skip(rel) || rel.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".dodd-tmp", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (new FileInfo(file).LinkTarget != null)
                    continue;
                yield return file;
            }
        }
    }

    static void Backup(string repo, string rel, byte[] data, string stamp)
    {
        string full = Path.Combine(repo, ".dodd-backup", stamp, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full));
        File.WriteAllBytes(full, data);
    }

    static void PruneEmpty(string repo, string dir, List<string> roots)
    {
        string root = Path.GetFullPath(repo);
        while (!string.IsNullOrEmpty(dir) && dir.StartsWith(root, StringComparison.Ordinal))
        {
            string rel = Path.GetRelativePath(root, dir).Replace('\\', '/');
            if (roots.Any(r => r.Equals(rel, StringComparison.OrdinalIgnoreCase)) || !Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any())
                return;
            Directory.Delete(dir);
            dir = Path.GetDirectoryName(dir);
        }
    }

    static bool IsUtf8(byte[] data)
    {
        try
        {
            new System.Text.UTF8Encoding(false, true).GetString(data);
            return true;
        }
        catch (System.Text.DecoderFallbackException)
        {
            return false;
        }
    }

    static bool Skip(string rel)
    {
        foreach (string part in rel.Split('/'))
        {
            if (part is ".git" or ".dodd" or ".dodd-backup" or "bin" or "obj" or "node_modules")
                return true;
            if (part.StartsWith('.'))
                return true;
        }
        return RepoFiles.Secret(rel);
    }
}
