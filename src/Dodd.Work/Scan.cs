namespace Dodd.Work;

public sealed class Finding
{
    public string Id { get; set; } = "";
    public string Audience { get; set; } = "business";
    public string Kind { get; set; } = Kinds.Business;
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>现在的具体行为，一条一句。</summary>
    public List<string> Behavior { get; set; } = new();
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

/// <summary>理解项目确认之后，把清单写成文档。已经有的文档不覆盖。读仓库、列清单在 RequirementScan。</summary>
public static class RepoScan
{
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

    /// <summary>一篇需求的基线：现在做什么、具体行为、代码在哪、依据读了哪些文件。</summary>
    public static string Body(Finding item)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("# ").Append(string.IsNullOrWhiteSpace(item.Title) ? "未命名" : item.Title.Trim()).Append("\n\n");
        sb.Append("## 现在做什么\n\n").Append(string.IsNullOrWhiteSpace(item.Summary) ? "待补充。" : item.Summary.Trim()).Append("\n");
        if (item.Behavior != null && item.Behavior.Count > 0)
        {
            sb.Append('\n');
            foreach (string line in item.Behavior)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    sb.Append("- ").Append(line.Trim()).Append('\n');
            }
        }
        sb.Append("\n## 代码位置\n\n");
        foreach (string code in item.Code ?? new List<string>())
        {
            if (!string.IsNullOrWhiteSpace(code))
                sb.Append("- `").Append(code.Trim()).Append("`\n");
        }
        if (item.Code == null || item.Code.Count == 0)
            sb.Append("- （没有对应代码）\n");
        sb.Append("\n## 依据\n\n");
        foreach (string ev in item.Evidence ?? new List<string>())
        {
            if (!string.IsNullOrWhiteSpace(ev))
                sb.Append("- ").Append(ev.Trim()).Append('\n');
        }
        return sb.ToString();
    }
}
