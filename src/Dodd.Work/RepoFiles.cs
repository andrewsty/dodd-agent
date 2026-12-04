using System.Text;

namespace Dodd.Work;

/// <summary>
/// 仓库里哪些文件能读给模型、能被 AI 改、能随发布提交，都在这里判断。
/// 密钥类文件（.env、私钥、代理口令文件）一律不读、不改、不提交。
/// </summary>
public static class RepoFiles
{
    public const int MaxReadBytes = 400 * 1024;

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".dodd", ".dodd-backup", ".svn", ".hg", ".idea", ".vs", ".vscode", ".venv", "venv",
        "node_modules", "bin", "obj", "dist", "build", "out", "target", "vendor", "__pycache__",
        ".next", ".nuxt", "coverage", "packages", ".gradle",
    };

    static readonly HashSet<string> BinaryExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".svgz", ".pdf", ".zip", ".gz", ".tgz", ".7z", ".rar",
        ".exe", ".dll", ".so", ".dylib", ".bin", ".class", ".jar", ".war", ".pdb", ".o", ".a", ".lib",
        ".mp3", ".mp4", ".mov", ".avi", ".wav", ".ttf", ".otf", ".woff", ".woff2", ".eot", ".psd",
        ".db", ".sqlite", ".lock", ".min.js", ".map",
    };

    /// <summary>密钥、证书、本机配置。不给模型看，AI 不能改，发布不提交。</summary>
    public static bool Secret(string rel)
    {
        string name = Name(rel).ToLowerInvariant();
        if (name == ".env" || name.StartsWith(".env.", StringComparison.Ordinal) || name.EndsWith(".env", StringComparison.Ordinal))
            return true;
        if (name.EndsWith(".pem") || name.EndsWith(".key") || name.EndsWith(".p12") || name.EndsWith(".pfx") || name.EndsWith(".keystore") || name.EndsWith(".jks"))
            return true;
        if (name.StartsWith("id_rsa") || name.StartsWith("id_ed25519") || name.StartsWith("id_ecdsa"))
            return true;
        if (name == "dodd-agent.env" || name == ".npmrc" || name == ".pypirc" || name == ".netrc" || name == "credentials" || name == "credentials.json")
            return true;
        return name.Contains("secret", StringComparison.Ordinal) && !name.EndsWith(".md", StringComparison.Ordinal);
    }

    public static bool SkippedDir(string name) => SkipDirs.Contains(name) || (name.Length > 0 && name[0] == '.' && name != ".github");

    public static bool Binary(string rel)
    {
        string name = Name(rel).ToLowerInvariant();
        foreach (string ext in BinaryExt)
        {
            if (name.EndsWith(ext, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>仓库里的相对路径是否合法：不含 ..、不以 / 开头、不进被跳过的目录。</summary>
    public static bool CleanRel(string rel, out string clean)
    {
        clean = Kinds.Clean(rel);
        if (clean.Length == 0 || clean.Split('/').Any(p => p.Length == 0 || p == "." || p == ".." || p.IndexOf(':') >= 0))
            return false;
        return true;
    }

    /// <summary>真实路径必须还在仓库里。符号链接指到外面的不认。</summary>
    public static bool Inside(string repo, string rel, out string full)
    {
        full = null;
        if (!CleanRel(rel, out string clean))
            return false;
        string root = Path.GetFullPath(repo).TrimEnd(Path.DirectorySeparatorChar);
        full = Path.GetFullPath(Path.Combine(root, clean.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return false;
        string probe = root;
        foreach (string part in clean.Split('/'))
        {
            probe = Path.Combine(probe, part);
            FileSystemInfo info = Directory.Exists(probe) ? new DirectoryInfo(probe) : new FileInfo(probe);
            if (info.Exists && info.LinkTarget != null)
            {
                FileSystemInfo target = info.ResolveLinkTarget(true);
                if (target == null || !Path.GetFullPath(target.FullName).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    /// <summary>仓库里所有可读的文本文件，按路径排好。except 里的目录不列（比如文档目录本身）。</summary>
    public static List<RepoFile> List(string repo, IEnumerable<string> except = null)
    {
        var list = new List<RepoFile>();
        if (string.IsNullOrEmpty(repo) || !Directory.Exists(repo))
            return list;
        var skip = (except ?? Array.Empty<string>()).Select(Kinds.Clean).Where(s => s.Length > 0).ToList();
        string root = Path.GetFullPath(repo);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir).ToList(); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                string rel = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if (skip.Any(s => rel.Equals(s, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(s + "/", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (Directory.Exists(entry))
                {
                    if (!SkippedDir(name) && new DirectoryInfo(entry).LinkTarget == null)
                        stack.Push(entry);
                    continue;
                }
                if (name.Length == 0 || Secret(rel) || Binary(rel))
                    continue;
                long size;
                try
                {
                    var info = new FileInfo(entry);
                    if (info.LinkTarget != null)
                        continue;
                    size = info.Length;
                }
                catch (IOException) { continue; }
                if (size > MaxReadBytes)
                    continue;
                list.Add(new RepoFile { Path = rel, Size = size });
            }
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return list;
    }

    /// <summary>读一个文件给模型。不是文本、太大、是密钥或在仓库外的，返回 null 并给出原因。</summary>
    public static string Read(string repo, string rel, out string why)
    {
        why = null;
        if (!Inside(repo, rel, out string full))
        {
            why = "路径不在仓库里";
            return null;
        }
        rel = Kinds.Clean(rel);
        if (Secret(rel))
        {
            why = "这是密钥类文件，不读";
            return null;
        }
        if (!File.Exists(full))
        {
            why = "没有这个文件";
            return null;
        }
        var info = new FileInfo(full);
        if (info.Length > MaxReadBytes)
        {
            why = "文件太大（" + (info.Length / 1024).ToString() + " KB）";
            return null;
        }
        byte[] data = File.ReadAllBytes(full);
        if (!LooksText(data))
        {
            why = "不是文本文件";
            return null;
        }
        return Encoding.UTF8.GetString(data);
    }

    /// <summary>只列路径的目录树，给模型认路。太多时截断并说明。</summary>
    public static string Tree(IReadOnlyList<RepoFile> files, int max = 800)
    {
        var sb = new StringBuilder();
        int n = 0;
        foreach (RepoFile file in files)
        {
            if (n >= max)
            {
                sb.Append("……还有 ").Append(files.Count - max).Append(" 个文件没列出\n");
                break;
            }
            sb.Append(file.Path).Append('\n');
            n++;
        }
        return sb.ToString();
    }

    public static bool LooksText(byte[] data)
    {
        int n = Math.Min(data.Length, 8000);
        for (int i = 0; i < n; i++)
        {
            if (data[i] == 0)
                return false;
        }
        return true;
    }

    static string Name(string rel)
    {
        rel = Kinds.Clean(rel);
        int at = rel.LastIndexOf('/');
        return at < 0 ? rel : rel.Substring(at + 1);
    }
}

public sealed class RepoFile
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
}
