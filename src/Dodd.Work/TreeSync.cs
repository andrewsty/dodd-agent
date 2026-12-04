namespace Dodd.Work;

public sealed class SyncFile
{
    public string Path { get; set; } = "";
    public long Mtime { get; set; }
    public string Text { get; set; }
    public string Base64 { get; set; }
    public bool Deleted { get; set; }
}

public static class TreeSync
{
    public const long MaxBytes = 50L * 1024 * 1024;

    public static List<SyncFile> List(string repo, IEnumerable<string> roots)
    {
        var list = new List<SyncFile>();
        if (string.IsNullOrEmpty(repo) || !Directory.Exists(repo))
            return list;
        foreach (string root in NormRoots(roots))
        {
            string full = Path.Combine(repo, root.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(full))
                continue;
            foreach (string file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(repo, file).Replace('\\', '/');
                if (Skip(rel))
                    continue;
                var info = new FileInfo(file);
                if (info.Length > MaxBytes)
                    continue;
                list.Add(Read(file, rel, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds()));
            }
        }
        return list;
    }

    /// <summary>
    /// 按修改时间把对方的文件合并进来。被覆盖的内容先备份。
    /// pullUnseen 为真时，把对方没带来、本仓库更新的文件一并返回。
    /// </summary>
    public static List<SyncFile> Apply(string repo, IReadOnlyList<SyncFile> incoming, IEnumerable<string> roots, bool pullUnseen)
    {
        var back = new List<SyncFile>();
        var allowed = NormRoots(roots);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(repo);
        foreach (SyncFile item in incoming ?? Array.Empty<SyncFile>())
        {
            string rel = Kinds.Clean(item?.Path);
            if (!Allowed(rel, allowed) || item == null || item.Deleted)
                continue;
            seen.Add(rel);
            string full = Path.Combine(repo, rel.Replace('/', Path.DirectorySeparatorChar));
            byte[] data = Bytes(item);
            if (data == null || data.Length > MaxBytes)
                continue;
            if (File.Exists(full))
            {
                var info = new FileInfo(full);
                long local = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
                byte[] have = File.ReadAllBytes(full);
                if (Same(have, data))
                    continue;
                if (local > item.Mtime)
                {
                    back.Add(Read(full, rel, local));
                    continue;
                }
                Backup(repo, rel, have);
            }
            string parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.WriteAllBytes(full, data);
            if (item.Mtime > 0)
                File.SetLastWriteTimeUtc(full, DateTimeOffset.FromUnixTimeSeconds(item.Mtime).UtcDateTime);
        }
        if (!pullUnseen)
            return back;
        foreach (SyncFile local in List(repo, allowed))
        {
            if (!seen.Contains(local.Path) && back.All(b => !string.Equals(b.Path, local.Path, StringComparison.OrdinalIgnoreCase)))
                back.Add(local);
        }
        return back;
    }

    static SyncFile Read(string full, string rel, long mtime)
    {
        byte[] data = File.ReadAllBytes(full);
        var row = new SyncFile { Path = rel, Mtime = mtime };
        if (IsText(data))
            row.Text = System.Text.Encoding.UTF8.GetString(data);
        else
            row.Base64 = Convert.ToBase64String(data);
        return row;
    }

    static byte[] Bytes(SyncFile item)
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

    static void Backup(string repo, string rel, byte[] data)
    {
        string dir = Path.Combine(repo, ".dodd-backup", DateTimeOffset.Now.ToString("yyyyMMddHHmmss"));
        string full = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full));
        File.WriteAllBytes(full, data);
    }

    static bool Same(byte[] a, byte[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    static bool IsText(byte[] data)
    {
        int n = Math.Min(data.Length, 8000);
        for (int i = 0; i < n; i++)
        {
            if (data[i] == 0)
                return false;
        }
        return true;
    }

    static bool Skip(string rel)
    {
        foreach (string part in rel.Split('/'))
        {
            if (part is ".git" or ".dodd" or ".dodd-backup" or "bin" or "obj" or "node_modules")
                return true;
        }
        return false;
    }

    static bool Allowed(string rel, List<string> roots)
    {
        if (rel.Length == 0 || rel.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
            return false;
        if (Skip(rel))
            return false;
        return roots.Any(r => rel.Equals(r, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase));
    }

    static List<string> NormRoots(IEnumerable<string> roots)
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
}
