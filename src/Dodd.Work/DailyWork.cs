using System.Diagnostics;
using System.Text;

namespace Dodd.Work;

/// <summary>按人写出这一天在项目里做了什么。每人一篇，放在业务工作记录下，两边都能看。</summary>
public static class DailyWork
{
    public static List<string> Write(string repo, string docsRoot, DateTimeOffset day)
    {
        docsRoot = Kinds.Clean(docsRoot);
        var byPerson = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        DateTimeOffset start = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, day.Offset);
        DateTimeOffset end = start.AddDays(1);
        CollectRecords(repo, docsRoot, start, end, byPerson);
        CollectGit(repo, start, end, byPerson);
        var written = new List<string>();
        foreach (string person in byPerson.Keys.OrderBy(s => s, StringComparer.Ordinal))
        {
            string name = PersonDir(person);
            string rel = docsRoot + "/业务/工作记录/" + name + "/" + start.ToString("yyyy-MM-dd") + ".md";
            string full = Path.Combine(repo, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            var sb = new StringBuilder();
            sb.Append("# ").Append(start.ToString("yyyy-MM-dd")).Append(' ').Append(person).Append("\n\n");
            sb.Append("这一天在项目里的工作。\n\n");
            foreach (string line in byPerson[person].Distinct())
                sb.Append("- ").Append(line).Append('\n');
            File.WriteAllText(full, sb.ToString());
            written.Add(rel);
        }
        return written;
    }

    static void CollectRecords(string repo, string docsRoot, DateTimeOffset start, DateTimeOffset end, Dictionary<string, List<string>> byPerson)
    {
        string root = Path.Combine(repo, docsRoot.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(root))
            return;
        foreach (string file in Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(repo, file).Replace('\\', '/');
            if (rel.Contains("/工作记录/", StringComparison.Ordinal))
                continue;
            string text = File.ReadAllText(file);
            string day = start.ToString("yyyy-MM-dd");
            string person = "";
            string what = "";
            string scope = "";
            string when = "";
            void Flush()
            {
                if (person.Length == 0 || !when.StartsWith(day, StringComparison.Ordinal))
                    return;
                Add(byPerson, person, when + " " + rel + "。" + what + (scope.Length == 0 ? "" : " 影响范围：" + scope));
            }
            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                if (raw.StartsWith("### ", StringComparison.Ordinal))
                {
                    Flush();
                    string head = raw.Substring(4).Trim();
                    int dot = head.IndexOf('·');
                    when = dot >= 0 ? head.Substring(0, dot).Trim() : head;
                    person = dot >= 0 ? head.Substring(dot + 1).Trim() : "";
                    what = "";
                    scope = "";
                    continue;
                }
                if (raw.StartsWith("- 修改内容：", StringComparison.Ordinal))
                    what = raw.Substring("- 修改内容：".Length).Trim();
                else if (raw.StartsWith("- 影响范围：", StringComparison.Ordinal))
                    scope = raw.Substring("- 影响范围：".Length).Trim();
            }
            Flush();
        }
    }

    static void CollectGit(string repo, DateTimeOffset start, DateTimeOffset end, Dictionary<string, List<string>> byPerson)
    {
        if (!Directory.Exists(Path.Combine(repo, ".git")))
            return;
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("log");
        psi.ArgumentList.Add("--since=" + start.ToString("yyyy-MM-dd HH:mm:ss zzz"));
        psi.ArgumentList.Add("--until=" + end.ToString("yyyy-MM-dd HH:mm:ss zzz"));
        psi.ArgumentList.Add("--format=" + "\x1e" + "%ci" + "\x1f" + "%an" + "\x1f" + "%s" + "\x1f" + "%b");
        psi.ArgumentList.Add("--name-only");
        using var p = Process.Start(psi);
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            return;
        foreach (string chunk in text.Split('\x1e'))
        {
            if (chunk.Trim().Length == 0)
                continue;
            string[] parts = chunk.Split('\x1f');
            if (parts.Length < 4)
                continue;
            string when = parts[0].Trim();
            if (when.Length >= 16)
                when = when.Substring(0, 16);
            string author = parts[1].Trim();
            string subject = parts[2].Trim();
            string body = parts[3];
            string person = author;
            foreach (string raw in body.Split('\n'))
            {
                if (raw.StartsWith("保存人：", StringComparison.Ordinal))
                    person = raw.Substring("保存人：".Length).Trim();
            }
            var files = new List<string>();
            foreach (string raw in parts[3].Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("保存人：", StringComparison.Ordinal) || line.StartsWith("修改：", StringComparison.Ordinal) || line.StartsWith("操作人：", StringComparison.Ordinal))
                    continue;
                if (line.Contains('/') || line.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || line.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    files.Add(line);
            }
            if (subject.StartsWith("文档：", StringComparison.Ordinal))
                continue;
            string where = files.Count == 0 ? subject : string.Join("、", files.Take(4));
            if (where.Contains("/工作记录/", StringComparison.Ordinal))
                continue;
            Add(byPerson, person.Length == 0 ? "未命名" : person, when + " " + subject + (files.Count == 0 ? "" : "。" + where));
        }
    }

    static void Add(Dictionary<string, List<string>> map, string person, string line)
    {
        if (person.Length == 0 || line.Length == 0)
            return;
        if (!map.TryGetValue(person, out List<string> list))
        {
            list = new List<string>();
            map[person] = list;
        }
        if (!list.Contains(line))
            list.Add(line);
    }

    static string PersonDir(string person)
    {
        string name = Kinds.FileName(person);
        if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            name = name.Substring(0, name.Length - 3);
        return name.Length == 0 ? "未命名" : name;
    }
}
