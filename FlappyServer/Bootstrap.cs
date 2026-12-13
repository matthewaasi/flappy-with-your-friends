using FlappyServer.Persistence.Entities;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using FlappyCore;

namespace FlappyServer;

/// <summary>
/// Builds the whole game app (static web client + WebSocket lobby). Shared by
/// Program.cs and the test harness so tests exercise the real pipeline.
/// </summary>
public static partial class Bootstrap
{
    /// <summary>Web-default (camelCase) JSON options. GET /api/chat goes through
    /// Results.Json, which already uses these; the SSE stream must serialize with
    /// the same casing or the client reads undefined fields and paints empty rows.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions WebJson =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    public static WebApplication Create(Action<string>? log = null, string? url = null,
        Leaderboard? leaderboard = null, Chat? chat = null, Accounts? accounts = null, CrewRecords? records = null,
        Stats? stats = null, Settings? settings = null, GameplaySettings? gameplay = null, Ratings? ratings = null,
        Changelog? changelog = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
        builder.WebHost.UseUrls(url ?? $"http://0.0.0.0:{port}");

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("auth-source", ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 90, Window = TimeSpan.FromMinutes(1) }));
        });
        var app = builder.Build();
        // Deployments can probe a candidate before opening public admission. A failed candidate
        // can be discarded without accepting player writes into the staged database.
        var activationFile = Environment.GetEnvironmentVariable("FLAPPY_ACTIVATION_FILE");
        if (!string.IsNullOrEmpty(activationFile))
        {
            bool activated = false;
            app.Use(async (ctx, next) =>
            {
                if (!Volatile.Read(ref activated) && ctx.Request.Path != "/ready" && ctx.Request.Path != "/health")
                {
                    if (!File.Exists(activationFile)) { ctx.Response.StatusCode = 503; return; }
                    Volatile.Write(ref activated, true);
                }
                await next();
            });
        }
        var version = ResolveVersion();
        var clientBuild = new ClientBuild(Path.Combine(app.Environment.ContentRootPath, "wwwroot"), version);
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path;
            if ((path.StartsWithSegments("/api") || path.StartsWithSegments("/ws"))
                && !string.Equals(path.Value?.TrimEnd('/'), "/api/version", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.Headers.CacheControl = "no-store";
                var stamp = ctx.Request.Headers.TryGetValue(ClientBuild.Header, out var header)
                    ? header : ctx.Request.Query["build"];
                if (stamp.Count != 1 || stamp[0] != clientBuild.Id)
                {
                    if (ctx.WebSockets.IsWebSocketRequest)
                    {
                        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
                        await GameHub.SendErrorAsync(socket, ClientBuild.UpdateMessage);
                        await socket.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation,
                            "Client update required", ctx.RequestAborted);
                    }
                    else
                    {
                        ctx.Response.Headers["X-Flappy-Update"] = "required";
                        await Results.Json(new { error = ClientBuild.UpdateMessage, version }, statusCode: 409).ExecuteAsync(ctx);
                    }
                    return;
                }
            }
            await next();
        });
        app.UseRateLimiter();
        var passwordWorkers = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
        leaderboard ??= new Leaderboard();
        chat ??= new Chat();
        accounts ??= new Accounts();
        records ??= new CrewRecords();
        stats ??= new Stats();
        settings ??= new Settings();
        gameplay ??= new GameplaySettings();
        ratings ??= new Ratings();
        changelog ??= new Changelog();
        var audit = accounts.Audit;
        var replays = accounts.Database is { } database ? new ReplayStore(database) : null;
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (Exception e) when (!ctx.Response.HasStarted && e is IOException or Microsoft.EntityFrameworkCore.DbUpdateException or Npgsql.NpgsqlException)
            {
                ServerLog.Error($"Storage request failed: {e.GetBaseException().Message}");
                await Results.Problem("Could not save or load the requested data. Try again.", statusCode: 503).ExecuteAsync(ctx);
            }
        });
        app.Use(async (ctx, next) =>
        {
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "";
            bool mutation = !HttpMethods.IsGet(ctx.Request.Method) && route != "/api/admin/replays/search"
                && (route.StartsWith("/api/admin/", StringComparison.Ordinal)
                || route is "/api/chat/delete" or "/api/chat/clear");
            if (!mutation || ResolveAccountName(ctx, accounts) is not { } actor || !accounts.IsAdmin(actor))
            {
                await next();
                return;
            }
            if (ctx.Request.ContentLength > 128 * 1024) { ctx.Response.StatusCode = 413; return; }
            var (target, fields) = await AdminAudit.Describe(ctx);
            if (route == "/api/admin/admins") fields = "Admin=true";
            if (route.StartsWith("/api/chat/") && target.Length == 0) target = "Global chat";
            if (route == "/api/admin/gameplay") target = "All modes";
            var entry = audit.Begin(actor, ctx.Request.Method + " " + route, target, fields);
            ctx.Items["audit-entry"] = entry;
            bool failed = false;
            try
            {
                ctx.Response.OnStarting(() =>
                {
                    if (!failed && !ctx.Items.ContainsKey("audit-committed")) audit.Finish(entry, ctx.Response.StatusCode < 400 ? "Succeeded" : $"Rejected ({ctx.Response.StatusCode})", ctx.Items["audit-target"] as string);
                    return Task.CompletedTask;
                });
                await next();
            }
            catch
            {
                failed = true;
                if (!ctx.Items.ContainsKey("audit-committed")) audit.Finish(entry, "Failed");
                throw;
            }
        });
        app.MapGet("/api/admin/audit", (HttpContext ctx, long? before) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            var page = audit.Page(before);
            return Results.Json(new { entries = page.Take(50), more = page.Count > 50 });
        });
        app.Lifetime.ApplicationStopped.Register(stats.Dispose);
        if (replays is not null) app.Lifetime.ApplicationStopped.Register(replays.Dispose);
        MapReplays(app, accounts, replays);
        var logLine = log ?? (msg => ServerLog.Info($"[flappy] {msg}"));
        var unranked = new UnrankedLobbies((mode, allowModeChanges) => new GameHub(logLine, leaderboard, accounts, records, stats,
            ResolveVersion(), gameplay, initialMode: mode, allowModeChanges: allowModeChanges,
            stopping: app.Lifetime.ApplicationStopping) { Replays = replays }, ResolveVersion());
        // The Competitive track is a matchmaker over the same hub code: Race
        // mode only, signed-in accounts only, Glicko-2 ratings at stake. It
        // queues players and spins up as many lobbies as the queue needs —
        // close ratings first, widening after 30s so nobody waits forever.
        var matchmaker = new Matchmaker(logLine, leaderboard, accounts, records, stats, ResolveVersion(), gameplay, ratings,
            stopping: app.Lifetime.ApplicationStopping) { Replays = replays };

        // Users online right now: one open chat stream per browser tab (the
        // stream rides along with the page through menu and game), with the
        // live WebSocket roster and the menu's /api/stats poll as fallbacks
        // for networks where the stream never opened. The max avoids
        // double-counting the same tab across signals.
        int MultiplayerPlayers() => unranked.PlayerCount() + matchmaker.PlayerCount();
        int OnlinePlayers() => Math.Max(stats.Viewers, Math.Max(MultiplayerPlayers(), stats.Pollers()));

        // The entry script and all relative module imports carry the same build
        // stamp. An open tab keeps that stamp until the player reloads.
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path;
            if (!path.Equals("/", StringComparison.Ordinal)
                && !path.Equals("/index.html", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }
            var file = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "index.html");
            if (!File.Exists(file)) { await next(); return; }
            var v = Uri.EscapeDataString(version);
            var html = (await File.ReadAllTextAsync(file))
                .Replace("<!-- client-import-map -->", $"<script type=\"importmap\">{clientBuild.ImportMap}</script>")
                .Replace("href=\"style.css\"", $"href=\"style.css?build={clientBuild.Id}\"")
                .Replace("src=\"js/start.js\"", $"src=\"js/start.js?v={v}&amp;build={clientBuild.Id}\"");
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-store";
            await ctx.Response.WriteAsync(html);
        });

        app.UseDefaultFiles();
        // no-cache: browsers must revalidate on every load (ETag/Last-Modified
        // still allow cheap 304s). Without this they heuristically cache the
        // JS/CSS for days, so a deploy ships a new version badge while players
        // keep running yesterday's script — the source of "the new settings
        // toggle does nothing" reports.
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
                ctx.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase) ? "no-store" : "no-cache",
        });

        app.Map("/ws", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            // A signed-in browser's session cookie rides along on the WebSocket
            // handshake, so the lobby can trust the account name over whatever
            // the client claims in the join message. ?track=ranked routes to
            // the Competitive matchmaker (which places the player in one of
            // many lobbies); otherwise route to the selected Unranked lobby.
            var accountName = ResolveAccountName(ctx, accounts);
            // A banned account's session stops resolving (guest), but the
            // game sockets refuse it outright instead of quietly letting the
            // player keep playing under guest status.
            using var watch = accountName == null ? null : accounts.WatchSession(ctx.Request.Cookies[Accounts.CookieName], accountName);
            if (ctx.Request.Cookies.ContainsKey(Accounts.CookieName) && watch is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var ranked = string.Equals(ctx.Request.Query["track"], "ranked", StringComparison.OrdinalIgnoreCase);
            var replayAddress = accountName is null ? replays?.GuestAddress(ctx) : null;
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            using var stopPlaying = app.Lifetime.ApplicationStopping.Register(ws.Abort);
            using var disconnect = watch?.Closed.Register(ws.Abort);
            var presence = stats.OpenPresence(accountName is null ? null : ctx.Request.Cookies[Accounts.CookieName]);
            try
            {
                if (ranked) await matchmaker.AcceptAsync(ws, accountName, () => watch?.Moderated == true, watch?.Closed ?? default, ctx.RequestAborted);
                else await unranked.AcceptAsync(ws, accountName, ctx.RequestAborted,
                    accountName == null ? Persistence.GuestPreferences.ActiveKey(ctx, accounts.Database) : null,
                    watch?.Closed ?? default, replayAddress);
            }
            finally { stats.ClosePresence(presence); }
        });
        var solo = new SoloGame(leaderboard, accounts, stats, gameplay, ResolveVersion()) { Replays = replays };
        app.Map("/ws/solo", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var accountName = ResolveAccountName(ctx, accounts);
            using var watch = accountName == null ? null : accounts.WatchSession(ctx.Request.Cookies[Accounts.CookieName], accountName);
            if (ctx.Request.Cookies.ContainsKey(Accounts.CookieName) && watch is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var replayAddress = accountName is null ? replays?.GuestAddress(ctx) : null;
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            using var disconnect = watch?.Closed.Register(socket.Abort);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, watch?.Closed ?? default,
                app.Lifetime.ApplicationStopping);
            var presence = stats.OpenPresence(accountName is null ? null : ctx.Request.Cookies[Accounts.CookieName]);
            try { await solo.PlayAsync(socket, accountName, lifetime.Token,
                accountName == null ? Persistence.GuestPreferences.ActiveKey(ctx, accounts.Database) : null, replayAddress); }
            finally { stats.ClosePresence(presence); }
        });
        app.MapGet("/api/lobbies", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { lobbies = unranked.Browse(), fields = GameplaySettings.Fields,
                quickPlayPlayers = unranked.QuickPlayPlayerCount(), rankedQueued = matchmaker.QueueCount() });
        });

        // ---- accounts: sign up / log in / log out / who am I ----
        app.MapGet("/api/auth/me", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var name = ResolveAccountName(ctx, accounts);
            if (name is null)
            {
                if (ctx.Request.Cookies.ContainsKey(Accounts.CookieName)) ctx.Response.Cookies.Delete(Accounts.CookieName);
                return Results.Unauthorized();
            }
            var p = accounts.GetProfile(name)!;
            var rating = ratings.Get(name);
            return Results.Json(new
            {
                name = p.Name, level = p.Level, xp = p.Xp, xpIntoLevel = p.XpIntoLevel,
                xpForNextLevel = p.XpForNextLevel, skin = p.Skin, admin = p.Admin,
                accessories = p.Accessories, wallet = accounts.GetWallet(name),
                rating = Math.Round(rating.Rating, 1), rank = BirdRanks.For(rating.Rating).Name,
                ratedGames = ratings.Games(name),
            });
        });

        // The competitive bird-rank ladder (public): id, display name, and the
        // minimum rating each tier starts at.
        app.MapGet("/api/ranks", () =>
            Results.Json(new { ranks = BirdRanks.All }));

        // Bird-skin catalog (public): id + display name + unlock level.
        app.MapGet("/api/skins", () =>
            Results.Json(new { skins = Skins.All }));

        app.MapGet("/api/customization", () =>
            Results.Json(accounts.StoreCatalog()));
        app.MapGet("/api/admin/store", (HttpContext ctx) =>
            RequireAdmin(ctx, accounts) ?? Results.Json(accounts.StoreCatalog(forAdmin: true)));

        async Task<IResult> SaveStore(HttpContext ctx, string? id)
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            StoreEdit? submitted;
            try
            {
                submitted = HttpMethods.IsPatch(ctx.Request.Method)
                    ? await ctx.Request.ReadFromJsonAsync<StoreEdit>()
                    : new StoreEdit(id == null ? await ctx.Request.ReadFromJsonAsync<Dictionary<string, PriceEdit?>>()
                        : new() { [id] = await ctx.Request.ReadFromJsonAsync<PriceEdit>() }, null);
            }
            catch (JsonException) { return Results.BadRequest(new { error = "Invalid Store changes." }); }
            catch (InvalidOperationException) { return Results.BadRequest(); }
            var edits = new Dictionary<string, (int Previous, int Price)>();
            foreach (var (key, edit) in submitted?.Prices ?? [])
            {
                if (Customization.Find(key) is not { IsStoreItem: true })
                    return Results.NotFound(new { error = "Choose an item from the coin store." });
                if (edit?.Price is not int price || price < 0 || edit.ExpectedPrice is not int previous || previous < 0)
                    return Results.BadRequest(new { error = "Enter a whole coin price from 0 through 2,147,483,647." });
                edits.Add(key, (previous, price));
            }
            var orders = new Dictionary<string, (string[] Previous, string[] ItemIds)>();
            foreach (var (category, order) in submitted?.Orders ?? [])
            {
                var items = Customization.Items.Where(i => Customization.StoreCategory(i) == category)
                    .Select(i => i.Id).ToHashSet();
                if (items.Count == 0 || order?.ItemIds is not { } ids || order.Expected is not { } expected
                    || ids.Length != items.Count || !items.SetEquals(ids))
                    return Results.BadRequest(new { error = "Include each item in the category exactly once." });
                orders.Add(category, (expected, ids));
            }
            var rewards = new Dictionary<string, (decimal Previous, decimal Value)>();
            foreach (var (changes, fields) in new[] { (submitted?.Rewards, StoreRewards.Fields), (submitted?.Packs, CoinPacks.Fields) })
            {
                foreach (var (key, change) in changes ?? [])
                {
                    var field = fields.FirstOrDefault(f => f.Key == key);
                    if (field == null || change?.Expected is not decimal expected || change.Value is not decimal value
                        || (value < field.Min && !(field.Optional && value == 0)) || value > field.Max || value % field.Step != 0)
                        return Results.BadRequest(new { error = "Invalid store setting or value." });
                    rewards.Add(key, (expected, value));
                }
            }
            if (edits.Count == 0 && orders.Count == 0 && rewards.Count == 0) return Results.BadRequest();
            if (ctx.Items["audit-entry"] is not AdminAuditEntry auditEntry) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (conflict, validationError) = accounts.SaveStore(edits, orders, auditEntry, rewards);
            if (validationError != null) return Results.BadRequest(new { error = validationError });
            if (conflict != null)
                return Results.Conflict(new { error = $"Another admin changed {conflict}. Reopen Store to review the current catalog." });
            ctx.Items["audit-committed"] = true;
            return id == null ? Results.NoContent() : Results.Ok(new { price = edits[id].Price });
        }
        app.MapPatch("/api/admin/store", (Func<HttpContext, Task<IResult>>)(ctx => SaveStore(ctx, null)));
        app.MapPut("/api/admin/store", (Func<HttpContext, Task<IResult>>)(ctx => SaveStore(ctx, null)));
        app.MapPut("/api/admin/store/{id}", (HttpContext ctx, string id) => SaveStore(ctx, id));

        app.MapPost("/api/auth/customization", (Func<HttpContext, Task<IResult>>)(async ctx =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            CustomizationPost? post;
            try { post = await ctx.Request.ReadFromJsonAsync<CustomizationPost>(); }
            catch (JsonException) { return Results.BadRequest(); }
            catch (InvalidOperationException) { return Results.BadRequest(); }
            var (wallet, error) = accounts.ChangeCustomization(name, post?.Item, post?.Action, post?.ExpectedPrice);
            if (error == Accounts.InsufficientCoins)
                return Results.BadRequest(new { error, code = "insufficient_coins", balance = accounts.GetWallet(name)?.Coins });
            if (wallet is null) return Results.BadRequest(new { error });
            if (post?.Action is "equip" or "remove")
            {
                unranked.RefreshAppearance(name);
                matchmaker.RefreshAppearance(name);
            }
            return Results.Json(wallet);
        }));

        // Equip a skin. Server validates the catalog entry and the unlock level.
        app.MapPost("/api/auth/skin", (Func<HttpContext, Task<IResult>>)(async ctx =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            SkinPost? post;
            try { post = await ctx.Request.ReadFromJsonAsync<SkinPost>(); }
            catch { return Results.BadRequest(); }
            if (!accounts.SetSkin(name, post?.Skin))
                return Results.BadRequest(new { error = "That skin is not available at your level." });
            unranked.RefreshAppearance(name);
            matchmaker.RefreshAppearance(name);
            var p = accounts.GetProfile(name)!;
            return Results.Json(new { skin = p.Skin });
        }));

        app.MapPost("/api/auth/signup", (Func<HttpContext, Task<IResult>>)(ctx => AuthAsync(ctx, accounts, passwordWorkers, signup: true))).RequireRateLimiting("auth-source");
        app.MapPost("/api/auth/login", (Func<HttpContext, Task<IResult>>)(ctx => AuthAsync(ctx, accounts, passwordWorkers, signup: false))).RequireRateLimiting("auth-source");

        app.MapPost("/api/auth/logout", (HttpContext ctx) =>
        {
            try { accounts.Logout(ctx.Request.Cookies[Accounts.CookieName]); }
            catch (IOException) { return Results.StatusCode(503); }
            ctx.Response.Cookies.Delete(Accounts.CookieName);
            return Results.Ok();
        });

        // The unfiltered route remains the all-time personal score board.
        // Users-only: entries whose names map to no registered account (guest
        // scores stored before that policy stopped landing new ones) never
        // surface. Endurance boards are crew runs, not individual scores, so
        // they stay unfiltered; guests still count for flaps/rounds/wins/pipes.
        Func<string, bool> isUser = accounts.IsRegistered;
        object ScoreEntry(Leaderboard.Entry e) => new { e.Name, e.Score, e.WhenUtc, Admin = accounts.IsAdmin(e.Name) };
        app.MapGet("/api/leaderboard", (string? category) => category switch
        {
            null or "all" => Results.Json(new { entries = leaderboard.Top(10, include: isUser).Select(ScoreEntry) }),
            "single-player" or "single-player-easy" =>
                Results.Json(new { entries = leaderboard.Top(10, Leaderboard.ScoreMode.SinglePlayerEasy, isUser).Select(ScoreEntry) }),
            "single-player-hard" => Results.Json(new { entries = leaderboard.Top(10, Leaderboard.ScoreMode.SinglePlayerHard, isUser).Select(ScoreEntry) }),
            "multiplayer" => Results.Json(new { entries = leaderboard.Top(10, Leaderboard.ScoreMode.Multiplayer, isUser).Select(ScoreEntry) }),
            "competitive" => Results.Json(new { entries = ratings.Top(10).Select(e => new
                { e.Name, e.Rating, e.Rank, e.Games, Admin = accounts.IsAdmin(e.Name) }), ranks = BirdRanks.All }),
            "level" => Results.Json(new { entries = accounts.TopLevels(10) }),
            "endurance" => Results.Json(new { entries = records.Top(10).Select(e => new
                { e.Members, e.Score, MemberAdmins = e.Accounts.Select(accounts.IsAdmin) }) }),
            _ => Results.BadRequest(new { error = "Unknown leaderboard category." }),
        });

        app.MapPost("/api/score", () => Results.StatusCode(StatusCodes.Status410Gone));

        // ---- global chat (main menu): history on GET, post on POST ----
        // The displayed level is always resolved from the account right now —
        // a message posted before a level-up shows the player's current level,
        // never the stamp cached at post time.
        app.MapGet("/api/chat", () => Results.Json(new { messages = chat.History().Select(m => ChatView(m, accounts, ratings)) }));

        app.MapPost("/api/chat", (Func<HttpContext, Task<IResult>>)(ctx => PostChatAsync(ctx, chat, accounts, ratings)));

        // Admins-only moderation: wipe the entire chat transcript. Every
        // connected client repaints to the empty log for free — the clear bumps
        // the same version counter a new message does, so the SSE streams and
        // the polling fallback both pick it up. Chat/Accounts are captured by
        // closure (not DI parameters) like every other endpoint here — they
        // are not registered services.
        app.MapPost("/api/chat/clear", (HttpContext ctx) =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            if (!accounts.IsAdmin(name)) return Results.Json(new { error = "Admins only." }, statusCode: StatusCodes.Status403Forbidden);
            chat.Clear();
            return Results.Ok();
        });
        // Admins-only moderation: delete one message by id — the little red
        // ✕ in the chat log. Same auth shape as the clear above, and the
        // delete bumps the chat version, so every open client's transcript
        // repaints without the message for free.
        app.MapPost("/api/chat/delete", (Func<HttpContext, Task<IResult>>)(async ctx =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            if (!accounts.IsAdmin(name)) return Results.Json(new { error = "Admins only." }, statusCode: StatusCodes.Status403Forbidden);
            ChatDeletePost? post;
            try { post = await ctx.Request.ReadFromJsonAsync<ChatDeletePost>(); }
            catch { return Results.BadRequest(); }
            if (post?.Id is null || post.Id <= 0)
                return Results.BadRequest(new { error = "Missing message id." });
            return chat.Delete(post.Id.Value)
                ? Results.Ok()
                : Results.NotFound(new { error = "No message with that id." });
        }));

        // ---- per-account client settings (server-synced) ----
        // The client's localStorage copy only survives on one browser; this
        // server copy is the source of truth for signed-in accounts, so the
        // same settings follow the account to any device. Signed-in only:
        // guests keep using their local copy (no account to key on).
        app.MapGet("/api/settings/me", (HttpContext ctx) =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            return Results.Json(settings.Get(name));
        });

        app.MapPost("/api/settings/me", (Func<HttpContext, Task<IResult>>)(async ctx =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            Settings.Profile? post;
            try { post = await ctx.Request.ReadFromJsonAsync<Settings.Profile>(); }
            catch { return Results.BadRequest(); }
            // Echo the stored (clamped) copy back so the client can adopt it.
            return Results.Json(settings.Set(name, post));
        }));

        app.MapPut("/api/settings/me/ranked-history", async (HttpContext ctx) =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            bool hidden;
            try { hidden = await ctx.Request.ReadFromJsonAsync<bool>(); }
            catch { return Results.BadRequest(); }
            try { settings.SetRankedHistoryPrivacy(name, hidden); }
            catch (IOException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            return Results.NoContent();
        });

        // Live chat push (server-sent events): a friend's message reaches every
        // open client the moment it lands, instead of waiting for the next
        // poll. The client keeps a slow polling fallback for networks that
        // can't hold the stream open. Comment frames keep proxies/timers from
        // closing an idle connection.
        app.MapGet("/api/chat/stream", async (HttpContext ctx, CancellationToken ct) =>
        {
            // SSE headers: browsers refuse an event stream whose MIME type is
            // not text/event-stream, and proxies must not buffer the frames
            // (the same trio the stats stream sets). Without these a strict
            // browser or proxy drops the stream and the online counter — fed
            // by the stream below — never sees the tab.
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";   // no proxy buffering
            // Every open stream is one user attached to the game right now
            // (the stream rides along with the page). The online counter on
            // the main menu reads this.
            var presence = stats.OpenPresence(ResolveAccountName(ctx, accounts) is null ? null : ctx.Request.Cookies[Accounts.CookieName]);
            stats.AddViewers(1);
            (long Chat, long Ratings) sent = (-1, -1);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var version = (chat.Version, ratings.RankVersion);
                    if (version != sent)
                    {
                        sent = version;
                        var json = System.Text.Json.JsonSerializer.Serialize(
                            new { messages = chat.History().Select(m => ChatView(m, accounts, ratings)) }, WebJson);
                        await ctx.Response.WriteAsync($"data: {json}\n\n", ct);
                    }
                    else
                    {
                        await ctx.Response.WriteAsync(": ping\n\n", ct);
                    }
                    await ctx.Response.Body.FlushAsync(ct);
                    await Task.Delay(400, ct);
                }
            }
            catch { /* client went away */ }
            finally
            {
                stats.AddViewers(-1);
                stats.ClosePresence(presence);
            }
        });

        // ---- live server stats (main-menu plates, top left) ----
        // users online + the all-time flap total. GET for the polling
        // fallback; the SSE stream pushes changes the moment they happen so
        // the plates tick in near-real time while the menu is up.
        app.MapGet("/api/stats", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            // The menu polls this every few seconds while its streams are
            // quiet — stamp the caller so a tab whose SSE died still counts
            // as online.
            var name = ResolveAccountName(ctx, accounts);
            stats.NotePoll(name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
                name is null ? null : ctx.Request.Cookies[Accounts.CookieName]);
            return Results.Json(new { players = OnlinePlayers(), flaps = stats.Flaps });
        });

        app.MapGet("/api/stats/stream", async (HttpContext ctx, CancellationToken ct) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache, no-transform";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";   // no proxy buffering
            long sentPlayers = -1, sentFlaps = -1;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var players = OnlinePlayers();
                    var flaps = stats.Flaps;
                    if (players != sentPlayers || flaps != sentFlaps)
                    {
                        sentPlayers = players;
                        sentFlaps = flaps;
                        var json = System.Text.Json.JsonSerializer.Serialize(new { players, flaps }, WebJson);
                        await ctx.Response.WriteAsync($"data: {json}\n\n", ct);
                    }
                    else
                    {
                        await ctx.Response.WriteAsync(": ping\n\n", ct);
                    }
                    await ctx.Response.Body.FlushAsync(ct);
                    await Task.Delay(400, ct);
                }
            }
            catch { /* client went away */ }
        });

        // ---- player profiles (the clickable names: leaderboard, chat, lobby) ----
        // Public, like the leaderboards: one player's account progression plus
        // the per-player counters (flaps/rounds/wins/pipes) and best scores.
        // 404 when nothing at all is known about the name.
        app.MapGet("/api/profile", (HttpContext ctx, string? name) =>
        {
            name = (name ?? "").Trim();
            if (name.Length == 0 || name.Length > Accounts.MaxNameLength) return Results.BadRequest();
            var profile = accounts.GetProfile(name);
            var user = stats.GetUser(name);
            var soloEasy = leaderboard.Best(name, Leaderboard.ScoreMode.SinglePlayerEasy);
            var soloHard = leaderboard.Best(name, Leaderboard.ScoreMode.SinglePlayerHard);
            var race = leaderboard.Best(name, Leaderboard.ScoreMode.Multiplayer);
            var ratingName = profile?.Name ?? name;
            var rating = ratings.Get(ratingName);
            if (profile is null && user is null && soloEasy is null && soloHard is null && race is null && ratings.Games(ratingName) == 0)
                return Results.NotFound();
            return Results.Json(new
            {
                name = profile?.Name ?? name,
                coins = profile is null ? (long?)null : accounts.GetWallet(profile.Name)?.Coins,
                level = profile?.Level,
                xp = profile?.Xp,
                xpIntoLevel = profile?.XpIntoLevel,
                xpForNextLevel = profile?.XpForNextLevel,
                skin = profile?.Skin ?? Skins.DefaultId,
                admin = profile?.Admin == true,
                accessories = profile?.VisibleAccessories ?? BirdAccessory.None,
                flaps = user?.Flaps ?? 0,
                rounds = user?.Rounds ?? 0,
                wins = user?.Wins ?? 0,
                pipes = user?.Pipes ?? 0,
                bestSolo = Math.Max(soloEasy?.Score ?? 0, soloHard?.Score ?? 0),
                bestRace = race?.Score ?? 0,
                rating = Math.Floor(rating.Rating),
                rank = BirdRanks.For(rating.Rating).Name,
                ratedGames = ratings.Games(ratingName),
            }, WebJson);
        });

        app.MapGet("/api/profile/ranked-history", (HttpContext ctx, string? name, int? page) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var profile = accounts.GetProfile(name?.Trim());
            if (profile is null) return Results.NotFound();
            var viewer = ResolveAccountName(ctx, accounts);
            if (settings.Get(profile.Name).HideRankedHistory &&
                !string.Equals(viewer, profile.Name, StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Json(RankedHistoryView(ratings.History(profile.Name, page ?? 1), accounts));
        });

        app.MapGet("/api/admin/users/ranked-history", (HttpContext ctx, string? name, int? page) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            var profile = accounts.GetProfile(name?.Trim());
            return profile is null ? Results.NotFound() : Results.Json(RankedHistoryView(ratings.History(profile.Name, page ?? 1), accounts));
        });

        app.MapGet("/api/changelog", (HttpContext ctx, bool? history) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var name = ResolveAccountName(ctx, accounts);
            var entries = changelog.Entries;
            return Results.Json(new
            {
                latestId = entries.FirstOrDefault()?.Id ?? 0,
                readId = name is null ? (long?)null : settings.Get(name).ChangelogReadId,
                entries = history == true ? entries : null,
            });
        });

        app.MapPost("/api/changelog/{id:long}/read", (HttpContext ctx, long id) =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            if (id < 1 || id > changelog.LatestId) return Results.NotFound();
            settings.MarkChangelogRead(name, id);
            return Results.NoContent();
        });

        async Task<IResult> SaveChangelog(HttpContext ctx, long? id)
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            Changelog.Draft? draft;
            try { draft = await ctx.Request.ReadFromJsonAsync<Changelog.Draft>(); }
            catch (JsonException) { draft = null; }
            catch (InvalidOperationException) { draft = null; }
            var title = draft?.Title?.Trim();
            var body = draft?.Body?.Trim();
            if (title is not { Length: > 0 and <= 100 } || body is not { Length: > 0 and <= 20000 })
                return Results.BadRequest(new { error = "Enter a title (up to 100 characters) and notes (up to 20,000 characters)." });
            if (id == null)
            {
                var entry = changelog.Publish(title, body);
                ctx.Items["audit-target"] = entry.Id.ToString();
                return Results.Json(entry, statusCode: 201);
            }
            var (updated, conflict) = changelog.Edit(id.Value, title, body, draft!);
            if (conflict) return Results.Conflict(new { error = "Another admin edited this entry. Reload it before saving." });
            return updated == null ? Results.NotFound(new { error = "Changelog entry not found." }) : Results.Json(updated);
        }
        app.MapPost("/api/admin/changelog", (Func<HttpContext, Task<IResult>>)(ctx => SaveChangelog(ctx, null)));
        app.MapPut("/api/admin/changelog/{id:long}", (long id, HttpContext ctx) => SaveChangelog(ctx, id));
        app.MapDelete("/api/admin/changelog/{id:long}", (long id, HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            return changelog.Delete(id) ? Results.NoContent() : Results.NotFound(new { error = "Changelog entry not found." });
        });

        // ---- admin menu: who is admin, promote more ----
        // Both endpoints are admins-only: the session cookie must resolve to
        // an account carrying the admin flag. Guests get 401, signed-in
        // non-admins get 403.
        app.MapGet("/api/admin/admins", (HttpContext ctx) =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            if (!accounts.IsAdmin(name)) return Results.Json(new { error = "Admins only." }, statusCode: StatusCodes.Status403Forbidden);
            return Results.Json(new { admins = accounts.AdminNames() });
        });

        app.MapPost("/api/admin/admins", (Func<HttpContext, Task<IResult>>)(async ctx =>
        {
            var name = ResolveAccountName(ctx, accounts);
            if (name is null) return Results.Unauthorized();
            if (!accounts.IsAdmin(name)) return Results.Json(new { error = "Admins only." }, statusCode: StatusCodes.Status403Forbidden);
            AdminPost? post;
            try { post = await ctx.Request.ReadFromJsonAsync<AdminPost>(); }
            catch { return Results.BadRequest(); }
            var (ok, promoted, error) = accounts.AddAdmin(post?.Name);
            if (ok) { unranked.RefreshAppearance(promoted); matchmaker.RefreshAppearance(promoted); }
            return ok
                ? Results.Json(new { name = promoted })
                : Results.BadRequest(new { error = error ?? "Could not add that admin." });
        }));

        app.MapGet("/api/admin/users", (HttpContext ctx, string? q, int? page) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            return Results.Json(accounts.FindUsers(q, page ?? 1));
        });

        app.MapGet("/api/admin/users/profile", (HttpContext ctx, string? name) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            ctx.Response.Headers.CacheControl = "no-store";
            return accounts.GetAdminProfile(name) is { } profile ? Results.Json(profile) : Results.NotFound();
        });

        app.MapGet("/api/admin/online-users", (HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            ctx.Response.Headers.CacheControl = "no-store";
            var users = stats.OnlineAccounts(accounts);
            return Results.Json(new { users, admins = users.Where(accounts.IsAdmin) });
        });

        app.MapGet("/api/admin/games", (HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            ctx.Response.Headers.CacheControl = "no-store";
            var games = unranked.ActiveGames().Concat(matchmaker.ActiveGames()).Concat(solo.ActiveGames())
                .OrderByDescending(game => game.InProgress).ThenBy(game => game.Id).ToArray();
            return Results.Json(new { games });
        });

        app.Map("/ws/admin/spectate", async ctx =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied)
            {
                await denied.ExecuteAsync(ctx);
                return;
            }
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var id = ctx.Request.Query["id"].ToString();
            var hub = unranked.FindGame(id) ?? matchmaker.FindGame(id);
            // Solo runs spectate through the same endpoint: their Active Games
            // ids ("solo-N") name the live run to replay.
            if (hub is null && !solo.FindGame(id))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var account = ResolveAccountName(ctx, accounts);
            using var watch = account == null ? null : accounts.WatchSession(ctx.Request.Cookies[Accounts.CookieName], account, requireAdmin: true);
            if (watch == null) { ctx.Response.StatusCode = 403; return; }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            using var disconnect = watch.Closed.Register(socket.Abort);
            var observation = audit.Begin(account!, "Spectate", id!, "");
            audit.Finish(observation, "Authorized");
            if (hub is not null) await hub.ObserveAsync(socket, account, ctx.RequestAborted);
            else await solo.ObserveAsync(socket, id, account, ctx.RequestAborted);
        });

        app.MapPut("/api/admin/users", async (HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            UserEdit? edit;
            try { edit = await ctx.Request.ReadFromJsonAsync<UserEdit>(); }
            catch { return Results.BadRequest(); }
            if (edit?.Accessories is not { } accessories || (accessories & ~Accounts.AvailableAccessories) != 0)
                return Results.BadRequest(new { error = "Choose accessories from the available options." });
            if (edit.Xp is < 0 or > Accounts.MaxEditableXp)
                return Results.BadRequest(new { error = "Enter a whole XP total between 0 and 9,007,199,254,740,991." });
            if (edit.Coins is < 0 or > Accounts.MaxEditableXp)
                return Results.BadRequest(new { error = "Enter a non-negative whole coin balance within the supported range." });
            if (edit.Appearance?.Validate() is { } invalid) return Results.BadRequest(new { error = invalid });
            if (edit.Rating is < 0 or > 4000) return Results.BadRequest(new { error = "Elo must be between 0 and 4000." });
            if (edit.Scores?.Any(pair => !EditableBoards.ContainsKey(pair.Key) || pair.Value is < 0 or > Leaderboard.MaxScore) == true)
                return Results.BadRequest(new { error = "Invalid leaderboard or score." });

            if (edit.RevokeAdmin && (edit.GrantAdmin || string.Equals(ResolveAccountName(ctx, accounts),
                edit.Name?.Trim(), StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new { error = "Another admin must remove your admin access." });

            var rename = edit.NewName != null && !string.Equals(edit.NewName.Trim(), edit.Name?.Trim(), StringComparison.OrdinalIgnoreCase);
            (Accounts.Profile? Profile, string? Error) Apply()
            {
                var actor = ResolveAccountName(ctx, accounts);
                if (!accounts.IsAdmin(actor)) return (null, "Admin access is required.");
                var original = accounts.GetProfile(edit.Name);
                if (original is null) return (null, null);
                if (edit.RevokeAdmin && string.Equals(actor, original.Name, StringComparison.OrdinalIgnoreCase))
                    return (null, "Another admin must remove your admin access.");
                if (edit.RevokeAdmin && accounts.IsLastActiveAdmin(original.Name))
                    return (null, "Keep at least one active administrator.");
                var name = original.Name;
                if (rename)
                {
                    var result = accounts.RenameUser(name, edit.NewName);
                    if (result.Profile == null) return result;
                    var next = result.Profile.Name;
                    records.RenameMember(name, next);
                    leaderboard.Rename(name, next);
                    chat.RenameAuthor(name, next);
                    settings.Rename(name, next);
                    ratings.Rename(name, next);
                    stats.RenameUser(name, next);
                    stats.Flush(requireSuccess: true);
                    name = next;
                }
                var updated = accounts.UpdateUser(name, edit.GrantAdmin, accessories, edit.Xp, edit.Appearance, edit.RevokeAdmin, edit.Coins);
                if (edit.Rating is int rating) ratings.SetRating(name, rating);
                foreach (var (board, score) in edit.Scores ?? [])
                    leaderboard.SetScore(name, score, EditableBoards[board]);
                return (updated, null);
            }

            Accounts.Profile? updated;
            // Use the rename lock order so a single save can change the name, scores and rating together.
            lock (leaderboard.SyncRoot)
            lock (records.SyncRoot)
            lock (chat.SyncRoot)
            lock (settings.SyncRoot)
            lock (ratings.SyncRoot)
            lock (stats.SyncRoot)
            lock (stats.CounterGate)
            lock (accounts.SyncRoot)
            {
                var database = accounts.Database;
                if (edit.Coins.HasValue && edit.ExpectedCoins.HasValue && accounts.GetAdminProfile(edit.Name)?.Wallet?.Coins != edit.ExpectedCoins)
                    return Results.Conflict(new { error = "The coin balance changed. Reopen the user to edit the current balance." });
                if (rename && database != null) stats.Flush(requireSuccess: true);
                try
                {
                    var result = database == null ? Apply() : database.Atomic(Apply);
                    if (result.Error != null) return Results.BadRequest(new { error = result.Error });
                    updated = result.Profile;
                    if (updated != null && (rename || edit.RevokeAdmin)) accounts.DisconnectAccount(updated.Name);
                }
                catch when (database != null)
                {
                    accounts.ReloadAfterRollback();
                    leaderboard.ReloadAfterRollback();
                    ratings.ReloadAfterRollback();
                    if (rename)
                    {
                        records.ReloadAfterRollback();
                        chat.ReloadAfterRollback();
                        settings.ReloadAfterRollback();
                        stats.ReloadAfterRollback();
                    }
                    return Results.Problem("Could not save changes to the account.");
                }
            }
            if (updated == null) return Results.NotFound();
            unranked.RefreshAppearance(updated.Name);
            matchmaker.RefreshAppearance(updated.Name);
            return Results.Json(updated);
        });

        // ---- admin menu: edit a player's leaderboard scores ----
        // The Users panel's edit card shows one player's best per solo/race
        // board; admins can overwrite or clear each one (empty = no entry).
        // Only registered players are editable — the boards never surface
        // unregistered names anyway.
        app.MapGet("/api/admin/users/scores", (HttpContext ctx, string? name) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            var profile = accounts.GetProfile(name);
            if (profile is null) return Results.NotFound(new { error = "No account with that name." });
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(ScoreView(profile.Name, leaderboard, ratings));
        });

        app.MapPut("/api/admin/users/rating", async (HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            RatingEdit? edit;
            try { edit = await ctx.Request.ReadFromJsonAsync<RatingEdit>(); }
            catch { return Results.BadRequest(); }
            if (edit?.Rating is not { } value || !double.IsFinite(value) || value is < 0 or > 4000 || Math.Truncate(value) != value)
                return Results.BadRequest(new { error = "Enter a whole Elo rating from 0 to 4000." });
            string name;
            lock (ratings.SyncRoot)
            {
                if (accounts.GetProfile(edit.Name) is not { } profile) return Results.NotFound();
                name = profile.Name;
                ratings.SetRating(name, value);
            }
            matchmaker.RefreshAppearance(name);
            return Results.Json(new { rating = value });
        });

        app.MapPut("/api/admin/users/scores", async (HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            ScoreEdit? edit;
            try { edit = await ctx.Request.ReadFromJsonAsync<ScoreEdit>(); }
            catch { return Results.BadRequest(); }
            if (edit?.Name is null || accounts.GetProfile(edit.Name) is not { } profile)
                return Results.NotFound(new { error = "No account with that name." });
            if (new int?[] { edit.Easy, edit.Hard, edit.Race }.Any(score => score is < 0 or > Leaderboard.MaxScore))
                return Results.BadRequest(new { error = $"Scores must be empty or whole numbers between 0 and {Leaderboard.MaxScore:N0}." });
            leaderboard.SetScore(profile.Name, edit.Easy, Leaderboard.ScoreMode.SinglePlayerEasy);
            leaderboard.SetScore(profile.Name, edit.Hard, Leaderboard.ScoreMode.SinglePlayerHard);
            leaderboard.SetScore(profile.Name, edit.Race, Leaderboard.ScoreMode.Multiplayer);
            return Results.Json(ScoreView(profile.Name, leaderboard, ratings));
        });

        // ---- admin menu: ban / unban ----
        // Banning signs the account out everywhere at once (its sessions stop
        // resolving) and blocks sign-in until an admin lifts the ban.
        app.MapPost("/api/admin/users/ban", async (HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            BanPost? post;
            try { post = await ctx.Request.ReadFromJsonAsync<BanPost>(); }
            catch { return Results.BadRequest(); }
            var actor = ResolveAccountName(ctx, accounts)!;
            try
            {
                var (ok, error) = accounts.SetBan(post?.Name, post?.Banned ?? false, actor);
                if (!ok) return Results.BadRequest(new { error = error ?? "Could not change that ban." });
                return Results.Json(new { name = post?.Name?.Trim(), banned = post?.Banned ?? false });
            }
            catch (IOException)
            {
                return Results.Problem("Could not save changes to the account.");
            }
        });

        app.MapGet("/api/gameplay", () => Results.Json(new { modes = gameplay.Snapshot() }));
        app.MapGet("/api/admin/gameplay", (HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            var saved = gameplay.Export();
            return Results.Json(new { saved.Modes, saved.Npcs, defaults = GameplaySettings.DefaultProfiles, fields = GameplaySettings.Fields,
                npcDefaults = NpcTuning.Default, npcFields = GameplaySettings.NpcFields });
        });
        app.MapPut("/api/admin/gameplay", async (HttpContext ctx) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            JsonElement file;
            try { file = await ctx.Request.ReadFromJsonAsync<JsonElement>(); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Results.BadRequest(new { error = "Invalid gameplay settings file." }); }
            var expected = GameplaySettings.DefaultProfiles.Keys.ToArray();
            if (file.ValueKind != JsonValueKind.Object || !file.TryGetProperty("modes", out var modes)
                || modes.ValueKind != JsonValueKind.Object || modes.EnumerateObject().Count() != expected.Length)
                return Results.BadRequest(new { error = "Include settings for all game modes." });
            var profiles = new Dictionary<string, GameplayTuning>();
            foreach (var mode in expected)
            {
                if (!modes.TryGetProperty(mode, out var json)) return Results.BadRequest(new { error = $"Missing mode: {mode}." });
                if (ReadTuning(mode, json, out var tuning) is { } error) return Results.BadRequest(new { error = $"{mode}: {error}" });
                profiles.Add(mode, tuning!);
            }
            NpcTuning? npcs = null;
            if (file.TryGetProperty("npcs", out var npcJson) && ReadNpcs(npcJson, gameplay.Npcs, out npcs) is { } npcError)
                return Results.BadRequest(new { error = npcError });
            gameplay.ReplaceAll(profiles, npcs);
            if (npcs is not null) unranked.RefreshNpcSettings();
            return Results.Json(gameplay.Export());
        });
        app.MapPut("/api/admin/gameplay/{mode}", async (HttpContext ctx, string mode) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            JsonElement json;
            try { json = await ctx.Request.ReadFromJsonAsync<JsonElement>(); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Results.BadRequest(new { error = "Settings must be valid numbers." }); }
            if (mode == "npcs")
            {
                if (ReadNpcs(json, gameplay.Npcs, out var npcs) is { } npcError) return Results.BadRequest(new { error = npcError });
                gameplay.SaveNpcs(npcs!);
                unranked.RefreshNpcSettings();
                return Results.Json(npcs);
            }
            if (ReadTuning(mode, json, out var tuning) is { } error) return Results.BadRequest(new { error });
            try { gameplay.Save(mode, tuning!); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Problem("Could not persist the gameplay settings.");
            }
            return Results.Json(tuning);
        });

        app.MapGet("/health", () => Results.Json(new { ok = true, players = MultiplayerPlayers() }));

        // Gameplay music phase manifest: derived by scanning wwwroot/audio for
        // recorded Phase_N_Entry/Loop pairs (any count), with the configurable
        // BPM ramp attached. The web client preloads everything listed here.
        var music = MusicPhases.Build(Path.Combine(app.Environment.ContentRootPath, "wwwroot", "audio"));
        app.MapGet("/api/music", () => Results.Json(music));

        // Version shown in the landing-page corner. Source of truth is the
        // assembly version (set in FlappyServer.csproj, bumped per release);
        // APP_VERSION env var overrides it if ever needed.
        app.MapGet("/api/version", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { version, build = clientBuild.Id });
        });
        return app;
    }

    /// <summary>The release build players must be on: APP_VERSION override, else
    /// the assembly's informational version. Public so the test harness can stamp
    /// matching builds onto its simulated joins.</summary>
    public static string ResolveVersion()
    {
        var env = Environment.GetEnvironmentVariable("APP_VERSION");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        var asm = typeof(Bootstrap).Assembly;
        var info = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(info)) info = asm.GetName().Version?.ToString();
        return FormatBuildVersion(info ?? "dev");
    }

    internal static string FormatBuildVersion(string info)
    {
        var plus = info.IndexOf('+');
        if (plus < 0) return info;
        var version = info[..plus];
        // The SDK appends the source revision after any existing build metadata.
        var metadata = info[(plus + 1)..];
        var revision = metadata[(metadata.LastIndexOf('.') + 1)..];
        if (revision.Length is not (40 or 64) || !revision.All(Uri.IsHexDigit)) return version;

        // Release labels can already end in a seven-character commit.
        var dash = version.LastIndexOf('-');
        if (dash >= 0 && version.Length - dash == 8 && version[(dash + 1)..].All(Uri.IsHexDigit))
            version = version[..dash];
        return $"{version}-{revision[..7].ToLowerInvariant()}";
    }

    private static async Task<IResult> PostChatAsync(HttpContext ctx, Chat chat, Accounts accounts, Ratings ratings)
    {
        ChatPost? post;
        try { post = await ctx.Request.ReadFromJsonAsync<ChatPost>(); }
        catch { return Results.BadRequest(); }
        // The global chat is signed-in only: guests get no voice. The name is
        // always the account's (never the posted one), and the level shown
        // beside it is stamped here server-side from the account.
        var account = ResolveAccountName(ctx, accounts);
        if (account is null) return Results.Unauthorized();
        var level = accounts.GetProfile(account)?.Level;
        var msg = chat.Post(account, post?.Text, level);
        return msg is null ? Results.BadRequest() : Results.Json(ChatView(msg, accounts, ratings));
    }

    private static async Task<IResult> AuthAsync(HttpContext ctx, Accounts accounts, SemaphoreSlim workers, bool signup)
    {
        const int maxAuthBytes = 4096;
        if (ctx.Request.ContentLength > maxAuthBytes) return Results.StatusCode(413);
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = maxAuthBytes;
        AuthPost? post;
        try { post = await ctx.Request.ReadFromJsonAsync<AuthPost>(); }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413) { return Results.StatusCode(413); }
        catch { return Results.BadRequest(); }
        if (!workers.Wait(0)) return Results.StatusCode(429);
        Accounts.AuthResult result;
        try { result = signup ? accounts.Signup(post?.Name, post?.Password) : accounts.Login(post?.Name, post?.Password); }
        finally { workers.Release(); }
        if (result.Limited) return Results.Json(new { error = result.Error }, statusCode: 429);
        if (result.Error is not null)
            return Results.Json(new { error = result.Error }, statusCode: signup ? StatusCodes.Status400BadRequest : StatusCodes.Status401Unauthorized);

        // Long-lived HttpOnly cookie: the session hash lives in PostgreSQL,
        // so staying signed in survives server restarts.
        ctx.Response.Cookies.Append(Accounts.CookieName, result.Token!, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = TimeSpan.FromDays(365),
        });
        return Results.Json(new { name = result.Name, admin = accounts.IsAdmin(result.Name) });
    }

    /// <summary>Account name behind a session cookie, or null for guests.</summary>
    private static string? ResolveAccountName(HttpContext ctx, Accounts accounts) =>
        accounts.ResolveSession(ctx.Request.Cookies[Accounts.CookieName]);

    private static IResult? RequireAdmin(HttpContext ctx, Accounts accounts)
    {
        var name = ResolveAccountName(ctx, accounts);
        if (name is null) return Results.Unauthorized();
        return accounts.IsAdmin(name) ? null : Results.Json(new { error = "Admins only." }, statusCode: 403);
    }

    /// <summary>
    /// One chat message as served to clients. The level shown beside a name is
    /// the account's CURRENT level, resolved at serve time — a message posted
    /// before a level-up must not keep showing the old stamp. Falls back to
    /// the stored stamp only for history from before chat went signed-in-only
    /// (messages with no matching account).
    /// </summary>
    private static object ChatView(Chat.Message m, Accounts accounts, Ratings ratings)
    {
        var profile = accounts.GetProfile(m.Name);
        return new
        {
            id = m.Id,
            name = m.Name,
            text = m.Text,
            whenUtc = m.WhenUtc,
            level = profile?.Level ?? m.Level,
            admin = profile?.Admin == true,
            rank = profile is null ? null : BirdRanks.For(ratings.Get(profile.Name).Rating).Name,
        };
    }

    private static object RankedHistoryView(Ratings.HistoryPage page, Accounts accounts) => new
    {
        page.Page,
        page.HasNext,
        Matches = page.Matches.Select(m => new
        {
            m.WhenUtc, m.Opponent, m.Result, m.Forfeit, m.EloBefore, m.EloAfter,
            OpponentAdmin = accounts.IsAdmin(m.Opponent),
        }),
    };

    /// <summary>One player's editable best scores: null per board when they
    /// have no entry (the admin score editor reads and writes these).</summary>
    private static object ScoreView(string name, Leaderboard leaderboard, Ratings ratings) => new
    {
        name,
        rating = Math.Floor(ratings.Get(name).Rating),
        easy = leaderboard.Best(name, Leaderboard.ScoreMode.SinglePlayerEasy)?.Score,
        hard = leaderboard.Best(name, Leaderboard.ScoreMode.SinglePlayerHard)?.Score,
        race = leaderboard.Best(name, Leaderboard.ScoreMode.Multiplayer)?.Score,
    };

    private static string? ReadTuning(string mode, JsonElement json, out GameplayTuning? tuning)
    {
        tuning = null;
        if (json.ValueKind != JsonValueKind.Object || GameplaySettings.Fields.Any(f => !json.TryGetProperty(f.Key, out _)))
            return "Enter a value for every setting.";
        try { tuning = json.Deserialize<GameplayTuning>(WebJson); }
        catch (JsonException) { return "Settings must be valid numbers."; }
        return tuning == null ? "Missing settings." : GameplaySettings.Validate(mode, tuning);
    }

    private static string? ReadNpcs(JsonElement json, NpcTuning current, out NpcTuning? tuning)
    {
        tuning = null;
        if (json.ValueKind != JsonValueKind.Object) return "Expected NPC settings.";
        bool includesNames = json.TryGetProperty("names", out var namesValue);
        bool hasMin = json.TryGetProperty("minExtraPipes", out _), hasMax = json.TryGetProperty("maxExtraPipes", out _);
        if (hasMin != hasMax) return "Include both extra pipe limits.";
        if (json.EnumerateObject().Count() != GameplaySettings.NpcFields.Count - (includesNames ? 0 : 1) - (hasMin ? 0 : 2))
            return "Include each NPC setting exactly once.";
        foreach (var field in GameplaySettings.NpcFields)
        {
            if (field.Key == "names") continue;
            if (!hasMin && field.Key is ("minExtraPipes" or "maxExtraPipes")) continue;
            if (!json.TryGetProperty(field.Key, out var value))
                return $"Missing NPC setting: {field.Label}.";
            if (field.Toggle ? value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) :
                value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int n) || n < field.Min || n > field.Max)
                return $"Invalid value for {field.Label}.";
        }
        string names = current.Names;
        if (includesNames)
        {
            if (namesValue.ValueKind != JsonValueKind.String || namesValue.GetString() is not { Length: <= 4096 } text)
                return "Enter one bird name per line.";
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (lines.Length is < 1 or > 100 || lines.Any(line => line.Length > Accounts.MaxNameLength || line.Any(char.IsControl)))
                return $"Enter 1–100 bird names, up to {Accounts.MaxNameLength} characters each.";
            names = string.Join('\n', lines);
        }
        tuning = json.Deserialize<NpcTuning>(WebJson)! with { Names = names };
        if (!hasMin) tuning = tuning with { MinExtraPipes = current.MinExtraPipes, MaxExtraPipes = current.MaxExtraPipes };
        if (tuning.MinExtraPipes > tuning.MaxExtraPipes) return "Minimum extra pipes must not exceed maximum extra pipes.";
        if (tuning.MinScore > tuning.MaxScore) return "Minimum elimination score must not exceed maximum.";
        if (tuning.FastReaction > tuning.SlowReaction) return "Fastest reaction must not take more ticks than slowest.";
        return null;
    }

    private sealed record ChatPost(string? Name, string? Text);
    private sealed record ChatDeletePost(int? Id);
    private sealed record AuthPost(string? Name, string? Password);
    private sealed record SkinPost(string? Skin);
    private sealed record CustomizationPost(string? Item, string? Action, int? ExpectedPrice = null);
    private sealed record PriceEdit(int? Price, int? ExpectedPrice);
    private sealed record StoreOrderEdit(string[]? Expected, string[]? ItemIds);
    private sealed record RewardEdit(decimal? Expected, decimal? Value);
    private sealed record StoreEdit(Dictionary<string, PriceEdit?>? Prices, Dictionary<string, StoreOrderEdit?>? Orders,
        Dictionary<string, RewardEdit?>? Rewards = null, Dictionary<string, RewardEdit?>? Packs = null);
    private sealed record AdminPost(string? Name);
    private sealed record UserEdit(string? Name, bool GrantAdmin, BirdAccessory? Accessories, long? Xp = null, string? NewName = null, Customization.AdminEdit? Appearance = null, int? Rating = null, Dictionary<string, int?>? Scores = null, bool RevokeAdmin = false, long? Coins = null, long? ExpectedCoins = null);
    private sealed record RatingEdit(string? Name, double? Rating);
    private static readonly Dictionary<string, Leaderboard.ScoreMode> EditableBoards = new()
    {
        ["easy"] = Leaderboard.ScoreMode.SinglePlayerEasy,
        ["hard"] = Leaderboard.ScoreMode.SinglePlayerHard,
        ["race"] = Leaderboard.ScoreMode.Multiplayer,
    };
    private sealed record ScoreEdit(string? Name, int? Easy, int? Hard, int? Race);
    private sealed record BanPost(string? Name, bool Banned);
}
