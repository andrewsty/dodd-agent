namespace Dodd.Work;

public static class Drafts
{
    public static string FindBrief(string repo, string docsRoot)
    {
        docsRoot = Kinds.Clean(docsRoot);
        if (string.IsNullOrEmpty(repo) || !Directory.Exists(repo))
            return null;
        string rootFull = Path.Combine(repo, docsRoot.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(rootFull))
            return null;
        string direct = Path.Combine(rootFull, "业务", "项目说明.md");
        if (File.Exists(direct))
            return docsRoot + "/业务/项目说明.md";
        string top = Path.Combine(rootFull, "项目说明.md");
        if (File.Exists(top))
            return docsRoot + "/项目说明.md";
        foreach (string file in Directory.EnumerateFiles(rootFull, "项目说明.md", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(repo, file).Replace('\\', '/');
            if (rel.Split('/').Any(p => p.Length > 0 && p[0] == '.'))
                continue;
            return rel;
        }
        return null;
    }

    public static List<Finding> Propose(string repo, string docsRoot)
    {
        var list = new List<Finding>();
        string rel = FindBrief(repo, docsRoot);
        if (rel == null)
            return list;
        string text = File.ReadAllText(Path.Combine(repo, rel.Replace('/', Path.DirectorySeparatorChar)));
        var sections = Split(text);
        if (sections.Count == 0)
            sections.Add(("项目说明", FirstText(text)));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int n = 1;
        foreach ((string title, string body) in sections)
        {
            if (title == "项目说明" && sections.Count > 1)
                continue;
            string summary = string.IsNullOrWhiteSpace(body) ? "待补充。" : body.Trim();
            string kind = Kinds.Classify(title, summary, new[] { rel });
            string path = Kinds.SuggestPath(docsRoot, kind, title);
            int dup = 2;
            while (!used.Add(path))
            {
                string stem = path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? path.Substring(0, path.Length - 3) : path;
                path = stem + "-" + dup.ToString() + ".md";
                dup++;
            }
            string full = Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar));
            list.Add(new Finding
            {
                Id = "d" + n.ToString(),
                Title = title,
                Summary = summary,
                Kind = kind,
                Audience = Kinds.AudienceOf(kind),
                Path = path,
                Code = new List<string>(),
                Evidence = new List<string> { rel },
                State = File.Exists(full) ? "existing" : "new",
            });
            n++;
        }
        return list;
    }

    public static string EmptyBody(Finding item)
    {
        string doing = string.IsNullOrWhiteSpace(item.Summary) ? "待补充。" : item.Summary.Trim();
        return "# " + (string.IsNullOrWhiteSpace(item.Title) ? "未命名" : item.Title.Trim())
            + "\n\n## 做什么\n\n" + doing
            + "\n\n## 不做什么\n\n待补充。\n\n## 怎样算完成\n\n待补充。\n";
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
            File.WriteAllText(full, EmptyBody(item));
            row.Created = true;
            written.Add(row);
        }
        return written;
    }

    static List<(string title, string body)> Split(string text)
    {
        var list = new List<(string, string)>();
        string title = "";
        var buf = new System.Text.StringBuilder();
        bool any = false;
        void Flush()
        {
            if (!any)
                return;
            list.Add((title, buf.ToString().Trim()));
            buf.Clear();
        }
        foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                any = true;
                title = raw.Substring(3).Trim();
                continue;
            }
            if (!any)
                continue;
            buf.AppendLine(raw);
        }
        Flush();
        return list;
    }

    static string FirstText(string text)
    {
        var sb = new System.Text.StringBuilder();
        foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("# ", StringComparison.Ordinal))
                continue;
            if (raw.Trim().Length == 0)
            {
                if (sb.Length > 0)
                    break;
                continue;
            }
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(raw.Trim());
        }
        string s = sb.ToString().Trim();
        return s.Length == 0 ? "待补充。" : s;
    }
}
