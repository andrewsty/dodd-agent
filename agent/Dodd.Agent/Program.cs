using System.Text.Json;
using Dodd.Work;

var state = new AgentState();
var envFile = LoadEnvFile();
state.Env = envFile;
state.Repo = Pick("DODD_AGENT_REPO", envFile);
state.Token = Pick("DODD_AGENT_TOKEN", envFile);
state.Listen = Pick("DODD_AGENT_URL", envFile);
if (state.Listen.Length == 0)
    state.Listen = "http://127.0.0.1:5091";
state.Server = Pick("DODD_SERVER_URL", envFile).TrimEnd('/');
state.Provider = AiCanon(Pick("DODD_AI_PROVIDER", envFile));
state.Compute = Pick("DODD_AI_COMPUTE", envFile) == "platform" ? "platform" : "own";
state.BaseUrl = Pick("DODD_AI_BASE_URL", envFile).TrimEnd('/');
JobBoard.MarkInterrupted(state.Repo);

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls(state.Listen);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 60L * 1024 * 1024);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
});
var app = builder.Build();
state.Http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
AgentRoutes.Map(app, state);

app.MapGet("/health", (HttpRequest request) =>
{
    if (!AgentRoutes.TokenOk(request, state))
        return Results.Json(new { ok = false, error = "口令不对" }, statusCode: 401);
    return Results.Json(new
    {
        ok = true,
        repo = state.Repo,
        repoReady = state.Repo.Length > 0 && Directory.Exists(state.Repo),
        aiProvider = state.Provider,
        aiReady = AiReady(state),
    });
});

if (state.Server.Length > 0 && state.Token.Length > 0)
{
    _ = Task.Run(async () =>
    {
        List<RootRow> roots = null;
        var logged = false;
        while (true)
        {
            var hurry = false;
            try
            {
                var res = await state.Http.PostAsJsonAsync(state.Server + "/api/agent/hello", new
                {
                    token = state.Token,
                    repo = state.Repo,
                    url = state.Listen,
                    aiProvider = state.Provider,
                    aiReady = AiReady(state),
                    roots = roots?.Select(r => new { path = r.Path, exists = r.Exists }),
                });
                if (res.IsSuccessStatusCode)
                {
                    HelloReply reply = await res.Content.ReadFromJsonAsync<HelloReply>(JsonOpts());
                    if (reply != null)
                    {
                        if (!string.IsNullOrEmpty(reply.AiProvider))
                            state.Provider = AiCanon(reply.AiProvider);
                        if (reply.BaseUrl != null)
                            state.BaseUrl = reply.BaseUrl.TrimEnd('/');
                        if (!string.IsNullOrEmpty(reply.Compute))
                            state.Compute = reply.Compute == "platform" ? "platform" : "own";
                        if (!string.IsNullOrWhiteSpace(reply.Repo) && reply.Repo.Trim() != state.Repo)
                        {
                            state.Repo = reply.Repo.Trim();
                            hurry = true;
                            app.Logger.LogWarning("仓库改为 {Repo}", state.Repo);
                        }
                        state.PlatformReady = reply.PlatformReady;
                        state.PlatformNote = reply.PlatformNote ?? "";
                    }
                    roots = CheckRoots(state.Repo, reply?.Roots);
                    if (!logged)
                    {
                        logged = true;
                        if (state.Compute == "platform")
                            app.Logger.LogWarning("模型 {Provider}，平台算力{State}", state.Provider.Length == 0 ? "还没选" : state.Provider, state.PlatformReady ? "可用" : "暂不可用：" + (state.PlatformNote.Length == 0 ? "还没准备好" : state.PlatformNote));
                        else
                            app.Logger.LogWarning("模型 {Provider}，密钥{Ready}", state.Provider.Length == 0 ? "还没选" : state.Provider, AiReady(state) ? "已放在这台机器上" : "还没有");
                        foreach (RootRow row in roots)
                            app.Logger.LogWarning("开放目录 {Title} 仓库路径 {Path} → {Full} {State}", row.Title, row.Path, row.Full, row.Exists ? "存在" : "还没有");
                    }
                }
            }
            catch (Exception)
            {
            }
            await Task.Delay(hurry ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(10));
        }
    });
}

app.Logger.LogWarning("dodd 代理监听 {Url}，仓库 {Repo}", state.Listen, state.Repo.Length == 0 ? "（未设置 DODD_AGENT_REPO）" : state.Repo);
app.Run(state.Listen);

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
    bool Has(string name) => Pick(name, state.Env).Length > 0;
    return state.Provider switch
    {
        "claude" => Has("ANTHROPIC_API_KEY"),
        "codex" => Has("OPENAI_API_KEY"),
        "cursor" => Has("CURSOR_API_KEY"),
        "github" => Has("GITHUB_TOKEN"),
        "openai" => Has("DODD_AI_KEY") && state.BaseUrl.Length > 0,
        _ => false,
    };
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

sealed class AgentState
{
    public string Repo = "";
    public string Token = "";
    public string Listen = "";
    public string Server = "";
    public string Provider = "";
    public string Compute = "own";
    public string BaseUrl = "";
    public bool PlatformReady;
    public string PlatformNote = "";
    public Dictionary<string, string> Env = new();
    public HttpClient Http;
    public readonly JobBoard Board = new();
    public CancellationTokenSource JobStop;
    public readonly object Gate = new();
    public readonly Dictionary<string, ChatRoom> Rooms = new(StringComparer.Ordinal);
}

sealed class ChatRoom
{
    public List<ChatMsg> Messages = new();
    public bool Busy;
    public string Draft = "";
    public CancellationTokenSource Run;
}

sealed class ChatMsg
{
    public string Role { get; set; }
    public string Text { get; set; }
    public string Actor { get; set; }
    public bool Image { get; set; }
    public List<ChatAttach> Attaches { get; set; }
    public ChoiceCard Choice { get; set; }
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
    public string Compute { get; set; }
    public string BaseUrl { get; set; }
    public string Repo { get; set; }
    public bool PlatformReady { get; set; }
    public string PlatformNote { get; set; }
    public List<HelloRoot> Roots { get; set; }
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
