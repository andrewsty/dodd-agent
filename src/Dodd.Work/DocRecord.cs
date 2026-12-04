namespace Dodd.Work;

/// <summary>文档保留最初写下的需求，以后每次修改另记一条。</summary>
public static class DocRecord
{
    public const string Original = "原始需求";
    public const string Current = "现行内容";
    public const string Log = "修改记录";

    public static string Stamp(string previous, string saved, string actor, DateTimeOffset when)
    {
        saved ??= "";
        string title = TitleOf(saved);
        if (title.Length == 0)
            title = TitleOf(previous);
        string oldCurrent = CurrentOf(previous);
        string frozen = OriginalOf(previous);
        if (frozen.Length == 0)
            frozen = oldCurrent.Length == 0 ? BodyOf(saved) : oldCurrent;
        string nextCurrent = CurrentOf(saved);
        if (nextCurrent.Length == 0)
            nextCurrent = BodyOf(saved);
        if (nextCurrent.Length == 0)
            nextCurrent = frozen;
        var records = RecordsOf(previous);
        if (!string.Equals(Norm(oldCurrent.Length == 0 ? frozen : oldCurrent), Norm(nextCurrent), StringComparison.Ordinal))
        {
            string basis = oldCurrent.Length == 0 ? frozen : oldCurrent;
            records.Add(new Note
            {
                At = when,
                Actor = string.IsNullOrWhiteSpace(actor) ? "未命名" : actor.Trim(),
                What = Describe(basis, nextCurrent),
                Scope = Scope(basis, nextCurrent),
            });
        }
        else if (records.Count == 0)
        {
            records.Add(new Note
            {
                At = when,
                Actor = string.IsNullOrWhiteSpace(actor) ? "未命名" : actor.Trim(),
                What = "初次写入。",
                Scope = Scope("", nextCurrent),
            });
        }
        return Render(title, frozen, nextCurrent, records);
    }

    public static string Describe(string before, string after)
    {
        var oldLines = Lines(before);
        var newLines = Lines(after);
        int added = 0, removed = 0;
        var sample = new List<string>();
        foreach (string line in newLines)
        {
            if (!oldLines.Contains(line))
            {
                added++;
                if (sample.Count < 2 && line.Length > 0)
                    sample.Add(line.Length > 40 ? line.Substring(0, 40) + "…" : line);
            }
        }
        foreach (string line in oldLines)
        {
            if (!newLines.Contains(line))
                removed++;
        }
        string head = "新增 " + added.ToString() + " 行，删去 " + removed.ToString() + " 行。";
        if (sample.Count == 0)
            return head;
        return head + " " + string.Join(" ", sample);
    }

    public static string Scope(string before, string after)
    {
        var oldHeads = Heads(before);
        var newHeads = Heads(after);
        var touched = new List<string>();
        foreach (string h in newHeads)
        {
            if (!oldHeads.Contains(h) && !touched.Contains(h))
                touched.Add(h);
        }
        foreach (string h in oldHeads)
        {
            if (!newHeads.Contains(h) && !touched.Contains(h))
                touched.Add(h);
        }
        if (touched.Count == 0)
        {
            foreach (string h in newHeads)
            {
                if (!touched.Contains(h))
                    touched.Add(h);
            }
        }
        if (touched.Count == 0)
            return "这篇文档";
        if (touched.Count > 4)
            touched = touched.Take(4).ToList();
        return string.Join("、", touched);
    }

    static string Render(string title, string original, string current, List<Note> records)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("# ").Append(title.Length == 0 ? "未命名" : title).Append("\n\n");
        sb.Append("## ").Append(Original).Append("\n\n").Append(original.Trim()).Append("\n\n");
        sb.Append("## ").Append(Current).Append("\n\n").Append(current.Trim()).Append("\n\n");
        sb.Append("## ").Append(Log).Append("\n\n");
        foreach (Note note in records)
        {
            sb.Append("### ").Append(note.At.ToString("yyyy-MM-dd HH:mm")).Append(" · ").Append(note.Actor).Append("\n\n");
            sb.Append("- 修改内容：").Append(note.What).Append("\n");
            sb.Append("- 影响范围：").Append(note.Scope).Append("\n\n");
        }
        return sb.ToString();
    }

    static string TitleOf(string text)
    {
        foreach (string raw in Lines(text))
        {
            if (raw.StartsWith("# ", StringComparison.Ordinal))
                return raw.Substring(2).Trim();
        }
        return "";
    }

    static string OriginalOf(string text)
    {
        return Section(text, Original);
    }

    static string CurrentOf(string text)
    {
        return Section(text, Current);
    }

    static string BodyOf(string text)
    {
        var sb = new System.Text.StringBuilder();
        bool skipTitle = true;
        foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (skipTitle && raw.StartsWith("# ", StringComparison.Ordinal))
            {
                skipTitle = false;
                continue;
            }
            skipTitle = false;
            if (raw.StartsWith("## " + Original, StringComparison.Ordinal)
                || raw.StartsWith("## " + Current, StringComparison.Ordinal)
                || raw.StartsWith("## " + Log, StringComparison.Ordinal))
                break;
            sb.AppendLine(raw);
        }
        return sb.ToString().Trim();
    }

    static string Section(string text, string name)
    {
        var sb = new System.Text.StringBuilder();
        bool on = false;
        foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("## ", StringComparison.Ordinal))
            {
                if (on)
                    break;
                on = raw.Substring(3).Trim() == name;
                continue;
            }
            if (on)
                sb.AppendLine(raw);
        }
        return sb.ToString().Trim();
    }

    static List<Note> RecordsOf(string text)
    {
        var list = new List<Note>();
        string block = Section(text, Log);
        Note cur = null;
        foreach (string raw in block.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("### ", StringComparison.Ordinal))
            {
                if (cur != null)
                    list.Add(cur);
                string head = raw.Substring(4).Trim();
                int dot = head.IndexOf('·');
                string when = dot >= 0 ? head.Substring(0, dot).Trim() : head;
                string actor = dot >= 0 ? head.Substring(dot + 1).Trim() : "";
                DateTimeOffset.TryParse(when, out DateTimeOffset at);
                cur = new Note { At = at, Actor = actor, What = "", Scope = "" };
                continue;
            }
            if (cur == null)
                continue;
            if (raw.StartsWith("- 修改内容：", StringComparison.Ordinal))
                cur.What = raw.Substring("- 修改内容：".Length).Trim();
            else if (raw.StartsWith("- 影响范围：", StringComparison.Ordinal))
                cur.Scope = raw.Substring("- 影响范围：".Length).Trim();
        }
        if (cur != null)
            list.Add(cur);
        return list;
    }

    static List<string> Lines(string text)
    {
        var list = new List<string>();
        foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length > 0)
                list.Add(line);
        }
        return list;
    }

    static List<string> Heads(string text)
    {
        var list = new List<string>();
        foreach (string line in Lines(text))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("# ", StringComparison.Ordinal))
            {
                string h = line.TrimStart('#').Trim();
                if (h is Original or Current or Log)
                    continue;
                if (h.Length > 0)
                    list.Add(h);
            }
        }
        return list;
    }

    static string Norm(string text)
    {
        return (text ?? "").Replace("\r\n", "\n").Trim();
    }

    sealed class Note
    {
        public DateTimeOffset At;
        public string Actor;
        public string What;
        public string Scope;
    }
}
