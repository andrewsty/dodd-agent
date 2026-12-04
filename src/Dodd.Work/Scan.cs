namespace Dodd.Work;

public sealed class Finding
{
    public string Id { get; set; } = "";
    public string Audience { get; set; } = "business";
    public string Kind { get; set; } = Kinds.Business;
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> Code { get; set; } = new();
    public List<string> Evidence { get; set; } = new();
    public string State { get; set; } = "new";
}

public sealed class Written
{
    public string Path { get; set; } = "";
    public bool Created { get; set; }
    public string Skip { get; set; } = "";
}

public static class RepoScan
{
    static readonly HashSet<string> SkipDir = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", "dist", ".dodd", ".dodd-backup",
    };

    static readonly HashSet<string> SourceExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".js", ".ts", ".tsx", ".jsx", ".py", ".go", ".java", ".rs", ".vue", ".php", ".rb", ".sh",
    };

    public static List<Finding> Read(string repo, string docsRoot)
    {
        var list = new List<Finding>();
        docsRoot = Kinds.Clean(docsRoot);
        if (string.IsNullOrEmpty(repo) || !Directory.Exists(repo))
            return list;
        foreach (string file in Walk(repo))
        {
            string rel = Rel(repo, file);
            if (Under(rel, docsRoot))
                continue;
            if (rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                list.AddRange(FromMarkdown(rel, ReadHead(file, 20000)));
            else if (SourceExt.Contains(Path.GetExtension(rel)))
                list.Add(FromSource(rel, ReadHead(file, 4000)));
        }
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int n = 1;
        foreach (Finding item in list)
        {
            item.Kind = Kinds.Classify(item.Title, item.Summary, item.Evidence);
            item.Audience = Kinds.AudienceOf(item.Kind);
            item.Path = Kinds.SuggestPath(docsRoot, item.Kind, item.Title);
            string path = item.Path;
            int dup = 2;
            while (!used.Add(path))
            {
                string stem = path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? path.Substring(0, path.Length - 3) : path;
                path = stem + "-" + dup.ToString() + ".md";
                dup++;
            }
            item.Path = path;
            string full = Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar));
            item.State = File.Exists(full) ? "existing" : "new";
            item.Id = "f" + n.ToString();
            n++;
        }
        return list;
    }

    public static List<Written> Confirm(string repo, string docsRoot, IReadOnlyList<Finding> items, bool allowEngineering)
    {
        var written = new List<Written>();
        docsRoot = Kinds.Clean(docsRoot);
        foreach (Finding item in items ?? Array.Empty<Finding>())
        {
            var row = new Written { Path = Kinds.Clean(item?.Path) };
            if (item == null || !Kinds.SafeDoc(docsRoot, row.Path))
            {
                row.Skip = "路径不合法";
                written.Add(row);
                continue;
            }
            if (!allowEngineering && row.Path.Contains("/" + Kinds.Engineering + "/", StringComparison.Ordinal))
            {
                row.Skip = "业务专家不写研发需求";
                written.Add(row);
                continue;
            }
            string full = Path.Combine(repo, row.Path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
            {
                row.Skip = "已有文档";
                written.Add(row);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, Body(item));
            row.Created = true;
            written.Add(row);
        }
        return written;
    }

    public static string Body(Finding item)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("# ").Append(string.IsNullOrWhiteSpace(item.Title) ? "未命名" : item.Title.Trim()).Append("\n\n");
        sb.Append(string.IsNullOrWhiteSpace(item.Summary) ? "待补充。" : item.Summary.Trim()).Append("\n\n");
        sb.Append("代码位置：\n\n");
        foreach (string code in item.Code ?? new List<string>())
        {
            if (!string.IsNullOrWhiteSpace(code))
                sb.Append("- ").Append(code.Trim()).Append('\n');
        }
        if (item.Code == null || item.Code.Count == 0)
            sb.Append("- （没有对应代码）\n");
        sb.Append("\n依据：\n\n");
        foreach (string ev in item.Evidence ?? new List<string>())
        {
            if (!string.IsNullOrWhiteSpace(ev))
                sb.Append("- ").Append(ev.Trim()).Append('\n');
        }
        return sb.ToString();
    }

    static List<Finding> FromMarkdown(string rel, string text)
    {
        var list = new List<Finding>();
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
        string title = Path.GetFileNameWithoutExtension(rel);
        var buf = new List<string>();
        void Flush()
        {
            string summary = FirstParagraph(buf);
            if (summary.Length == 0 && title.Length == 0)
                return;
            list.Add(Make(title, summary, rel, new[] { rel }));
        }
        bool saw = false;
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (saw)
                    Flush();
                saw = true;
                title = line.Substring(3).Trim();
                buf.Clear();
                continue;
            }
            if (!saw && line.StartsWith("# ", StringComparison.Ordinal))
            {
                title = line.Substring(2).Trim();
                continue;
            }
            buf.Add(line);
        }
        if (saw || buf.Any(s => s.Trim().Length > 0))
            Flush();
        return list;
    }

    static Finding FromSource(string rel, string text)
    {
        string name = Path.GetFileNameWithoutExtension(rel);
        string title = TypeName(text) ?? name;
        if (name.Equals("build", StringComparison.OrdinalIgnoreCase) || rel.EndsWith("/build.sh", StringComparison.OrdinalIgnoreCase) || rel.Equals("build.sh", StringComparison.OrdinalIgnoreCase))
            title = "编译";
        else if (name.Equals("deploy", StringComparison.OrdinalIgnoreCase) || rel.Equals("deploy.sh", StringComparison.OrdinalIgnoreCase))
            title = "部署";
        else if (name.Equals("package", StringComparison.OrdinalIgnoreCase) || rel.Equals("package.sh", StringComparison.OrdinalIgnoreCase))
            title = "安装包";
        else if (rel.Contains("/tests/", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Tests", StringComparison.Ordinal))
            title = name + " 单元测试";
        string summary = FirstComment(text);
        if (summary.Length == 0)
            summary = title + "，见代码。";
        return Make(title, summary, rel, new[] { rel });
    }

    static Finding Make(string title, string summary, string code, IEnumerable<string> evidence)
    {
        return new Finding
        {
            Title = string.IsNullOrWhiteSpace(title) ? "未命名" : title.Trim(),
            Summary = (summary ?? "").Trim(),
            Code = new List<string> { code },
            Evidence = evidence.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList(),
        };
    }

    static string TypeName(string text)
    {
        foreach (string raw in (text ?? "").Split('\n'))
        {
            string line = raw.Trim();
            foreach (string key in new[] { "class ", "record ", "interface ", "func ", "function " })
            {
                int at = line.IndexOf(key, StringComparison.Ordinal);
                if (at < 0)
                    continue;
                string rest = line.Substring(at + key.Length).Trim();
                int end = 0;
                while (end < rest.Length && (char.IsLetterOrDigit(rest[end]) || rest[end] == '_'))
                    end++;
                if (end > 0)
                    return rest.Substring(0, end);
            }
        }
        return null;
    }

    static string FirstComment(string text)
    {
        foreach (string raw in (text ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("///", StringComparison.Ordinal))
                line = line.Substring(3).Trim();
            else if (line.StartsWith("//", StringComparison.Ordinal))
                line = line.Substring(2).Trim();
            else if (line.StartsWith("#", StringComparison.Ordinal) && !line.StartsWith("#!", StringComparison.Ordinal))
                line = line.Substring(1).Trim();
            else
                continue;
            if (line.Length > 0)
                return line;
        }
        return "";
    }

    static string FirstParagraph(List<string> lines)
    {
        var sb = new System.Text.StringBuilder();
        foreach (string line in lines)
        {
            if (line.Trim().Length == 0)
            {
                if (sb.Length > 0)
                    break;
                continue;
            }
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(line.Trim());
        }
        return sb.ToString().Trim();
    }

    static IEnumerable<string> Walk(string repo)
    {
        var stack = new Stack<string>();
        stack.Push(repo);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    if (!SkipDir.Contains(name))
                        stack.Push(entry);
                    continue;
                }
                if (name.Length == 0 || name[0] == '.')
                    continue;
                yield return entry;
            }
        }
    }

    static string ReadHead(string file, int max)
    {
        try
        {
            using var stream = File.OpenRead(file);
            int n = (int)Math.Min(max, stream.Length);
            var buf = new byte[n];
            stream.ReadExactly(buf);
            return System.Text.Encoding.UTF8.GetString(buf);
        }
        catch (IOException)
        {
            return "";
        }
    }

    static string Rel(string repo, string file)
    {
        string rel = Path.GetRelativePath(repo, file).Replace('\\', '/');
        return rel;
    }

    static bool Under(string rel, string root)
    {
        if (root.Length == 0)
            return false;
        return rel.Equals(root, StringComparison.OrdinalIgnoreCase)
            || rel.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }
}
