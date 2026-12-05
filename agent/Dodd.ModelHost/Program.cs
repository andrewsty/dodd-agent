using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dodd.Work;

// 开发服务器上的模型入口。协作服务把 Claude、Cursor 的平台算力转到这里，用这台机器上已经登录的命令执行。
string token = (Environment.GetEnvironmentVariable("DODD_MODEL_TOKEN") ?? "").Trim();
if (token.Length == 0)
{
    Console.Error.WriteLine("请设置 DODD_MODEL_TOKEN");
    return 2;
}

var builder = WebApplication.CreateBuilder(args);
string url = (Environment.GetEnvironmentVariable("DODD_MODEL_URL") ?? "http://127.0.0.1:5077").Trim();
builder.WebHost.UseUrls(url);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
});
var app = builder.Build();
var http = ModelClient.NewHttp();

app.Use(async (ctx, next) =>
{
    string got = ctx.Request.Headers.Authorization.ToString();
    const string prefix = "Bearer ";
    string presented = got.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? got[prefix.Length..].Trim() : "";
    if (!Same(presented, token))
    {
        ctx.Response.StatusCode = 401;
        await ctx.Response.WriteAsJsonAsync(new { error = "口令不对" });
        return;
    }
    await next();
});

app.MapGet("/health", () => Results.Json(new
{
    claude = ModelClient.CommandPath("claude") != null,
    cursor = ModelClient.CommandPath("agent") != null || ModelClient.CommandPath("cursor-agent") != null,
}));

app.MapPost("/complete", async (ModelRequest req, CancellationToken ct) =>
{
    req ??= new ModelRequest();
    req.ApiKey = "";
    ModelReply reply = await ModelClient.Complete(http, req, ct);
    return Results.Json(reply);
});

app.Run();
return 0;

static bool Same(string a, string b)
{
    byte[] x = Encoding.UTF8.GetBytes(a ?? "");
    byte[] y = Encoding.UTF8.GetBytes(b ?? "");
    if (x.Length != y.Length)
        return false;
    return CryptographicOperations.FixedTimeEquals(x, y);
}
