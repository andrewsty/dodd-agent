using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Dodd.Work;

public sealed class ModelTurn
{
    public string Role { get; set; } = "user";
    public string Text { get; set; } = "";
    public string ImageMedia { get; set; }
    public string ImageBase64 { get; set; }
    public List<ModelImage> Images { get; set; }
}

public sealed class ModelImage
{
    public string Media { get; set; }
    public string Data { get; set; }
}

public sealed class ModelRequest
{
    public string Provider { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>开发机仓库根。命令在这个目录里跑。空着就用代理自己的工作目录。</summary>
    public string WorkDir { get; set; } = "";
    public string System { get; set; } = "";
    public List<ModelTurn> Turns { get; set; } = new();
    /// <summary>这一次最多回多少 token。0 表示按默认上限。</summary>
    public int MaxTokens { get; set; }

    /// <summary>一次回复的上限。改文件改用补丁之后，这个量够写完一轮改动。</summary>
    public const int MaxOutput = 16000;
}

public sealed class ModelReply
{
    public string Text { get; set; } = "";
    public long Input { get; set; }
    public long Output { get; set; }
    public string Error { get; set; }
    public string Model { get; set; } = "";
    /// <summary>回复写到上限被截断了。调用方要知道，不能把半截的改动当完整的落下。</summary>
    public bool Truncated { get; set; }
}

public static class ModelClient
{
    public const string DefaultClaude = "claude-sonnet-5-5";

    /// <summary>调模型用的连接。改代码和理解项目一次可能要好几分钟，不能用 3 分钟就断的那种。</summary>
    public static HttpClient NewHttp() => new() { Timeout = TimeSpan.FromMinutes(20) };

    public static async Task<ModelReply> Complete(HttpClient http, ModelRequest req, CancellationToken ct)
    {
        req ??= new ModelRequest();
        if (req.Model == "default")
            req.Model = "";
        string provider = (req.Provider ?? "").Trim().ToLowerInvariant();
        if (provider == "cursor")
            return await Cursor(req, ct);
        if (provider == "claude" && string.IsNullOrWhiteSpace(req.ApiKey))
            return await ClaudeCli(req, ct);
        if (string.IsNullOrWhiteSpace(req.ApiKey))
            return new ModelReply { Error = "这台机器上还没有模型密钥" };
        return provider switch
        {
            "claude" => await Claude(http, req, ct),
            "codex" => await OpenAi(http, req, string.IsNullOrWhiteSpace(req.BaseUrl) ? "https://api.openai.com/v1" : req.BaseUrl, req.Model.Length == 0 ? "gpt-4o" : req.Model, ct),
            "github" => await OpenAi(http, req, "https://models.inference.ai.azure.com", req.Model.Length == 0 ? "gpt-4o" : req.Model, ct),
            "openai" => await OpenAi(http, req, req.BaseUrl, req.Model.Length == 0 ? "gpt-4o" : req.Model, ct),
            _ => new ModelReply { Error = "还没选定模型" },
        };
    }

    static async Task<ModelReply> Claude(HttpClient http, ModelRequest req, CancellationToken ct)
    {
        bool truncated = false;
        string model = req.Model.Length == 0 ? DefaultClaude : req.Model;
        var messages = new List<object>();
        foreach (ModelTurn turn in req.Turns ?? new List<ModelTurn>())
        {
            string role = turn.Role == "assistant" ? "assistant" : "user";
            var pics = Pictures(turn);
            if (pics.Count > 0)
            {
                var parts = new List<object>();
                foreach (ModelImage pic in pics)
                    parts.Add(new { type = "image", source = new { type = "base64", media_type = pic.Media ?? "image/png", data = pic.Data } });
                parts.Add(new { type = "text", text = turn.Text ?? "" });
                messages.Add(new { role, content = parts });
            }
            else
                messages.Add(new { role, content = turn.Text ?? "" });
        }
        int max = req.MaxTokens > 0 ? Math.Min(req.MaxTokens, ModelRequest.MaxOutput) : ModelRequest.MaxOutput;
        var body = new { model, max_tokens = max, system = req.System ?? "", messages };
        using var msg = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        msg.Headers.TryAddWithoutValidation("x-api-key", req.ApiKey);
        msg.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        msg.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        HttpResponseMessage res;
        try { res = await http.SendAsync(msg, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new ModelReply { Error = ex.Message }; }
        string json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            return new ModelReply { Error = Tail(json) };
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("stop_reason", out JsonElement stop) && stop.GetString() == "max_tokens")
            truncated = true;
        var sb = new StringBuilder();
        if (doc.RootElement.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement block in content.EnumerateArray())
            {
                if (block.TryGetProperty("text", out JsonElement text))
                    sb.Append(text.GetString());
            }
        }
        long input = Long(doc.RootElement, "usage", "input_tokens");
        long output = Long(doc.RootElement, "usage", "output_tokens");
        return new ModelReply { Text = sb.ToString(), Input = input, Output = output, Model = model, Truncated = truncated };
    }

    static async Task<ModelReply> OpenAi(HttpClient http, ModelRequest req, string baseUrl, string model, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return new ModelReply { Error = "还没有接口地址" };
        string url = baseUrl.TrimEnd('/');
        if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            url += "/chat/completions";
        var messages = new List<object> { new { role = "system", content = req.System ?? "" } };
        foreach (ModelTurn turn in req.Turns ?? new List<ModelTurn>())
        {
            string role = turn.Role == "assistant" ? "assistant" : "user";
            var pics = Pictures(turn);
            if (pics.Count > 0)
            {
                var parts = new List<object> { new { type = "text", text = turn.Text ?? "" } };
                foreach (ModelImage pic in pics)
                    parts.Add(new { type = "image_url", image_url = new { url = "data:" + (pic.Media ?? "image/png") + ";base64," + pic.Data } });
                messages.Add(new { role, content = parts });
            }
            else
                messages.Add(new { role, content = turn.Text ?? "" });
        }
        object body = req.MaxTokens > 0 ? new { model, messages, max_tokens = req.MaxTokens } : new { model, messages };
        using var msg = new HttpRequestMessage(HttpMethod.Post, url);
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", req.ApiKey);
        msg.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        HttpResponseMessage res;
        try { res = await http.SendAsync(msg, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new ModelReply { Error = ex.Message }; }
        string json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            return new ModelReply { Error = Tail(json) };
        using var doc = JsonDocument.Parse(json);
        string text = "";
        bool truncated = false;
        if (doc.RootElement.TryGetProperty("choices", out JsonElement choices) && choices.GetArrayLength() > 0)
        {
            if (choices[0].TryGetProperty("finish_reason", out JsonElement fin) && fin.ValueKind == JsonValueKind.String && fin.GetString() == "length")
                truncated = true;
            JsonElement message = choices[0].GetProperty("message");
            if (message.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.String)
                text = content.GetString() ?? "";
        }
        long input = Long(doc.RootElement, "usage", "prompt_tokens");
        long output = Long(doc.RootElement, "usage", "completion_tokens");
        return new ModelReply { Text = text, Input = input, Output = output, Model = model, Truncated = truncated };
    }

    static async Task<ModelReply> Cursor(ModelRequest req, CancellationToken ct)
    {
        string file = CommandPath("agent") ?? CommandPath("cursor-agent");
        if (file == null)
            return new ModelReply { Error = "这台机器上没有 Cursor 的 agent 命令" };
        var psi = new System.Diagnostics.ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        bool inRepo = UseWorkDir(psi, req.WorkDir);
        if (!inRepo)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "dodd-model");
            Directory.CreateDirectory(scratch);
            psi.WorkingDirectory = scratch;
        }
        if (!string.IsNullOrWhiteSpace(req.ApiKey))
            psi.Environment["CURSOR_API_KEY"] = req.ApiKey;
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add("--trust");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("text");
        if (!inRepo)
        {
            psi.ArgumentList.Add("--mode");
            psi.ArgumentList.Add("ask");
        }
        if (!string.IsNullOrWhiteSpace(req.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(req.Model);
        }
        System.Diagnostics.Process p;
        try { p = System.Diagnostics.Process.Start(psi); }
        catch (Exception)
        {
            return new ModelReply { Error = "这台机器上没有 Cursor 的 agent 命令" };
        }
        using (p)
        {
            var sb = new StringBuilder();
            sb.Append(req.System).Append("\n\n");
            foreach (ModelTurn turn in req.Turns ?? new List<ModelTurn>())
                sb.Append(turn.Role).Append("：").Append(turn.Text).Append("\n");
            await p.StandardInput.WriteAsync(sb.ToString().AsMemory(), ct);
            p.StandardInput.Close();
            string text = await p.StandardOutput.ReadToEndAsync(ct);
            string err = await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0)
                return new ModelReply { Error = string.IsNullOrWhiteSpace(err) ? "Cursor 没有完成" : err.Trim() };
            return new ModelReply { Text = text, Model = string.IsNullOrWhiteSpace(req.Model) ? "cursor" : req.Model };
        }
    }

    /// <summary>没有密钥时用这台机器上已经登录的 claude 命令。只取文字，不让它自己改仓库。</summary>
    static async Task<ModelReply> ClaudeCli(ModelRequest req, CancellationToken ct)
    {
        string file = CommandPath("claude");
        if (file == null)
            return new ModelReply { Error = "这台机器上没有 claude 命令" };
        var psi = new System.Diagnostics.ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        UseWorkDir(psi, req.WorkDir);
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("--tools");
        psi.ArgumentList.Add("");
        psi.ArgumentList.Add("--restricted");
        if (!string.IsNullOrWhiteSpace(req.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(req.Model);
        }
        System.Diagnostics.Process p;
        try { p = System.Diagnostics.Process.Start(psi); }
        catch (Exception)
        {
            return new ModelReply { Error = "这台机器上没有 claude 命令" };
        }
        using (p)
        {
            var sb = new StringBuilder();
            sb.Append(req.System).Append("\n\n");
            foreach (ModelTurn turn in req.Turns ?? new List<ModelTurn>())
                sb.Append(turn.Role).Append("：").Append(turn.Text).Append("\n");
            await p.StandardInput.WriteAsync(sb.ToString().AsMemory(), ct);
            p.StandardInput.Close();
            string text = await p.StandardOutput.ReadToEndAsync(ct);
            string err = await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return ReadClaude(text, err, p.ExitCode, req.Model);
        }
    }

    static ModelReply ReadClaude(string stdout, string stderr, int exit, string model)
    {
        string raw = (stdout ?? "").Trim();
        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(raw[start..(end + 1)]);
                JsonElement root = doc.RootElement;
                bool failed = root.TryGetProperty("is_error", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
                string result = root.TryGetProperty("result", out JsonElement body) && body.ValueKind == JsonValueKind.String ? body.GetString() ?? "" : "";
                if (failed)
                    return new ModelReply { Error = result.Length > 0 ? result : (string.IsNullOrWhiteSpace(stderr) ? "Claude 没有完成" : stderr.Trim()) };
                long input = 0;
                long output = 0;
                if (root.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    input = Num(usage, "input_tokens") + Num(usage, "cache_creation_input_tokens") + Num(usage, "cache_read_input_tokens");
                    output = Num(usage, "output_tokens");
                }
                return new ModelReply { Text = result, Input = input, Output = output, Model = string.IsNullOrWhiteSpace(model) ? "claude" : model };
            }
            catch (JsonException)
            {
            }
        }
        if (exit != 0)
            return new ModelReply { Error = string.IsNullOrWhiteSpace(stderr) ? "Claude 没有完成" : stderr.Trim() };
        return new ModelReply { Text = raw, Model = string.IsNullOrWhiteSpace(model) ? "claude" : model };
    }

    static bool UseWorkDir(System.Diagnostics.ProcessStartInfo psi, string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;
        psi.WorkingDirectory = dir;
        return true;
    }

    /// <summary>先看 PATH，再看用户目录下的 ~/.local/bin。返回可执行文件的绝对路径。</summary>
    public static string CommandPath(string name)
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string full = Path.Combine(dir, name);
            if (File.Exists(full))
                return full;
            if (OperatingSystem.IsWindows() && File.Exists(full + ".exe"))
                return full + ".exe";
        }
        string home = Environment.GetEnvironmentVariable("HOME") ?? "";
        if (home.Length > 0)
        {
            string local = Path.Combine(home, ".local", "bin", name);
            if (File.Exists(local))
                return local;
        }
        return null;
    }

    static List<ModelImage> Pictures(ModelTurn turn)
    {
        var list = new List<ModelImage>();
        if (turn.Images != null)
        {
            foreach (ModelImage pic in turn.Images)
            {
                if (pic != null && !string.IsNullOrEmpty(pic.Data))
                    list.Add(pic);
            }
        }
        if (list.Count == 0 && !string.IsNullOrEmpty(turn.ImageBase64))
            list.Add(new ModelImage { Media = turn.ImageMedia, Data = turn.ImageBase64 });
        return list;
    }

    static long Num(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement n))
            return 0;
        return n.TryGetInt64(out long v) ? v : 0;
    }

    static long Long(JsonElement root, string obj, string name)
    {
        if (!root.TryGetProperty(obj, out JsonElement usage) || !usage.TryGetProperty(name, out JsonElement n))
            return 0;
        return n.TryGetInt64(out long v) ? v : 0;
    }

    static string Tail(string json)
    {
        json = (json ?? "").Trim();
        if (json.Length > 400)
            json = json.Substring(0, 400);
        return json.Length == 0 ? "模型没有回应" : json;
    }
}
