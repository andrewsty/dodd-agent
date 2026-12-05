using System.Net.Http.Json;
using System.Text.Json;
using Dodd.Work;

/// <summary>
/// 代理在本机 127.0.0.1 上的接口。只有取活循环会调它（带着启动时随机生成的本机口令），
/// 协作服务发来的每个活都在这里做。
/// </summary>
static class AgentRoutes
{
    public static void Map(WebApplication app, AgentState state)
    {
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers["X-Dodd-Local"] != state.Local)
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { error = "口令不对" });
                return;
            }
            await next();
        });

        app.MapGet("/health", () => Results.Json(new
        {
            ok = true,
            repo = state.Repo,
            repoReady = state.Repo.Length > 0 && Directory.Exists(state.Repo),
            aiProvider = state.Provider,
        }));

        // —— 开放目录同步：协作服务按内容哈希对照基线来定谁新谁旧 ——
        app.MapPost("/sync/state", async (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            SyncIn body = await request.ReadFromJsonAsync<SyncIn>() ?? new SyncIn();
            List<FileState> files = TreeSync.State(state.Repo, body.Roots);
            Dictionary<string, string> by = AiTouched(state.Repo);
            foreach (FileState f in files)
            {
                if (by.TryGetValue(f.Path + "\n" + f.Hash, out string who))
                    f.By = who;
            }
            return Results.Json(new { ok = true, files });
        });

        app.MapPost("/sync/get", async (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            SyncIn body = await request.ReadFromJsonAsync<SyncIn>() ?? new SyncIn();
            return Results.Json(new { ok = true, files = TreeSync.Get(state.Repo, body.Paths, body.Roots) });
        });

        app.MapPost("/sync/put", async (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            SyncIn body = await request.ReadFromJsonAsync<SyncIn>() ?? new SyncIn();
            return Results.Json(new { ok = true, done = TreeSync.Put(state.Repo, body.Files, body.Deletes, body.Roots) });
        });

        app.MapPost("/commit", async (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            CommitIn body = await request.ReadFromJsonAsync<CommitIn>() ?? new CommitIn();
            string err = OneCommit.Commit(state.Repo, body.Path, body.By, body.ById, body.Authors, body.Note);
            if (err != null)
                return Results.Json(new { error = err }, statusCode: 500);
            return Results.Json(new { ok = true });
        });

        // —— 理解项目、起草需求：在后台跑，进度写到任务日志，结果等人确认 ——
        app.MapPost("/understand", async (HttpRequest request) => await StartScan(state, request, "理解项目"));
        app.MapPost("/draft", async (HttpRequest request) => await StartScan(state, request, "起草需求"));

        app.MapGet("/scan/result", () =>
        {
            lock (state.Gate)
            {
                if (state.LastScan == null)
                    return Results.Json(new { ready = false });
                return Results.Json(new { ready = true, kind = state.LastScanKind, items = state.LastScan.Items, error = state.LastScan.Error });
            }
        });

        app.MapPost("/confirm", async (HttpRequest request) =>
        {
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

        // —— 对话 ——
        app.MapGet("/history", (HttpRequest request) => Results.Json(History(state, request.Query["path"])));

        app.MapPost("/chat", async (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            ChatIn body = await request.ReadFromJsonAsync<ChatIn>() ?? new ChatIn();
            return StartTurn(state, body);
        });

        app.MapPost("/stop", async (HttpRequest request) =>
        {
            RootIn body = await request.ReadFromJsonAsync<RootIn>() ?? new RootIn();
            ChatRoom room = Room(state, body.Path);
            lock (state.Gate)
                room.Run?.Cancel();
            return Results.Json(new { ok = true });
        });

        app.MapPost("/reset", async (HttpRequest request) =>
        {
            RootIn body = await request.ReadFromJsonAsync<RootIn>() ?? new RootIn();
            ChatRoom room = Room(state, body.Path);
            lock (state.Gate)
            {
                if (room.Busy)
                    return Results.Json(new { error = "还在回复" }, statusCode: 409);
                room.Messages.Clear();
                room.Draft = "";
            }
            ChatStore.Save(state);
            return Results.Json(History(state, body.Path));
        });

        app.MapPost("/input", async (HttpRequest request) =>
        {
            InputIn body = await request.ReadFromJsonAsync<InputIn>() ?? new InputIn();
            ChatRoom room = Room(state, body.Path);
            lock (state.Gate)
                room.Draft = body.Text ?? "";
            return Results.Json(new { ok = true });
        });

        app.MapGet("/turn", (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            string id = request.Query["id"].ToString();
            return Results.Json(new { id, files = CodeTurn.Diff(state.Repo, id) });
        });

        app.MapPost("/undo", async (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            UndoIn body = await request.ReadFromJsonAsync<UndoIn>() ?? new UndoIn();
            UndoResult result = CodeTurn.Undo(state.Repo, body.Id);
            if (result.Error != null)
                return Results.Json(new { error = result.Error }, statusCode: 409);
            lock (state.Gate)
            {
                foreach (ChatRoom room in state.Rooms.Values)
                {
                    foreach (ChatMsg msg in room.Messages.Where(m => m.TurnId == body.Id))
                        msg.Undone = true;
                }
            }
            ChatStore.Save(state);
            return Results.Json(new { ok = true, restored = result.Restored, skipped = result.Skipped });
        });

        // —— 编译发布、工作总结：命令只从仓库里的 dodd.release.json 读 ——
        app.MapGet("/release-config", () =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            ReleaseConfig cfg = ReleaseConfig.Load(state.Repo, out string error);
            return Results.Json(new { text = ReleaseConfig.Text(state.Repo), error, sight = cfg?.Sight() });
        });

        app.MapPut("/release-config", async (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            if (state.Board.Busy)
                return Results.Json(new { error = "正在发布，等它结束再改" }, statusCode: 409);
            ConfigIn body = await request.ReadFromJsonAsync<ConfigIn>() ?? new ConfigIn();
            string error = ReleaseConfig.Save(state.Repo, body.Text);
            if (error != null)
                return Results.Json(new { error }, statusCode: 400);
            string commit = OneCommit.CommitPaths(state.Repo, body.Actor, body.ActorId,
                "发布配置：修改 " + ReleaseConfig.FileName + "\n\n修改人：" + (body.Actor ?? "") + "\n", new[] { ReleaseConfig.FileName });
            return Results.Json(new { ok = true, committed = commit == null, error = commit });
        });

        app.MapPost("/job", async (HttpRequest request) =>
        {
            if (!RepoReady(state, out IResult missing))
                return missing;
            JobIn body = await request.ReadFromJsonAsync<JobIn>() ?? new JobIn();
            ReleaseConfig cfg = ReleaseConfig.Load(state.Repo, out string cfgError);
            if (cfg == null)
                return Results.Json(new { error = cfgError }, statusCode: 409);
            bool summary = body.Kind == "summary";
            if (summary && (cfg.Summary?.Count ?? 0) == 0)
                return Results.Json(new { error = ReleaseConfig.FileName + " 里没有写工作总结" }, statusCode: 409);
            if (!summary && (cfg.Build?.Count ?? 0) == 0 && (cfg.Deploy?.Count ?? 0) == 0)
                return Results.Json(new { error = ReleaseConfig.FileName + " 里没有写编译和部署命令" }, statusCode: 409);
            if (!state.Board.TryStart(summary ? "工作总结" : "编译发布", body.Actor))
                return Results.Json(new { error = "这个项目正在跑别的任务" }, statusCode: 409);
            state.JobStop = new CancellationTokenSource();
            CancellationToken ct = state.JobStop.Token;
            state.Board.Save(state.Repo);
            var picks = (cfg.Options ?? new()).Where(o => (body.Options ?? new()).Contains(o.Id)).ToList();
            var commit = new List<string>(cfg.Commit ?? new());
            commit.AddRange(body.Docs ?? new());
            var req = new ReleaseRequest
            {
                Actor = body.Actor,
                ActorId = body.ActorId,
                VersionFile = cfg.VersionFile,
                FixLimit = cfg.FixLimit,
                FixDirs = cfg.FixDirs ?? new(),
                Build = cfg.Build ?? new(),
                Deploy = cfg.Deploy ?? new(),
                Commit = commit,
                Options = picks,
            };
            _ = Task.Run(async () =>
            {
                try
                {
                    if (summary)
                        await ReleaseRun.RunSummary(state.Repo, state.Board, body.Actor, cfg.Summary, ct);
                    else
                        await ReleaseRun.Run(state.Repo, state.Board, req, (phase, output, token) => Fix(state, req.FixDirs, phase, output, body.Actor, token), ct);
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

        app.MapPost("/job/stop", () =>
        {
            state.JobStop?.Cancel();
            state.Board.Line("正在停止");
            return Results.Json(new { ok = true });
        });

        app.MapGet("/job", () => Results.Json(state.Board.Snapshot()));
        app.MapGet("/log", () => Results.Json(new { lines = state.Board.Lines() }));
        app.MapGet("/releases", () => Results.Json(new { items = ReleaseRecord.List(state.Repo) }));

        app.MapGet("/errors", () =>
        {
            string[] lines = state.Board.Lines();
            int n = Math.Max(0, lines.Length - 40);
            return Results.Json(new { lines = lines.Skip(n).ToArray() });
        });

        // —— 选仓库、看目录 ——
        app.MapGet("/browse", (HttpRequest request) =>
        {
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
            BrowseIn body = await request.ReadFromJsonAsync<BrowseIn>() ?? new BrowseIn();
            if (!TryAbsDir(body.Parent, out string parentFull, out string error) || !Directory.Exists(parentFull))
                return Results.Json(new { error = error.Length == 0 ? "先进入一个目录" : error }, statusCode: 400);
            string name = (body.Name ?? "").Trim();
            if (name.Length == 0 || name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || name == "." || name == "..")
                return Results.Json(new { error = "目录名不合法" }, statusCode: 400);
            string full = Path.GetFullPath(Path.Combine(parentFull, name));
            string prefix = parentFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "目录名不合法" }, statusCode: 400);
            Directory.CreateDirectory(full);
            return Results.Json(new { ok = true, path = full, parent = parentFull });
        });

        app.MapGet("/dirs", (HttpRequest request) =>
        {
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
            if (!RepoReady(state, out IResult missing))
                return missing;
            BrowseIn body = await request.ReadFromJsonAsync<BrowseIn>() ?? new BrowseIn();
            if (!TryRepoDir(state.Repo, body.Path, out string rel, out string full, out string error) || rel.Length == 0)
                return Results.Json(new { error = error.Length == 0 ? "目录路径不合法" : error }, statusCode: 400);
            Directory.CreateDirectory(full);
            return Results.Json(new { ok = true, path = rel });
        });
    }

    static async Task<IResult> StartScan(AgentState state, HttpRequest request, string kind)
    {
        if (!RepoReady(state, out IResult missing))
            return missing;
        RootIn body = await request.ReadFromJsonAsync<RootIn>() ?? new RootIn();
        if (!ModelReady(state, out string why))
            return Results.Json(new { error = why }, statusCode: 409);
        if (kind == "起草需求" && Drafts.FindBrief(state.Repo, body.DocsRoot) == null)
            return Results.Json(new { error = "先写好项目说明并保存" }, statusCode: 400);
        if (!state.Board.TryStart(kind, body.Actor))
            return Results.Json(new { error = "这个项目正在跑别的任务" }, statusCode: 409);
        state.JobStop = new CancellationTokenSource();
        CancellationToken ct = state.JobStop.Token;
        lock (state.Gate)
        {
            state.LastScan = null;
            state.LastScanKind = kind == "起草需求" ? "draft" : "scan";
        }
        _ = Task.Run(async () =>
        {
            ScanOutcome outcome;
            try
            {
                AskModel ask = (req, purpose, token) => Ask(state, req, purpose, body.Actor, token);
                void Pace(ScanPace p) => state.Board.Pace(p.Step, p.Steps, p.Text, p.EtaSeconds);
                outcome = kind == "起草需求"
                    ? await RequirementScan.Draft(state.Repo, body.DocsRoot, ask, state.Board.Line, ct, Pace)
                    : await RequirementScan.Understand(state.Repo, body.DocsRoot, ask, state.Board.Line, ct, Pace);
            }
            catch (OperationCanceledException)
            {
                outcome = new ScanOutcome { Error = "已停止" };
            }
            catch (Exception ex)
            {
                outcome = new ScanOutcome { Error = ex.Message };
            }
            lock (state.Gate)
                state.LastScan = outcome;
            if (outcome.Error != null)
                state.Board.Line(outcome.Error);
            state.Board.Finish(outcome.Error == null ? "完成" : (outcome.Error == "已停止" ? "已停止" : "失败"));
            state.Board.Save(state.Repo);
        });
        return Results.Json(state.Board.Snapshot());
    }

    /// <summary>开始一轮对话，立刻返回；网页轮询 /history 看回复。</summary>
    static IResult StartTurn(AgentState state, ChatIn body)
    {
        string path = body.Path ?? "";
        ChatRoom room = Room(state, path);
        CancellationTokenSource cts;
        var history = new List<ModelTurn>();
        List<ChatAttach> attaches = ReadAttaches(body);
        lock (state.Gate)
        {
            if (room.Busy)
                return Results.Json(new { error = "正在回复" }, statusCode: 409);
            foreach (ChatMsg msg in room.Messages.TakeLast(30))
                history.Add(new ModelTurn { Role = msg.Role, Text = msg.Text ?? "" });
            room.Busy = true;
            room.Run = new CancellationTokenSource();
            cts = room.Run;
            room.Messages.Add(new ChatMsg { Role = "user", Text = body.Text ?? "", Actor = body.Actor ?? "", At = Now(), Image = attaches.Any(a => a.Kind == "image"), Attaches = attaches });
            room.Draft = "";
        }
        if (!ModelReady(state, out string why))
        {
            Say(state, room, why);
            return Results.Json(History(state, path));
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var input = new TurnInput
                {
                    DocPath = path,
                    Doc = body.Doc ?? "",
                    Text = ModelText(body.Text, attaches),
                    Model = string.IsNullOrWhiteSpace(body.Model) ? state.Model : body.Model,
                    Write = body.Write ?? new List<string>(),
                    CodeAllowed = Marks.CodeAllowed(body.Doc),
                    History = history,
                    Images = ImageParts(attaches),
                    Actor = body.Actor ?? "",
                };
                TurnResult result = await CodeTurn.Run(state.Repo, input, (req, purpose, token) => Ask(state, req, purpose, body.Actor, token), cts.Token);
                if (result.Error != null)
                {
                    Say(state, room, result.Error);
                    return;
                }
                string text = result.Text;
                if (result.Notes.Count > 0)
                    text = (text + "\n\n这些改动没有落下：\n- " + string.Join("\n- ", result.Notes)).Trim();
                lock (state.Gate)
                    room.Messages.Add(new ChatMsg { Role = "assistant", Text = text, At = Now(), Choice = result.Choice, Files = result.Files, TurnId = result.TurnId });
            }
            catch (OperationCanceledException)
            {
                Say(state, room, "已停止");
            }
            catch (Exception ex)
            {
                Say(state, room, "出错了：" + ex.Message);
            }
            finally
            {
                lock (state.Gate)
                    room.Busy = false;
                ChatStore.Save(state);
            }
        });
        return Results.Json(History(state, path));
    }

    static void Say(AgentState state, ChatRoom room, string text)
    {
        lock (state.Gate)
        {
            room.Messages.Add(new ChatMsg { Role = "assistant", Text = text, At = Now() });
            room.Busy = false;
        }
        ChatStore.Save(state);
    }

    /// <summary>问模型。平台算力交给协作服务：Claude 和 Cursor 由开发服务器执行，其余用协作服务上的密钥。本公司密钥就在这台机器上直接问。</summary>
    static async Task<ModelReply> Ask(AgentState state, ModelRequest req, string purpose, string actor, CancellationToken ct)
    {
        if (state.Compute == "platform")
        {
            HttpResponseMessage res;
            try
            {
                res = await state.Http.PostAsJsonAsync(state.Server + "/api/agent/model", new { token = state.Token, purpose, actor, request = req }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return new ModelReply { Error = "连不上协作服务：" + ex.Message }; }
            string json = await res.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = ParseOrEmpty(json);
            JsonElement root = doc.RootElement;
            if (!res.IsSuccessStatusCode)
                return new ModelReply { Error = root.TryGetProperty("error", out JsonElement e) ? e.GetString() : "平台算力调用失败（" + (int)res.StatusCode + "）" };
            return new ModelReply
            {
                Text = root.TryGetProperty("text", out JsonElement t) ? t.GetString() ?? "" : "",
                Input = root.TryGetProperty("input", out JsonElement i) && i.TryGetInt64(out long iv) ? iv : 0,
                Output = root.TryGetProperty("output", out JsonElement o) && o.TryGetInt64(out long ov) ? ov : 0,
                Model = root.TryGetProperty("model", out JsonElement m) ? m.GetString() ?? "" : "",
                Truncated = root.TryGetProperty("truncated", out JsonElement tr) && tr.ValueKind == JsonValueKind.True,
            };
        }
        req.Provider = state.Provider;
        req.BaseUrl = state.BaseUrl;
        req.ApiKey = KeyOf(state);
        if (string.IsNullOrWhiteSpace(req.Model))
            req.Model = state.Model;
        return await ModelClient.Complete(state.Http, req, ct);
    }

    static bool OnMachine(string provider) => provider is "claude" or "cursor";

    public static bool CommandOnPath(string file)
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(dir, file)))
                return true;
            if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(dir, file + ".exe")))
                return true;
        }
        return false;
    }

    static bool CliHere(string provider)
    {
        return provider switch
        {
            "claude" => CommandOnPath("claude"),
            "cursor" => CommandOnPath("agent"),
            _ => false,
        };
    }

    /// <summary>在开发机上跑命令。先向协作服务预留额度，失败或中断就退回，成功再按用量结算。</summary>
    static async Task<ModelReply> AskHere(AgentState state, ModelRequest req, string purpose, string actor, CancellationToken ct)
    {
        if (!CliHere(state.Provider))
            return new ModelReply { Error = "开发机上还没有可用的命令" };
        req.Provider = state.Provider;
        req.ApiKey = "";
        req.BaseUrl = "";
        if (string.IsNullOrWhiteSpace(req.Model))
            req.Model = state.Model;
        req.WorkDir = state.Repo ?? "";
        long guess = Math.Max(1, ((req.System ?? "").Length + (req.Turns ?? new List<ModelTurn>()).Sum(t => (t.Text ?? "").Length)) / 3);
        int cap = req.MaxTokens > 0 ? req.MaxTokens : ModelRequest.MaxOutput;
        string hold = await Hold(state, guess + cap, ct);
        if (hold == null)
            return new ModelReply { Error = state.LastHoldError ?? "平台算力暂不可用" };
        ModelReply reply;
        try
        {
            reply = await ModelClient.Complete(state.Http, req, ct);
        }
        catch (OperationCanceledException)
        {
            await Release(state, hold, CancellationToken.None);
            throw;
        }
        if (!string.IsNullOrEmpty(reply.Error))
        {
            await Release(state, hold, CancellationToken.None);
            return reply;
        }
        if (reply.Input <= 0)
            reply.Input = guess;
        if (reply.Output <= 0)
            reply.Output = Math.Max(1, (reply.Text ?? "").Length / 3);
        await Settle(state, hold, reply, purpose, actor, ct);
        return reply;
    }

    static async Task<string> Hold(AgentState state, long estimate, CancellationToken ct)
    {
        state.LastHoldError = null;
        HttpResponseMessage res;
        try
        {
            res = await state.Http.PostAsJsonAsync(state.Server + "/api/agent/hold", new { token = state.Token, estimate }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            state.LastHoldError = "连不上协作服务：" + ex.Message;
            return null;
        }
        string json = await res.Content.ReadAsStringAsync(ct);
        using JsonDocument doc = ParseOrEmpty(json);
        JsonElement root = doc.RootElement;
        if (!res.IsSuccessStatusCode)
        {
            state.LastHoldError = root.TryGetProperty("error", out JsonElement e) ? e.GetString() : "平台算力调用失败（" + (int)res.StatusCode + "）";
            return null;
        }
        string hold = root.TryGetProperty("hold", out JsonElement h) ? h.GetString() : "";
        if (hold.Length == 0)
            state.LastHoldError = "协作服务没有返回预留编号";
        return hold.Length == 0 ? null : hold;
    }

    static async Task Settle(AgentState state, string hold, ModelReply reply, string purpose, string actor, CancellationToken ct)
    {
        try
        {
            await state.Http.PostAsJsonAsync(state.Server + "/api/agent/settle", new
            {
                token = state.Token,
                hold,
                input = reply.Input,
                output = reply.Output,
                model = reply.Model,
                purpose,
                actor,
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
        }
    }

    static async Task Release(AgentState state, string hold, CancellationToken ct)
    {
        try
        {
            await state.Http.PostAsJsonAsync(state.Server + "/api/agent/release", new { token = state.Token, hold }, ct);
        }
        catch (Exception)
        {
        }
    }

    static bool ModelReady(AgentState state, out string why)
    {
        why = null;
        if (state.Provider.Length == 0)
            why = "还没选模型。请管理员在项目设置里选一个模型";
        else if (state.Compute == "platform" && !state.PlatformReady)
            why = "平台算力暂不可用：" + (state.PlatformNote.Length == 0 ? "还没准备好" : state.PlatformNote);
        else if (state.Compute != "platform" && KeyOf(state).Length == 0)
            why = "开发机上还没有放模型密钥，请在 dodd-agent.env 里填好后重启代理";
        return why == null;
    }

    static async Task<string> Fix(AgentState state, IReadOnlyList<string> dirs, string phase, string output, string actor, CancellationToken ct)
    {
        if (dirs == null || dirs.Count == 0 || !ModelReady(state, out _))
            return null;
        var input = new TurnInput
        {
            DocPath = ReleaseConfig.FileName,
            Doc = "",
            Text = phase + " 失败了，输出如下：\n" + Tail(output, 12000),
            Model = state.Model,
            Write = dirs.ToList(),
            CodeAllowed = true,
            Purpose = "发布修复",
            Actor = actor ?? "",
            Extra = "你只做让当前命令通过的最小修改，不改业务行为。若做不到，或要改业务行为，或问题在脚本和远程机器上，只回复一个字：停。",
        };
        TurnResult result = await CodeTurn.Run(state.Repo, input, (req, purpose, token) => Ask(state, req, purpose, actor, token), ct);
        if (result.Error != null || result.Files.Count == 0)
            return null;
        return string.Join("、", result.Files);
    }

    /// <summary>最近 AI 改过的文件，按「路径 + 改后内容哈希」找回是谁让改的，同步回协作服务时记作「AI（某人）」。</summary>
    static Dictionary<string, string> AiTouched(string repo)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string dir = Path.Combine(repo, ".dodd", "undo");
        if (!Directory.Exists(dir))
            return map;
        foreach (string sub in Directory.EnumerateDirectories(dir).OrderByDescending(d => d, StringComparer.Ordinal).Take(200))
        {
            string file = Path.Combine(sub, "manifest.json");
            if (!File.Exists(file))
                continue;
            try
            {
                UndoManifest m = JsonSerializer.Deserialize<UndoManifest>(File.ReadAllText(file));
                if (m == null || m.Undone)
                    continue;
                foreach (UndoFile f in m.Files)
                {
                    string after = File.Exists(Path.Combine(sub, f.Keep + ".after")) ? File.ReadAllText(Path.Combine(sub, f.Keep + ".after")) : null;
                    if (after == null)
                        continue;
                    string hash = TreeSync.HashBytes(System.Text.Encoding.UTF8.GetBytes(after));
                    map.TryAdd(f.Path + "\n" + hash, string.IsNullOrWhiteSpace(m.Actor) ? "AI" : "AI（" + m.Actor + "）");
                }
            }
            catch (Exception)
            {
            }
        }
        return map;
    }

    public static string KeyOf(AgentState state)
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
                    at = m.At,
                    image = m.Image,
                    images = (m.Attaches ?? new List<ChatAttach>()).Where(a => a.Kind == "image" && a.Data != null).Select(a => a.Data).ToList(),
                    files = (m.Attaches ?? new List<ChatAttach>()).Where(a => a.Kind == "file").Select(a => a.Name).ToList(),
                    choice = m.Choice,
                    changed = m.Files ?? new List<string>(),
                    turnId = m.TurnId ?? "",
                    undone = m.Undone,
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

    static List<ChatAttach> ReadAttaches(ChatIn body)
    {
        var list = new List<ChatAttach>();
        foreach (ChatAttach item in body.Images ?? new List<ChatAttach>())
        {
            if (item == null || string.IsNullOrEmpty(item.Data))
                continue;
            item.Kind = "image";
            list.Add(item);
        }
        foreach (ChatAttach item in body.Files ?? new List<ChatAttach>())
        {
            if (item == null)
                continue;
            item.Kind = "file";
            list.Add(item);
        }
        return list;
    }

    static string ModelText(string text, List<ChatAttach> attaches)
    {
        var sb = new System.Text.StringBuilder(text ?? "");
        foreach (ChatAttach file in attaches.Where(a => a.Kind == "file"))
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
        if (cut < 0)
            return "";
        try
        {
            byte[] raw = Convert.FromBase64String(dataUrl.Substring(cut + 1));
            if (!RepoFiles.LooksText(raw))
                return "";
            if (raw.Length > 20000)
                raw = raw.Take(20000).ToArray();
            return System.Text.Encoding.UTF8.GetString(raw);
        }
        catch (FormatException)
        {
            return "";
        }
    }

    static List<ModelImage> ImageParts(List<ChatAttach> attaches)
    {
        var list = new List<ModelImage>();
        foreach (ChatAttach item in attaches.Where(a => a.Kind == "image"))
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
                if (drive.IsReady)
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
        try
        {
            return Directory.EnumerateDirectories(full)
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrEmpty(name) && !RepoFiles.SkippedDir(name))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(name => (object)new { name, path = Path.Combine(full, name) })
                .ToArray();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<object>();
        }
    }

    static bool TryRepoDir(string repo, string raw, out string rel, out string full, out string error)
    {
        rel = (raw ?? "").Replace('\\', '/').Trim().Trim('/');
        full = "";
        error = "";
        if (rel.Length == 0)
        {
            full = Path.GetFullPath(repo);
            return true;
        }
        if (!RepoFiles.Inside(repo, rel, out full))
        {
            error = "目录超出了仓库根";
            return false;
        }
        return true;
    }

    static object[] ChildDirs(string full, string rel)
    {
        return Directory.EnumerateDirectories(full)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name) && !RepoFiles.SkippedDir(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => (object)new { name, path = rel.Length == 0 ? name : rel + "/" + name })
            .ToArray();
    }

    static JsonDocument ParseOrEmpty(string json)
    {
        try { return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json); }
        catch (JsonException) { return JsonDocument.Parse("{}"); }
    }

    static string Tail(string s, int max)
    {
        s ??= "";
        return s.Length <= max ? s : s.Substring(s.Length - max);
    }

    static string Now() => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm");

    sealed class SyncIn
    {
        public List<string> Roots { get; set; }
        public List<string> Paths { get; set; }
        public List<SyncFile> Files { get; set; }
        public List<string> Deletes { get; set; }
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
        public string Actor { get; set; }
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
        public string Model { get; set; }
        public List<string> Write { get; set; }
        public List<ChatAttach> Images { get; set; }
        public List<ChatAttach> Files { get; set; }
    }

    sealed class InputIn
    {
        public string Path { get; set; }
        public string Text { get; set; }
    }

    sealed class UndoIn
    {
        public string Id { get; set; }
    }

    sealed class ConfigIn
    {
        public string Text { get; set; }
        public string Actor { get; set; }
        public string ActorId { get; set; }
    }

    sealed class BrowseIn
    {
        public string Parent { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
    }

    sealed class JobIn
    {
        public string Kind { get; set; }
        public string Actor { get; set; }
        public string ActorId { get; set; }
        public List<string> Options { get; set; }
        /// <summary>协作服务告诉代理哪些是文档目录，发布时一起提交。</summary>
        public List<string> Docs { get; set; }
    }
}
