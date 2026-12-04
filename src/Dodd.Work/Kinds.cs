using System.Text;

namespace Dodd.Work;

/// <summary>扫描仓库时给一条发现归类。人能确认的行为归业务；做法、协议、构建和测试归研发。</summary>
public static class Kinds
{
    public const string Business = "业务";
    public const string Engineering = "研发";

    static readonly string[] EngineeringWords =
    {
        "编译", "部署", "构建", "打包", "重构", "接口协议", "协议", "数据表", "表结构", "模块划分",
        "缓存", "并发", "日志", "性能", "单元测试", "集成测试", "签名", "票据", "代理协议",
        "自动修复", "代码结构", "构建脚本", "git", "提交队列", "框架", "依赖", "环境变量",
        "类图", "内部接口", "单测",
    };

    static readonly string[] BusinessWords =
    {
        "给谁用", "业务", "流程", "规则", "审批", "订单", "客户", "做什么", "不做什么",
        "怎样算完成", "用户", "提示", "页面", "专家", "需求",
    };

    public static string Classify(string title, string summary, IEnumerable<string> evidence)
    {
        string text = (title ?? "") + "\n" + (summary ?? "");
        bool eng = Hits(text, EngineeringWords) || EvidenceIsImplementationOnly(evidence);
        bool biz = Hits(text, BusinessWords) || EvidenceHasBusinessMaterial(evidence);
        if (eng && !biz)
            return Engineering;
        if (biz && !eng)
            return Business;
        if (eng && biz)
            return Hits(title, EngineeringWords) ? Engineering : Business;
        return EvidenceIsImplementationOnly(evidence) ? Engineering : Business;
    }

    public static string SuggestPath(string docsRoot, string kind, string title)
    {
        string folder = kind == Engineering ? Engineering : Business;
        string name = FileName(title);
        string root = (docsRoot ?? "").Replace('\\', '/').Trim('/');
        return (root.Length == 0 ? folder : root + "/" + folder) + "/" + name;
    }

    public static string FileName(string title)
    {
        string name = (title ?? "").Trim();
        var sb = new StringBuilder();
        foreach (char c in name)
        {
            if (c < 32 || "\\/:*?\"<>|".IndexOf(c) >= 0)
                continue;
            sb.Append(c);
        }
        name = sb.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length == 0)
            name = "未命名";
        if (name.Length > 80)
            name = name.Substring(0, 80).TrimEnd('.', ' ');
        if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            name += ".md";
        return name;
    }

    public static string AudienceOf(string kind)
    {
        return kind == Engineering ? "engineering" : "business";
    }

    public static bool SafeDoc(string docsRoot, string rel)
    {
        rel = Clean(rel);
        docsRoot = Clean(docsRoot);
        if (rel.Length == 0 || rel.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
            return false;
        if (!rel.StartsWith(docsRoot + "/", StringComparison.Ordinal))
            return false;
        string rest = rel.Substring(docsRoot.Length + 1);
        if (!rest.StartsWith(Business + "/", StringComparison.Ordinal) && !rest.StartsWith(Engineering + "/", StringComparison.Ordinal))
            return false;
        if (!rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return false;
        string name = rel.Substring(rel.LastIndexOf('/') + 1);
        if (name.StartsWith('.') || name.EndsWith('.') || name.EndsWith(' '))
            return false;
        return name.IndexOfAny(new[] { '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0;
    }

    public static string Clean(string path)
    {
        return (path ?? "").Replace('\\', '/').Trim().Trim('/');
    }

    static bool Hits(string text, string[] words)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        foreach (string word in words)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool EvidenceIsImplementationOnly(IEnumerable<string> evidence)
    {
        var list = (evidence ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (list.Count == 0)
            return false;
        return list.All(IsImplementationFile) && !list.Any(EvidenceHasBusinessMaterialPath);
    }

    static bool EvidenceHasBusinessMaterial(IEnumerable<string> evidence)
    {
        return (evidence ?? Enumerable.Empty<string>()).Any(EvidenceHasBusinessMaterialPath);
    }

    static bool EvidenceHasBusinessMaterialPath(string path)
    {
        string p = (path ?? "").Replace('\\', '/').ToLowerInvariant();
        if (p.EndsWith(".md") || p.EndsWith(".html") || p.EndsWith(".vue") || p.EndsWith(".tsx") || p.EndsWith(".jsx"))
            return true;
        return p.Contains("/pages/") || p.Contains("/page/");
    }

    static bool IsImplementationFile(string path)
    {
        string p = (path ?? "").Replace('\\', '/').ToLowerInvariant();
        string name = p.Contains('/') ? p.Substring(p.LastIndexOf('/') + 1) : p;
        if (name.EndsWith("tests.cs") || name.EndsWith(".csproj") || name.EndsWith(".sln") || name == "program.cs")
            return true;
        if (name.StartsWith("build") || name.StartsWith("deploy") || name.EndsWith(".sh") || name == "dockerfile" || name.EndsWith(".yml") && p.Contains("/.github/"))
            return true;
        if (p.Contains("/tests/") || p.Contains(".tests/") || p.Contains("/.github/") || p.Contains("/obj/") || p.Contains("/bin/"))
            return true;
        return name.EndsWith(".cs") && !p.Contains("/pages/");
    }
}
