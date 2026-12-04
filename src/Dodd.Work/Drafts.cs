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
}
