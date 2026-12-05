using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dodd.Work;

// dodd 开发机代理。
// 它主动连协作服务：先报到（hello），再一直取活（poll），把活交给本机只听 127.0.0.1 的接口去做，做完把结果交回去。
// 协作服务从不连开发机，所以开发机可以在内网、NAT 后面，不用开端口。

var state = new AgentState();
var envFile = LoadEnvFile();
state.Env = envFile;
state.Repo = Pick("DODD_AGENT_REPO", envFile);
state.Token = Pick("DODD_AGENT_TOKEN", envFile);
state.Server = Pick("DODD_SERVER_URL", envFile).TrimEnd('/');
state.Provider = AiCanon(Pick("DODD_AI_PROVIDER", envFile));
state.Compute = Pick("DODD_AI_COMPUTE", envFile) == "platform" ? "platform" : "own";
state.BaseUrl = Pick("DODD_AI_BASE_URL", envFile).TrimEnd('/');
JobBoard.MarkInterrupted(state.Repo);
ChatStore.Load(state);

if (state.Server.Length == 0 || state.Token.Length == 0)
{
    Console.Error.WriteLine("请在 dodd-agent.env 里写好 DODD_SERVER_URL 和 DODD_AGENT_TOKEN（项目设置页上有）。");
    return 2;
}

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 80L * 1024 * 1024);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
});
var app = builder.Build();
state.Http = ModelClient.NewHttp();
state.Local = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
AgentRoutes.Map(app, state);
await app.StartAsync();
string localUrl = app.Urls.First().TrimEnd('/');
var local = new HttpClient { BaseAddress = new Uri(localUrl), Timeout = TimeSpan.FromMinutes(10) };
var server = new HttpClient { Timeout = TimeSpan.FromSeconds(AgentPoll + 20) };

app.Logger.LogWarning("dodd 代理已启动，协作服务 {Server}，仓库 {Repo}", state.Server, state.Repo.Length == 0 ? "（未设置 DODD_AGENT_REPO）" : state.Repo);

var stop = app.Lifetime.ApplicationStopping;
_ = Task.Run(() => HelloLoop(state, server, app.Logger, stop));
await PollLoop(state, server, local, app.Logger, stop);
await app.StopAsync();
return 0;

static async Task HelloLoop(AgentState state, HttpClient server, ILogger log, CancellationToken stop)
{
    List<RootRow> roots = null;
    bool logged = false;
    while (!stop.IsCancellationRequested)
    {
        bool hurry = false;
        try
        {
            ReleaseConfig cfg = state.Repo.Length > 0 ? ReleaseConfig.Load(state.Repo, out string cfgError) : null;
            string relError = state.Repo.Length == 0 ? "开发机上还没有仓库" : (cfg == null ? ReleaseConfigError(state.Repo) : null);
            var res = await server.PostAsJsonAsync(state.Server + "/api/agent/hello", new
            {
                token = state.Token,
                protocol = 2,
                repo = state.Repo,
                aiProvider = state.Provider,
                aiReady = AiReady(state),
                localCli = new { claude = AgentRoutes.CommandOnPath("claude"), cursor = AgentRoutes.CommandOnPath("agent") },
                roots = roots?.Select(r => new { path = r.Path, exists = r.Exists }),
                release = new
                {
                    enabled = cfg != null && ((cfg.Build?.Count ?? 0) > 0 || (cfg.Deploy?.Count ?? 0) > 0),
                    summary = cfg != null && (cfg.Summary?.Count ?? 0) > 0,
                    error = relError ?? "",
                    options = (cfg?.Options ?? new()).Select(o => new { id = o.Id, title = string.IsNullOrWhiteSpace(o.Title) ? o.Id : o.Title }),
                },
            }, stop);
            if ((int)res.StatusCode == 426)
            {
                log.LogError("协作服务说这个代理太旧了，请下载新的代理程序");
                await Task.Delay(TimeSpan.FromMinutes(5), stop);
                continue;
            }
            if (res.IsSuccessStatusCode)
            {
                HelloReply reply = await res.Content.ReadFromJsonAsync<HelloReply>(JsonOpts(), stop);
                if (reply != null)
                {
                    if (!string.IsNullOrEmpty(reply.AiProvider))
                        state.Provider = AiCanon(reply.AiProvider);
                    if (reply.BaseUrl != null)
                        state.BaseUrl = reply.BaseUrl.TrimEnd('/');
                    if (!string.IsNullOrEmpty(reply.Compute))
                        state.Compute = reply.Compute == "platform" ? "platform" : "own";
                    if (reply.Model != null)
                        state.Model = reply.Model == "default" ? "" : reply.Model;
                    if (!string.IsNullOrWhiteSpace(reply.Repo) && reply.Repo.Trim() != state.Repo)
                    {
                        state.Repo = reply.Repo.Trim();
                        ChatStore.Load(state);
                        hurry = true;
                        log.LogWarning("仓库改为 {Repo}", state.Repo);
                    }
                    state.PlatformReady = reply.PlatformReady;
                    state.PlatformNote = reply.PlatformNote ?? "";
                    roots = CheckRoots(state.Repo, reply.Roots);
                }
                if (!logged)
                {
                    logged = true;
                    if (state.Compute == "platform")
                        log.LogWarning("模型 {Provider}，平台算力{State}", state.Provider.Length == 0 ? "还没选" : state.Provider, state.PlatformReady ? "可用" : "暂不可用：" + (state.PlatformNote.Length == 0 ? "还没准备好" : state.PlatformNote));
                    else
                        log.LogWarning("模型 {Provider}，密钥{Ready}", state.Provider.Length == 0 ? "还没选" : state.Provider, AiReady(state) ? "已放在这台机器上" : "还没有");
                    foreach (RootRow row in roots ?? new List<RootRow>())
                        log.LogWarning("开放目录 {Title} 仓库路径 {Path} {State}", row.Title, row.Path, row.Exists ? "存在" : "还没有");
                }
            }
            else if ((int)res.StatusCode == 404)
            {
                log.LogError("协作服务不认这个口令。请到项目设置页复制新的口令");
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
        }
        try { await Task.Delay(hurry ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(15), stop); }
        catch (OperationCanceledException) { return; }
    }
}

static async Task PollLoop(AgentState state, HttpClient server, HttpClient local, ILogger log, CancellationToken stop)
{
    int failures = 0;
    while (!stop.IsCancellationRequested)
    {
        try
        {
            var res = await server.PostAsJsonAsync(state.Server + "/api/agent/poll", new { token = state.Token }, stop);
            if (!res.IsSuccessStatusCode)
            {
                failures++;
                if (failures == 1 || failures % 20 == 0)
                    log.LogWarning("取活失败：{Status}", (int)res.StatusCode);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * failures)), stop);
                continue;
            }
            failures = 0;
            PollReply reply = await res.Content.ReadFromJsonAsync<PollReply>(JsonOpts(), stop);
            foreach (RelayCall call in reply?.Calls ?? new List<RelayCall>())
                _ = Task.Run(() => Serve(state, server, local, call, stop));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            failures++;
            if (failures == 1 || failures % 20 == 0)
                log.LogWarning("连不上协作服务：{Error}", ex.Message);
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * failures)), stop); }
            catch (OperationCanceledException) { return; }
        }
    }
}

static async Task Serve(AgentState state, HttpClient server, HttpClient local, RelayCall call, CancellationToken stop)
{
    int status;
    string body;
    try
    {
        string path = call.Path ?? "/";
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException("路径不合法");
        var req = new HttpRequestMessage(new HttpMethod(call.Method ?? "GET"), path);
        req.Headers.Add("X-Dodd-Local", state.Local);
        if (call.Body != null)
            req.Content = new StringContent(call.Body, Encoding.UTF8, "application/json");
        using var res = await local.SendAsync(req, stop);
        status = (int)res.StatusCode;
        body = await res.Content.ReadAsStringAsync(stop);
    }
    catch (Exception ex)
    {
        status = 500;
        body = JsonSerializer.Serialize(new { error = ex.Message });
    }
    for (int attempt = 0; attempt < 3; attempt++)
    {
        try
        {
            var res = await server.PostAsJsonAsync(state.Server + "/api/agent/reply", new { token = state.Token, id = call.Id, status, body }, stop);
            if (res.IsSuccessStatusCode || (int)res.StatusCode == 404)
                return;
        }
        catch (Exception) when (!stop.IsCancellationRequested)
        {
        }
        await Task.Delay(TimeSpan.FromSeconds(1 + attempt), stop);
    }
}

static string ReleaseConfigError(string repo)
{
    ReleaseConfig.Load(repo, out string error);
    return error;
}

static List<RootRow> CheckRoots(string repo, List<HelloRoot> roots)
{
    var list = new List<RootRow>();
    if (roots == null)
        return list;
    foreach (HelloRoot root in roots)
    {
        string rel = (root.Path ?? "").Replace('\\', '/').Trim('/');
        if (rel.Length == 0 || rel.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
            continue;
        string full = repo.Length == 0 ? rel : Path.GetFullPath(Path.Combine(repo, rel.Replace('/', Path.DirectorySeparatorChar)));
        bool exists = repo.Length > 0 && Directory.Exists(full);
        list.Add(new RootRow { Title = root.Title ?? root.Id ?? rel, Path = rel, Full = full, Exists = exists });
    }
    return list;
}

static bool AiReady(AgentState state)
{
    if (state.Compute == "platform")
        return state.PlatformReady;
    return AgentRoutes.KeyOf(state).Length > 0 && (state.Provider != "openai" || state.BaseUrl.Length > 0);
}

static JsonSerializerOptions JsonOpts() => new() { PropertyNameCaseInsensitive = true };

static string AiCanon(string value)
{
    value = (value ?? "").Trim().ToLowerInvariant();
    return value is "claude" or "codex" or "cursor" or "github" or "openai" ? value : "";
}

static string Pick(string name, Dictionary<string, string> file)
{
    string env = (Environment.GetEnvironmentVariable(name) ?? "").Trim();
    if (env.Length > 0)
        return env;
    return file != null && file.TryGetValue(name, out string value) ? value.Trim() : "";
}

static Dictionary<string, string> LoadEnvFile()
{
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    string path = (Environment.GetEnvironmentVariable("DODD_AGENT_CONFIG") ?? "").Trim();
    if (path.Length == 0)
        path = Path.Combine(Directory.GetCurrentDirectory(), "dodd-agent.env");
    if (!File.Exists(path))
        return map;
    foreach (string raw in File.ReadAllLines(path))
    {
        string line = raw.Trim();
        if (line.Length == 0 || line[0] == '#')
            continue;
        int cut = line.IndexOf('=');
        if (cut <= 0)
            continue;
        string key = line[..cut].Trim();
        string value = line[(cut + 1)..].Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];
        map[key] = value;
    }
    return map;
}

partial class Program
{
    const int AgentPoll = 25;
}

sealed class AgentState
{
    public string Repo = "";
    public string Token = "";
    /// <summary>本机接口的口令。只有取活循环知道，别的本机程序调不了。</summary>
    public string Local = "";
    public string Server = "";
    public string Provider = "";
    public string Model = "";
    public string Compute = "own";
    public string BaseUrl = "";
    public bool PlatformReady;
    public string PlatformNote = "";
    public string LastHoldError;
    public Dictionary<string, string> Env = new();
    public HttpClient Http;
    public readonly JobBoard Board = new();
    public CancellationTokenSource JobStop;
    public readonly object Gate = new();
    public readonly Dictionary<string, ChatRoom> Rooms = new(StringComparer.Ordinal);
    /// <summary>理解项目、起草需求的最近一次结果，等人确认。</summary>
    public ScanOutcome LastScan;
    public string LastScanKind = "";
}

sealed class ChatRoom
{
    public List<ChatMsg> Messages { get; set; } = new();
    public bool Busy { get; set; }
    public string Draft { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationTokenSource Run;
}

sealed class ChatMsg
{
    public string Role { get; set; }
    public string Text { get; set; }
    public string Actor { get; set; }
    public string At { get; set; }
    public bool Image { get; set; }
    public List<ChatAttach> Attaches { get; set; }
    public ChoiceCard Choice { get; set; }
    /// <summary>这条回复改了哪些文件，以及撤销用的轮次。</summary>
    public List<string> Files { get; set; }
    public string TurnId { get; set; }
    public bool Undone { get; set; }
}

sealed class ChatAttach
{
    public string Kind { get; set; }
    public string Name { get; set; }
    public string Media { get; set; }
    public string Data { get; set; }
}

sealed class HelloReply
{
    public string AiProvider { get; set; }
    public string Model { get; set; }
    public string Compute { get; set; }
    public string BaseUrl { get; set; }
    public string Repo { get; set; }
    public bool PlatformReady { get; set; }
    public string PlatformNote { get; set; }
    public List<HelloRoot> Roots { get; set; }
}

sealed class PollReply
{
    public List<RelayCall> Calls { get; set; }
}

sealed class RelayCall
{
    public string Id { get; set; }
    public string Method { get; set; }
    public string Path { get; set; }
    public string Body { get; set; }
}

sealed class HelloRoot
{
    public string Id { get; set; }
    public string Title { get; set; }
    public string Path { get; set; }
    public string Mode { get; set; }
}

sealed class RootRow
{
    public string Title { get; set; }
    public string Path { get; set; }
    public string Full { get; set; }
    public bool Exists { get; set; }
}

/// <summary>对话记录放在仓库的 .dodd/chat 里，代理重启也还在。图片和附件不存，只记名字。</summary>
static class ChatStore
{
    static string File(AgentState state) => Path.Combine(state.Repo, ".dodd", "chat.json");

    public static void Load(AgentState state)
    {
        lock (state.Gate)
        {
            state.Rooms.Clear();
            if (state.Repo.Length == 0 || !System.IO.File.Exists(File(state)))
                return;
            try
            {
                var rooms = JsonSerializer.Deserialize<Dictionary<string, ChatRoom>>(System.IO.File.ReadAllText(File(state)));
                foreach (var pair in rooms ?? new())
                {
                    pair.Value.Busy = false;
                    state.Rooms[pair.Key] = pair.Value;
                }
            }
            catch (Exception)
            {
            }
        }
    }

    public static void Save(AgentState state)
    {
        if (state.Repo.Length == 0 || !Directory.Exists(state.Repo))
            return;
        string json;
        lock (state.Gate)
        {
            var copy = state.Rooms.ToDictionary(p => p.Key, p => new ChatRoom
            {
                Draft = p.Value.Draft,
                Messages = p.Value.Messages.TakeLast(200).Select(m => new ChatMsg
                {
                    Role = m.Role,
                    Text = m.Text,
                    Actor = m.Actor,
                    At = m.At,
                    Image = m.Image,
                    Choice = m.Choice,
                    Files = m.Files,
                    TurnId = m.TurnId,
                    Undone = m.Undone,
                    Attaches = m.Attaches?.Select(a => new ChatAttach { Kind = a.Kind, Name = a.Name, Media = a.Media }).ToList(),
                }).ToList(),
            });
            json = JsonSerializer.Serialize(copy);
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File(state)));
            string tmp = File(state) + ".tmp";
            System.IO.File.WriteAllText(tmp, json);
            System.IO.File.Move(tmp, File(state), true);
        }
        catch (IOException)
        {
        }
    }
}
