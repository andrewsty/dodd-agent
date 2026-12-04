using System.Text.Json;

namespace Dodd.Work;

public sealed class ChoiceCard
{
    public string Question { get; set; } = "";
    public List<string> Options { get; set; } = new();
}

public sealed class FileEdit
{
    public string Path { get; set; } = "";
    public string Content { get; set; } = "";
}

public sealed class ParsedReply
{
    public string Text { get; set; } = "";
    public ChoiceCard Choice { get; set; }
    public List<FileEdit> Files { get; set; } = new();
}

public static class Marks
{
    public static bool CodeAllowed(string markdown)
    {
        return (markdown ?? "").IndexOf("待补充", StringComparison.Ordinal) < 0;
    }

    public static ParsedReply Parse(string reply)
    {
        string text = reply ?? "";
        ChoiceCard choice = Take(ref text, "dodd-choice", raw =>
        {
            try
            {
                var card = JsonSerializer.Deserialize<ChoiceCard>(raw, JsonOpts());
                if (card == null || string.IsNullOrWhiteSpace(card.Question) || card.Options == null || card.Options.Count == 0)
                    return null;
                card.Options = card.Options.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToList();
                return card.Options.Count == 0 ? null : card;
            }
            catch (JsonException)
            {
                return null;
            }
        });
        List<FileEdit> files = Take(ref text, "dodd-edit", raw =>
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("files", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
                    return new List<FileEdit>();
                var list = new List<FileEdit>();
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    string path = item.TryGetProperty("path", out JsonElement p) ? p.GetString() ?? "" : "";
                    string content = item.TryGetProperty("content", out JsonElement c) ? c.GetString() ?? "" : "";
                    if (path.Length > 0)
                        list.Add(new FileEdit { Path = path, Content = content });
                }
                return list;
            }
            catch (JsonException)
            {
                return new List<FileEdit>();
            }
        }) ?? new List<FileEdit>();
        return new ParsedReply { Text = text.Trim(), Choice = choice, Files = files };
    }

    public static bool Writable(string rel, IReadOnlyList<string> write)
    {
        rel = Kinds.Clean(rel);
        if (rel.Length == 0 || rel.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
            return false;
        if (write == null || write.Count == 0)
            return false;
        foreach (string root in write)
        {
            string clean = Kinds.Clean(root);
            if (clean.Length == 0)
                continue;
            if (rel.Equals(clean, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(clean + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static T Take<T>(ref string text, string lang, Func<string, T> read) where T : class
    {
        string open = "```" + lang;
        int at = text.LastIndexOf(open, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return null;
        int start = text.IndexOf('\n', at);
        if (start < 0)
            return null;
        int end = text.IndexOf("```", start + 1, StringComparison.Ordinal);
        if (end < 0)
            return null;
        string raw = text.Substring(start + 1, end - start - 1).Trim();
        T value = read(raw);
        if (value == null)
            return null;
        text = (text.Substring(0, at) + text.Substring(end + 3)).Trim();
        return value;
    }

    static JsonSerializerOptions JsonOpts() => new() { PropertyNameCaseInsensitive = true };
}
