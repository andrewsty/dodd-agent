using System.Text.Json;
using Dodd.Work;

static class AgentRoutes
{
    public static bool TokenOk(HttpRequest request, AgentState state)
    {
        if (state.Token.Length == 0)
            return false;
        return request.Headers["X-Dodd-Token"] == state.Token;
    }

    public static void Map(WebApplication app, AgentState state)
    {
        app.MapPost("/sync", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            SyncIn body = await request.ReadFromJsonAsync<SyncIn>() ?? new SyncIn();
            List<SyncFile> back = TreeSync.Apply(state.Repo, body.Files, body.Roots, body.PullUnseen);
            return Results.Json(new { ok = true, files = back });
        });

        app.MapPost("/commit", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            CommitIn body = await request.ReadFromJsonAsync<CommitIn>() ?? new CommitIn();
            string err = OneCommit.Commit(state.Repo, body.Path, body.By, body.ById, body.Authors, body.Note);
            if (err != null)
                return Results.Json(new { error = err }, statusCode: 500);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/scan", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            if (state.Board.Busy)
                return Results.Json(new { error = "这个项目正在跑别的任务" }, statusCode: 409);
            RootIn body = await request.ReadFromJsonAsync<RootIn>() ?? new RootIn();
            return Results.Json(new { ok = true, items = RepoScan.Read(state.Repo, body.DocsRoot) });
        });

        app.MapPost("/draft", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            if (state.Board.Busy)
                return Results.Json(new { error = "这个项目正在跑别的任务" }, statusCode: 409);
            RootIn body = await request.ReadFromJsonAsync<RootIn>() ?? new RootIn();
            if (Drafts.FindBrief(state.Repo, body.DocsRoot) == null)
                return Results.Json(new { error = "先写好项目说明并保存" }, statusCode: 400);
            return Results.Json(new { ok = true, items = Drafts.Propose(state.Repo, body.DocsRoot) });
        });

        app.MapPost("/confirm", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            if (state.Board.Busy)
                return Results.Json(new { error = "这个项目正在跑别的任务" }, statusCode: 409);
            ConfirmIn body = await request.ReadFromJsonAsync<ConfirmIn>() ?? new ConfirmIn();
            List<Written> written = body.Kind == "draft"
                ? Drafts.Confirm(state.Repo, body.DocsRoot, body.Items, body.AllowEngineering)
                : RepoScan.Confirm(state.Repo, body.DocsRoot, body.Items, body.AllowEngineering);
            return Results.Json(new { ok = true, written });
        });

        app.MapGet("/history", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            return Results.Json(History(state, request.Query["path"]));
        });

        app.MapGet("/attach", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            return Results.Json(History(state, request.Query["path"]));
        });

        app.MapPost("/chat", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            ChatIn body = await request.ReadFromJsonAsync<ChatIn>() ?? new ChatIn();
            if (state.Compute == "platform")
                return Results.Json(new { error = "平台算力由协作服务调用" }, statusCode: 409);
            return await Turn(state, body, null);
        });

        app.MapPost("/say", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            SayIn body = await request.ReadFromJsonAsync<SayIn>() ?? new SayIn();
            ChatRoom room = Room(state, body.Path);
            var attaches = ReadAttaches(new ChatIn { Images = body.Images, Files = body.Files });
            lock (state.Gate)
            {
                room.Messages.Add(new ChatMsg
                {
                    Role = body.Role == "assistant" ? "assistant" : "user",
                    Text = body.Text ?? "",
                    Actor = body.Actor ?? "",
                    Image = body.Image || attaches.Any(a => a.Kind == "image"),
                    Attaches = attaches,
                    Choice = body.Choice,
                });
            }
            return Results.Json(History(state, body.Path));
        });

        app.MapPost("/apply", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            ApplyIn body = await request.ReadFromJsonAsync<ApplyIn>() ?? new ApplyIn();
            List<string> done = Marks.Apply(state.Repo, body.Files, body.Write, body.CodeAllowed);
            return Results.Json(new { ok = true, files = done });
        });

        app.MapPost("/stop", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            RootIn body = await request.ReadFromJsonAsync<RootIn>() ?? new RootIn();
            ChatRoom room = Room(state, body.Path);
            lock (state.Gate)
                room.Run?.Cancel();
            return Results.Json(new { ok = true });
        });

        app.MapPost("/reset", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            RootIn body = await request.ReadFromJsonAsync<RootIn>() ?? new RootIn();
            ChatRoom room = Room(state, body.Path);
            lock (state.Gate)
            {
                if (room.Busy)
                    return Results.Json(new { error = "还在回复" }, statusCode: 409);
                room.Messages.Clear();
                room.Draft = "";
            }
            return Results.Json(History(state, body.Path));
        });

        app.MapPost("/input", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            SayIn body = await request.ReadFromJsonAsync<SayIn>() ?? new SayIn();
            ChatRoom room = Room(state, body.Path);
            lock (state.Gate)
                room.Draft = body.Text ?? "";
            return Results.Json(new { ok = true });
        });

        app.MapPost("/job", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            JobIn body = await request.ReadFromJsonAsync<JobIn>() ?? new JobIn();
            string kind = body.Kind == "summary" ? "工作总结" : "编译发布";
            if (!state.Board.TryStart(kind, body.Actor))
                return Results.Json(new { error = "这个项目正在跑别的任务" }, statusCode: 409);
            state.JobStop = new CancellationTokenSource();
            CancellationToken ct = state.JobStop.Token;
            state.Board.Save(state.Repo);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (body.Kind == "summary")
                        await ReleaseRun.RunSummary(state.Repo, state.Board, body.Actor, body.Summary, ct);
                    else
                    {
                        var req = new ReleaseRequest
                        {
                            Actor = body.Actor,
                            ActorId = body.ActorId,
                            VersionFile = body.VersionFile,
                            FixLimit = body.FixLimit,
                            FixDirs = body.FixDirs ?? new List<string>(),
                            Build = body.Build ?? new List<string>(),
                            Deploy = body.Deploy ?? new List<string>(),
                            Exclude = body.Exclude ?? new List<string>(),
                            Options = body.Options ?? new List<ReleaseOptionPick>(),
                        };
                        await ReleaseRun.Run(state.Repo, state.Board, req, (phase, output, token) => Fix(state, req.FixDirs, phase, output, token), ct);
                    }
                }
                catch (Exception ex)
                {
                    state.Board.Line(ex.Message);
                    state.Board.Finish("失败");
                }
                finally
                {
                    state.Board.Save(state.Repo);
                }
            });
            return Results.Json(state.Board.Snapshot());
        });

        app.MapPost("/job/stop", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            state.JobStop?.Cancel();
            state.Board.Line("正在停止");
            return Results.Json(new { ok = true });
        });

        app.MapGet("/job", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            return Results.Json(state.Board.Snapshot());
        });

        app.MapGet("/log", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            return Results.Json(new { lines = state.Board.Lines() });
        });

        app.MapGet("/gitstatus", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            var run = await OneCommit.Exec(state.Repo, new[] { "git", "status", "--porcelain=v1" }, CancellationToken.None);
            return Results.Json(new { ok = run.code == 0, text = run.text });
        });

        app.MapGet("/errors", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            string[] lines = state.Board.Lines();
            int n = Math.Max(0, lines.Length - 40);
            return Results.Json(new { lines = lines.Skip(n).ToArray() });
        });

        app.MapGet("/show", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            string rel = Kinds.Clean(request.Query["path"]);
            if (rel.Length == 0 || rel.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
                return Results.Json(new { error = "路径不合法" }, statusCode: 400);
            string full = Path.Combine(state.Repo, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
                return Results.Json(new { error = "找不到" }, statusCode: 404);
            return Results.Text(File.ReadAllText(full), "text/plain; charset=utf-8");
        });

        app.MapGet("/recent", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            var run = await OneCommit.Exec(state.Repo, new[] { "git", "log", "-1", "--format=%s" }, CancellationToken.None);
            return Results.Json(new { subject = (run.text ?? "").Trim() });
        });

        app.MapGet("/browse", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            string raw = request.Query["path"].ToString() ?? "";
            if (string.IsNullOrWhiteSpace(raw))
                return Results.Json(new { path = "", parent = "", dirs = StartPlaces() });
            if (!TryAbsDir(raw, out string full, out string error))
                return Results.Json(new { error }, statusCode: 400);
            if (!Directory.Exists(full))
                return Results.Json(new { error = "没有这个目录" }, statusCode: 404);
            string parent = Directory.GetParent(full)?.FullName ?? "";
            return Results.Json(new { path = full, parent, dirs = ChildAbs(full) });
        });

        app.MapPost("/browse", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            JsonDocument doc;
            try { doc = await JsonDocument.ParseAsync(request.Body); }
            catch (Exception ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
            using (doc)
            {
                string parent = doc.RootElement.TryGetProperty("parent", out JsonElement parentEl) ? parentEl.GetString() ?? "" : "";
                string name = doc.RootElement.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() ?? "" : "";
                if (!TryAbsDir(parent, out string parentFull, out string error) || !Directory.Exists(parentFull))
                    return Results.Json(new { error = error.Length == 0 ? "先进入一个目录" : error }, statusCode: 400);
                name = name.Trim();
                if (name.Length == 0 || name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || name == "." || name == "..")
                    return Results.Json(new { error = "目录名不合法" }, statusCode: 400);
                string full = Path.GetFullPath(Path.Combine(parentFull, name));
                string prefix = parentFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return Results.Json(new { error = "目录名不合法" }, statusCode: 400);
                Directory.CreateDirectory(full);
                return Results.Json(new { ok = true, path = full, parent = parentFull });
            }
        });

        app.MapGet("/dirs", (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            if (!TryRepoDir(state.Repo, request.Query["path"], out string rel, out string full, out string error))
                return Results.Json(new { error }, statusCode: 400);
            if (!Directory.Exists(full))
                return Results.Json(new { path = rel, dirs = Array.Empty<object>(), missing = true });
            return Results.Json(new { path = rel, dirs = ChildDirs(full, rel), missing = false });
        });

        app.MapPost("/mkdir", async (HttpRequest request) =>
        {
            if (!TokenOk(request, state))
                return Results.Json(new { error = "口令不对" }, statusCode: 401);
            if (!RepoReady(state, out IResult missing))
                return missing;
            JsonDocument doc;
            try { doc = await JsonDocument.ParseAsync(request.Body); }
            catch (Exception ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
            using (doc)
            {
                string raw = doc.RootElement.TryGetProperty("path", out JsonElement path) ? path.GetString() ?? "" : "";
                if (!TryRepoDir(state.Repo, raw, out string rel, out string full, out string error) || rel.Length == 0)
                    return Results.Json(new { error = error ?? "目录路径不合法" }, statusCode: 400);
                Directory.CreateDirectory(full);
                return Results.Json(new { ok = true, path = rel });
            }
        });
    }

    static object[] StartPlaces()
    {
        var list = new List<object>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && Directory.Exists(home))
            list.Add(new { name = "用户目录", path = home });
        if (OperatingSystem.IsWindows())
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady)
                    continue;
                list.Add(new { name = drive.Name, path = drive.RootDirectory.FullName });
            }
        }
        else if (Directory.Exists("/"))
            list.Add(new { name = "文件系统根", path = "/" });
        return list.ToArray();
    }

    static bool TryAbsDir(string raw, out string full, out string error)
    {
        full = "";
        error = "";
        string text = (raw ?? "").Trim();
        if (text.Length == 0 || text.IndexOf('\0') >= 0)
        {
            error = "请选择目录";
            return false;
        }
        bool abs = text.StartsWith('/') || text.StartsWith('\\')
            || (text.Length >= 3 && char.IsLetter(text[0]) && text[1] == ':' && (text[2] == '\\' || text[2] == '/'));
        if (!abs || text.Split('/', '\\').Any(p => p == ".."))
        {
            error = "要选开发机上的绝对路径";
            return false;
        }
        full = Path.GetFullPath(text);
        return true;
    }

    static object[] ChildAbs(string full)
    {
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "node_modules", "bin", "obj" };
        return Directory.EnumerateDirectories(full)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name) && name[0] != '.' && !skip.Contains(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => (object)new { name, path = Path.Combine(full, name) })
            .ToArray();
    }

    static bool TryRepoDir(string repo, string raw, out string rel, out string full, out string error)
    {
        rel = (raw ?? "").Replace('\\', '/').Trim().Trim('/');
        full = "";
        error = "";
        if (rel.Length > 0 && rel.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
        {
            error = "目录路径不合法";
            return false;
        }
        string root = Path.GetFullPath(repo);
        full = rel.Length == 0 ? root : Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.Equals(root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            error = "目录超出了仓库根";
            return false;
        }
        return true;
    }

    static object[] ChildDirs(string full, string rel)
    {
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "node_modules", "bin", "obj" };
        return Directory.EnumerateDirectories(full)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name) && name[0] != '.' && !skip.Contains(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => (object)new { name, path = rel.Length == 0 ? name : rel + "/" + name })
            .ToArray();
    }

    static async Task<IResult> Turn(AgentState state, ChatIn body, ModelReply given)
    {
        string path = body.Path ?? "";
        ChatRoom room = Room(state, path);
        CancellationTokenSource cts;
        lock (state.Gate)
        {
            if (room.Busy)
                return Results.Json(new { error = "正在回复" }, statusCode: 409);
            room.Busy = true;
            room.Run = new CancellationTokenSource();
            cts = room.Run;
            var attaches = ReadAttaches(body);
            room.Messages.Add(new ChatMsg { Role = "user", Text = body.Text ?? "", Actor = body.Actor ?? "", Image = attaches.Any(a => a.Kind == "image"), Attaches = attaches });
            room.Draft = "";
        }
        try
        {
            bool allowed = Marks.CodeAllowed(body.Doc);
            bool asksCode = AsksCode(body.Text);
            if (!allowed && asksCode)
            {
                lock (state.Gate)
                    room.Messages.Add(new ChatMsg { Role = "assistant", Text = "这篇文档还有待补充。先写清楚做什么、不做什么、怎样算完成，再生成代码。" });
                return Results.Json(History(state, path));
            }
            ModelReply reply = given;
            if (reply == null)
            {
                var turns = new List<ModelTurn>();
                lock (state.Gate)
                {
                    for (int i = 0; i < room.Messages.Count; i++)
                    {
                        ChatMsg msg = room.Messages[i];
                        var turn = new ModelTurn { Role = msg.Role, Text = ModelText(msg) };
                        if (i == room.Messages.Count - 1 && msg.Role == "user")
                            turn.Images = ImageParts(msg);
                        turns.Add(turn);
                    }
                }
                reply = await ModelClient.Complete(state.Http, new ModelRequest
                {
                    Provider = state.Provider,
                    BaseUrl = state.BaseUrl,
                    ApiKey = KeyOf(state),
                    System = Marks.SystemPrompt(body.Write, path, body.Doc, allowed),
                    Turns = turns,
                }, cts.Token);
            }
            if (!string.IsNullOrEmpty(reply.Error))
            {
                lock (state.Gate)
                    room.Messages.Add(new ChatMsg { Role = "assistant", Text = reply.Error });
                return Results.Json(History(state, path));
            }
            ParsedReply parsed = Marks.Parse(reply.Text);
            List<string> files = Marks.Apply(state.Repo, parsed.Files, body.Write, allowed);
            string text = parsed.Text;
            if (files.Count > 0)
                text = (text + "\n\n改了：" + string.Join("、", files)).Trim();
            lock (state.Gate)
                room.Messages.Add(new ChatMsg { Role = "assistant", Text = text, Choice = parsed.Choice });
            return Results.Json(new { ok = true, files, history = History(state, path) });
        }
        catch (OperationCanceledException)
        {
            lock (state.Gate)
                room.Messages.Add(new ChatMsg { Role = "assistant", Text = "已停止" });
            return Results.Json(History(state, path));
        }
        finally
        {
            lock (state.Gate)
                room.Busy = false;
        }
    }

    static async Task<string> Fix(AgentState state, IReadOnlyList<string> dirs, string phase, string output, CancellationToken ct)
    {
        if (state.Compute == "platform")
        {
            if (state.Server.Length == 0)
                return null;
            HttpResponseMessage res;
            try
            {
                res = await state.Http.PostAsJsonAsync(state.Server + "/api/agent/fix", new
                {
                    token = state.Token,
                    phase,
                    output,
                    write = dirs,
                }, ct);
            }
            catch (Exception)
            {
                return null;
            }
            if (!res.IsSuccessStatusCode)
                return null;
            ApplyIn body = await res.Content.ReadFromJsonAsync<ApplyIn>(cancellationToken: ct);
            List<string> done = Marks.Apply(state.Repo, body?.Files, dirs, true);
            return done.Count == 0 ? null : string.Join("、", done);
        }
        var reply = await ModelClient.Complete(state.Http, new ModelRequest
        {
            Provider = state.Provider,
            BaseUrl = state.BaseUrl,
            ApiKey = KeyOf(state),
            System = "你只做让当前命令通过的最小修改，不改业务行为。只改这些目录：" + string.Join("、", dirs ?? Array.Empty<string>())
                + "。若做不到，或要改业务行为，或问题在脚本和远程机器上，回复一个字：停。否则用 dodd-edit 围栏给出完整新文件。",
            Turns = new List<ModelTurn> { new() { Role = "user", Text = phase + "\n" + output } },
        }, ct);
        if (!string.IsNullOrEmpty(reply.Error) || (reply.Text ?? "").Trim() == "停")
            return null;
        ParsedReply parsed = Marks.Parse(reply.Text);
        List<string> files = Marks.Apply(state.Repo, parsed.Files, dirs, true);
        return files.Count == 0 ? null : string.Join("、", files);
    }

    static bool AsksCode(string text)
    {
        text ??= "";
        return text.Contains("写代码", StringComparison.Ordinal)
            || text.Contains("生成代码", StringComparison.Ordinal)
            || text.Contains("实现", StringComparison.Ordinal);
    }

    static string KeyOf(AgentState state)
    {
        string name = state.Provider switch
        {
            "claude" => "ANTHROPIC_API_KEY",
            "codex" => "OPENAI_API_KEY",
            "cursor" => "CURSOR_API_KEY",
            "github" => "GITHUB_TOKEN",
            "openai" => "DODD_AI_KEY",
            _ => "",
        };
        if (name.Length == 0)
            return "";
        string env = (Environment.GetEnvironmentVariable(name) ?? "").Trim();
        if (env.Length > 0)
            return env;
        return state.Env != null && state.Env.TryGetValue(name, out string value) ? value.Trim() : "";
    }

    static object History(AgentState state, string path)
    {
        ChatRoom room = Room(state, path ?? "");
        lock (state.Gate)
        {
            return new
            {
                path,
                busy = room.Busy,
                draft = room.Draft,
                messages = room.Messages.Select(m => new
                {
                    role = m.Role,
                    text = m.Text,
                    actor = m.Actor,
                    image = m.Image,
                    images = (m.Attaches ?? new List<ChatAttach>()).Where(a => a.Kind == "image").Select(a => a.Data).ToList(),
                    files = (m.Attaches ?? new List<ChatAttach>()).Where(a => a.Kind == "file").Select(a => a.Name).ToList(),
                    choice = m.Choice,
                }).ToList(),
            };
        }
    }

    static ChatRoom Room(AgentState state, string path)
    {
        path = (path ?? "").Trim();
        lock (state.Gate)
        {
            if (!state.Rooms.TryGetValue(path, out ChatRoom room))
            {
                room = new ChatRoom();
                state.Rooms[path] = room;
            }
            return room;
        }
    }

    static bool RepoReady(AgentState state, out IResult missing)
    {
        if (state.Repo.Length > 0 && Directory.Exists(state.Repo))
        {
            missing = null;
            return true;
        }
        missing = Results.Json(new { error = "开发机上还没有仓库" }, statusCode: 409);
        return false;
    }

    sealed class SyncIn
    {
        public List<string> Roots { get; set; }
        public List<SyncFile> Files { get; set; }
        public bool PullUnseen { get; set; }
    }

    sealed class CommitIn
    {
        public string Path { get; set; }
        public string By { get; set; }
        public string ById { get; set; }
        public List<string> Authors { get; set; }
        public string Note { get; set; }
    }

    sealed class RootIn
    {
        public string DocsRoot { get; set; }
        public string Path { get; set; }
    }

    sealed class ConfirmIn
    {
        public string Kind { get; set; }
        public string DocsRoot { get; set; }
        public bool AllowEngineering { get; set; } = true;
        public List<Finding> Items { get; set; }
    }

    sealed class ChatIn
    {
        public string Path { get; set; }
        public string Text { get; set; }
        public string Actor { get; set; }
        public string Doc { get; set; }
        public List<string> Write { get; set; }
        public string ImageMedia { get; set; }
        public string ImageBase64 { get; set; }
        public List<ChatAttach> Images { get; set; }
        public List<ChatAttach> Files { get; set; }
    }

    static List<ChatAttach> ReadAttaches(ChatIn body)
    {
        var list = new List<ChatAttach>();
        if (!string.IsNullOrEmpty(body.ImageBase64))
            list.Add(new ChatAttach { Kind = "image", Media = body.ImageMedia, Data = "data:" + (string.IsNullOrEmpty(body.ImageMedia) ? "image/png" : body.ImageMedia) + ";base64," + body.ImageBase64 });
        if (body.Images != null)
        {
            foreach (ChatAttach item in body.Images)
            {
                if (item == null || string.IsNullOrEmpty(item.Data))
                    continue;
                item.Kind = "image";
                list.Add(item);
            }
        }
        if (body.Files != null)
        {
            foreach (ChatAttach item in body.Files)
            {
                if (item == null)
                    continue;
                item.Kind = "file";
                list.Add(item);
            }
        }
        return list;
    }

    static string ModelText(ChatMsg msg)
    {
        var sb = new System.Text.StringBuilder(msg.Text ?? "");
        if (msg.Attaches == null)
            return sb.ToString();
        foreach (ChatAttach file in msg.Attaches.Where(a => a.Kind == "file"))
        {
            sb.Append("\n\n附件：").Append(file.Name);
            string excerpt = FileExcerpt(file.Data);
            if (excerpt.Length > 0)
                sb.Append("\n```\n").Append(excerpt).Append("\n```");
        }
        return sb.ToString();
    }

    static string FileExcerpt(string dataUrl)
    {
        if (string.IsNullOrEmpty(dataUrl))
            return "";
        int cut = dataUrl.IndexOf(',');
        if (cut < 0 || dataUrl.IndexOf("text/", StringComparison.OrdinalIgnoreCase) < 0 && dataUrl.IndexOf("json", StringComparison.OrdinalIgnoreCase) < 0 && dataUrl.IndexOf("xml", StringComparison.OrdinalIgnoreCase) < 0)
            return "";
        try
        {
            byte[] raw = Convert.FromBase64String(dataUrl.Substring(cut + 1));
            if (raw.Length > 20000)
                raw = raw.Take(20000).ToArray();
            return System.Text.Encoding.UTF8.GetString(raw);
        }
        catch (FormatException)
        {
            return "";
        }
    }

    static List<ModelImage> ImageParts(ChatMsg msg)
    {
        var list = new List<ModelImage>();
        if (msg.Attaches == null)
            return list;
        foreach (ChatAttach item in msg.Attaches.Where(a => a.Kind == "image"))
        {
            string data = item.Data ?? "";
            int cut = data.IndexOf(',');
            string b64 = cut >= 0 ? data.Substring(cut + 1) : data;
            string media = item.Media;
            if (string.IsNullOrEmpty(media) && data.StartsWith("data:", StringComparison.Ordinal))
            {
                int semi = data.IndexOf(';');
                if (semi > 5)
                    media = data.Substring(5, semi - 5);
            }
            if (b64.Length > 0)
                list.Add(new ModelImage { Media = string.IsNullOrEmpty(media) ? "image/png" : media, Data = b64 });
        }
        return list;
    }

    sealed class SayIn
    {
        public string Path { get; set; }
        public string Role { get; set; }
        public string Text { get; set; }
        public string Actor { get; set; }
        public bool Image { get; set; }
        public List<ChatAttach> Images { get; set; }
        public List<ChatAttach> Files { get; set; }
        public ChoiceCard Choice { get; set; }
    }

    sealed class ApplyIn
    {
        public List<FileEdit> Files { get; set; }
        public List<string> Write { get; set; }
        public bool CodeAllowed { get; set; } = true;
    }

    sealed class JobIn
    {
        public string Kind { get; set; }
        public string Actor { get; set; }
        public string ActorId { get; set; }
        public string VersionFile { get; set; }
        public int FixLimit { get; set; } = 2;
        public List<string> FixDirs { get; set; }
        public List<string> Build { get; set; }
        public List<string> Deploy { get; set; }
        public List<string> Exclude { get; set; }
        public List<ReleaseOptionPick> Options { get; set; }
        public List<List<string>> Summary { get; set; }
    }
}
