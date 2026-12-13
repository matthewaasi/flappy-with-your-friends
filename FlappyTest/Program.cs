using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FlappyCore;
using FlappyServer;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

var failures = 0;
void Check(bool ok, string name)
{
    Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name);
    if (!ok) failures++;
}

if (args is ["--quick-play-npcs"])
{
    await QuickPlayNpcTests.Check(Check);
    return failures == 0 ? 0 : 1;
}
if (args is ["--lobby-coins"])
{
    await MultiplayerTimingTests.CheckMajorityStart(Check);
    return failures == 0 ? 0 : 1;
}
if (args is ["--store"])
{
    await CheckStore();
    return failures == 0 ? 0 : 1;
}

if (args is ["--replays"])
{
    var connection = Environment.GetEnvironmentVariable("FLAPPY_TEST_POSTGRES_REPLAYS")
        ?? throw new InvalidOperationException("Set FLAPPY_TEST_POSTGRES_REPLAYS to a disposable database.");
    await ReplayTests.Run(connection, Check);
    return failures == 0 ? 0 : 1;
}

if (Environment.GetEnvironmentVariable("FLAPPY_TEST_POSTGRES_MIGRATION") is { Length: > 0 } postgres)
    PostgresMigrationTests.Run(postgres, Check);

const string buildRevision = "ABCDEF1234567890ABCDEF1234567890ABCDEF12";
Check(Bootstrap.FormatBuildVersion("2.1.6+" + buildRevision) == "2.1.6-abcdef1" &&
    Bootstrap.FormatBuildVersion("2.1.6-3252dbc+" + buildRevision) == "2.1.6-abcdef1" &&
    Bootstrap.FormatBuildVersion("2.1.6-rc.1+ci." + buildRevision) == "2.1.6-rc.1-abcdef1",
    "a source build includes its actual revision once and preserves prerelease labels");
Check(Bootstrap.FormatBuildVersion("2.1.6-3252dbc") == "2.1.6-3252dbc" &&
    Bootstrap.FormatBuildVersion("2.1.6+build.123") == "2.1.6",
    "a build without a source revision keeps its configured display version");

// Drive the replica on the server timeline and inject ordered uplink jitter.
async Task AutoFlyAsync(WsClient client, JsonElement start, int flyMs, CancellationToken ct)
{
    var seed = start.GetProperty("seed").GetInt64();
    var roundId = start.GetProperty("roundId").GetInt32();
    var startAt = start.GetProperty("startAtMs").GetInt64();
    var replica = new GameSim(seed) { StartYOffset = start.GetProperty("startYOffset").GetInt32() };
    replica.BeginMultiplayerRound(seed);
    var jitterMs = new[] { 40, 145, 70, 160, 95, 50, 125 };
    var wire = new Queue<(long DeliverAt, Protocol.FlapMsg Message)>();
    long lastDelivery = 0;
    int seq = 0;
    while (Environment.TickCount64 < startAt + flyMs && !ct.IsCancellationRequested)
    {
        await Task.Delay(4, ct);
        long now = Environment.TickCount64;
        long target = (now - startAt + 200) * GameSim.TickRate / 1000;
        while (replica.Frame < target && replica.State != GameSim.Phase.Dead)
        {
            if (replica.State == GameSim.Phase.Playing)
            {
                var pipe = replica.Pipes.FirstOrDefault(p =>
                    p.X + GameSim.PipeWidth > GameSim.BirdX - GameSim.BirdRadius);
                double goal = pipe is null ? 300 : pipe.GapY + pipe.Gap / 2 + 15;
                if (replica.BirdY > goal && replica.BirdV > -100)
                {
                    replica.Flap();
                    lastDelivery = Math.Max(lastDelivery, now + jitterMs[seq % jitterMs.Length]);
                    wire.Enqueue((lastDelivery, new Protocol.FlapMsg { RoundId = roundId, Seq = ++seq, Frame = replica.Frame }));
                }
            }
            replica.Step();
        }
        while (wire.TryPeek(out var item) && item.DeliverAt <= now)
        {
            wire.Dequeue();
            await client.Send(item.Message);
        }
    }
}

// Use a private race for tests whose fixtures specify an exact set of human racers.
static async Task<Protocol.LobbySelection> JoinTestRace(string url, string host)
{
    using var http = new GameTestClient { BaseAddress = new Uri(url) };
    var rooms = await http.GetFromJsonAsync<JsonElement>("/api/lobbies");
    var room = rooms.GetProperty("lobbies").EnumerateArray().Single(l => l.GetProperty("host").GetString() == host);
    return new(Id: room.GetProperty("id").GetString(), Password: "test-race");
}

// Fly two sims with the same flap script; return whether they stayed
// bit-identical (course, score, state) for the whole run. This is exactly
// what MP relies on: the client's local sim â€” seeded from the seed that
// crossed the wire â€” must match the server's authoritative sim frame for
// frame, or the client dies on pipes it never saw.
static bool CoursesIdentical(long seedA, long seedB, int ticks)
{
    var a = new GameSim(seedA);
    var b = new GameSim(seedB);
    a.BeginMultiplayerRound(seedA);
    b.BeginMultiplayerRound(seedB);
    for (int i = 0; i < ticks; i++)
    {
        if (i % 8 == 0 && a.State == GameSim.Phase.Playing && a.BirdY > 280)
        {
            a.Flap(); b.Flap();
        }
        a.Step(); b.Step();
        if (a.State == GameSim.Phase.Dead && b.State == GameSim.Phase.Dead) break;
    }
    if (a.Pipes.Count != b.Pipes.Count) return false;
    for (int i = 0; i < a.Pipes.Count; i++)
    {
        var pa = a.Pipes[i]; var pb = b.Pipes[i];
        if (Math.Abs(pa.X - pb.X) > 1e-9 || Math.Abs(pa.GapY - pb.GapY) > 1e-9
            || Math.Abs(pa.Gap - pb.Gap) > 1e-9 || pa.Passed != pb.Passed) return false;
    }
    return a.Score == b.Score && a.Frame == b.Frame
        && (a.State == GameSim.Phase.Dead) == (b.State == GameSim.Phase.Dead);
}

// ============ 1. sim: determinism, ramp, countdown, spectate ============

// Gentle autopilot: flap when sinking below a target height so the bird
// survives a few seconds (may still die on a pipe â€” identical inputs make
// identical deaths, which the comparisons below account for).
{
    var a = new GameSim(999);
    var b = new GameSim(999);
    for (int i = 0; i < 240 * 5; i++)
    {
        if (i == 0 || (i % 8 == 0 && a.BirdY > 280)) { a.Flap(); b.Flap(); }
        a.Step(); b.Step();
    }
    bool same = a.Pipes.Count >= 1 && a.Pipes.Count == b.Pipes.Count
        && a.Frame == b.Frame && a.Score == b.Score
        && a.Pipes.Zip(b.Pipes).All(p =>
            Math.Abs(p.First.X - p.Second.X) < 1e-9
            && Math.Abs(p.First.GapY - p.Second.GapY) < 1e-9
            && Math.Abs(p.First.Gap - p.Second.Gap) < 1e-9);
    Check(same, "same seed -> identical course");

    var c = new GameSim(1000);
    for (int i = 0; i < 240 * 5; i++)
    {
        if (i == 0 || (i % 8 == 0 && c.BirdY > 280)) c.Flap();
        c.Step();
    }
    bool different = c.Pipes.Count != a.Pipes.Count
        || c.Pipes.Any(p => a.Pipes.Any(q => Math.Abs(q.GapY - p.GapY) > 1e-9))
        || c.Score != a.Score;
    Check(different, "different seed -> different course");
}

{
    // Min gap center shift: every consecutive pair of openings must move at
    // least the configured distance apart (measured center to center), and
    // together with MaxGapShift the course stays inside both bounds. Spectate
    // keeps the pipe history so consecutive pairs can be inspected.
    var minShifted = new GameSim(4242, GameplayTuning.Race with { MinGapShift = 60 }) { Spectate = true };
    minShifted.Flap();
    for (int i = 0; i < 240 * 20; i++) minShifted.Step();
    bool respectsMin = minShifted.Pipes.Count >= 3;
    for (int i = 1; i < minShifted.Pipes.Count && respectsMin; i++)
    {
        var prev = minShifted.Pipes[i - 1]; var pipe = minShifted.Pipes[i];
        double move = Math.Abs((pipe.GapY + pipe.Gap / 2) - (prev.GapY + prev.Gap / 2));
        if (move < 60 - 1e-9) respectsMin = false;
    }
    Check(respectsMin, "min gap center shift keeps consecutive openings at least that far apart");

    var fixedShift = new GameSim(17, GameplayTuning.Race with { MinGapShift = 90, MaxGapShift = 90 });
    var sample = typeof(GameSim).GetMethod("SampleGapY", BindingFlags.NonPublic | BindingFlags.Instance)!;
    double Gap(double lo, double hi) => (double)sample.Invoke(fixedShift, [lo, hi, (double?)100])!;
    Check(Gap(10, 190) is 10 or 190 && Gap(20, 190) == 190 && Gap(10, 175) == 10 && Gap(50, 150) is >= 50 and <= 150,
        "pipe sampler accepts exact left, right and paired endpoints and stays in bounds for an impossible shift");
    var bothShifted = new GameSim(777, GameplayTuning.Race with { MaxGapShift = 120, MinGapShift = 50 }) { Spectate = true };
    bothShifted.Flap();
    for (int i = 0; i < 240 * 20; i++) bothShifted.Step();
    bool respectsBoth = bothShifted.Pipes.Count >= 3;
    for (int i = 1; i < bothShifted.Pipes.Count && respectsBoth; i++)
    {
        var prev = bothShifted.Pipes[i - 1]; var pipe = bothShifted.Pipes[i];
        double move = Math.Abs((pipe.GapY + pipe.Gap / 2) - (prev.GapY + prev.Gap / 2));
        if (move < 50 - 1e-9 || move > 120 + 1e-9) respectsBoth = false;
    }
    Check(respectsBoth, "min and max gap center shifts hold together on the same course");
}

{
    var s = new GameSim(1);
    var spawned = typeof(GameSim).GetField("_spawned", BindingFlags.NonPublic | BindingFlags.Instance)!;
    spawned.SetValue(s, 20);
    Check(s.Level == 5 && Math.Abs(s.Speed - 210 * 1.4) < 1e-9 && Math.Abs(s.GapSize - 120) < 1e-9 && Math.Abs(s.Spacing - 370) < 1e-9,
        "difficulty ramp at level 5");
    spawned.SetValue(s, 100);
    Check(s.Level == 25 && Math.Abs(s.Speed - 210 * 1.8) < 1e-9 && Math.Abs(s.GapSize - 110) < 1e-9 && Math.Abs(s.Spacing - 330) < 1e-9,
        "difficulty ramp caps (speed 1.8x, gap 110, spacing 330)");
}

{
    var s = new GameSim(5);
    s.BeginMultiplayerRound(77);
    Check(s.State == GameSim.Phase.Countdown && Math.Abs(s.CountdownRemaining - 3.0) < 0.01,
        "multiplayer round starts with 3s countdown");
    for (int i = 0; i < 240 * 3 + 2; i++) s.Step();
    Check(s.State == GameSim.Phase.Playing, "countdown rolls into playing");
}

{
    var cases = new (string Name, double Left, double Edge, double Velocity, bool Lower, string? Surface)[]
    {
        ("empty upper corner", 12, -12, 0, false, null),
        ("head", 11, -9, 0, false, "upperPipe"),
        ("beak beyond the old square", 15.5, -1, 0, false, "upperPipe"),
        ("extra clearance at the visible beak tip", 17.25, -1, 0, false, null),
        ("empty corner beside the beak", 15.5, -4, 0, false, null),
        ("level bird clears the pipe", 6, -12.5, 0, false, null),
        ("nose-up bird hits the same pipe", 6, -12.5, -200, false, "upperPipe"),
        ("body", -8, 12, 0, true, "lowerPipe"),
        ("body just touching the pipe", -8, 13.05, 0, true, null),
        ("extra clearance at the visible belly", -8, 13.5, 0, true, null),
    };
    foreach (var (name, left, edge, velocity, lower, surface) in cases)
    {
        var tuning = GameplayTuning.Race with
        {
            Gravity = 0, FlapStrength = -velocity, StartY = 260 - velocity * GameSim.Dt, StartSpeed = GameSim.TickRate,
        };
        var sim = new GameSim(42, tuning);
        sim.Flap();
        ((List<GameSim.Pipe>)sim.Pipes).Add(new()
        {
            X = GameSim.BirdX + left + 1, GapY = 260 + edge - (lower ? 160 : 0), Gap = 160,
        });
        sim.Step();
        Check(sim.Impact?.Surface == surface && (surface is null || sim.Impact?.EdgeY == 260 + edge),
            $"pipe hitbox: {name}");
    }

    var scoring = new GameSim(42, GameplayTuning.Race with { Gravity = 0, FlapStrength = 0, StartSpeed = GameSim.TickRate });
    scoring.Flap();
    ((List<GameSim.Pipe>)scoring.Pipes).Add(new()
    {
        X = GameSim.BirdX - GameSim.PipeWidth - 13.25, GapY = 160, Gap = 200,
    });
    scoring.Step();
    Check(scoring.Score == 0, "the trailing pipe must leave the full hitbox before scoring");
    scoring.Step();
    Check(scoring.Score == 1, "the trailing pipe scores after clearing the hitbox");
}

{
    var s = new GameSim(9);
    s.Flap();
    for (int i = 0; i < 240 * 3 && s.State != GameSim.Phase.Dead; i++) s.Step();
    Check(s.State == GameSim.Phase.Dead, "bird dies without flapping");
    s.Spectate = true;
    double? deathX = s.DeathWorldX;
    double d0 = s.Distance;
    for (int i = 0; i < 240; i++) s.Step();
    Check(s.Distance > d0 && s.DeathWorldX == deathX && s.BirdAngle == 0,
        "spectate: course scrolls while the landed bird stays at its death X");

    var ceiling = new GameSim(77) { Spectate = true };
    for (int i = 0; i < 600 && ceiling.State != GameSim.Phase.Dead; i++)
    {
        if (i % 8 == 0) ceiling.Flap();
        ceiling.Step();
    }
    Check(ceiling.State == GameSim.Phase.Dead && ceiling.BirdAngle == -0.5,
        "the server records nose-up angle on ceiling collision");
    double impactY = ceiling.BirdY;
    double? impactX = ceiling.DeathWorldX;
    for (int i = 0; i < 30; i++) ceiling.Step();
    Check(ceiling.BirdY < impactY && ceiling.DeathWorldX == impactX,
        "the authoritative death pose moves vertically while its horizontal position stays fixed");
    for (int i = 0; i < 600; i++) ceiling.Step();
    Check(ceiling.BirdY == GameSim.WorldHeight - GameSim.GroundHeight - GameSim.BirdRadius
        && ceiling.BirdV == 0 && ceiling.BirdAngle == 0 && ceiling.DeathWorldX == impactX,
        "the authoritative dead bird lands with a level pose");
}

// ============ 1b. MP seed integrity: the seed crosses the wire as a JSON number ============
// Browsers parse JSON numbers as float64, so any seed above 2^53 loses its
// low bits in JSON.parse. The mulberry32 stream is seeded from the seed's
// low 32 bits, so a corrupted seed makes every client generate a DIFFERENT
// pipe course than the server's authoritative sim â€” the "I threaded the gap
// perfectly but still died in MP" defect. A 32-bit seed survives the round
// trip exactly and, since the sim only ever consumes 32 bits, loses nothing.
{
    long big = 5_238_914_721_383_456_789;            // what NextInt64 returns ~99.9% of the time
    long viaJson = (long)(double)big;                // what JSON.parse yields in the browser
    Check(viaJson != big, "a 64-bit seed does NOT survive JSON/float64 (the hazard)");
    Check(!CoursesIdentical(big, viaJson, 240 * 5),
        "a corrupted seed flies a different course than the server's");

    long low32 = unchecked((long)(uint)big);         // the low 32 bits â€” what the server must send
    Check(CoursesIdentical(big, low32, 240 * 5),
        "masking a seed to 32 bits loses nothing â€” identical course");
}

// ============ 2. soundtrack assets ============

{
    bool WavOk(byte[] wav) => wav.Length > 44 && wav[0] == 'R' && wav[1] == 'I' && wav[2] == 'F' && wav[3] == 'F'
        && wav[8] == 'W' && wav[9] == 'A' && wav[10] == 'V' && wav[11] == 'E';

    Check(WavOk(Soundtrack.BuildLoopWav()), "menu wav header");
    Check(WavOk(Soundtrack.BuildWaitingWav()), "waiting wav header");
    Check(WavOk(Soundtrack.BuildSadWav()), "sad wav header");
    Check(WavOk(Soundtrack.BuildFlapWav()), "quack wav header");

    var (wav, bars) = Soundtrack.BuildGameplayWav(22050, 140);
    Check(WavOk(wav) && bars.Length == 9 && Math.Abs(bars[8] - 8 * 4 * 60.0 / 140) < 0.01,
        "gameplay wav + 8 bars at 140 bpm");

    var (hot, hotBars) = Soundtrack.BuildGameplayWav(22050, 250);
    Check(WavOk(hot) && hotBars.Length == 9 && hotBars[8] < bars[8], "250 bpm variant is shorter");

    var baked = Soundtrack.BakeSeamlessLoop(wav);
    Check(WavOk(baked) && Soundtrack.ParsePcm(baked).Length == Soundtrack.ParsePcm(wav).Length,
        "seamless-loop bake preserves length");
}

// ============ 2b. music phase manifest (folder scan + BPM ramp) ============

{
    var dir = Path.Combine(Path.GetTempPath(), $"flappy-music-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    void Fake(string name) => File.WriteAllBytes(Path.Combine(dir, name), new byte[64]);
    Fake("Phase_1_Entry.wav"); Fake("Phase_1_Loop.wav");
    Fake("Phase_2_Entry.wav"); Fake("Phase_2_Loop.wav");
    Fake("Phase_4_Entry.wav");   // no matching loop -> incomplete, must be skipped
    Fake("gameplay_199.wav");    // legacy name -> ignored

    var m = MusicPhases.Build(dir);
    Check(m.Phases.Count == 2
        && m.Phases[0].Number == 1 && m.Phases[0].Entry == "Phase_1_Entry"
        && m.Phases[0].Loop == "Phase_1_Loop"
        && m.Phases[0].StartBpm == 116 && m.Phases[0].ArrivalBpm == 128
        && m.Phases[1].StartBpm == 128 && m.Phases[1].ArrivalBpm == 140,
        "manifest scans folder, pairs entry+loop, chains arrival->start BPM");

    Environment.SetEnvironmentVariable("FWYF_MUSIC_START_BPM", "100");
    Environment.SetEnvironmentVariable("FWYF_MUSIC_BPM_STEP", "10");
    var m2 = MusicPhases.Build(dir);
    Check(m2.Phases[0].StartBpm == 100 && m2.Phases[0].ArrivalBpm == 110,
        "music BPM ramp is configurable via environment");
    Environment.SetEnvironmentVariable("FWYF_MUSIC_START_BPM", null);
    Environment.SetEnvironmentVariable("FWYF_MUSIC_BPM_STEP", null);

    var m3 = MusicPhases.Build(Path.Combine(Path.GetTempPath(), $"flappy-music-missing-{Guid.NewGuid():N}"));
    Check(m3.Phases.Count == 0, "missing audio folder yields an empty phase list");
    Directory.Delete(dir, true);
}

// ============ 3. live WebSocket lobby (two clients) ============

{
    var lbPath = Path.Combine(Path.GetTempPath(), $"flappy-lb-test-{Guid.NewGuid():N}.json");
    var chatPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-test-{Guid.NewGuid():N}.json");
    var accountsPath = Path.Combine(Path.GetTempPath(), $"flappy-acc-test-{Guid.NewGuid():N}.json");
    var flapsPath = Path.Combine(Path.GetTempPath(), $"flappy-flaps-test-{Guid.NewGuid():N}.json");
    var accounts = new Accounts(new TestSnapshot(accountsPath));
    var app = Bootstrap.Create(url: "http://127.0.0.1:0", leaderboard: new Leaderboard(new TestSnapshot(lbPath)), chat: new Chat(new TestSnapshot(chatPath)), accounts: accounts, stats: new Stats(new TestSnapshot(flapsPath)));
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    var wsUrl = new Uri(url.Replace("http", "ws") + "/ws");

    using (var staleHttp = new HttpClient { BaseAddress = new Uri(url) })
    {
        var current = await GameTestClient.ReadBuild(wsUrl);
        Check((await staleHttp.PostAsJsonAsync("/api/chat", new { text = "unstamped" })).StatusCode == HttpStatusCode.Conflict,
            "unstamped clients cannot submit chat");
        staleHttp.DefaultRequestHeaders.Add(ClientBuild.Header, "previous-build");
        foreach (var path in new[] { "/api/settings/me", "/api/chat/stream", "/api/admin/users" })
        {
            using var rejected = await staleHttp.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
            Check(rejected.StatusCode == HttpStatusCode.Conflict && rejected.Headers.Contains("X-Flappy-Update"),
                $"a stale tab receives the update signal for {path}");
        }
        var metadata = await staleHttp.GetAsync("/api/version");
        Check(metadata.IsSuccessStatusCode && metadata.Headers.CacheControl?.NoStore == true,
            "a stale tab can discover the current build without using a cached response");
        staleHttp.DefaultRequestHeaders.Remove(ClientBuild.Header);
        Check((await staleHttp.GetAsync("/api/stats?build=" + current)).IsSuccessStatusCode,
            "a current browser can use its build in a stream URL");
        using var staleSocket = new ClientWebSocket();
        await staleSocket.ConnectAsync(new Uri(wsUrl + "?build=previous-build"), CancellationToken.None);
        var bytes = new byte[2048];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var notice = await staleSocket.ReceiveAsync(new ArraySegment<byte>(bytes), deadline.Token);
        Check(Encoding.UTF8.GetString(bytes, 0, notice.Count).Contains("hard refresh"),
            "an old socket gets recovery instructions before sending a join");
    }

    // Users-only leaderboard: everyone whose scores should land on the board
    // signs up first â€” the session cookie rides the WebSocket handshake for
    // runs. Returns the fresh cookie string ("name=value").
    async Task<string> SignUpCookie(string name)
    {
        var cookies = new CookieContainer();
        using var client = new GameTestClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = new Uri(url) };
        var up = await client.PostAsync("/api/auth/signup",
            new StringContent($$"""{"name":"{{name}}","password":"pw12345-test-passphrase"}""", Encoding.UTF8, "application/json"));
        if (!up.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"signup failed: {name} ({(int)up.StatusCode}): {await up.Content.ReadAsStringAsync()}");
        return cookies.GetCookies(new Uri(url)).Single(c => c.Name == Accounts.CookieName).ToString();
    }
    var annCookie = await SignUpCookie("Ann");
    var bobCookie = await SignUpCookie("Bob");

    var a = new WsClient(); var b = new WsClient();
    await a.Connect(wsUrl, annCookie); await b.Connect(wsUrl, bobCookie);

    await a.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = new(Mode: Protocol.Race, Password: "test-race"), Name = "Ann" });
    var aId = (await a.RecvType("joined")).GetProperty("playerId").GetInt32();
    var annRace = await JoinTestRace(url, "Ann");
    await b.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = annRace, Name = "Bob" });
    var bId = (await b.RecvType("joined")).GetProperty("playerId").GetInt32();
    Check(aId != bId, "joined clients get stable distinct IDs");
    var lobby0 = await a.RecvType("lobby");
    Check(lobby0.GetProperty("players").EnumerateArray().All(p => p.TryGetProperty("wins", out _)),
        "lobby rosters carry every player's all-time win count");

    await a.Send(new Protocol.ReadyMsg { Ready = true });
    await b.Send(new Protocol.ReadyMsg { Ready = true });
    var ra = await a.RecvType("roundStart");
    var rb = await b.RecvType("roundStart");
    Check(ra.GetProperty("seed").GetInt64() == rb.GetProperty("seed").GetInt64(), "both clients get the same round seed");
    Check(ra.TryGetProperty("startYOffset", out _) && rb.TryGetProperty("startYOffset", out _),
        "roundStart carries the server-chosen start offset");

    // Regression: "dies in MP despite perfect flying". The wire seed must
    // survive the browser's JSON.parse bit-for-bit â€” JS numbers are float64,
    // exact only up to 2^53. A corrupted seed makes the client's sim diverge
    // from the server's authoritative sim, so a perfectly flown round ends
    // dead on a pipe the client never saw.
    long wireSeed = ra.GetProperty("seed").GetInt64();
    Check((long)(double)wireSeed == wireSeed,
        "round seed survives the browser's JSON.parse exactly");
    Check(CoursesIdentical(wireSeed, (long)(double)wireSeed, 240 * 8),
        "the client's post-JSON-parse seed flies the identical course");

    // A late joiner mid-round must NOT block the round from ending â€” this
    // used to hang everyone on the "round over" screen forever.
    var c = new WsClient();
    await c.Connect(wsUrl);
    await c.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = annRace, Name = "Late" });
    await c.RecvType("joined");

    var state = await b.RecvType("roundState");
    var birds = state.GetProperty("players").EnumerateArray().ToList();
    Check(birds.Select(p => p.GetProperty("playerId").GetInt32()).ToHashSet().SetEquals(new[] { aId, bId })
        && state.GetProperty("course").GetProperty("distance").GetDouble() == 0
        && state.GetProperty("frame").GetInt32() == 0,
        "a complete checkpoint contains both players and one course at a common tick");
    Check(ra.GetProperty("startAtMs").GetInt64() == rb.GetProperty("startAtMs").GetInt64(),
        "all players receive the same server-clock start");

    // Ann flies through real WebSockets with asymmetric, variable uplink delay.
    using var flyCts = new CancellationTokenSource();
    var flying = AutoFlyAsync(a, ra, 9000, flyCts.Token);
    var sound = await b.RecvType("flapSound");
    Check(sound.GetProperty("roundId").GetInt32() == ra.GetProperty("roundId").GetInt32(),
        "the server relays sound for an applied flap");
    var res = await a.RecvType("roundResult", 40000);
    flyCts.Cancel();
    try { await flying; } catch { }
    var standings = res.GetProperty("standings").EnumerateArray().ToList();
    Check(standings.Count == 2
        && standings[0].GetProperty("name").GetString() == "Ann"
        && standings[0].GetProperty("score").GetInt32() > 0
        && standings[1].GetProperty("name").GetString() == "Bob"
        && standings[1].GetProperty("score").GetInt32() == 0,
        "server-authoritative round: Ann's flown score outranks Bob's crash, despite a mid-round joiner");
    Check(standings[0].TryGetProperty("flaps", out var annFlaps) && annFlaps.GetInt32() > 0
        && standings[1].GetProperty("flaps").GetInt32() == 0,
        "standings carry each player's flaps for the round (the death screen's report)");

    // Check that Race results still reach the HTTP boards independently of solo.
    using (var http = new GameTestClient { BaseAddress = new Uri(url) })
    {
        using var lbDoc = JsonDocument.Parse(await http.GetStringAsync("/api/leaderboard"));
        var entries = lbDoc.RootElement.GetProperty("entries").EnumerateArray().ToList();
        Check(entries.Any(e => e.GetProperty("name").GetString() == "Ann" && e.GetProperty("score").GetInt32() >= 1)
            && entries[0].GetProperty("score").GetInt32() >= entries[^1].GetProperty("score").GetInt32(),
            "all-time leaderboard returns server-confirmed Race scores, best first");
        using var soloDoc = JsonDocument.Parse(await http.GetStringAsync("/api/leaderboard?category=single-player"));
        using var raceDoc = JsonDocument.Parse(await http.GetStringAsync("/api/leaderboard?category=multiplayer"));
        var race = raceDoc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("name").GetString());
        Check(soloDoc.RootElement.GetProperty("entries").GetArrayLength() == 0
            && race.SequenceEqual(new[] { "Ann", "Bob" }),
            "Race scores appear only in the appropriate mode board");
        using var unknown = await http.GetAsync("/api/leaderboard?category=unknown");
        Check(unknown.StatusCode == HttpStatusCode.BadRequest, "unknown leaderboard categories are rejected");

        // Live server stats (the main-menu plates): flaps flown over real
        // WebSockets land on the all-time counter, and the online counter
        // sees the clients attached right now.
        var statsDoc = JsonDocument.Parse(await http.GetStringAsync("/api/stats")).RootElement;
        Check(statsDoc.GetProperty("flaps").GetInt64() > 0,
            "flaps flown over WebSockets land on the all-time counter");
        Check(statsDoc.GetProperty("players").GetInt32() >= 1,
            "the online counter sees attached clients");

        // A tab whose SSE died still counts: the menu's /api/stats poll is a
        // presence signal on its own, no stream or socket required.
        using (var pol = new GameTestClient { BaseAddress = new Uri(url) })
        {
            await pol.GetStringAsync("/api/stats");
            var pollDoc = JsonDocument.Parse(await pol.GetStringAsync("/api/stats")).RootElement;
            Check(pollDoc.GetProperty("players").GetInt32() >= 1,
                "a stats poll counts as presence even with no streams or sockets");
        }

        // Player profiles (the clickable names): the round above credited Ann
        // with flaps, a round, the win and her pipes.
        using var profDoc = JsonDocument.Parse(await http.GetStringAsync("/api/profile?name=Ann"));
        var prof = profDoc.RootElement;
        Check(prof.GetProperty("name").GetString() == "Ann"
            && prof.GetProperty("flaps").GetInt64() > 0
            && prof.GetProperty("rounds").GetInt32() >= 1
            && prof.GetProperty("wins").GetInt32() >= 1
            && prof.GetProperty("pipes").GetInt64() > 0,
            "the profile reports the MP round's flaps, rounds, win and pipes");
        Check((await http.GetAsync("/api/profile?name=GhostNobody")).StatusCode == HttpStatusCode.NotFound,
            "an unknown name 404s the profile");

        var man = await http.GetStringAsync("/api/music");
        using var manDoc = JsonDocument.Parse(man);
        Check(manDoc.RootElement.TryGetProperty("phases", out _),
            "GET /api/music serves the gameplay phase manifest");

        // Global chat is signed-in only: a guest's post is rejected outright,
        // and the rejected message never reaches the history endpoint. Reading
        // the transcript stays open to everyone.
        var guestChat = await http.PostAsync("/api/chat",
            new StringContent("""{"name":"Ann","text":"hello world"}""", Encoding.UTF8, "application/json"));
        Check(guestChat.StatusCode == HttpStatusCode.Unauthorized, "guest chat posts are rejected (signed-in only)");

        var chatGet = await http.GetAsync("/api/chat");
        Check(chatGet.IsSuccessStatusCode, "guests can still read the chat transcript");
        using var chatDoc = JsonDocument.Parse(await chatGet.Content.ReadAsStringAsync());
        var msgs = chatDoc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Check(!msgs.Any(m => m.GetProperty("text").GetString() == "hello world"),
            "a guest's rejected message never lands in the transcript");
    }

    // ---- accounts over HTTP: signup, me, duplicate, wrong password,
    //      name override on chat, logout ----
    using (var auth = new GameTestClient { BaseAddress = new Uri(url) })
    {
        var me0 = await auth.GetAsync("/api/auth/me");
        Check(me0.StatusCode == HttpStatusCode.Unauthorized, "guest has no session");

        var up = await auth.PostAsync("/api/auth/signup",
            new StringContent("""{"name":"Flappy","password":"hunter2-test-passphrase"}""", Encoding.UTF8, "application/json"));
        Check(up.IsSuccessStatusCode, "signup succeeds");

        var me1 = await auth.GetStringAsync("/api/auth/me");
        using var meDoc = JsonDocument.Parse(me1);
        Check(meDoc.RootElement.GetProperty("name").GetString() == "Flappy", "me returns the account name after signup");

        var dup = await auth.PostAsync("/api/auth/signup",
            new StringContent("""{"name":"flappy","password":"x"}""", Encoding.UTF8, "application/json"));
        Check(!dup.IsSuccessStatusCode, "signup rejects a duplicate username (case-insensitive)");

        var profaneSignup = await auth.PostAsJsonAsync("/api/auth/signup",
            new { name = "Flappy_FuCk42", password = "good-password" });
        Check(profaneSignup.StatusCode == HttpStatusCode.BadRequest
            && (await profaneSignup.Content.ReadAsStringAsync()).Contains("username without profanity"),
            "registration rejects profanity in a decorated username");

        var bad = await auth.PostAsync("/api/auth/login",
            new StringContent("""{"name":"Flappy","password":"wrong"}""", Encoding.UTF8, "application/json"));
        Check(bad.StatusCode == HttpStatusCode.Unauthorized, "login rejects a wrong password");

        // Signed-in chat: posts land under the ACCOUNT name (never the posted
        // one) with the server-stamped level; blank messages are still
        // rejected; guest posts (from the block above) never reached history.
        var cp = await auth.PostAsync("/api/chat",
            new StringContent("""{"name":"Impostor","text":"really me"}""", Encoding.UTF8, "application/json"));
        Check(cp.IsSuccessStatusCode, "chat post accepted while signed in");
        var cpBlank = await auth.PostAsync("/api/chat",
            new StringContent("""{"name":"Flappy","text":"   "}""", Encoding.UTF8, "application/json"));
        Check(!cpBlank.IsSuccessStatusCode, "chat rejects a blank message");
        var filtered = await auth.PostAsJsonAsync("/api/chat", new { text = "Damn, that was SH1T! Class act." });
        using var filteredDoc = JsonDocument.Parse(await filtered.Content.ReadAsStringAsync());
        const string censored = "****, that was ****! Class act.";
        Check(filtered.IsSuccessStatusCode && filteredDoc.RootElement.GetProperty("text").GetString() == censored,
            "chat censors profanity and preserves nearby punctuation and ordinary words");
        var chatAll = await auth.GetStringAsync("/api/chat");
        using var chatAllDoc = JsonDocument.Parse(chatAll);
        var all = chatAllDoc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Check(all.Any(m => m.GetProperty("text").GetString() == censored),
            "chat history returns the censored message");
        Check(all.Any(m => m.GetProperty("name").GetString() == "Flappy" && m.GetProperty("text").GetString() == "really me")
            && !all.Any(m => m.GetProperty("name").GetString() == "Impostor"),
            "signed-in chat overrides the posted name with the account name");
        Check(all.Any(m => m.GetProperty("name").GetString() == "Flappy"
            && m.TryGetProperty("level", out var lv) && lv.GetInt32() == 0),
            "signed-in chat stamps the account level server-side");
        // Chat shows the CURRENT level, not the one cached at post time:
        // a level-up after posting must not leave the old stamp behind.
        // (Score 500 earns 500 + 500Â²/20 = 13000 XP â€” far past level 1's 100.)
        accounts.AwardXp("Flappy", 500);
        var chatAfter = await auth.GetStringAsync("/api/chat");
        using var chatAfterDoc = JsonDocument.Parse(chatAfter);
        var flappyLevel = chatAfterDoc.RootElement.GetProperty("messages").EnumerateArray()
            .First(m => m.GetProperty("name").GetString() == "Flappy"
                     && m.GetProperty("text").GetString() == "really me")
            .GetProperty("level").GetInt32();
        Check(flappyLevel > 0, "chat resolves the account's current level, not the post-time stamp");
        Check(!all.Any(m => m.GetProperty("name").GetString() == "Ann"),
            "guest chat never reaches the transcript");

        // The live chat stream must push the same camelCase shape as GET
        // /api/chat â€” a PascalCase frame makes the client read undefined
        // fields and repaint the whole transcript as empty rows. Posting to
        // chat is signed-in only, so the stream test posts through this
        // client's session.
        var ssePost = await auth.PostAsync("/api/chat",
            new StringContent("""{"name":"whoever","text":"stream me"}""", Encoding.UTF8, "application/json"));
        Check(ssePost.IsSuccessStatusCode, "SSE test: post accepted");
        using var sse = await auth.GetAsync("/api/chat/stream", HttpCompletionOption.ResponseHeadersRead);
        Check(sse.StatusCode == HttpStatusCode.OK, "GET /api/chat/stream opens");
        Check(sse.Content.Headers.ContentType?.MediaType == "text/event-stream",
            "chat stream declares text/event-stream (browsers refuse other MIME types)");
        await using var sseStream = await sse.Content.ReadAsStreamAsync();
        using var sseReader = new StreamReader(sseStream);
        using var sseCts = new CancellationTokenSource(8000);
        string? frame = null;
        while (frame is null)
        {
            var line = await sseReader.ReadLineAsync(sseCts.Token);
            if (line is null) break;
            if (line.StartsWith("data: ")) frame = line["data: ".Length..];
        }
        Check(frame is not null, "chat stream pushes a data frame");
        using var sseDoc = JsonDocument.Parse(frame ?? "{}");
        var sseMsgs = sseDoc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Check(sseMsgs.Any(m => m.TryGetProperty("name", out _)
                && m.GetProperty("name").GetString() == "Flappy"
                && m.GetProperty("text").GetString() == "stream me"
                && m.TryGetProperty("whenUtc", out _)),
            "SSE push carries messages with camelCase name/whenUtc fields");
        Check(!sseMsgs.Any(m => m.TryGetProperty("Name", out _)),
            "SSE push does not emit PascalCase fields");

        var outp = await auth.PostAsync("/api/auth/logout",
            new StringContent("", Encoding.UTF8, "application/json"));
        Check(outp.IsSuccessStatusCode, "logout succeeds");
        var me2 = await auth.GetAsync("/api/auth/me");
        Check(me2.StatusCode == HttpStatusCode.Unauthorized, "me is guest again after logout");
    }

    // ---- round teardown edge: every in-round player leaves and only a
    //      mid-round joiner remains. The round must still close â€” a stuck
    //      _roundActive would block every future round forever.
    a.Dispose(); b.Dispose(); c.Dispose();
    var d = new WsClient(); var e = new WsClient();
    using var departingPeer = new WsClient();
    await d.Connect(wsUrl); await e.Connect(wsUrl);
    await d.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = new(Mode: Protocol.Race, Password: "test-race"), Name = "Dana" });
    await d.RecvType("joined");
    await d.Send(new Protocol.ReadyMsg { Ready = true });
    await departingPeer.Connect(wsUrl);
    var danaRace = await JoinTestRace(url, "Dana");
    await departingPeer.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = danaRace, Name = "Departing" });
    await departingPeer.RecvType("joined");
    await departingPeer.Send(new Protocol.ReadyMsg { Ready = true });
    var interrupted = await d.RecvType("roundStart");
    await e.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = danaRace, Name = "Eli" });
    await e.RecvType("joined");
    d.Dispose();
    departingPeer.Dispose();
    var canceled = await e.RecvType("roundCanceled");
    Check(canceled.GetProperty("roundId").GetInt32() == interrupted.GetProperty("roundId").GetInt32(),
        "a spectator is notified when the last racer leaves");
    await e.Send(new Protocol.ReadyMsg { Ready = true });
    using var replacement = new WsClient();
    await replacement.Connect(wsUrl);
    await replacement.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = danaRace, Name = "Replacement" });
    await replacement.RecvType("joined");
    await replacement.Send(new Protocol.ReadyMsg { Ready = true });
    var rd2 = await e.RecvType("roundStart", 15000);
    Check(rd2.TryGetProperty("seed", out _),
        "a new round starts after every in-round player left a late joiner behind");
    e.Dispose();
    replacement.Dispose();

    await app.StopAsync();
    File.Delete(lbPath);
    File.Delete(chatPath);
    File.Delete(accountsPath);
    File.Delete(flapsPath);
}

// ============ 3b. MP rounds credit XP to signed-in accounts ============
// The session cookie rides the WebSocket handshake (Bootstrap /ws), so a
// signed-in browser earns XP/levels for multiplayer runs just like SP runs.

{
    var lbPath = Path.Combine(Path.GetTempPath(), $"flappy-lb-mpxp-{Guid.NewGuid():N}.json");
    var chatPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-mpxp-{Guid.NewGuid():N}.json");
    var accountsPath = Path.Combine(Path.GetTempPath(), $"flappy-acc-mpxp-{Guid.NewGuid():N}.json");
    var app = Bootstrap.Create(url: "http://127.0.0.1:0", leaderboard: new Leaderboard(new TestSnapshot(lbPath)), chat: new Chat(new TestSnapshot(chatPath)), accounts: new Accounts(new TestSnapshot(accountsPath)));
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    var wsUrl = new Uri(url.Replace("http", "ws") + "/ws");

    var cookies = new CookieContainer();
    using var http = new GameTestClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = new Uri(url) };
    var up = await http.PostAsync("/api/auth/signup",
        new StringContent("""{"name":"MpAce","password":"hunter2-test-passphrase"}""", Encoding.UTF8, "application/json"));
    Check(up.IsSuccessStatusCode, "MP XP test: signup succeeds");
    var cookie = cookies.GetCookies(new Uri(url)).Single(c => c.Name == Accounts.CookieName).ToString();

    var a = new WsClient();
    await a.Connect(wsUrl, cookie);
    // The join message claims a guest name; the handshake cookie must win.
    await a.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = new(Mode: Protocol.Race, Password: "test-race"), Name = "Impostor" });
    await a.RecvType("joined");
    await a.Send(new Protocol.ReadyMsg { Ready = true });
    using var wing = new WsClient();
    await wing.Connect(wsUrl);
    var mpaceRace = await JoinTestRace(url, "MpAce");
    await wing.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = mpaceRace, Name = "MpAce" });
    await wing.RecvType("joined");
    await wing.Send(new Protocol.ReadyMsg { Ready = true });
    var ra = await a.RecvType("roundStart");
    // The client never reports a score â€” its autopilot only sends flaps, and
    // the server's own sim decides how far MpAce gets.
    using var flyCts = new CancellationTokenSource();
    var flying = AutoFlyAsync(a, ra, 6000, flyCts.Token);
    var res = await a.RecvType("roundResult", 30000);
    flyCts.Cancel();
    try { await flying; } catch { }
    var standings = res.GetProperty("standings").EnumerateArray().ToList();
    Check(standings.Count == 2 && standings[0].GetProperty("name").GetString() == "MpAce"
        && standings[0].GetProperty("score").GetInt32() > 0,
        "signed-in WS client joins under the account name, not the claimed one");

    var me = JsonDocument.Parse(await http.GetStringAsync("/api/auth/me")).RootElement;
    var mpScore = standings[0].GetProperty("score").GetInt32();
    var privateMultiplier = StoreRewards.Fields.Single(field => field.Key == "privateXp").DefaultValue;
    var expectedXp = (long)decimal.Floor(Accounts.XpForRun(mpScore) * privateMultiplier);
    Check(me.GetProperty("xp").GetInt64() == expectedXp, "MP round credits the signed-in account the configured private-lobby XP");
    var playerProfile = await http.GetFromJsonAsync<JsonElement>("/api/profile?name=MpAce");
    Check(playerProfile.GetProperty("rounds").GetInt32() == 1 && standings[1].GetProperty("wins").GetInt32() == 0,
        "a guest using the account display name has independent wins and cannot credit the account's rounds");
    var guestResult = await wing.RecvType("roundResult");
    var mpCoins = res.TryGetProperty("coinsGained", out var paidCoins) ? paidCoins.GetInt64() : 0;
    Check((mpCoins > 0) == (mpScore > 10)
        && mpCoins == me.GetProperty("wallet").GetProperty("coins").GetInt64()
        && !guestResult.TryGetProperty("coinsGained", out _), "MP reports the paid coin award only to its recipient");
    Check(standings[0].TryGetProperty("level", out _), "MP standings carry account levels");
    // First scoring round on a fresh board: the account's score beats its
    // (nonexistent) all-time best, so the standings badge a personal best.
    // The guest who scored nothing never gets the badge.
    Check(standings[0].GetProperty("newBest").GetBoolean(),
        "a signed-in account's first scoring round flags newBest in the standings");
    Check(!standings[1].GetProperty("newBest").GetBoolean(),
        "a guest with no score is not flagged newBest");

    a.Dispose();
    wing.Dispose();
    await app.StopAsync();
    File.Delete(lbPath);
    File.Delete(chatPath);
    File.Delete(accountsPath);
}

// ============ 3c. spectator slot: watch without playing, join next game ============
// Spectators never ready up and never block a round from starting; mid-round
// joiners land in the spectator slot with a catch-up frame; "join next game"
// (ready with spectate:false) puts them in the following round's standings.

{
    var lbPath = Path.Combine(Path.GetTempPath(), $"flappy-lb-spec-{Guid.NewGuid():N}.json");
    var chatPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-spec-{Guid.NewGuid():N}.json");
    var accountsPath = Path.Combine(Path.GetTempPath(), $"flappy-acc-spec-{Guid.NewGuid():N}.json");
    var app = Bootstrap.Create(url: "http://127.0.0.1:0", leaderboard: new Leaderboard(new TestSnapshot(lbPath)), chat: new Chat(new TestSnapshot(chatPath)), accounts: new Accounts(new TestSnapshot(accountsPath)));
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    var wsUrl = new Uri(url.Replace("http", "ws") + "/ws");

    var spec = new WsClient();
    await spec.Connect(wsUrl);
    await spec.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = new(Mode: Protocol.Race, Password: "test-race"), Name = "Spec" });
    await spec.RecvType("joined");

    var pilot = new WsClient();
    await pilot.Connect(wsUrl);
    var specRace = await JoinTestRace(url, "Spec");
    await pilot.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = specRace, Name = "Pilot" });
    await pilot.RecvType("joined");

    // Spec opts into the spectator slot (the waiting room's "Spectate"
    // button: ready:false + spectate:true). Pilot then readies â€” the round
    // must start even though Spec never readies up, and Spec must receive
    // the round's seed (frame 0) so their replica course scrolls in sync.
    await spec.Send(new Protocol.ReadyMsg { Ready = false, Spectate = true });
    await pilot.Send(new Protocol.ReadyMsg { Ready = true });
    using var wing = new WsClient();
    await wing.Connect(wsUrl);
    await wing.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = specRace, Name = "Wing" });
    await wing.RecvType("joined");
    await wing.Send(new Protocol.ReadyMsg { Ready = true });
    var rs1 = await pilot.RecvType("roundStart", 15000);
    Check(rs1.TryGetProperty("seed", out _), "round starts while a spectator never readies up");
    var rs1s = await spec.RecvType("roundStart", 15000);
    Check(rs1s.GetProperty("seed").GetInt64() == rs1.GetProperty("seed").GetInt64()
        && rs1s.GetProperty("startAtMs").GetInt64() == rs1.GetProperty("startAtMs").GetInt64()
        && rs1s.GetProperty("spectating").GetBoolean(),
        "spectator receives the shared round start");

    // Mid-round joiner: spectator slot + a catch-up frame into the live course.
    await Task.Delay(900);
    var joiner = new WsClient();
    await joiner.Connect(wsUrl);
    await joiner.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = specRace, Name = "Late2" });
    await joiner.RecvType("joined");
    var lobbyJ = await joiner.RecvType("lobby", 5000);
    var lateMe = lobbyJ.GetProperty("players").EnumerateArray()
        .Single(p => p.GetProperty("name").GetString() == "Late2");
    Check(lateMe.GetProperty("spectator").GetBoolean(), "mid-round joiner lands in the spectator slot");
    var rsJ = await joiner.RecvType("roundStart", 15000);
    var catchUp = await joiner.RecvType("roundState");
    Check(catchUp.GetProperty("roundId").GetInt32() == rsJ.GetProperty("roundId").GetInt32()
        && catchUp.GetProperty("frame").GetInt32() > 0, "mid-round joiner gets a live course checkpoint");

    // Round 1 ends (nobody flies: the birds drop). Spec gets the results but
    // is NOT in the standings â€” they never took part.
    await pilot.RecvType("roundResult", 30000);
    var res1s = await spec.RecvType("roundResult", 30000);
    var names1 = res1s.GetProperty("standings").EnumerateArray()
        .Select(m => m.GetProperty("name").GetString()).ToList();
    Check(names1.OrderBy(name => name).SequenceEqual(new[] { "Pilot", "Wing" }),
        "spectator is absent from the round they only watched");

    // "Join next game": Spec readies out of the spectator slot; the next
    // round includes them in its standings.
    await pilot.Send(new Protocol.ReadyMsg { Ready = true });
    await pilot.RecvType("lobby", predicate: m => m.GetProperty("players").EnumerateArray()
        .Any(p => p.GetProperty("name").GetString() == "Pilot" && p.GetProperty("ready").GetBoolean()));
    await spec.Send(new Protocol.ReadyMsg { Ready = true, Spectate = false });
    await wing.Send(new Protocol.ReadyMsg { Ready = true });
    var rs2 = await spec.RecvType("roundStart", 20000);
    Check(rs2.TryGetProperty("seed", out _), "join-next puts the spectator in the next round");
    var res2 = await spec.RecvType("roundResult", 30000);
    var names2 = res2.GetProperty("standings").EnumerateArray()
        .Select(m => m.GetProperty("name").GetString()).ToList();
    Check(names2.Contains("Spec") && names2.Contains("Pilot"),
        "join-next player counts in the following round's standings");

    spec.Dispose(); pilot.Dispose(); joiner.Dispose(); wing.Dispose();
    await app.StopAsync();
    File.Delete(lbPath);
    File.Delete(chatPath);
    File.Delete(accountsPath);
}

// ============ 3c2. admin override: force-start rounds + the admin menu ============
// Explicitly promoted accounts are admins. An admin can start a round at any
// time â€” an empty lobby or before everyone is ready â€” via the red Force
// Start button. The server re-checks adminship from the session account, so
// a non-admin's adminStart is a no-op (the button is presentation, not the
// gate). The Admin menu endpoints are admins-only too.

{
    var lbPath = Path.Combine(Path.GetTempPath(), $"flappy-lb-admin-{Guid.NewGuid():N}.json");
    var chatPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-admin-{Guid.NewGuid():N}.json");
    var accountsPath = Path.Combine(Path.GetTempPath(), $"flappy-acc-admin-{Guid.NewGuid():N}.json");
    var recordsPath = Path.Combine(Path.GetTempPath(), $"flappy-records-admin-{Guid.NewGuid():N}.json");
    var flapsPath = Path.Combine(Path.GetTempPath(), $"flappy-flaps-admin-{Guid.NewGuid():N}.json");
    var accounts = new Accounts(new TestSnapshot(accountsPath));
    var app = Bootstrap.Create(url: "http://127.0.0.1:0", leaderboard: new Leaderboard(new TestSnapshot(lbPath)), chat: new Chat(new TestSnapshot(chatPath)),
        accounts: accounts, records: new CrewRecords(new TestSnapshot(recordsPath)), stats: new Stats(new TestSnapshot(flapsPath)));
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    var wsUrl = new Uri(url.Replace("http", "ws") + "/ws");

    // Signup is unprivileged even for historical owner names.
    var cookies = new CookieContainer();
    using var http = new GameTestClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = new Uri(url) };
    var up = await http.PostAsync("/api/auth/signup",
        new StringContent("""{"name":"Matt","password":"hunter2-test-passphrase"}""", Encoding.UTF8, "application/json"));
    Check(up.IsSuccessStatusCode, "admin test: signup succeeds");
    using var oversized = await http.PostAsJsonAsync("/api/auth/login", new { name = "Matt", password = new string('p', 5000) });
    Check((int)oversized.StatusCode == 413, "oversized auth requests are rejected before credential verification");
    Check(!accounts.IsAdmin("Matt") && accounts.AddAdmin("Matt").Ok, "owner name requires explicit provisioning");
    var meDoc = JsonDocument.Parse(await http.GetStringAsync("/api/auth/me")).RootElement;
    Check(meDoc.GetProperty("admin").GetBoolean(), "explicitly promoted admin carries the admin flag");
    var cookie = cookies.GetCookies(new Uri(url)).Single(c => c.Name == Accounts.CookieName).ToString();

    // The admin menu is admins-only over HTTP: guests get 401, signed-in
    // non-admins get 403 (and cannot promote anyone).
    using (var guestHttp = new GameTestClient { BaseAddress = new Uri(url) })
        Check((await guestHttp.GetAsync("/api/admin/admins")).StatusCode == HttpStatusCode.Unauthorized,
            "the admin list rejects guests");
    await http.PostAsync("/api/auth/signup",
        new StringContent("""{"name":"Norm","password":"hunter2-test-passphrase"}""", Encoding.UTF8, "application/json"));
    Check((await http.GetAsync("/api/admin/admins")).StatusCode == HttpStatusCode.Forbidden,
        "the admin list rejects signed-in non-admins");
    var promoteAsNorm = await http.PostAsync("/api/admin/admins",
        new StringContent("""{"name":"Norm"}""", Encoding.UTF8, "application/json"));
    Check(promoteAsNorm.StatusCode == HttpStatusCode.Forbidden, "promoting is rejected for non-admins");

    // Matt signs back in and promotes Norm through the menu; the promotions
    // are validated server-side (unknown name, already-admin, blank).
    await http.PostAsync("/api/auth/login",
        new StringContent("""{"name":"Matt","password":"hunter2-test-passphrase"}""", Encoding.UTF8, "application/json"));
    var add = await http.PostAsync("/api/admin/admins",
        new StringContent("""{"name":"Norm"}""", Encoding.UTF8, "application/json"));
    var addDoc = JsonDocument.Parse(await add.Content.ReadAsStringAsync()).RootElement;
    Check(add.IsSuccessStatusCode && addDoc.GetProperty("name").GetString() == "Norm",
        "an admin can promote an existing account");
    var listDoc = JsonDocument.Parse(await http.GetStringAsync("/api/admin/admins")).RootElement;
    var admins = listDoc.GetProperty("admins").EnumerateArray().Select(a => a.GetString()).ToList();
    Check(admins.Contains("Matt") && admins.Contains("Norm"), "the promoted admin shows up in the list");
    Check(!(await http.PostAsync("/api/admin/admins",
        new StringContent("""{"name":"Norm"}""", Encoding.UTF8, "application/json"))).IsSuccessStatusCode,
        "promoting an existing admin fails with a message");
    Check(!(await http.PostAsync("/api/admin/admins",
        new StringContent("""{"name":"Ghost"}""", Encoding.UTF8, "application/json"))).IsSuccessStatusCode,
        "promoting a nonexistent account fails");

    // Chat moderation is admins-only over HTTP: guests get 401, signed-in
    // non-admins 403, and an admin's clear wipes the transcript for everyone.
    // (Norm was promoted above, so the non-admin check needs a fresh account.)
    using (var guestChat = new GameTestClient { BaseAddress = new Uri(url) })
    {
        Check((await guestChat.PostAsync("/api/chat/clear", null)).StatusCode == HttpStatusCode.Unauthorized,
            "clearing the chat rejects guests");
        Check((await guestChat.PostAsync("/api/chat/delete",
            new StringContent("""{"id":1}""", Encoding.UTF8, "application/json"))).StatusCode == HttpStatusCode.Unauthorized,
            "deleting a chat message rejects guests");
    }
    using (var randoHttp = new GameTestClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(url) })
    {
        await randoHttp.PostAsync("/api/auth/signup",
            new StringContent("""{"name":"Rando","password":"hunter2-test-passphrase"}""", Encoding.UTF8, "application/json"));
        Check((await randoHttp.PostAsync("/api/chat/clear", null)).StatusCode == HttpStatusCode.Forbidden,
            "clearing the chat rejects signed-in non-admins");
        Check((await randoHttp.PostAsync("/api/chat/delete",
            new StringContent("""{"id":1}""", Encoding.UTF8, "application/json"))).StatusCode == HttpStatusCode.Forbidden,
            "deleting a chat message rejects signed-in non-admins");
    }
    Check((await http.PostAsync("/api/chat",
        new StringContent("""{"text":"moderate me"}""", Encoding.UTF8, "application/json"))).IsSuccessStatusCode,
        "an admin can post to chat for the clear test");
    var transcript = JsonDocument.Parse(await http.GetStringAsync("/api/chat")).RootElement;
    Check(transcript.GetProperty("messages").EnumerateArray().Any(message =>
        message.GetProperty("text").GetString() == "moderate me" && message.GetProperty("admin").GetBoolean()),
        "the posted message lands in the transcript with its author's admin flag");

    // Deleting one message (the red âœ•): the served id is the handle, and a
    // delete removes exactly that message â€” the rest of the transcript stays.
    Check((await http.PostAsync("/api/chat",
        new StringContent("""{"text":"delete me too"}""", Encoding.UTF8, "application/json"))).IsSuccessStatusCode,
        "posted a second message for the delete test");
    int delId;
    using (var delDoc = JsonDocument.Parse(await http.GetStringAsync("/api/chat")))
        delId = delDoc.RootElement.GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("text").GetString() == "delete me too").GetProperty("id").GetInt32();
    Check(delId > 0, "chat messages serve an id the client can delete by");
    Check((await http.PostAsync("/api/chat/delete",
        new StringContent("{\"id\":" + delId + "}", Encoding.UTF8, "application/json"))).IsSuccessStatusCode,
        "an admin can delete a single chat message by id");
    var afterDelete = await http.GetStringAsync("/api/chat");
    Check(!afterDelete.Contains("delete me too") && afterDelete.Contains("moderate me"),
        "deleting one message leaves the rest of the transcript intact");
    Check((await http.PostAsync("/api/chat/delete",
        new StringContent("""{"id":999999}""", Encoding.UTF8, "application/json"))).StatusCode == HttpStatusCode.NotFound,
        "deleting an unknown message id is a 404");

    Check((await http.PostAsync("/api/chat/clear", null)).IsSuccessStatusCode,
        "an admin can clear the chat history");
    Check(!(await http.GetStringAsync("/api/chat")).Contains("moderate me"),
        "clearing the chat wipes the transcript");

    // ---- over WebSockets ----
    // Matt (signed in via the handshake cookie) joins alone: an "empty" lobby.
    var admin = new WsClient();
    await admin.Connect(wsUrl, cookie);
    await admin.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = new(Mode: Protocol.Race, Password: "test-race"), Name = "Matt" });
    await admin.RecvType("joined");
    await admin.RecvType("lobby");

    // A non-admin peer, joined and NOT ready.
    var norm = new WsClient();
    await norm.Connect(wsUrl);
    var mattRace = await JoinTestRace(url, "Matt");
    await norm.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = mattRace, Name = "Norm" });
    await norm.RecvType("joined");
    var crownLobby = await norm.RecvType("lobby");
    Check(crownLobby.GetProperty("players").EnumerateArray().All(p =>
        p.GetProperty("admin").GetBoolean() == (p.GetProperty("name").GetString() == "Matt")),
        "only the authenticated admin receives a crown flag, even when a guest claims another admin's name");

    // Their adminStart must be ignored. An observer proves
    // the silence: it waits for the lobby broadcast showing Matt ready (the
    // sync point â€” everything sent before it, including Norm's adminStart,
    // has been processed by then), then confirms no roundStart follows. The
    // timed-out receive aborts the observer's socket (a ClientWebSocket
    // quirk), so the observer is disposable by design â€” the real clients
    // never see a timeout.
    var obs = new WsClient();
    await obs.Connect(wsUrl);
    await obs.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = mattRace, Name = "Obs" });
    await obs.RecvType("joined");
    await norm.Send(new Protocol.AdminStartMsg());
    await admin.Send(new Protocol.ReadyMsg { Ready = true });
    await obs.RecvType("lobby", predicate: m => m.GetProperty("players").EnumerateArray()
        .Any(p => p.GetProperty("name").GetString() == "Matt" && p.GetProperty("ready").GetBoolean()));
    var nonAdminStarted = false;
    try { await obs.RecvType("roundStart", 700); nonAdminStarted = true; }
    catch (TimeoutException) { /* the expected silence */ }
    Check(!nonAdminStarted, "a non-admin's adminStart never starts a round");
    obs.Dispose();

    // The admin force-starts with Norm not ready: the round begins for both.
    await admin.Send(new Protocol.AdminStartMsg());
    var rsA = await admin.RecvType("roundStart", 5000);
    var rsN = await norm.RecvType("roundStart", 5000);
    Check(rsA.GetProperty("roundId").GetInt32() == rsN.GetProperty("roundId").GetInt32(),
        "an admin starts the round even when not everyone is ready");
    var crownState = await norm.RecvType("roundState");
    Check(crownState.GetProperty("players").EnumerateArray().All(p =>
        p.GetProperty("admin").GetBoolean() == (p.GetProperty("name").GetString() == "Matt")),
        "the authoritative race snapshot carries the same admin bird flags");
    await admin.RecvType("roundResult", 30000);   // nobody flies: both birds drop

    // Empty lobby: with Norm gone, the admin alone still starts a solo race.
    norm.Dispose();
    await Task.Delay(300);   // let the leave + lobby broadcast settle
    await admin.Send(new Protocol.AdminStartMsg());
    var rsSolo = await admin.RecvType("roundStart", 5000);
    Check(rsSolo.GetProperty("roundId").GetInt32() > 0,
        "an admin starts a round with an empty lobby (solo race)");
    await admin.RecvType("roundResult", 30000);

    admin.Dispose();
    await app.StopAsync();
    File.Delete(lbPath);
    File.Delete(chatPath);
    File.Delete(accountsPath);
    File.Delete(recordsPath);
    File.Delete(flapsPath);
}

// ============ Admin tuning, account editing, and single-message moderation ============
{
    var dir = Directory.CreateTempSubdirectory("flappy-admin-settings");
    string TestFile(string name) => Path.Combine(dir.FullName, name);
    var accounts = new Accounts(new TestSnapshot(TestFile("accounts.json")));
    var settings = new GameplaySettings(new TestSnapshot(TestFile("gameplay.json")));
    var preferencesStore = new TestSnapshot(TestFile("settings.json"));
    var preferences = new Settings(preferencesStore);
    var changelogStore = new TestSnapshot(TestFile("changelog.json"));
    var changelog = new Changelog(changelogStore);
    var ranked = new Ratings();
    await File.WriteAllTextAsync(TestFile("chat.json"), """[{"Name":"Matt","Text":"legacy message"}]""");
    var chat = new Chat(new TestSnapshot(TestFile("chat.json")));
    var legacyId = chat.History().Single().Id;
    Check(legacyId > 0 && new Chat(new TestSnapshot(TestFile("chat.json"))).History().Single().Id == legacyId,
        "legacy chat history receives stable message IDs");
    await using var app = Bootstrap.Create(url: "http://127.0.0.1:0", leaderboard: new Leaderboard(new TestSnapshot(TestFile("scores.json"))),
        accounts: accounts, chat: chat, records: new CrewRecords(new TestSnapshot(TestFile("crews.json"))), stats: new Stats(new TestSnapshot(TestFile("flaps.json"))),
        gameplay: settings, settings: preferences, ratings: ranked, changelog: changelog);
    await app.StartAsync();
    var uri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    var adminCookies = new CookieContainer();
    using var admin = new GameTestClient(new HttpClientHandler { CookieContainer = adminCookies }) { BaseAddress = uri };
    using var member = new GameTestClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = uri };
    await admin.PostAsJsonAsync("/api/auth/signup", new { name = "Matt", password = "fixture-password" });
    accounts.AddAdmin("Matt");
    await member.PostAsJsonAsync("/api/auth/signup", new { name = "Example/User", password = "fixture-password" });
    using var changelogGuest = new GameTestClient { BaseAddress = uri };
    var draft = new Changelog.Draft("Lobby improvements", "**Ready up** with your friends.");
    Check((await changelogGuest.PostAsJsonAsync("/api/admin/changelog", draft)).StatusCode == HttpStatusCode.Unauthorized &&
        (await member.PostAsJsonAsync("/api/admin/changelog", draft)).StatusCode == HttpStatusCode.Forbidden,
        "only admins can publish release notes");
    Check((await admin.PostAsJsonAsync("/api/admin/changelog", draft with { Body = " " })).StatusCode == HttpStatusCode.BadRequest &&
        (await admin.PostAsJsonAsync("/api/admin/changelog", draft)).StatusCode == HttpStatusCode.Created,
        "changelog publishing validates drafts and accepts formatted notes");
    Check((await member.PostAsync("/api/changelog/2/read", null)).StatusCode == HttpStatusCode.NotFound &&
        (await member.PostAsync("/api/changelog/1/read", null)).StatusCode == HttpStatusCode.NoContent,
        "players can mark published entries as read");
    preferences.Set("Example/User", new Settings.Profile { Music = 25 });
    Check(new Settings(preferencesStore).Get("Example/User").ChangelogReadId == 1 &&
        preferences.Get("Matt").ChangelogReadId == 0 &&
        new Changelog(changelogStore).Entries.Single().Body == draft.Body,
        "read receipts survive settings updates and release notes survive a reload");
    var history = await changelogGuest.GetFromJsonAsync<JsonElement>("/api/changelog?history=true");
    Check(history.GetProperty("entries")[0].GetProperty("title").GetString() == draft.Title,
        "guests can read published release notes");
    var beforeNotes = changelog.Entries.Single();
    var editNotes = new Changelog.Draft("Corrected title", "Corrected notes", beforeNotes.Title, beforeNotes.Body);
    const string editPath = "/api/admin/changelog/1";
    Check((await changelogGuest.PutAsJsonAsync(editPath, editNotes)).StatusCode == HttpStatusCode.Unauthorized &&
        (await member.PutAsJsonAsync(editPath, editNotes)).StatusCode == HttpStatusCode.Forbidden,
        "only admins can edit a changelog entry");
    Check((await admin.PutAsJsonAsync("/api/admin/changelog/99", editNotes)).StatusCode == HttpStatusCode.NotFound &&
        (await admin.PutAsJsonAsync(editPath, editNotes with { Body = " " })).StatusCode == HttpStatusCode.BadRequest &&
        (await admin.PutAsJsonAsync(editPath, editNotes)).StatusCode == HttpStatusCode.OK &&
        (await admin.PutAsJsonAsync(editPath, editNotes)).StatusCode == HttpStatusCode.Conflict,
        "changelog edits validate, persist, and reject stale drafts");
    var editedNotes = new Changelog(changelogStore).Entries.Single();
    Check(editedNotes == (beforeNotes with { Title = "Corrected title", Body = "Corrected notes" }) &&
        preferences.Get("Example/User").ChangelogReadId == editedNotes.Id, "editing preserves publication time, identity and read status");
    Check((await changelogGuest.DeleteAsync(editPath)).StatusCode == HttpStatusCode.Unauthorized &&
        (await member.DeleteAsync(editPath)).StatusCode == HttpStatusCode.Forbidden &&
        changelog.Entries.Count == 1, "only admins can delete a changelog entry");
    Check((await admin.DeleteAsync(editPath)).StatusCode == HttpStatusCode.NoContent &&
        (await admin.DeleteAsync(editPath)).StatusCode == HttpStatusCode.NotFound,
        "deleting a published changelog entry succeeds once");
    var remaining = await changelogGuest.GetFromJsonAsync<JsonElement>("/api/changelog?history=true");
    var reopened = new Changelog(changelogStore);
    Check(remaining.GetProperty("latestId").GetInt64() == 0 && remaining.GetProperty("entries").GetArrayLength() == 0 &&
        reopened.Entries.Count == 0 && reopened.Publish("New update", "New notes").Id > editedNotes.Id,
        "deleted changelog entries disappear and their read markers cannot hide a later publication");
    for (int i = 0; i < 10; i++) accounts.Signup($"Player{i:00}", "fixture-password");
    var firstPage = await admin.GetFromJsonAsync<Accounts.UserPage>("/api/admin/users");
    var secondPage = await admin.GetFromJsonAsync<Accounts.UserPage>("/api/admin/users?page=2");
    var search = await admin.GetFromJsonAsync<Accounts.UserPage>("/api/admin/users?q=EXAMPLE");
    Check(firstPage?.Users.Count == 10 && firstPage.Total == 12 && secondPage?.Users.Count == 2 &&
        search?.Users.Single().Name == "Example/User", "admin user list is paginated and searchable without case sensitivity");
    Check((await member.GetAsync("/api/admin/users")).StatusCode == HttpStatusCode.Forbidden &&
        (await member.GetAsync("/api/admin/games")).StatusCode == HttpStatusCode.Forbidden &&
        (await member.GetAsync("/ws/admin/spectate")).StatusCode == HttpStatusCode.Forbidden &&
        (await member.GetAsync("/api/admin/gameplay")).StatusCode == HttpStatusCode.Forbidden &&
        (await member.PutAsJsonAsync("/api/admin/users", new { name = "Example/User", grantAdmin = true, accessories = BirdAccessory.Bacon | BirdAccessory.Coffee }))
            .StatusCode == HttpStatusCode.Forbidden, "non-admins cannot list or edit accounts");
    const string selectionRoute = "/api/admin/users/profile?name=Player01";
    var appearanceEdit = new { name = "Player01", accessories = 0, appearance = new {
        skin = "goose", slots = new { head = "cloud-cap", theme = "night-flight" },
        ownership = new Dictionary<string, bool> { ["flight-goggles"] = true }
    } };
    Check((await member.GetAsync(selectionRoute)).StatusCode == HttpStatusCode.Forbidden &&
        (await member.PutAsJsonAsync("/api/admin/users", appearanceEdit)).StatusCode == HttpStatusCode.Forbidden,
        "only admins may inspect or override another player's loadout");
    var priorLook = await admin.GetFromJsonAsync<Accounts.Profile>(selectionRoute);
    var lookResult = await admin.PutAsJsonAsync("/api/admin/users", appearanceEdit);
    var newLook = await admin.GetFromJsonAsync<Accounts.Profile>(selectionRoute);
    Check(lookResult.IsSuccessStatusCode && newLook is { Skin: "goose", Wallet.Theme: "night-flight" }
        && newLook.Xp == priorLook!.Xp && newLook.Wallet.Coins == priorLook.Wallet!.Coins
        && newLook.Wallet.Equipped.HasFlag(BirdAccessory.CloudCap)
        && new[] { "cloud-cap", "night-flight", "flight-goggles" }.All(newLook.Wallet.Owned.Contains),
        "admin loadout grants, equips and overrides level without spending coins or XP");
    Check((await admin.PutAsJsonAsync("/api/admin/users", new { name = "Player01", accessories = 0, xp = 222,
        appearance = new { slots = new { head = "night-flight" } } })).StatusCode == HttpStatusCode.BadRequest
        && accounts.GetProfile("Player01")!.Xp == priorLook!.Xp, "wrong-slot loadout rejects the whole edit");
    var revoke = await admin.PutAsJsonAsync("/api/admin/users", new { name = "Player01", accessories = 0, xp = 5,
        appearance = new { ownership = new Dictionary<string, bool> { ["cloud-cap"] = false, ["night-flight"] = false } } });
    var recoveredLook = new Accounts(new TestSnapshot(TestFile("accounts.json"))).GetAdminProfile("Player01");
    Check(revoke.IsSuccessStatusCode && recoveredLook is { Skin: "goose", Wallet.Theme: "classic" }
        && !recoveredLook.Wallet.Equipped.HasFlag(BirdAccessory.CloudCap)
        && recoveredLook.Wallet.Owned.SequenceEqual(new[] { "flight-goggles" }),
        "revoking selected items persists, clears the slots and preserves unrelated loadout overrides");
    var combined = new { name = "Player01", newName = "Edited01", xp = 42, accessories = 0,
        rating = 1723, scores = new { easy = 77, race = 31 } };
    Check((await member.PutAsJsonAsync("/api/admin/users", combined)).StatusCode == HttpStatusCode.Forbidden &&
        (await admin.PutAsJsonAsync("/api/admin/users", new { combined.name, combined.newName, combined.xp,
            combined.accessories, combined.rating, scores = new { easy = -1 } })).StatusCode == HttpStatusCode.BadRequest &&
        accounts.GetProfile("Player01")!.Xp == 5 && accounts.GetProfile("Edited01") == null,
        "unified save validates all fields before changing the account");
    var combinedResponse = await admin.PutAsJsonAsync("/api/admin/users", combined);
    var partial = await admin.PutAsJsonAsync("/api/admin/users", new { name = "Edited01", accessories = 0, scores = new { easy = (int?)null } });
    var board = await admin.GetFromJsonAsync<JsonElement>("/api/admin/users/scores?name=Edited01");
    Check(combinedResponse.IsSuccessStatusCode && partial.IsSuccessStatusCode && accounts.GetProfile("Edited01")?.Xp == 42
        && board.GetProperty("easy").ValueKind == JsonValueKind.Null && board.GetProperty("race").GetInt32() == 31
        && board.GetProperty("rating").GetInt32() == 1723, "unified save renames and edits Elo and scores, preserving omitted boards");
    const string publicHistory = "/api/profile/ranked-history?name=example%2Fuser";
    const string adminHistory = "/api/admin/users/ranked-history?name=example%2Fuser";
    const string historyPrivacy = "/api/settings/me/ranked-history";
    const string memberName = "Example/User";
    const string onlineUsers = "/api/admin/online-users";
    using (var anonymous = new GameTestClient { BaseAddress = uri })
    {
        Check((await anonymous.GetAsync(onlineUsers)).StatusCode == HttpStatusCode.Unauthorized &&
            (await member.GetAsync(onlineUsers)).StatusCode == HttpStatusCode.Forbidden,
            "online account names are available only to admins");
        await anonymous.GetAsync("/api/stats");
    }
    async Task<string[]> OnlineAccounts()
    {
        using var response = await admin.GetAsync(onlineUsers);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("users").Deserialize<string[]>()!;
    }
    Check((await OnlineAccounts()).Length == 0, "guest presence and offline accounts are omitted");
    using (var poller = new GameTestClient { BaseAddress = uri })
    {
        await poller.PostAsJsonAsync("/api/auth/login", new { name = "Player00", password = "fixture-password" });
        await poller.GetAsync("/api/stats");
        using var firstStream = await member.GetAsync("/api/chat/stream", HttpCompletionOption.ResponseHeadersRead);
        using var secondStream = await member.GetAsync("/api/chat/stream", HttpCompletionOption.ResponseHeadersRead);
        Check((await OnlineAccounts()).SequenceEqual(new[] { memberName, "Player00" }),
            "online accounts include open streams and polling-only users, deduplicated across tabs");
        await member.GetAsync("/api/stats");
        Check((await OnlineAccounts()).SequenceEqual(new[] { memberName, "Player00" }),
            "online accounts are sorted and deduplicated across presence signals");
        await poller.PostAsync("/api/auth/logout", null);
        Check((await OnlineAccounts()).SequenceEqual(new[] { memberName }),
            "online accounts omit revoked sessions even within the poll window");
    }
    await admin.GetAsync("/api/stats");
    var onlineAdminNames = (await admin.GetFromJsonAsync<JsonElement>(onlineUsers))
        .GetProperty("admins").Deserialize<string[]>();
    Check(onlineAdminNames?.SequenceEqual(new[] { "Matt" }) == true,
        "Online Users identifies authenticated administrators for gold names");
    var emptyHistory = await admin.GetFromJsonAsync<Ratings.HistoryPage>(publicHistory);
    Check(emptyHistory is { Matches.Count: 0, HasNext: false }, "a profile with no ranked matches has an empty history page");
    for (int i = 0; i < 7; i++)
        ranked.ApplyDuel(Guid.NewGuid(), "Matt", memberName, Ratings.DuelOutcome.Draw);
    ranked.ApplyDuel(Guid.NewGuid(), memberName, "Matt", Ratings.DuelOutcome.PlayerOneWin);
    ranked.ApplyDuel(Guid.NewGuid(), memberName, "Player00", Ratings.DuelOutcome.PlayerOneWin);
    ranked.ApplyDuel(Guid.NewGuid(), "Matt", memberName, Ratings.DuelOutcome.PlayerOneWin);
    ranked.ApplyDuel(Guid.NewGuid(), memberName, "Matt", Ratings.DuelOutcome.PlayerTwoForfeit);
    Check(ranked.HeadToHead(memberName, "Matt") == new Protocol.HeadToHead(2, 1)
        && ranked.HeadToHead("Matt", memberName) == new Protocol.HeadToHead(1, 2)
        && ranked.HeadToHead("Player00", memberName) == new Protocol.HeadToHead(0, 1),
        "head-to-head includes forfeits, respects seat order and excludes draws and other opponents");
    var firstHistory = await admin.GetFromJsonAsync<Ratings.HistoryPage>(publicHistory);
    var lastHistory = await admin.GetFromJsonAsync<Ratings.HistoryPage>(publicHistory + "&page=2");
    var styledHistory = (await member.GetFromJsonAsync<JsonElement>(publicHistory))
        .GetProperty("matches").EnumerateArray().ToArray();
    Check(styledHistory.Any(m => m.GetProperty("opponent").GetString() == "Matt")
        && styledHistory.Any(m => m.GetProperty("opponent").GetString() == "Player00")
        && styledHistory.All(m => m.GetProperty("opponentAdmin").GetBoolean()
            == (m.GetProperty("opponent").GetString() == "Matt")),
        "ranked history marks admin opponents and leaves ordinary opponents unmarked");
    Check(firstHistory is { Matches.Count: 10, HasNext: true, Page: 1 }
        && lastHistory is { Matches.Count: 1, HasNext: false, Page: 2 }
        && firstHistory.Matches.Concat(lastHistory.Matches)
            .Any(m => m is { Result: "Win", Forfeit: true, Opponent: "Matt" })
        && firstHistory.Matches.All(m => m.EloBefore == Math.Floor(m.EloBefore) && m.EloAfter == Math.Floor(m.EloAfter))
        && firstHistory.Matches.Select(m => m.WhenUtc).SequenceEqual(
            firstHistory.Matches.Select(m => m.WhenUtc).OrderDescending())
        && firstHistory.Matches[^1].WhenUtc >= lastHistory.Matches[0].WhenUtc,
        "public ranked history defaults to visible, shows whole Elo and paginates newest first");
    using (var visitor = new GameTestClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = uri })
    using (var anonymous = new GameTestClient { BaseAddress = uri })
    {
        var login = await visitor.PostAsJsonAsync("/api/auth/login", new { name = "Player00", password = "fixture-password" });
        Check(login.IsSuccessStatusCode, "history access test signs in a separate non-admin viewer");
        Check((await visitor.GetAsync(publicHistory)).StatusCode == HttpStatusCode.OK
            && (await anonymous.GetAsync(publicHistory)).StatusCode == HttpStatusCode.OK,
            "other signed-in players and guests can see visible history");
        Check((await member.PutAsJsonAsync(historyPrivacy, true)).StatusCode == HttpStatusCode.NoContent,
            "owner can hide ranked match history");
        await member.PostAsJsonAsync("/api/settings/me", new { music = 50 });
        Check(new Settings(preferencesStore).Get(memberName).HideRankedHistory,
            "history privacy survives reload and ordinary settings saves");
        var ownerHistory = await member.GetFromJsonAsync<Ratings.HistoryPage>(publicHistory);
        var privilegedHistory = await admin.GetFromJsonAsync<Ratings.HistoryPage>(adminHistory);
        Check(ownerHistory?.Matches.Count == 10 && privilegedHistory?.Matches.Count == 10
            && (await visitor.GetAsync(publicHistory + "&page=2")).StatusCode == HttpStatusCode.Forbidden
            && (await anonymous.GetAsync(publicHistory)).StatusCode == HttpStatusCode.Forbidden
            && (await admin.GetAsync(publicHistory)).StatusCode == HttpStatusCode.Forbidden
            && (await visitor.GetAsync(adminHistory)).StatusCode == HttpStatusCode.Forbidden
            && (await member.GetAsync(adminHistory)).StatusCode == HttpStatusCode.Forbidden
            && (await anonymous.GetAsync(adminHistory)).StatusCode == HttpStatusCode.Unauthorized,
            "only the owner or a server-authorized admin on the admin route can fetch hidden history");
        Check((await member.PutAsJsonAsync(historyPrivacy, false)).StatusCode == HttpStatusCode.NoContent
            && (await visitor.GetAsync(publicHistory)).StatusCode == HttpStatusCode.OK,
            "the owner can make history visible again");
    }

    var changes = new { name = "Example/User", grantAdmin = true, accessories = Accounts.AvailableAccessories };
    Check((await admin.PutAsJsonAsync("/api/admin/users", new { name = "Example/User", accessories = 32 }))
        .StatusCode == HttpStatusCode.BadRequest, "admin users cannot assign an unknown accessory");
    Check((await admin.PutAsJsonAsync("/api/admin/users", changes)).IsSuccessStatusCode &&
        new Accounts(new TestSnapshot(TestFile("accounts.json"))).GetProfile("Example/User") is { Admin: true, Accessories: Accounts.AvailableAccessories },
        "admin grants and all accessories persist");

    const string editedUser = "Example/User";
    var newTotal = Accounts.XpForLevel(10);
    var xpEdit = await admin.PutAsJsonAsync("/api/admin/users", new
    {
        name = editedUser, xp = newTotal, accessories = Accounts.AvailableAccessories,
    });
    Check(xpEdit.IsSuccessStatusCode && await xpEdit.Content.ReadFromJsonAsync<Accounts.Profile>() is
        { Level: 10, Xp: var total } && total == newTotal &&
        new Accounts(new TestSnapshot(TestFile("accounts.json"))).GetProfile(editedUser)?.Xp == newTotal,
        "admin XP edits recalculate the level and persist");
    Check(accounts.SetSkin(editedUser, "pigeon") && (await admin.PutAsJsonAsync("/api/admin/users", new
    {
        name = editedUser, xp = 0, accessories = Accounts.AvailableAccessories,
    })).IsSuccessStatusCode && accounts.GetProfile(editedUser) is { Level: 0, Xp: 0, Skin: Skins.DefaultId },
        "reducing XP below a skin unlock equips the default bird");
    Check((await admin.PutAsJsonAsync("/api/admin/users", new { name = editedUser, xp = -1, accessories = 0 }))
        .StatusCode == HttpStatusCode.BadRequest, "negative admin XP edits are rejected");

    // ---- admin leaderboard score editing ----
    const string scoreRoute = "/api/admin/users/scores";
    var rando = new GameTestClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = uri };
    await rando.PostAsJsonAsync("/api/auth/signup", new { name = "Rando", password = "fixture-password" });
    using (var anonymous = new GameTestClient { BaseAddress = uri })
        Check((await anonymous.GetAsync(scoreRoute + "?name=Example%2FUser")).StatusCode == HttpStatusCode.Unauthorized &&
            (await rando.GetAsync(scoreRoute + "?name=Example%2FUser")).StatusCode == HttpStatusCode.Forbidden,
            "score editing is admin-only");
    Check((await admin.GetAsync(scoreRoute + "?name=Ghost+Player")).StatusCode == HttpStatusCode.NotFound,
        "score editing only knows registered accounts");
    const string ratingRoute = "/api/admin/users/rating";
    var ratingEdit = new { name = memberName, rating = 1777 };
    var stateBeforeEdit = ranked.Get(memberName);
    int gamesBeforeEdit = ranked.Games(memberName);
    var editorScores = await admin.GetFromJsonAsync<JsonElement>(scoreRoute + "?name=" + Uri.EscapeDataString(memberName));
    Check(editorScores.GetProperty("rating").GetDouble() == Math.Floor(stateBeforeEdit.Rating),
        "the admin editor reads whole Elo");
    Check((await admin.PutAsJsonAsync(ratingRoute, new { name = memberName, rating = 1777.5 })).StatusCode == HttpStatusCode.BadRequest
        && ranked.Get(memberName) == stateBeforeEdit, "a fractional admin Elo edit is rejected without changing the rating");
    Check((await rando.PutAsJsonAsync(ratingRoute, ratingEdit)).StatusCode == HttpStatusCode.Forbidden
        && (await admin.PutAsJsonAsync(ratingRoute, new { name = memberName, rating = -1 })).StatusCode == HttpStatusCode.BadRequest,
        "only admins can set a valid competitive rating");
    Check((await admin.PutAsJsonAsync(ratingRoute, ratingEdit)).IsSuccessStatusCode
        && ranked.Get(memberName) == (stateBeforeEdit with { Rating = 1777 })
        && ranked.Games(memberName) == gamesBeforeEdit, "an admin Elo edit preserves games, rating deviation, and volatility");
    var setScores = await admin.PutAsJsonAsync(scoreRoute, new { name = editedUser, easy = 120, hard = 340, race = 56 });
    var scoreDoc = await setScores.Content.ReadFromJsonAsync<JsonElement>();
    Check(setScores.IsSuccessStatusCode && scoreDoc.GetProperty("easy").GetInt32() == 120 &&
        scoreDoc.GetProperty("hard").GetInt32() == 340 && scoreDoc.GetProperty("race").GetInt32() == 56,
        "admin overwrites a player's best score on every board");
    Check((await admin.PutAsJsonAsync(scoreRoute, new { name = editedUser, easy = -5, hard = (int?)null, race = (int?)null }))
        .StatusCode == HttpStatusCode.BadRequest, "negative scores are rejected");
    var clearedScores = await admin.PutAsJsonAsync(scoreRoute, new { name = editedUser, easy = (int?)null, hard = 340, race = (int?)null });
    var clearedDoc = await clearedScores.Content.ReadFromJsonAsync<JsonElement>();
    Check(clearedScores.IsSuccessStatusCode && clearedDoc.GetProperty("easy").ValueKind == JsonValueKind.Null &&
        clearedDoc.GetProperty("race").ValueKind == JsonValueKind.Null && clearedDoc.GetProperty("hard").GetInt32() == 340,
        "empty scores clear the stored best");
    Check(new Leaderboard(new TestSnapshot(TestFile("scores.json")))
        .Best(editedUser, Leaderboard.ScoreMode.SinglePlayerHard) is { Score: 340 },
        "score edits persist across reloads");
    var hardBoard = await admin.GetFromJsonAsync<JsonElement>("/api/leaderboard?category=single-player-hard");
    Check(hardBoard.GetProperty("entries")[0].GetProperty("name").GetString() == editedUser &&
        hardBoard.GetProperty("entries")[0].GetProperty("score").GetInt32() == 340,
        "edited scores surface on the public leaderboard");

    // ---- admin rename ----
    // A rename moves the account AND its history: the session keeps working,
    // scores, settings, ratings and chat follow the new name, and taken or
    // invalid targets are rejected without touching anything.
    Check((await admin.PutAsJsonAsync("/api/admin/users", new { name = editedUser, newName = "example/USER", grantAdmin = true, accessories = Accounts.AvailableAccessories }))
        .IsSuccessStatusCode, "a same-name rename (any case) succeeds as a no-op");
    Check((await admin.PutAsJsonAsync("/api/admin/users", new { name = editedUser, newName = "Player00", grantAdmin = true, accessories = Accounts.AvailableAccessories }))
        .StatusCode == HttpStatusCode.BadRequest, "renaming onto a taken username is rejected");
    await member.PostAsJsonAsync("/api/chat", new { text = "rename me" });
    var renameRes = await admin.PutAsJsonAsync("/api/admin/users", new { name = editedUser, newName = "Renamed/User", grantAdmin = true, accessories = Accounts.AvailableAccessories });
    Check(renameRes.IsSuccessStatusCode && await renameRes.Content.ReadFromJsonAsync<Accounts.Profile>() is { Name: "Renamed/User" },
        "admin renames an account");
    Check((await member.GetAsync("/api/auth/me")).IsSuccessStatusCode &&
        (await member.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("name").GetString() == "Renamed/User",
        "a renamed account keeps its session under the new name");
    using (var anonymous = new GameTestClient { BaseAddress = uri })
        Check((await anonymous.GetAsync("/api/profile?name=Example%2FUser")).StatusCode == HttpStatusCode.NotFound &&
            (await anonymous.GetAsync("/api/profile?name=Renamed%2FUser")).IsSuccessStatusCode,
            "profiles resolve under the new name only");
    Check((await admin.GetFromJsonAsync<JsonElement>(scoreRoute + "?name=Renamed%2FUser")).GetProperty("hard").GetInt32() == 340,
        "leaderboard bests follow the rename");
    Check(new Settings(preferencesStore).Get("Renamed/User") is { Music: 50 },
        "saved settings follow the rename");
    Check(ranked.History("Renamed/User", 1).Matches.Any(m => m.Opponent == "Matt"),
        "ranked history follows the rename");
    Check((await admin.GetFromJsonAsync<JsonElement>("/api/chat")).GetProperty("messages").EnumerateArray()
        .Any(m => m.GetProperty("text").GetString() == "rename me" && m.GetProperty("name").GetString() == "Renamed/User"),
        "chat history follows the rename");
    Check(new Accounts(new TestSnapshot(TestFile("accounts.json"))).GetProfile("Example/User") is null &&
        new Accounts(new TestSnapshot(TestFile("accounts.json"))).GetProfile("Renamed/User") is { Admin: true },
        "the rename persists and the old name is free");

    using var auditGuest = new GameTestClient { BaseAddress = uri };
    Check((await auditGuest.GetAsync("/api/admin/audit")).StatusCode == HttpStatusCode.Unauthorized
        && (await rando.GetAsync("/api/admin/audit")).StatusCode == HttpStatusCode.Forbidden, "audit history is admin-only");
    var auditEntries = (await admin.GetFromJsonAsync<JsonElement>("/api/admin/audit")).GetProperty("entries");
    Check(auditEntries.EnumerateArray().Any(e => e.GetProperty("actor").GetString() == "Matt" &&
        e.GetProperty("action").GetString() == "PUT /api/admin/users" && e.GetProperty("result").GetString() == "Succeeded"),
        "the audit menu returns completed user edits with actor and outcome");
    // ---- admin bans ----
    const string banRoute = "/api/admin/users/ban";
    Check((await rando.PostAsJsonAsync(banRoute, new { name = "Player00", banned = true })).StatusCode == HttpStatusCode.Forbidden,
        "non-admins cannot ban");
    Check((await admin.PostAsJsonAsync(banRoute, new { name = "Matt", banned = true })).StatusCode == HttpStatusCode.BadRequest,
        "the acting admin cannot ban their own account");
    Check((await member.PostAsJsonAsync(banRoute, new { name = "Renamed/User", banned = true })).StatusCode == HttpStatusCode.BadRequest,
        "admins cannot ban their own account");
    using (var target = new GameTestClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = uri })
    {
        Check((await target.PostAsJsonAsync("/api/auth/login", new { name = "Player00", password = "fixture-password" })).IsSuccessStatusCode,
            "ban test signs in a target account");
        using var active = new WsClient();
        var socketSession = accounts.Login("Player00", "fixture-password");
        await active.Connect(new Uri(uri.ToString().Replace("http:", "ws:") + "ws"),
            $"{Accounts.CookieName}={socketSession.Token}");
        await active.Send(new Protocol.JoinMsg { Name = "Player00", Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion() });
        await active.RecvType("joined");
        Check((await admin.PostAsJsonAsync(banRoute, new { name = "Player00", banned = true })).IsSuccessStatusCode,
            "admin bans a user");
        Check((await target.GetAsync("/api/auth/me")).StatusCode == HttpStatusCode.Unauthorized,
            "a ban signs the account out everywhere at once");
        bool closedByBan = false;
        try { await active.RecvType("pong", 2000); }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or IOException) { closedByBan = true; }
        Check(closedByBan, "banning a signed-in player closes an already joined socket");
        var bannedLogin = await target.PostAsJsonAsync("/api/auth/login", new { name = "Player00", password = "fixture-password" });
        Check(bannedLogin.StatusCode == HttpStatusCode.Unauthorized &&
            (await bannedLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!.Contains("banned"),
            "banned accounts cannot sign back in");
        Check(new Accounts(new TestSnapshot(TestFile("accounts.json"))).GetProfile("Player00") is { Banned: true },
            "bans persist");
        Check((await admin.PostAsJsonAsync(banRoute, new { name = "Player00", banned = false })).IsSuccessStatusCode &&
            (await target.PostAsJsonAsync("/api/auth/login", new { name = "Player00", password = "fixture-password" })).IsSuccessStatusCode,
            "lifting a ban lets the account sign in again");
        Check(accounts.ResolveSession(socketSession.Token) == null, "unban does not revive any old session");
    }

    Check((await member.PutAsJsonAsync("/api/admin/gameplay/race", GameplayTuning.Race)).IsSuccessStatusCode,
        "granted admin can edit gameplay settings");
    var easy = GameplayTuning.Easy with { StartSpeed = 198 };
    var hard = GameplayTuning.Hard with { StartGap = 174 };
    var race = GameplayTuning.Race with { StartSpeed = 225, PipeWidth = 56, MaxGapShift = 70 };
    var endurance = GameplayTuning.Endurance with { StartSpeed = 185, StartSpacing = 475, StartGap = 180 };
    var competitive = GameplayTuning.Race with { StartSpeed = 240, MinGapShift = 40 };
    Check((await admin.PutAsJsonAsync("/api/admin/gameplay/race", race with { StartSpeed = 500, MaxSpeed = 430 }))
        .StatusCode == HttpStatusCode.BadRequest, "gameplay settings validate related speed limits");
    Check((await admin.PutAsJsonAsync("/api/admin/gameplay/race", race with { PipeWidth = 120.1 }))
        .StatusCode == HttpStatusCode.BadRequest, "gameplay settings reject fractional values beyond field bounds");
    Check((await admin.PutAsJsonAsync("/api/admin/gameplay/competitive",
            competitive with { MaxGapShift = 20 }))
        .StatusCode == HttpStatusCode.BadRequest,
        "gameplay settings reject a minimum gap center shift above the maximum");
    foreach (var (mode, tuning) in new[] { ("easy", easy), ("hard", hard), (Protocol.Race, race), (Protocol.Endurance, endurance), (Protocol.Competitive, competitive) })
        Check((await admin.PutAsJsonAsync("/api/admin/gameplay/" + mode, tuning)).IsSuccessStatusCode, $"admin can tune {mode}");
    var reloaded = new GameplaySettings(new TestSnapshot(TestFile("gameplay.json"))).Snapshot();
    Check(reloaded["easy"] == easy && reloaded["hard"] == hard && reloaded[Protocol.Race] == race &&
        reloaded[Protocol.Endurance] == endurance && reloaded[Protocol.Competitive] == competitive,
        "all five tuning profiles persist independently");

    const string settingsRoute = "/api/admin/gameplay";
    const string npcRoute = settingsRoute + "/npcs";
    var overrideNpcs = NpcTuning.Default with { OneHuman = 2, MinScore = 42, MaxScore = 70, SlowReaction = 20 };
    Check((await rando.PutAsJsonAsync(npcRoute, overrideNpcs)).StatusCode == HttpStatusCode.Forbidden &&
        (await admin.PutAsJsonAsync(npcRoute, overrideNpcs)).IsSuccessStatusCode &&
        new GameplaySettings(new TestSnapshot(TestFile("gameplay.json"))).Npcs == overrideNpcs,
        "only admins can save NPC overrides beyond the default score range and they survive a restart");
    Check((await admin.PutAsJsonAsync(npcRoute, overrideNpcs with { MinScore = 71 })).StatusCode == HttpStatusCode.BadRequest &&
        (await admin.PutAsJsonAsync(npcRoute, overrideNpcs with { OneHuman = 4 })).StatusCode == HttpStatusCode.BadRequest &&
        (await admin.PutAsJsonAsync(npcRoute, overrideNpcs with { FastReaction = 21 })).StatusCode == HttpStatusCode.BadRequest,
        "NPC edits validate seats, reaction intervals and score bounds");
    var export = (await admin.GetFromJsonAsync<JsonElement>(settingsRoute)).GetProperty("modes");
    var importedModes = reloaded.ToDictionary(pair => pair.Key, pair => pair.Value);
    importedModes["easy"] = easy with { StartSpeed = 190 };
    importedModes["competitive"] = competitive with { StartSpeed = 1000 };
    Check((await rando.PutAsJsonAsync(settingsRoute, new { modes = export })).StatusCode == HttpStatusCode.Forbidden
        && (await admin.PutAsJsonAsync(settingsRoute, new { modes = new { easy } })).StatusCode == HttpStatusCode.BadRequest
        && (await admin.PutAsJsonAsync(settingsRoute, new { modes = importedModes })).StatusCode == HttpStatusCode.BadRequest
        && new GameplaySettings(new TestSnapshot(TestFile("gameplay.json"))).Snapshot()["easy"] == easy,
        "settings import rejects unauthorized, incomplete and invalid files without partial writes");
    importedModes["competitive"] = competitive with { StartSpeed = 244 };
    Check((await admin.PutAsJsonAsync(settingsRoute, new { modes = importedModes })).IsSuccessStatusCode
        && new GameplaySettings(new TestSnapshot(TestFile("gameplay.json"))).Snapshot().All(pair => importedModes[pair.Key] == pair.Value)
        && (await admin.PutAsJsonAsync(settingsRoute, new { modes = export })).IsSuccessStatusCode
        && new GameplaySettings(new TestSnapshot(TestFile("gameplay.json"))).Snapshot().All(pair => reloaded[pair.Key] == pair.Value),
        "settings import persists all modes together and restores a previous export");
    Check(settings.Npcs == overrideNpcs &&
        (await admin.PutAsJsonAsync(settingsRoute, new { modes = export, npcs = overrideNpcs with { MaxScore = 1 } })).StatusCode == HttpStatusCode.BadRequest &&
        settings.Npcs == overrideNpcs &&
        (await admin.PutAsJsonAsync(settingsRoute, new { modes = export, npcs = NpcTuning.Default })).IsSuccessStatusCode &&
        new GameplaySettings(new TestSnapshot(TestFile("gameplay.json"))).Npcs == NpcTuning.Default,
        "legacy imports preserve NPC settings and new exports can restore them with the modes");

    chat.Post("Matt", "keep me");
    var duplicateOne = chat.Post("Matt", "same message")!;
    var duplicateTwo = chat.Post("Matt", "same message")!;
    using var guest = new GameTestClient { BaseAddress = uri };
    await member.PostAsJsonAsync("/api/auth/login", new { name = "Player00", password = "fixture-password" });
    Check((await guest.PostAsJsonAsync("/api/chat/delete", new { id = duplicateOne.Id })).StatusCode == HttpStatusCode.Unauthorized &&
        (await member.PostAsJsonAsync("/api/chat/delete", new { id = duplicateOne.Id })).StatusCode == HttpStatusCode.Forbidden,
        "guests and regular users cannot delete a chat message");
    long chatVersion = chat.Version;
    Check((await admin.PostAsJsonAsync("/api/chat/delete", new { id = duplicateOne.Id })).IsSuccessStatusCode &&
        chat.Version == chatVersion + 1 && new Chat(new TestSnapshot(TestFile("chat.json"))).History().Select(m => m.Id).Contains(duplicateTwo.Id) &&
        chat.History().All(m => m.Id != duplicateOne.Id),
        "single-message deletion removes exactly the selected message and bumps live chat");

    var cookie = adminCookies.GetCookies(uri).Single(c => c.Name == Accounts.CookieName).ToString();
    using var racer = new WsClient();
    await racer.Connect(new UriBuilder(uri) { Scheme = "ws", Path = "/ws" }.Uri, cookie);
    await racer.Send(new Protocol.JoinMsg
    {
        Name = "Matt", Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(),
        Lobby = new(Mode: Protocol.Race, Password: "test-lobby"),
    });
    await racer.RecvType("joined");
    await admin.PutAsJsonAsync("/api/admin/users", new { name = "Matt", accessories = Accounts.AvailableAccessories });
    await racer.Send(new Protocol.AdminStartMsg());
    var raceStart = await racer.RecvType("roundStart");
    var webJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    Check(raceStart.GetProperty("tuning").Deserialize<GameplayTuning>(webJson) == race, "Race sends the exact starting tuning to clients");
    await admin.PutAsJsonAsync("/api/admin/gameplay/race", race with { StartSpeed = 260 });
    var raceState = await racer.RecvType("roundState");
    while (raceState.GetProperty("frame").GetInt32() < GameSim.CountdownTicks + 30)
        raceState = await racer.RecvType("roundState");
    var raceTicks = raceState.GetProperty("frame").GetInt32() - GameSim.CountdownTicks;
    var distance = raceState.GetProperty("course").GetProperty("distance").GetDouble();
    Check(Math.Abs(distance - raceTicks * race.StartSpeed * GameSim.Dt) < 1e-6,
        "changing Race settings does not change the running round");
    Check(raceState.GetProperty("players")[0].GetProperty("accessories").GetInt32() == (int)Accounts.AvailableAccessories,
        "admin-assigned accessories reach an already-connected player in authoritative snapshots");
    await racer.RecvType("roundResult");
    await racer.Send(new Protocol.SetModeMsg { Mode = Protocol.Endurance });
    var lobby = await racer.RecvType("lobby");
    while (lobby.GetProperty("mode").GetString() != Protocol.Endurance) lobby = await racer.RecvType("lobby");
    await racer.Send(new Protocol.AdminStartMsg());
    var coOp = await racer.RecvType("roundStart");
    Check(coOp.GetProperty("tuning").Deserialize<GameplayTuning>(webJson) == endurance,
        "Endurance sends its independent settings to clients");
    racer.Dispose();
    await app.StopAsync();
    dir.Delete(recursive: true);
}

// ============ 3d. latency probe + bogus flap frames can't wedge a round ============
{
    var lbPath = Path.Combine(Path.GetTempPath(), $"flappy-lb-test-{Guid.NewGuid():N}.json");
    var chatPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-test-{Guid.NewGuid():N}.json");
    var accountsPath = Path.Combine(Path.GetTempPath(), $"flappy-acc-test-{Guid.NewGuid():N}.json");
    var app = Bootstrap.Create(url: "http://127.0.0.1:0", leaderboard: new Leaderboard(new TestSnapshot(lbPath)), chat: new Chat(new TestSnapshot(chatPath)), accounts: new Accounts(new TestSnapshot(accountsPath)));
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    var wsUrl = new Uri(url.Replace("http", "ws") + "/ws");

    using (var legacy = new WsClient())
    {
        await legacy.Connect(wsUrl);
        await legacy.Send(new Protocol.JoinMsg { Name = "OldClient" });
        var error = await legacy.RecvType("error");
        Check(error.GetProperty("reason").GetString()!.Contains("Reload"), "an old client is prompted to reload");
    }

    // Stale release builds are refused too: correct protocol version but an
    // outdated Build stamp means the tab is running old code, so the join is
    // rejected until the player reloads.
    using (var stale = new WsClient())
    {
        await stale.Connect(wsUrl);
        await stale.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = "0.0.0", Name = "Stale" });
        var error = await stale.RecvType("error");
        Check(error.GetProperty("reason").GetString()!.Contains("Reload"), "a stale release build is refused until it reloads");
    }

    // The served index.html stamps the current release onto the client's asset
    // URLs, so a version bump changes every URL and browsers/proxies pull the
    // fresh bundle on the next page open. (Skipped when the test host has no
    // wwwroot â€” the production container always does.)
    if (File.Exists(Path.Combine(app.Environment.ContentRootPath, "wwwroot", "index.html")))
    {
        using var http = new GameTestClient { BaseAddress = new Uri(url) };
        var page = await http.GetStringAsync("/");
        Check(page.Contains($"js/start.js?v={Uri.EscapeDataString(Bootstrap.ResolveVersion())}")
            && page.Contains("type=\"importmap\"") && page.Contains("netcode.js?build="),
            "index.html cache-busts the client bundle with the current version");
    }

    using var a = new WsClient();
    await a.Connect(wsUrl);
    await a.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = new(Mode: Protocol.Race, Password: "test-race"), Name = "Pinger" });
    await a.RecvType("joined");
    await a.Send(new Protocol.PingMsg { T = 42 });
    var pong = await a.RecvType("pong");
    Check(pong.GetProperty("t").GetInt64() == 42
        && Math.Abs(Environment.TickCount64 - pong.GetProperty("serverTimeMs").GetInt64()) < 500,
        "pong returns the probe ID and a monotonic server timestamp");

    await a.Send(new Protocol.ReadyMsg { Ready = true });
    using var peer = new WsClient();
    await peer.Connect(wsUrl);
    var pingerRace = await JoinTestRace(url, "Pinger");
    await peer.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Lobby = pingerRace, Name = "Peer" });
    await peer.RecvType("joined");
    await peer.Send(new Protocol.ReadyMsg { Ready = true });
    var rs = await a.RecvType("roundStart");
    var id = rs.GetProperty("roundId").GetInt32();
    await a.Send(new Protocol.FlapMsg { RoundId = id - 1, Seq = 1, Frame = 720 });
    await a.Send(new Protocol.FlapMsg { RoundId = id, Seq = 1, Frame = int.MaxValue });
    await a.Send(new Protocol.FlapMsg { RoundId = id, Seq = 2, Frame = int.MinValue });
    await a.Send(new Protocol.FlapMsg { RoundId = id, Seq = 4, Frame = 720 });
    var res = await a.RecvType("roundResult", 30000);
    var standings = res.GetProperty("standings").EnumerateArray().ToList();
    var pinger = standings.Single(p => p.GetProperty("name").GetString() == "Pinger");
    Check(standings.Count == 2 && pinger.GetProperty("score").GetInt32() == 0 && pinger.GetProperty("flaps").GetInt32() == 0,
        "invalid flap frames do not affect the outcome");
    Check(res.GetProperty("state").GetProperty("players").EnumerateArray()
        .Single(p => p.GetProperty("name").GetString() == "Pinger").GetProperty("inputAck").GetInt32() == 2,
        "rejected input is acknowledged, while cross-round and out-of-sequence input are ignored");

    a.Dispose();
    peer.Dispose();
    await app.StopAsync();
    File.Delete(lbPath);
    File.Delete(chatPath);
    File.Delete(accountsPath);
}

await MultiplayerTimingTests.CheckSlowPeer(Check);
await MultiplayerTimingTests.CheckMajorityStart(Check);
await MultiplayerTimingTests.CheckEndurance(Check);
await MultiplayerTimingTests.CheckRanked(Check);
await MatchmakingTests.Check(Check);
await MediumAuditTests.Solo(Check);
await UnrankedLobbyTests.Check(Check);
await QuickPlayNpcTests.Check(Check);

{
    var fixedCourse = new GameSim(19) { FixedDifficulty = true, Spectate = true };
    fixedCourse.BeginMultiplayerRound(19);
    for (int tick = 0; tick < GameSim.TickRate * 18; tick++) fixedCourse.Step();
    var course = fixedCourse.CaptureCourse();
    Check(course.Spawned > 4 && fixedCourse.Level == 0 && fixedCourse.Speed == GameSim.PipeSpeed
        && fixedCourse.Spacing == GameSim.PipeSpacing && course.Pipes.All(p => p.Gap == GameSim.PipeGap),
        "Endurance keeps starting speed, spacing and gap after several pipes");
}

// ============ 4. leaderboard: best-per-player + persistence ============

{
    var path = Path.Combine(Path.GetTempPath(), $"flappy-lb-unit-{Guid.NewGuid():N}.json");
    File.WriteAllText(path, """
        [{"Name":"Old Bird","Score":18,"WhenUtc":"2026-01-01T00:00:00Z"},
         {"Name":"Ann","Score":3,"Mode":1,"WhenUtc":"2026-01-01T00:00:00Z"}]
        """);
    var lb = new Leaderboard(new TestSnapshot(path));
    Check(lb.Best("Ann", Leaderboard.ScoreMode.SinglePlayerEasy)?.Score == 3,
        "the previous solo score mode loads as Easy");
    lb.Submit("ann", 7, Leaderboard.ScoreMode.SinglePlayerEasy);
    lb.Submit("Ann", 8, Leaderboard.ScoreMode.SinglePlayerHard);
    lb.Submit("Ann", 4, Leaderboard.ScoreMode.Multiplayer);
    lb.Submit("Bob", 10, Leaderboard.ScoreMode.Multiplayer);
    lb.Submit("Bob", 4, Leaderboard.ScoreMode.Multiplayer);
    var top = lb.Top(10);
    Check(top.Select(e => (e.Name, e.Score)).SequenceEqual(new[] { ("Old Bird", 18), ("Bob", 10), ("Ann", 8) }),
        "all-time keeps the best per player across the new modes and old unclassified scores");

    var reloaded = new Leaderboard(new TestSnapshot(path));
    Check(reloaded.Top(10).SequenceEqual(top)
        && reloaded.Top(10, Leaderboard.ScoreMode.SinglePlayerEasy).Select(e => e.Score).SequenceEqual(new[] { 7 })
        && reloaded.Top(10, Leaderboard.ScoreMode.SinglePlayerHard).Select(e => e.Score).SequenceEqual(new[] { 8 })
        && reloaded.Top(10, Leaderboard.ScoreMode.Multiplayer).Select(e => e.Score).SequenceEqual(new[] { 10, 4 }),
        "mode-specific scores and legacy scores persist across restarts");
    File.Delete(path);
}

// ============ 5. global chat: validation, cap, persistence ============

{
    var path = Path.Combine(Path.GetTempPath(), $"flappy-chat-unit-{Guid.NewGuid():N}.json");
    var chat = new Chat(new TestSnapshot(path));

    Check(chat.Post("Ann", "hi") is { Text: "hi" }, "chat accepts a normal message");
    Check(chat.Post("  ", "hi") is null && chat.Post("Ann", "   ") is null,
        "chat rejects blank name or text");
    Check(chat.Post("Ann", new string('x', 500))!.Text.Length == Chat.MaxTextLength,
        "chat caps message length");
    Check(chat.Post("AVeryLongPlayerNameIndeed", "hi")!.Name.Length == Chat.MaxNameLength,
        "chat caps name length");

    // Strip control characters so a message can't smuggle newlines or escapes.
    Check(chat.Post("Ann", "ab\u0000cd\u001b")!.Text == "abcd", "chat strips control characters");

    // History is capped at the most recent MaxHistory messages, oldest first.
    // (4 valid warm-up messages above + MaxHistory+25 = MaxHistory+29 stored;
    // the oldest 29 fall off, so the window starts at "m25".)
    for (int i = 0; i < Chat.MaxHistory + 25; i++) chat.Post("Bob", "m" + i);
    var hist = chat.History();
    Check(hist.Count == Chat.MaxHistory
        && hist[0].Text == "m25" && hist[^1].Text == "m" + (Chat.MaxHistory + 24),
        "chat keeps only the newest MaxHistory messages, oldest first");

    var reloaded = new Chat(new TestSnapshot(path));
    Check(reloaded.History().Count == Chat.MaxHistory, "chat persists across restarts");

    // Message ids: assigned at post time, unique and increasing, stable
    // across a restart, and the handle admins use to delete one message.
    var idPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-ids-{Guid.NewGuid():N}.json");
    {
        var chatI = new Chat(new TestSnapshot(idPath));
        var first = chatI.Post("Ann", "first")!;
        var second = chatI.Post("Bob", "second")!;
        Check(first.Id > 0 && second.Id > first.Id, "chat messages carry unique increasing ids");
        Check(chatI.Delete(first.Id) && chatI.History().Single().Text == "second",
            "deleting a message by id removes exactly that message");
        Check(!chatI.Delete(first.Id), "deleting the same id twice fails the second time");
        Check(!chatI.Delete(999999), "deleting an unknown id fails");
        var reloadI = new Chat(new TestSnapshot(idPath));
        var survivor = reloadI.History().Single();
        Check(survivor.Id == second.Id && survivor.Text == "second",
            "message ids survive a server restart");
        var third = reloadI.Post("Cal", "third")!;
        Check(third.Id > second.Id, "ids keep climbing after a restart (no collisions)");
    }
    File.Delete(idPath);

    // Logs written before ids existed carry none: loading must hand out
    // fresh sequential ones so every stored message is deletable.
    var legacyPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-legacy-{Guid.NewGuid():N}.json");
    {
        File.WriteAllText(legacyPath,
            """[{"Name":"Old","Text":"no id here","WhenUtc":"2026-01-01T00:00:00Z","Level":null}]""");
        var chatLegacy = new Chat(new TestSnapshot(legacyPath));
        var loaded = chatLegacy.History().Single();
        Check(loaded.Id > 0, "legacy messages without ids get fresh ids on load");
        Check(chatLegacy.Delete(loaded.Id) && chatLegacy.History().Count == 0,
            "a legacy message is deletable by its fresh id");
        var fresh = chatLegacy.Post("New", "after legacy")!;
        Check(fresh.Id > loaded.Id, "new posts after a legacy load never reuse an id");
    }
    File.Delete(legacyPath);

    var guidPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-guid-{Guid.NewGuid():N}.json");
    {
        const string priorLog = """
            [{"Id":"ffffffff-125a-471f-a901-39a9f29e03d5","Name":"Old","Text":"keep the GUID message","WhenUtc":"2026-01-01T00:00:00Z","Level":4},
             {"Id":2,"Name":"New","Text":"keep the numeric message","WhenUtc":"2026-01-01T00:00:01Z","Level":5}]
            """;
        File.WriteAllText(guidPath, priorLog);
        var migrated = new Chat(new TestSnapshot(guidPath));
        var loaded = migrated.History();
        Check(loaded.Count == 2 && loaded[0] is { Text: "keep the GUID message", Level: 4 } && loaded[0].Id > 2 &&
            loaded[1] is { Id: 2, Text: "keep the numeric message", Level: 5 },
            "chat loads the previous release's GUID messages alongside numeric messages with unique ids");
        Check(File.ReadAllText(guidPath) == priorLog && new Chat(new TestSnapshot(guidPath)).History()[0].Id == loaded[0].Id,
            "chat keeps the previous format through startup and assigns consistent ids");
        var next = migrated.Post("New", "a message after upgrading")!;
        Check(next.Id > loaded[0].Id &&
            new Chat(new TestSnapshot(guidPath)).History().Select(m => m.Id).SequenceEqual(new[] { loaded[0].Id, 2, next.Id }),
            "the first new chat write persists migrated ids and all existing messages");
    }
    File.Delete(guidPath);

    // Admin moderation: clearing empties the transcript â€” and the empty state
    // persists, so a restart can't resurrect the wiped history.
    chat.Post("Ann", "one more");
    chat.Clear();
    Check(chat.History().Count == 0, "clearing the chat empties the transcript");
    var clearedReload = new Chat(new TestSnapshot(path));
    Check(clearedReload.History().Count == 0, "a cleared chat stays empty across restarts");
    File.Delete(path);

    // The level is part of the stored log: a "restarted" server (fresh Chat
    // over the same file) must serve it back. Load() used to drop it, so the
    // client showed levels only on messages posted during the current uptime
    // â€” the "user levels aren't loading until I type" bug.
    var lvlPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-lvl-{Guid.NewGuid():N}.json");
    var chatL = new Chat(new TestSnapshot(lvlPath));
    chatL.Post("Zed", "leveled", 7);
    var reloadedL = new Chat(new TestSnapshot(lvlPath));
    Check(reloadedL.History().Single() is { Name: "Zed", Level: 7 },
        "chat levels survive a server restart (stored with the log)");
    File.Delete(lvlPath);
}

// ============ 6. accounts: hashing, persistence, sessions ============

{
    var path = Path.Combine(Path.GetTempPath(), $"flappy-acc-unit-{Guid.NewGuid():N}.json");
    var acc = new Accounts(new TestSnapshot(path));

    var up = acc.Signup("Zed", "s3cr3t-pw-test-passphrase");
    Check(up.Error is null && up.Name == "Zed" && up.Token.Length > 0, "signup returns a session token");
    Check(acc.Login("zed", "s3cr3t-pw-test-passphrase").Error is null, "login is case-insensitive on the username");
    Check(acc.Login("Zed", "wrong").Error is not null, "login rejects a wrong password");
    Check(acc.Signup("zed", "other").Error is not null, "signup rejects a duplicate username");
    Check(acc.Signup("", "fixture-password").Error is not null && acc.Signup("Zed2", "").Error is not null,
        "signup rejects blank username or password");

    // The file must hold hashes, never the plain-text password.
    Check(!File.ReadAllText(path).Contains("s3cr3t-pw-test-passphrase"), "password is stored hashed, not in plain text");

    // "Server restart": a fresh store over the same file keeps everything.
    var reloaded = new Accounts(new TestSnapshot(path));
    Check(reloaded.ResolveSession(up.Token) == "Zed", "session tokens survive a restart");
    Check(reloaded.Login("Zed", "s3cr3t-pw-test-passphrase").Error is null, "password hashes survive a restart");
    reloaded.Logout(up.Token);
    Check(reloaded.ResolveSession(up.Token) is null, "logout invalidates the token");
    File.Delete(path);
}

// ============ 7. XP / levels / bird skins ============

{
    // Level curve: level N starts at 100*N + 25*N*(N-1) total XP.
    Check(Accounts.XpForRun(0) == 0 && Accounts.XpForRun(10) == 10 + 5 && Accounts.XpForRun(50) == 50 + 125,
        "XP per run = score + quadratic bonus (longer runs earn more)");
    Check(Accounts.XpForRun(10) > Accounts.XpForRun(5) * 2 - 100 && Accounts.XpForRun(50) > Accounts.XpForRun(10) * 4,
        "XP grows superlinearly with score");
    Check(Accounts.LevelForXp(0) == 0 && Accounts.LevelForXp(99) == 0 && Accounts.LevelForXp(100) == 1
        && Accounts.LevelForXp(Accounts.XpForLevel(10)) == 10 && Accounts.LevelForXp(Accounts.XpForLevel(10) - 1) == 9,
        "level thresholds match the curve");
    Check(Accounts.LevelForXp(long.MaxValue / 4) == Accounts.MaxLevel && Accounts.MaxLevel == 999,
        "level caps at 999");

    var path = Path.Combine(Path.GetTempPath(), $"flappy-xp-unit-{Guid.NewGuid():N}.json");
    var acc = new Accounts(new TestSnapshot(path));
    acc.Signup("Zed", "s3cr3t-pw-test-passphrase");

    Check(acc.AwardXp("Zed", 10) is { XpGained: 15, LevelBefore: 0, LevelAfter: 0 }, "running credits XP to the account");
    Check(acc.AwardXp("zed", 10) is { Xp: 30 }, "XP award is case-insensitive on the name and accumulates");
    Check(acc.AwardXp("Ghost", 10) is null, "guests (no account) earn no XP");

    // Level-up: 100 XP is needed for level 1, and this run pushes well past it.
    long expectedTotal = 30 + Accounts.XpForRun(90);
    Check(acc.AwardXp("Zed", 90) is { LevelBefore: 0, LevelUp: true, Xp: var t } && t == expectedTotal
        && Accounts.LevelForXp(t) > 0,
        "crossing a threshold reports a level-up");

    // Skins: default always equips; the level-10 skin is locked until level 10.
    Check(acc.SetSkin("Zed", "default"), "equipping the default skin works at level 0+");
    Check(!acc.SetSkin("Zed", "pigeon"), "a locked skin cannot be equipped below its unlock level");
    Check(!acc.SetSkin("Zed", "rocket"), "an unknown skin id is rejected");

    // Push past level 10 (cumXp(10) = 3250) with one big run.
    var award = acc.AwardXp("Zed", 250);
    Check(award is { LevelAfter: >= 10 }, "a long run can cross multiple levels");
    Check(acc.SetSkin("Zed", "pigeon"), "the level-10 skin equips once unlocked");

    // "Server restart": XP, level and equipped skin all survive.
    var reloaded = new Accounts(new TestSnapshot(path));
    var p = reloaded.GetProfile("Zed");
    Check(p is { Level: >= 10, Skin: "pigeon" } && p.Xp == reloaded.GetProfile("zed")!.Xp,
        "XP and equipped skin persist across restarts");
    Check(reloaded.GetProfile("Nobody") is null, "unknown accounts have no profile");

    // Special skins: unlocked by an accessory instead of a level, optional
    // to equip, and never forced on the account.
    Check(!acc.SetSkin("Zed", "liopleurodon"), "the special skin stays locked without its accessory");
    acc.UpdateUser("Zed", grantAdmin: false, BirdAccessory.Liopleurodon);
    Check(acc.SetSkin("Zed", "liopleurodon"), "granting the accessory unlocks the special skin");
    Check(acc.GetProfile("Zed") is { Skin: "liopleurodon" }, "the special skin sticks in the profile");
    Check(acc.SetSkin("Zed", Skins.DefaultId), "the special skin is optional: the default bird still equips over it");
    Check(acc.SetSkin("Zed", "liopleurodon"), "the special skin can be equipped again");
    acc.UpdateUser("Zed", grantAdmin: false, BirdAccessory.None);
    Check(acc.GetProfile("Zed") is { Skin: Skins.DefaultId }, "losing the accessory falls back to the default bird");
    File.Delete(path);
}

// ---- explicit admin provisioning and persistence ----
{
    var path = Path.Combine(Path.GetTempPath(), $"flappy-admin-test-{Guid.NewGuid():N}.json");
    var acc = new Accounts(new TestSnapshot(path));
    Check(acc.Signup("Matt", "fixture-password").Error is null && acc.Signup("Greg", "fixture-password").Error is null,
        "default admin signups succeed");
    acc.Signup("Norm", "fixture-password");
    var first = acc.Login("Norm", "fixture-password");
    var other = acc.Login("Norm", "fixture-password");
    using var watching = acc.WatchSession(first.Token, "Norm")!;
    using var independent = acc.WatchSession(other.Token, "Norm")!;
    acc.Logout(first.Token);
    Check(watching.Closed.IsCancellationRequested && !independent.Closed.IsCancellationRequested
        && new Accounts(new TestSnapshot(path)).ResolveSession(first.Token) == null,
        "logout revokes one live session durably and preserves a separate login");
    Check(acc.WatchSession(other.Token, "Norm", requireAdmin: true) == null,
        "an authenticated session must still have admin access when registering an observer");
    Check(!acc.IsAdmin("Matt") && !acc.IsAdmin("GREG") && acc.ProvisionAdmin("Matt", "new").Error != null,
        "historical owner names register normally and provisioning cannot claim an existing account");
    acc.AddAdmin("Matt");
    acc.AddAdmin("Greg");
    Check(!acc.IsAdmin("Norm") && !acc.IsAdmin(null), "ordinary accounts (and guests) are not admins");
    Check(acc.AddAdmin("norm") is { Ok: true, Name: "Norm" }, "an existing account can be promoted");
    Check(acc.IsAdmin("NORM"), "the promotion sticks (case-insensitive lookup)");
    Check(!acc.AddAdmin("Norm").Ok, "promoting an existing admin reports it");
    Check(!acc.AddAdmin("Ghost").Ok, "promoting a nonexistent account is rejected");
    Check(!acc.AddAdmin("  ").Ok, "promoting a blank name is rejected");
    var limits = new Accounts();
    var salt = new byte[16];
    var oldHash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2("short", salt, 100000,
        System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
    var legacy = new MemorySnapshot();
    legacy.Write(JsonSerializer.Serialize(new[] { new Accounts.Account { Name = "LegacyPass",
        PasswordHash = $"pbkdf2$100000${Convert.ToBase64String(salt)}${Convert.ToBase64String(oldHash)}" } }));
    Check(new Accounts(legacy).Login("LegacyPass", "short").Error == null,
        "an existing account can sign in with its pre-policy short password");
    Check(limits.Signup("Small", new string('a', 14)).Error != null &&
        limits.Signup("Minimum", new string('a', 15)).Error == null &&
        limits.Signup("Maximum", new string('a', 128)).Error == null &&
        limits.Login("Maximum", new string('a', 128)).Error == null &&
        limits.Signup("Excess", new string('a', 129)).Error != null, "signup and login handle password length boundaries without truncation");
    Check(acc.RenameUser("Norm", "NewNorm").Error != null, "a live game connection prevents renaming its account");
    var alias = limits.CrewIdentity("Minimum");
    var crew = new CrewRecords();
    var historicalKey = CrewRecords.Key([(alias, "Minimum")]);
    crew.Submit(historicalKey, 13, [CrewRecords.EncodeMember("Minimum", true)]);
    crew.RenameMember("Minimum", "Later");
    Check(crew.Best(historicalKey) == 13 && crew.Top(1)[0].Accounts![0] == "Later",
        "the renamed pilot remains attached to the verified historic roster and original score");
    limits.RenameUser("Minimum", "Later");
    limits.Signup("Minimum", "distinct-account-password");
    Check(alias == limits.CrewIdentity("Later") && alias != limits.CrewIdentity("Minimum"), "renamed and newly reused display names have distinct crew identities");
    var isolated = new Accounts();
    var owner = isolated.ProvisionAdmin("Operator", "fixture-password");
    Check(owner.Error == null && isolated.IsAdmin("Operator") &&
        isolated.Signup("TooLong", new string('p', 129)).Error != null, "offline provisioning creates a privileged account and overlong passwords are rejected");
    for (int attempt = 0; attempt < 30; attempt++) isolated.Login("Operator", "incorrect");
    Check(isolated.Login("Operator", "incorrect").Limited && isolated.ResolveSession(owner.Token) == "Operator",
        "per-account authentication limit leaves existing session access responsive");
    Check(acc.AdminNames().SequenceEqual(new[] { "Greg", "Matt", "Norm" }),
        "AdminNames lists every admin, alphabetical");
    Check(acc.GetProfile("Matt") is { Admin: true } && acc.GetProfile("Norm") is { Admin: true },
        "the profile carries the admin flag");

    // "Server restart": the flags survive.
    var reloaded = new Accounts(new TestSnapshot(path));
    Check(reloaded.IsAdmin("Matt") && reloaded.IsAdmin("Norm") && !reloaded.IsAdmin("Ghost"),
        "admin flags survive a restart");

    // Restore must preserve a cleared privilege flag.
    var seedPath = Path.Combine(Path.GetTempPath(), $"flappy-admin-seed-{Guid.NewGuid():N}.json");
    File.WriteAllText(seedPath, """[{"Name":"Matt","PasswordHash":"x","Admin":false}]""");
    Check(!new Accounts(new TestSnapshot(seedPath)).IsAdmin("Matt"),
        "a restart preserves an explicitly unprivileged owner name");
    File.Delete(seedPath);
    File.Delete(path);
}

// ---- flap counter: accumulates in memory and persists through restarts ----
{
    var path = Path.Combine(Path.GetTempPath(), $"flappy-stats-test-{Guid.NewGuid():N}.json");
    using (var stats = new Stats(new TestSnapshot(path)))
    {
        Check(stats.Flaps == 0, "a fresh flap counter starts at zero");
        // Per-player counters behind the profile page: flaps, rounds, wins,
        // pipes â€” keyed case-insensitively, like the leaderboards.
        stats.RecordFlaps("Matt", 3);
        stats.RecordFlaps("matt", 2);
        Check(stats.Flaps == 5, "flaps accumulate in the global total");
        stats.RecordRound("Matt", 4, won: true);
        Check(stats.GetUser("MATT") is { Flaps: 5, Rounds: 1, Wins: 1, Pipes: 4 },
            "per-player counters accumulate case-insensitively");
        stats.Flush();
    }
    using (var reloaded = new Stats(new TestSnapshot(path)))
    {
        Check(reloaded.Flaps == 5, "the flap total survives a restart");
        Check(reloaded.GetUser("Matt") is { Flaps: 5, Rounds: 1, Wins: 1, Pipes: 4 },
            "per-player counters survive a restart");
    }
    File.Delete(path);
}

await CheckStore();
async Task CheckStore()
{
    // HTTP surface: catalog, me-with-level, score awards XP, skin equip is
    // validated server-side against the session's account.
    var accountsPath = Path.Combine(Path.GetTempPath(), $"flappy-xp-http-{Guid.NewGuid():N}.json");
    var lbPath = Path.Combine(Path.GetTempPath(), $"flappy-lb-xp-{Guid.NewGuid():N}.json");
    var chatPath = Path.Combine(Path.GetTempPath(), $"flappy-chat-xp-{Guid.NewGuid():N}.json");
    var recordsPath = Path.Combine(Path.GetTempPath(), $"flappy-crew-http-{Guid.NewGuid():N}.json");
    var accounts = new Accounts(new TestSnapshot(accountsPath));
    var records = new CrewRecords(new TestSnapshot(recordsPath));
    records.Submit(CrewRecords.Key([("Flyer", "Flyer"), (null, "Wing")]), 6, ["Wing", "Flyer"]);
    var app = Bootstrap.Create(url: "http://127.0.0.1:0",
        leaderboard: new Leaderboard(new TestSnapshot(lbPath)),
        chat: new Chat(new TestSnapshot(chatPath)),
        accounts: accounts, records: records);
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    using var http = new GameTestClient { BaseAddress = new Uri(url) };

    var skins = await http.GetStringAsync("/api/skins");
    using var skinsDoc = JsonDocument.Parse(skins);
    var catalog = skinsDoc.RootElement.GetProperty("skins").EnumerateArray().ToList();
    Check(catalog.Any(s => s.GetProperty("id").GetString() == "default" && s.GetProperty("unlockLevel").GetInt32() == 0)
        && catalog.Any(s => s.GetProperty("id").GetString() == "pigeon" && s.GetProperty("unlockLevel").GetInt32() == 10)
        && catalog.Any(s => s.GetProperty("id").GetString() == "goose" && s.GetProperty("unlockLevel").GetInt32() == 55),
        "GET /api/skins serves the catalog with unlock levels");
    Check(catalog.Count > 0 && catalog[0].GetProperty("id").GetString() == "liopleurodon"
        && catalog[0].GetProperty("special").GetBoolean()
        && catalog[0].GetProperty("requiresAccessory").GetInt32() == (int)BirdAccessory.Liopleurodon,
        "the catalog leads with the accessory-gated special Liopleurodon skin");

    await http.PostAsync("/api/auth/signup",
        new StringContent("""{"name":"Flyer","password":"pw12345-test-passphrase"}""", Encoding.UTF8, "application/json"));

    var me = JsonDocument.Parse(await http.GetStringAsync("/api/auth/me")).RootElement;
    Check(me.GetProperty("name").GetString() == "Flyer" && me.GetProperty("level").GetInt32() == 0
        && me.GetProperty("skin").GetString() == "default",
        "me reports level and skin for a signed-in account");

    Task<HttpResponseMessage> Customize(string item, string action) =>
        http.PostAsJsonAsync("/api/auth/customization", new { item, action });

    using var noFunds = await Customize("cloud-cap", "buy");
    using var shortage = JsonDocument.Parse(await noFunds.Content.ReadAsStringAsync());
    Check(shortage.RootElement.GetProperty("code").GetString() == "insufficient_coins"
        && shortage.RootElement.GetProperty("balance").GetInt64() == 0, "a declined cosmetic purchase reports the wallet shortfall");
    using var noOwnership = await Customize("cloud-cap", "equip");
    Check(noFunds.StatusCode == HttpStatusCode.BadRequest && noOwnership.StatusCode == HttpStatusCode.BadRequest,
        "the customization endpoint requires funds to buy and ownership to equip");
    Check(accounts.AwardXp("Flyer", 10, Guid.NewGuid(), earnsXp: false) is { CoinsGained: 0 }
        && accounts.AwardXp("Flyer", 11, Guid.NewGuid(), earnsXp: false) is { CoinsGained: 3 },
        "solo coins start at pipe 11");
    accounts.UpdateUser("Flyer", false, BirdAccessory.None, coins: 360);
    var purchases = await Task.WhenAll(Customize("cloud-cap", "buy"), Customize("cloud-cap", "buy"));
    foreach (var purchase in purchases)
    {
        using (purchase)
        {
            var wallet = JsonDocument.Parse(await purchase.Content.ReadAsStringAsync()).RootElement;
            Check(purchase.IsSuccessStatusCode && wallet.GetProperty("coins").GetInt64() == 10
                && wallet.GetProperty("owned").GetArrayLength() == 1, "concurrent purchase retries debit the wallet only once");
        }
    }
    using var equip = await Customize("cloud-cap", "equip");
    Check(equip.IsSuccessStatusCode
        && accounts.GetProfile("Flyer")?.VisibleAccessories == BirdAccessory.CloudCap, "purchased accessories equip via HTTP");

    var locked = await http.PostAsync("/api/auth/skin",
        new StringContent("""{"skin":"pigeon"}""", Encoding.UTF8, "application/json"));
    Check(!locked.IsSuccessStatusCode, "equipping a locked skin is rejected over HTTP");

    accounts.AwardXp("Flyer", 250);
    var unlocked = await http.PostAsync("/api/auth/skin",
        new StringContent("""{"skin":"pigeon"}""", Encoding.UTF8, "application/json"));
    Check(unlocked.IsSuccessStatusCode, "equipping the level-10 skin succeeds once unlocked");

    var me2 = JsonDocument.Parse(await http.GetStringAsync("/api/auth/me")).RootElement;
    Check(me2.GetProperty("level").GetInt32() >= 10 && me2.GetProperty("skin").GetString() == "pigeon",
        "me reflects the new level and equipped skin");

    // The special skin is accessory-gated, not level-gated: Flyer is past
    // level 10 but still cannot equip it until the accessory lands.
    var specialLocked = await http.PostAsync("/api/auth/skin",
        new StringContent("""{"skin":"liopleurodon"}""", Encoding.UTF8, "application/json"));
    Check(!specialLocked.IsSuccessStatusCode, "equipping the special skin without the accessory is rejected");
    accounts.UpdateUser("Flyer", grantAdmin: false, BirdAccessory.Liopleurodon);
    var specialEquipped = await http.PostAsync("/api/auth/skin",
        new StringContent("""{"skin":"liopleurodon"}""", Encoding.UTF8, "application/json"));
    Check(specialEquipped.IsSuccessStatusCode, "equipping the special skin succeeds with the accessory");
    var backToDefault = await http.PostAsync("/api/auth/skin",
        new StringContent("""{"skin":"default"}""", Encoding.UTF8, "application/json"));
    Check(backToDefault.IsSuccessStatusCode, "the special skin is optional: default still equips over it");

    using (var guest = new GameTestClient { BaseAddress = new Uri(url) })
    {
        await guest.PostAsync("/api/auth/signup",
            new StringContent("""{"name":"Other","password":"pw12345-test-passphrase"}""", Encoding.UTF8, "application/json"));
        accounts.AwardXp("Other", 247);
        await guest.PostAsync("/api/auth/logout", null);
        await guest.PostAsync("/api/score",
            new StringContent("""{"name":"Other","score":500}""", Encoding.UTF8, "application/json"));
        using var levelDoc = JsonDocument.Parse(await guest.GetStringAsync("/api/leaderboard?category=level"));
        var levels = levelDoc.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Check(levels.Length == 2 && levels[0].GetProperty("name").GetString() == "Flyer"
            && levels[0].GetProperty("level").GetInt32() == levels[1].GetProperty("level").GetInt32()
            && levels[1].GetProperty("xp").GetInt64() == Accounts.XpForRun(247)
            && !levels[0].TryGetProperty("passwordHash", out _),
            "level rankings break ties with XP and a guest post cannot award XP to a claimed account");
        using var enduranceDoc = JsonDocument.Parse(await guest.GetStringAsync("/api/leaderboard?category=endurance"));
        var crews = enduranceDoc.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Check(crews.Length == 1 && crews[0].GetProperty("score").GetInt32() == 6
            && crews[0].GetProperty("members").EnumerateArray().Select(e => e.GetString()).SequenceEqual(new[] { "Flyer", "Wing" }),
            "Endurance exposes the crew's shared score and roster");
    }

    using (var operatorHttp = new GameTestClient { BaseAddress = new Uri(url) })
    {
        var op = accounts.ProvisionAdmin("Storekeeper", "store-fixture-passphrase");
        operatorHttp.DefaultRequestHeaders.Add("Cookie", $"{Accounts.CookieName}={op.Token}");
        const string path = "/api/admin/store/berry-beanie";
        var edit = new { expectedPrice = 450, price = 6 };
        Check((await http.PutAsJsonAsync(path, edit)).StatusCode == HttpStatusCode.Forbidden,
            "only admins can change store prices");
        Check((await operatorHttp.PutAsJsonAsync("/api/admin/store/classic", edit)).StatusCode == HttpStatusCode.NotFound
            && (await operatorHttp.PutAsJsonAsync(path, new { expectedPrice = 450, price = -1 })).StatusCode == HttpStatusCode.BadRequest,
            "the starter theme and invalid prices are rejected");
        (await operatorHttp.PutAsJsonAsync(path, edit)).EnsureSuccessStatusCode();
        Check((await operatorHttp.PutAsJsonAsync(path, new { expectedPrice = 450, price = 2 })).StatusCode == HttpStatusCode.Conflict,
            "a stale store editor cannot overwrite a newer price");
        var shop = JsonDocument.Parse(await http.GetStringAsync("/api/customization")).RootElement.GetProperty("items");
        Check(shop.EnumerateArray().Single(i => i.GetProperty("id").GetString() == "berry-beanie").GetProperty("price").GetInt32() == 6,
            "the player catalog immediately serves the edited price");
        Check(!(await Customize("berry-beanie", "buy")).IsSuccessStatusCode && accounts.GetWallet("Flyer")!.Coins == 10,
            "an old catalog cannot charge a different price");
        (await http.PostAsJsonAsync("/api/auth/customization", new { item = "berry-beanie", action = "buy", expectedPrice = 6 })).EnsureSuccessStatusCode();
        Check(accounts.GetWallet("Flyer")!.Coins == 4, "a confirmed purchase debits the edited coin price");
        var batch = new { winter = new { expectedPrice = 800, price = 0 }, underwater = new { expectedPrice = 700, price = 25 } };
        Check((await operatorHttp.PutAsJsonAsync("/api/admin/store", batch)).StatusCode == HttpStatusCode.Conflict
            && accounts.Catalog.Single(i => i.Id == "winter").Price == 800, "a price conflict preserves every item in a Store save");
        (await operatorHttp.PutAsJsonAsync("/api/admin/store", batch with { underwater = new { expectedPrice = 800, price = 25 } })).EnsureSuccessStatusCode();
        Check(accounts.Audit.Page(null).Any(e => e.Target == "Store" && e.Fields.Contains("Winter: 800 -> 0") &&
            e.Fields.Contains("Underwater: 800 -> 25")), "one Store save audits both updated prices");
        (await http.PostAsJsonAsync("/api/auth/customization", new { item = "winter", action = "buy", expectedPrice = 0 })).EnsureSuccessStatusCode();
        (await operatorHttp.PutAsJsonAsync("/api/admin/store/winter", new { expectedPrice = 0, price = 800 })).EnsureSuccessStatusCode();
        Check((await Customize("winter", "equip")).IsSuccessStatusCode && accounts.GetWallet("Flyer")!.Coins == 4,
            "claiming a zero-coin item preserves ownership when its price rises");
        Check(accounts.Audit.Page(null).Any(e => e.Actor == "Storekeeper" && e.Target == "Berry Beanie" &&
            e.Result == "Succeeded" && e.Fields == "Price: 450 -> 6 coins"), "store audit records the admin, item and committed price change");

        var hats = accounts.Catalog.Where(i => i.Category == "hats").Select(i => i.Id).ToArray();
        var otherAccessories = accounts.Catalog.Where(i => i.Category is "glasses" or "handhelds").Select(i => i.Id).ToArray();
        var legacyOrder = Customization.OrderStoreItems(Customization.Items, new Dictionary<string, string[]>
        {
            ["accessories"] = ["berry-beanie", "lantern", "cloud-cap", "dawnblade"]
        });
        Check(legacyOrder.Where(i => i.Category == "hats").Take(2).Select(i => i.Id).SequenceEqual(["berry-beanie", "cloud-cap"])
            && legacyOrder.Where(i => i.Category == "handhelds").Take(2).Select(i => i.Id).SequenceEqual(["lantern", "dawnblade"]),
            "existing accessory orders carry over to each new category");
        var themes = accounts.Catalog.Where(i => i.Slot == "theme").Select(i => i.Id).ToArray();
        var trails = accounts.Catalog.Where(i => i.Slot == "trail").Select(i => i.Id).ToArray();
        var reorderedThemes = themes.Reverse().ToArray();
        var orderEdit = new
        {
            prices = new Dictionary<string, object> { ["berry-beanie"] = new { expectedPrice = 6, price = 12 } },
            orders = new { themes = new { expected = themes, itemIds = reorderedThemes } }
        };
        const string store = "/api/admin/store";
        var packEdit = new { packs = new Dictionary<string, object> {
            ["coin-pocketCoins"] = new { expected = 500, value = 750 },
            ["coin-pocketUsd"] = new { expected = .99m, value = 1.49m },
            ["coin-pocketSaleUsd"] = new { expected = 0m, value = 1.19m }
        } };
        Check((await http.PatchAsJsonAsync(store, packEdit)).StatusCode == HttpStatusCode.Forbidden,
            "pack prices and amounts require an admin");
        foreach (var (key, value) in new[] { ("coin-pocketCoins", 1.5m), ("coin-pocketCoins", 0m), ("coin-pocketUsd", .001m), ("coin-pocketUsd", 0m) })
        {
            var invalid = new Dictionary<string, object>(packEdit.packs) { [key] = new { expected = key.EndsWith("Usd") ? .99m : 500m, value } };
            Check((await operatorHttp.PatchAsJsonAsync(store, new { packs = invalid })).StatusCode == HttpStatusCode.BadRequest,
                "invalid coin pack values reject the whole edit");
        }
        (await operatorHttp.PatchAsJsonAsync(store, packEdit)).EnsureSuccessStatusCode();
        using var packCatalog = JsonDocument.Parse(await http.GetStringAsync("/api/customization"));
        var pocket = packCatalog.RootElement.GetProperty("coinPacks").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "coin-pocket");
        Check(pocket.GetProperty("coins").GetInt32() == 750 && pocket.GetProperty("priceUsd").GetDecimal() == 1.49m
            && pocket.GetProperty("salePriceUsd").GetDecimal() == 1.19m
            && (await operatorHttp.PatchAsJsonAsync(store, packEdit)).StatusCode == HttpStatusCode.Conflict
            && accounts.Audit.Page(null).Any(e => e.Actor == "Storekeeper" && e.Result == "Succeeded"
                && e.Fields.Contains("Coin Pocket Price (USD)") && e.Fields.Contains("Coins per pack") && e.Fields.Contains("Sale price")),
            "pack edits reach the public preview, reject stale saves and record both changes in the audit log");
        Task<HttpResponseMessage> EditPrice(string key, decimal expected, decimal value) => operatorHttp.PatchAsJsonAsync(store,
            new { packs = new Dictionary<string, object> { [key] = new { expected, value } } });
        (await EditPrice("coinStoreEnabled", 1, 0)).EnsureSuccessStatusCode();
        using var closedShop = JsonDocument.Parse(await http.GetStringAsync("/api/customization"));
        using var adminShop = JsonDocument.Parse(await operatorHttp.GetStringAsync(store));
        Check(!closedShop.RootElement.GetProperty("coinStoreEnabled").GetBoolean()
            && closedShop.RootElement.GetProperty("coinPacks").GetArrayLength() == 0
            && closedShop.RootElement.GetProperty("items").GetArrayLength() > 0
            && adminShop.RootElement.GetProperty("packFields").EnumerateArray().Any(f => f.GetProperty("key").GetString() == "coin-pocketUsd")
            && (await http.GetAsync(store)).StatusCode == HttpStatusCode.Forbidden,
            "disabling the Coin Store hides public packs while preserving cosmetics and administrator editing");
        (await EditPrice("coinStoreEnabled", 0, 1)).EnsureSuccessStatusCode();
        using var reopenedShop = JsonDocument.Parse(await http.GetStringAsync("/api/customization"));
        Check(reopenedShop.RootElement.GetProperty("coinStoreEnabled").GetBoolean()
            && reopenedShop.RootElement.GetProperty("coinPacks").GetArrayLength() == 3
            && accounts.Audit.Page(null).Any(e => e.Result == "Succeeded" && e.Fields.Contains("Enable Coin Store")),
            "reopening the Coin Store restores the packs and records the change");
        Check((await EditPrice("coin-pocketSaleUsd", 1.19m, 1.49m)).StatusCode == HttpStatusCode.BadRequest
            && (await EditPrice("coin-pocketUsd", 1.49m, .99m)).StatusCode == HttpStatusCode.BadRequest,
            "changes to either price must keep the sale below the regular price");
        (await EditPrice("coin-pocketSaleUsd", 1.19m, 0m)).EnsureSuccessStatusCode();
        using var clearedCatalog = JsonDocument.Parse(await http.GetStringAsync("/api/customization"));
        var cleared = clearedCatalog.RootElement.GetProperty("coinPacks").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "coin-pocket");
        Check(cleared.GetProperty("priceUsd").GetDecimal() == 1.49m && cleared.GetProperty("salePriceUsd").ValueKind == JsonValueKind.Null,
            "clearing a sale restores the regular-only display");
        Check((await Customize("coin-pocket", "buy")).StatusCode == HttpStatusCode.BadRequest && accounts.GetWallet("Flyer")!.Coins == 4,
            "a preview pack cannot be purchased or credited through the cosmetic shop");
        Check((await http.PatchAsJsonAsync(store, orderEdit)).StatusCode == HttpStatusCode.Forbidden,
            "only admins can change Store order");
        var duplicate = reorderedThemes.ToArray();
        duplicate[0] = duplicate[1];
        Check((await operatorHttp.PatchAsJsonAsync(store, orderEdit with
        {
            orders = new { themes = new { expected = themes, itemIds = duplicate } }
        })).StatusCode == HttpStatusCode.BadRequest && accounts.Catalog.Single(i => i.Id == "berry-beanie").Price == 6,
            "an invalid order rejects the price edit in the same save");
        (await operatorHttp.PatchAsJsonAsync(store, orderEdit)).EnsureSuccessStatusCode();
        using var orderedShop = JsonDocument.Parse(await http.GetStringAsync("/api/customization"));
        Check(orderedShop.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .SequenceEqual(hats.Concat(otherAccessories).Concat(trails).Concat(reorderedThemes)), "the public catalog follows the saved theme order, including Classic");
        Check((await operatorHttp.PatchAsJsonAsync(store, orderEdit with
        {
            prices = new Dictionary<string, object> { ["berry-beanie"] = new { expectedPrice = 12, price = 13 } }
        })).StatusCode == HttpStatusCode.Conflict && accounts.Catalog.Single(i => i.Id == "berry-beanie").Price == 12,
            "a stale order rejects the price edit in the same save");
        (await operatorHttp.PatchAsJsonAsync(store, new
        {
            orders = new { hats = new { expected = hats, itemIds = hats.Reverse().ToArray() } }
        })).EnsureSuccessStatusCode();
        Check(accounts.Catalog.Select(i => i.Id).SequenceEqual(hats.Reverse().Concat(otherAccessories).Concat(trails).Concat(reorderedThemes))
            && accounts.Audit.Page(null).Any(e => e.Action == "PATCH /api/admin/store" && e.Result == "Succeeded" &&
                e.Fields.Contains("Themes order") && e.Fields.Contains("Berry Beanie: 6 -> 12 coins")),
            "an order-only save preserves the other category, and the audit records combined edits");
        var walletEdit = new { name = "Flyer", accessories = 4, coins = 3000, expectedCoins = 4 };
        Check((await http.PutAsJsonAsync("/api/admin/users", walletEdit)).StatusCode == HttpStatusCode.Forbidden,
            "coin balance edits require an admin");
        (await operatorHttp.PutAsJsonAsync("/api/admin/users", walletEdit)).EnsureSuccessStatusCode();
        Check((await operatorHttp.PutAsJsonAsync("/api/admin/users", walletEdit)).StatusCode == HttpStatusCode.Conflict
            && accounts.GetWallet("Flyer")!.Coins == 3000, "a stale admin cannot overwrite wallet activity");
        foreach (var (id, price) in new[] { ("star-shades", 450), ("shark-fin", 400), ("antenna-headband", 500),
            ("pinwheel", 500), ("paper-planes", 700) })
        {
            (await http.PostAsJsonAsync("/api/auth/customization", new { item = id, action = "buy", expectedPrice = price })).EnsureSuccessStatusCode();
            (await Customize(id, "equip")).EnsureSuccessStatusCode();
        }
        Check(accounts.GetWallet("Flyer")!.Equipped == (BirdAccessory.StarShades | BirdAccessory.AntennaHeadband |
            BirdAccessory.Pinwheel | BirdAccessory.PaperPlanes), "new cosmetics equip together and replacing a hat affects only the head slot");
        var ruleEdit = new { rewards = new { hardCap = new { expected = 25, value = 7 }, levelCoins = new { expected = 25, value = 13 },
            hardXp = new { expected = 1.5m, value = 1.75m }, hardCoins = new { expected = 1.5m, value = .8m } } };
        var previous = accounts.RewardsFor("hard");
        (await operatorHttp.PatchAsJsonAsync(store, ruleEdit)).EnsureSuccessStatusCode();
        var rules = accounts.RewardsFor("hard");
        Check(previous == new RunRewards(25, 1.5m, 25, 1.5m) && rules == new RunRewards(7, 1.75m, 13, .8m)
            && accounts.RewardsFor("quick") is { XpMultiplier: 1.2m, CoinMultiplier: 1.2m }
            && accounts.RewardsFor("ranked") is { XpMultiplier: 2m, CoinMultiplier: 2m }
            && accounts.RewardsFor("private") is { XpMultiplier: .5m, CoinMultiplier: .5m }
            && accounts.RewardsFor("easy") is { XpMultiplier: 1m, CoinMultiplier: 1m },
            "reward changes apply to new runs and preserve other mode multipliers");
        Check((await operatorHttp.PatchAsJsonAsync(store, ruleEdit)).StatusCode == HttpStatusCode.Conflict
            && accounts.Audit.Page(null).Any(e => e.Result == "Succeeded" && e.Fields.Contains("Maximum pipe coins")
                && e.Fields.Contains("XP multiplier")), "Store reward changes are audited and reject stale edits");
        accounts.UpdateUser("Flyer", false, BirdAccessory.None, xp: Accounts.XpForLevel(10) - 1, coins: 0);
        var receipt = Guid.NewGuid();
        var live = accounts.CoinProgress("Flyer", 1, 250, false, rules)!;
        Check(accounts.CoinProgress("Flyer", 1, 11, false, rules)!.Earned == 2
            && accounts.CoinProgress("Flyer", 1, 11, true, accounts.RewardsFor("ranked"))!.Earned == 8,
            "live coins use the mode rate and round down before hitting the cap");
        var award = accounts.AwardXp("Flyer", 250, receipt, rules: rules)!;
        var progress = award.Progress();
        Check(live.Earned == 7 && progress.XpGained == (long)(Accounts.XpForRun(250) * 1.75m)
            && progress.UnlockedSkins.Contains("Pigeon") && progress.LevelBonus == (long)((progress.Level - 9) * 13 * .8m)
            && progress.CoinsGained == live.Earned + progress.LevelBonus && accounts.AwardXp("Flyer", 250, receipt, rules: rules) == null,
            "multi-level rewards include actual skin unlocks, respect the mode cap, and credit once");
    }

    await app.StopAsync();
    File.Delete(accountsPath);
    File.Delete(lbPath);
    File.Delete(chatPath);
    File.Delete(recordsPath);
}

// ============ 8. server-synced settings: per-account, clamped, persistent ============

{
    var settingsPath = Path.Combine(Path.GetTempPath(), $"flappy-settings-{Guid.NewGuid():N}.json");
    var accountsPath = Path.Combine(Path.GetTempPath(), $"flappy-acc-settings-{Guid.NewGuid():N}.json");
    var settings = new Settings(new TestSnapshot(settingsPath));
    var app = Bootstrap.Create(url: "http://127.0.0.1:0",
        accounts: new Accounts(new TestSnapshot(accountsPath)), settings: settings);
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

    // Guests have no account to key settings on: both endpoints are signed-in only.
    using (var guest = new GameTestClient { BaseAddress = new Uri(url) })
    {
        Check((await guest.GetAsync("/api/settings/me")).StatusCode == HttpStatusCode.Unauthorized,
            "reading settings rejects guests");
        Check((await guest.PostAsync("/api/settings/me",
            new StringContent("""{"music":10}""", Encoding.UTF8, "application/json"))).StatusCode == HttpStatusCode.Unauthorized,
            "writing settings rejects guests");
    }

    var cookies = new CookieContainer();
    using var http = new GameTestClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = new Uri(url) };
    await http.PostAsync("/api/auth/signup",
        new StringContent("""{"name":"Flyer","password":"hunter2-test-passphrase"}""", Encoding.UTF8, "application/json"));

    // An account that never saved anything reads back the client's defaults.
    var fresh = JsonDocument.Parse(await http.GetStringAsync("/api/settings/me")).RootElement;
    Check(fresh.GetProperty("music").GetInt32() == 100 && fresh.GetProperty("sfx").GetInt32() == 100
        && fresh.GetProperty("fps").GetBoolean() && fresh.GetProperty("liveScores").GetBoolean()
        && fresh.GetProperty("flapSounds").GetBoolean() && fresh.GetProperty("otherFlapSounds").GetBoolean()
        && !fresh.GetProperty("muted").GetBoolean(),
        "an account that never saved reads back the defaults");

    // A saved bundle is stored per account and echoed back; volumes clamp to
    // the slider range the same way the client sliders enforce.
    var savedRes = await http.PostAsync("/api/settings/me",
        new StringContent("""{"music":40,"sfx":500,"fps":false,"liveScores":false,"flapSounds":false,"muted":true}""",
            Encoding.UTF8, "application/json"));
    var saved = JsonDocument.Parse(await savedRes.Content.ReadAsStringAsync()).RootElement;
    Check(saved.GetProperty("music").GetInt32() == 40 && saved.GetProperty("sfx").GetInt32() == 100
        && !saved.GetProperty("fps").GetBoolean() && !saved.GetProperty("liveScores").GetBoolean()
        && !saved.GetProperty("flapSounds").GetBoolean() && !saved.GetProperty("otherFlapSounds").GetBoolean()
        && saved.GetProperty("muted").GetBoolean(),
        "saved settings are stored per-account with volumes clamped");
    Check(JsonDocument.Parse(await http.GetStringAsync("/api/settings/me")).RootElement
        .GetProperty("music").GetInt32() == 40, "the server serves back the saved settings");

    // Settings are per-account: a second account keeps its own copy.
    using (var other = new GameTestClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(url) })
    {
        await other.PostAsync("/api/auth/signup",
            new StringContent("""{"name":"Wing","password":"hunter2-test-passphrase"}""", Encoding.UTF8, "application/json"));
        Check(JsonDocument.Parse(await other.GetStringAsync("/api/settings/me")).RootElement
            .GetProperty("music").GetInt32() == 100,
            "a different account still reads the defaults");
        await other.PostAsync("/api/settings/me",
            new StringContent("""{"music":7}""", Encoding.UTF8, "application/json"));
        Check(JsonDocument.Parse(await other.GetStringAsync("/api/settings/me")).RootElement
            .GetProperty("music").GetInt32() == 7, "one account's settings save independently");
    }
    Check(JsonDocument.Parse(await http.GetStringAsync("/api/settings/me")).RootElement
        .GetProperty("music").GetInt32() == 40, "saving for one account leaves the other's alone");
    Check(settings.Get("FLYER").Music == 40, "settings keys are case-insensitive, like the rest of the server");

    // "Server restart": a fresh Settings over the same file serves the bundle back.
    Check(new Settings(new TestSnapshot(settingsPath)).Get("Flyer") is { Music: 40, Sfx: 100, Fps: false, Muted: true },
        "settings survive a server restart");
    var flapSettings = await http.PostAsJsonAsync("/api/settings/me", new { flapSounds = true, otherFlapSounds = false });
    Check(flapSettings.IsSuccessStatusCode && new Settings(new TestSnapshot(settingsPath)).Get("Flyer") is
        { FlapSounds: true, OtherFlapSounds: false }, "local and other-player flap settings persist independently");
    var legacySettings = await http.PostAsJsonAsync("/api/settings/me", new { flapSounds = true });
    Check(legacySettings.IsSuccessStatusCode && !new Settings(new TestSnapshot(settingsPath)).Get("Flyer").OtherFlapSounds,
        "a settings save from an older client preserves the other-player flap preference");

    await app.StopAsync();
    File.Delete(settingsPath);
    File.Delete(accountsPath);
}

// ============ 9. competitive: Glicko-2 math, bird ranks, ratings store ============
{
    var fresh = Glicko2State.Fresh;
    Check(fresh.Rating == 1500 && fresh.Rd == 350 && fresh.Vol == 0.06,
        "a new competitive player starts at 1500 / 350 / 0.06");

    // A round with no opponents (solo admin force-start) moves nothing.
    Check(fresh.Update([]).Rating == fresh.Rating, "a solo round moves no rating");

    // Two identical players: the winner climbs, the loser falls â€” by the same
    // amount, and both become more certain about their strength.
    var opp = fresh;
    var win = fresh.Update([(opp, 1.0)]);
    var loss = fresh.Update([(opp, 0.0)]);
    Check(win.Rating > fresh.Rating && loss.Rating < fresh.Rating
        && Math.Abs((win.Rating - fresh.Rating) - (fresh.Rating - loss.Rating)) < 1e-9
        && win.Rd < fresh.Rd && loss.Rd < fresh.Rd,
        "symmetric players exchange rating symmetrically and both firm up");

    // Beating a much stronger player is worth more than beating an equal one.
    var strong = new Glicko2State(1800, 100, 0.06);
    Check(fresh.Update([(strong, 1.0)]).Rating - fresh.Rating > win.Rating - fresh.Rating,
        "an upset against a higher-rated player moves the rating more");

    var underdog = new Glicko2State(1316.2, 350, 0.06);
    var favorite = new Glicko2State(1850.3, 350, 0.06);
    var upset = underdog.Update([(favorite, 1.0)]);
    Check(Math.Abs(upset.Rating - 1670.2001) < 0.001 && Math.Abs(upset.Vol - 0.060002883) < 1e-8,
        "a large upset keeps the initial log variance fixed throughout the solver");

    // An all-draw round among equals holds the rating exactly.
    Check(Math.Abs(fresh.Update([(fresh, 0.5), (fresh, 0.5)]).Rating - fresh.Rating) < 1e-9,
        "a drawn round among equals holds the rating");

    // The bird ladder: ten tiers at their rating thresholds.
    Check(BirdRanks.All.Count == 10
        && BirdRanks.For(0).Id == "sparrow" && BirdRanks.For(1099).Id == "sparrow"
        && BirdRanks.For(1100).Id == "wren" && BirdRanks.For(1500).Id == "toucan"
        && BirdRanks.For(1899).Id == "peacock" && BirdRanks.For(1900).Id == "albatross"
        && BirdRanks.For(5000).Id == "albatross",
        "the bird ladder has ten tiers at their rating thresholds");

    // The ratings store: persistence, case-insensitive names, leaderboard.
    var dir = Directory.CreateTempSubdirectory("flappy-ratings-");
    try
    {
        var path = Path.Combine(dir.FullName, "ratings.json");
        var ratings = new Ratings(new TestSnapshot(path));
        var update = ratings.ApplyRound("Alice", [(new Glicko2State(1400, 150, 0.06), 1.0)]);
        Check(update.Delta > 0 && update.After.Rating > update.Before.Rating
            && update.RankBefore.Id == "toucan",
            "ApplyRound moves and reports one player's rating");
        ratings.ApplyRound("bob", [(new Glicko2State(1500, 350, 0.06), 0.5)]);

        var reloaded = new Ratings(new TestSnapshot(path));
        Check(reloaded.Games("Alice") == 1 && reloaded.Games("BOB") == 1
            && Math.Abs(reloaded.Get("Alice").Rating - Math.Round(update.After.Rating, 1)) < 1e-9,
            "ratings survive a restart and keys are case-insensitive");
        var top = reloaded.Top(10);
        Check(top.Count == 2 && top[0].Name == "Alice" && top[1].Name == "bob"
            && top[0].Rating > top[1].Rating,
            "the competitive leaderboard sorts by rating");
    }
    finally { dir.Delete(recursive: true); }
}

// The HTTP surface: the rank ladder, the auth snapshot's rating fields, and
// the competitive leaderboard category.
{
    var dir = Directory.CreateTempSubdirectory("flappy-competitive-api-");
    try
    {
        var ratings = new Ratings(new TestSnapshot(Path.Combine(dir.FullName, "ratings.json")));
        var app = Bootstrap.Create(url: "http://127.0.0.1:0",
            leaderboard: new Leaderboard(new TestSnapshot(Path.Combine(dir.FullName, "scores.json"))),
            chat: new Chat(new TestSnapshot(Path.Combine(dir.FullName, "chat.json"))),
            accounts: new Accounts(new TestSnapshot(Path.Combine(dir.FullName, "accounts.json"))),
            stats: new Stats(new TestSnapshot(Path.Combine(dir.FullName, "flaps.json"))),
            ratings: ratings);
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var http = new GameTestClient(new HttpClientHandler { CookieContainer = new CookieContainer() })
            { BaseAddress = new Uri(url) };
        await http.PostAsync("/api/auth/signup",
            new StringContent("""{"name":"Racer","password":"pw12345-test-passphrase"}""", Encoding.UTF8, "application/json"));

        var ranks = JsonDocument.Parse(await http.GetStringAsync("/api/ranks")).RootElement;
        Check(ranks.GetProperty("ranks").GetArrayLength() == 10, "GET /api/ranks serves the ten-bird ladder");

        var me = JsonDocument.Parse(await http.GetStringAsync("/api/auth/me")).RootElement;
        Check(me.GetProperty("rating").GetDouble() == Glicko2State.DefaultRating
            && me.GetProperty("rank").GetString() == "Toucan"
            && me.GetProperty("ratedGames").GetInt32() == 0,
            "the auth snapshot carries the competitive rating");

        var board = JsonDocument.Parse(await http.GetStringAsync("/api/leaderboard?category=competitive")).RootElement;
        Check(board.GetProperty("entries").GetArrayLength() == 0, "the competitive board starts empty");

        var post = await http.PostAsJsonAsync("/api/chat", new { text = "Rank check" });
        using var posted = JsonDocument.Parse(await post.Content.ReadAsStringAsync());
        Check(posted.RootElement.GetProperty("rank").GetString() == "Toucan",
            "chat posts include the account's starting rank");

        var updated = ratings.ApplyRound("Racer", new[] { (Glicko2State.Fresh, 1.0) });
        using var history = JsonDocument.Parse(await http.GetStringAsync("/api/chat"));
        var message = history.RootElement.GetProperty("messages")[0];
        Check(updated.RankAfter.Name != "Toucan" && message.GetProperty("rank").GetString() == updated.RankAfter.Name,
            "chat history shows the current rank after a promotion");

        await app.StopAsync();
    }
    finally { dir.Delete(recursive: true); }
}

// ============ 9c. competitive matchmaking end-to-end over /ws?track=ranked ============
// The real pipeline: two signed-in browsers connect to the ranked track, the
// matchmaker queues them, reports the search, places them in one lobby, and
// the rated round plays out over real WebSockets.
{
    var dir = Directory.CreateTempSubdirectory("flappy-matchmaking-e2e-");
    try
    {
        var app = Bootstrap.Create(url: "http://127.0.0.1:0",
            leaderboard: new Leaderboard(new TestSnapshot(Path.Combine(dir.FullName, "scores.json"))),
            chat: new Chat(new TestSnapshot(Path.Combine(dir.FullName, "chat.json"))),
            accounts: new Accounts(new TestSnapshot(Path.Combine(dir.FullName, "accounts.json"))),
            stats: new Stats(new TestSnapshot(Path.Combine(dir.FullName, "flaps.json"))),
            ratings: new Ratings(new TestSnapshot(Path.Combine(dir.FullName, "ratings.json"))));
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        async Task<string> SignUpCookie(string name)
        {
            var cookies = new CookieContainer();
            using var client = new GameTestClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = new Uri(url) };
            var up = await client.PostAsync("/api/auth/signup",
                new StringContent($$"""{"name":"{{name}}","password":"pw12345-test-passphrase"}""", Encoding.UTF8, "application/json"));
            if (!up.IsSuccessStatusCode)
                throw new InvalidOperationException($"signup failed: {name}");
            return cookies.GetCookies(new Uri(url)).Single(c => c.Name == Accounts.CookieName).ToString();
        }
        var annCookie = await SignUpCookie("Ann");
        var bobCookie = await SignUpCookie("Bob");

        var wsUrl = new Uri(url.Replace("http", "ws") + "/ws?track=ranked");
        var a = new WsClient(); var b = new WsClient();
        await a.Connect(wsUrl, annCookie);
        await b.Connect(wsUrl, bobCookie);
        await a.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Name = "Ann" });
        // Alone in the queue, the matchmaker reports the search before placing her.
        await a.RecvType("matchmaking");
        await b.Send(new Protocol.JoinMsg { Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(), Name = "Bob" });
        await a.RecvType("joined", 15000);
        await b.RecvType("joined", 15000);
        var lobbyA = await a.RecvType("lobby", 15000, m => m.GetProperty("players").GetArrayLength() == 2);
        Check(lobbyA.GetProperty("players").EnumerateArray().Select(p => p.GetProperty("name").GetString())
                .OrderBy(n => n).SequenceEqual(new[] { "Ann", "Bob" }),
            "the matchmaker places both ranked players in one lobby over /ws?track=ranked");
        var ratedRow = lobbyA.GetProperty("players").EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == "Ann");
        Check(ratedRow.GetProperty("rating").GetDouble() == Glicko2State.DefaultRating
            && ratedRow.GetProperty("rank").GetString() == "Toucan",
            "the matched lobby carries the competitive rating fields");

        await a.Send(new Protocol.ReadyMsg { Ready = true });
        await b.Send(new Protocol.ReadyMsg { Ready = true });
        var ra = await a.RecvType("roundStart", 15000);
        await b.RecvType("roundStart", 15000);
        Check(ra.GetProperty("mode").GetString() == Protocol.Race, "the matched lobby flies Race mode");
        await a.RecvType("roundResult", 40000);   // nobody flies: both birds drop, the round still closes
        await b.RecvType("roundResult", 40000);

        a.Dispose(); b.Dispose();
        await app.StopAsync();
    }
    finally { dir.Delete(recursive: true); }
}

// Solo authority over the actual HTTP/WebSocket pipeline.
{
    var accounts = new Accounts();
    var leaderboard = new Leaderboard();
    var stats = new Stats();
    var gameplay = new GameplaySettings();
    gameplay.Save("easy", GameplayTuning.Easy with
    {
        StartGap = 400, MinGap = 400, StartSpacing = 160, MinSpacing = 160,
        StartSpeed = 350, PipesPerLevel = 1,
    });
    await using var app = Bootstrap.Create(url: "http://127.0.0.1:0", accounts: accounts,
        leaderboard: leaderboard, stats: stats, gameplay: gameplay);
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    var wsUrl = new Uri(url.Replace("http", "ws") + "/ws/solo");
    var signup = accounts.Signup("SoloPilot", "pw12345-test-passphrase");
    var initialXp = accounts.AwardXp("SoloPilot", 35)!.Xp;
    string cookie = $"{Accounts.CookieName}={signup.Token}";
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));

    using var adminHttp = new GameTestClient { BaseAddress = new Uri(url) };
    var admin = accounts.ProvisionAdmin("Matt", "pw12345-test-passphrase");
    adminHttp.DefaultRequestHeaders.Add("Cookie", $"{Accounts.CookieName}={admin.Token}");
    async Task<JsonElement> ActiveGames() =>
        (await adminHttp.GetFromJsonAsync<JsonElement>("/api/admin/games")).GetProperty("games");

    async Task<int> Join(WsClient client, string difficulty, string? session = null)
    {
        if (session is null) await client.Connect(wsUrl);
        else await client.Connect(wsUrl, session);
        await client.Send(new Protocol.SoloJoinMsg
        {
            Difficulty = difficulty, Build = Bootstrap.ResolveVersion(), Name = "Bird12345",
        });
        var start = await client.RecvType("soloStart");
        var tuning = start.GetProperty("tuning");
        Check(tuning.GetProperty("birdX").GetDouble() == (difficulty == "hard" ? 44 : 90),
            $"solo {difficulty} uses its server tuning");
        return start.GetProperty("roundId").GetInt32();
    }

    int interruptedId;
    using (var disconnected = new WsClient())
    {
        int id = interruptedId = await Join(disconnected, "easy", cookie);
        Check((await ActiveGames()).GetArrayLength() == 0, "solo waiting for the first flap stays off Active Games");
        await disconnected.Send(new Protocol.FlapMsg { RoundId = id, Seq = 1 });
        await disconnected.RecvType("soloState");
        var easyGame = (await ActiveGames())[0];
        Check(easyGame.GetProperty("id").GetString() == $"solo-{id}"
            && easyGame.GetProperty("mode").GetString() == "easy"
            && easyGame.GetProperty("inProgress").GetBoolean()
            && easyGame.GetProperty("players")[0].GetProperty("name").GetString() == "SoloPilot",
            "an active Easy run shows its mode and authenticated player on Active Games");
        const int scheduledFrame = GameSim.TickRate * 3 / 10;
        await disconnected.Send(new Protocol.FlapMsg { RoundId = id, Seq = 2, Frame = scheduledFrame });
        await disconnected.Send(new Protocol.FlapMsg { RoundId = id, Seq = 3, Frame = int.MaxValue });
        var before = (await disconnected.RecvType("soloState")).GetProperty("state");
        Check(before.GetProperty("frame").GetInt32() < scheduledFrame
            && before.GetProperty("players")[0].GetProperty("inputAck").GetInt32() == 1,
            "solo leaves a future flap unacknowledged until its simulation frame");
        var applied = (await disconnected.RecvType("soloState", predicate: m =>
            m.GetProperty("state").GetProperty("players")[0].GetProperty("inputAck").GetInt32() == 3))
            .GetProperty("state").GetProperty("players")[0];
        Check(applied.GetProperty("flapFrame").GetInt32() == scheduledFrame,
            "solo applies the scheduled flap at the requested frame and rejects a far-future flap");
        await disconnected.CloseOutput(timeout.Token);
    }

    using (var guest = new WsClient())
    {
        int id = await Join(guest, "hard");
        await guest.Send(new Protocol.FlapMsg { RoundId = id, Seq = 1 });
        await guest.RecvType("soloState");
        var hardGame = (await ActiveGames()).EnumerateArray().Single(game => game.GetProperty("id").GetString() == $"solo-{id}");
        Check(hardGame.GetProperty("mode").GetString() == "hard"
            && hardGame.GetProperty("players")[0].GetProperty("name").GetString() == "Bird12345",
            "an active Hard run shows its mode and guest player on Active Games");
        var result = (await guest.RecvType("soloResult")).GetProperty("result");
        Check((await ActiveGames()).GetArrayLength() == 0, "solo runs disappear from Active Games after death or disconnect");
        await guest.CloseOutput(timeout.Token);
        Check(result.GetProperty("score").GetInt32() == 0 && result.GetProperty("flaps").GetInt32() == 1
            && !result.TryGetProperty("progress", out _) && stats.GetUser("Bird12345") == null
            && leaderboard.Best("Bird12345", Leaderboard.ScoreMode.SinglePlayerHard) is null,
            "guest Hard crash records one server-applied flap without adding a leaderboard entry or XP");
    }

    Check(stats.Flaps == 1 && accounts.GetProfile("SoloPilot")?.Xp == initialXp
        && leaderboard.Best("SoloPilot", Leaderboard.ScoreMode.SinglePlayerEasy) is null,
        "disconnect after takeoff discards the unfinished solo run");

    int score;
    int flaps;
    using (var retry = new WsClient())
    {
        int id = await Join(retry, "easy", cookie);
        Check(id != interruptedId, "retry creates a new server run");
        await retry.Send(new Protocol.FlapMsg { RoundId = interruptedId, Seq = 1 });
        await retry.SendRaw("""{"type":"score","score":999999,"finished":true}""");
        await retry.SendRaw("""{"type":"soloResult","score":999999,"flaps":999999,"level":500}""");
        await retry.SendRaw($$"""{"type":"flap","roundId":{{id}},"seq":1,"frame":-9000,"score":999999,"difficulty":"hard"}""");
        await retry.Send(new Protocol.FlapMsg { RoundId = id, Seq = 1 }); // duplicated opening input
        int seq = 1;
        int earned = 0;
        int spawned = 0;
        int requiredAck = 1;
        while (earned < 4)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var state = (await retry.RecvType("soloState", 3500, m =>
                m.GetProperty("state").GetProperty("players")[0].GetProperty("inputAck").GetInt32() >= requiredAck))
                .GetProperty("state");
            spawned = state.GetProperty("course").GetProperty("spawned").GetInt32();
            var bird = state.GetProperty("players")[0];
            earned = bird.GetProperty("score").GetInt32();
            if (earned < 4 && bird.GetProperty("y").GetDouble() >= 275 && bird.GetProperty("v").GetDouble() > 0)
            {
                requiredAck = ++seq;
                await retry.Send(new Protocol.FlapMsg { RoundId = id, Seq = seq });
            }
        }

        var final = await retry.RecvType("soloResult");
        await retry.CloseOutput(timeout.Token);
        var result = final.GetProperty("result");
        score = result.GetProperty("score").GetInt32();
        flaps = result.GetProperty("flaps").GetInt32();
        var birdAtDeath = final.GetProperty("state").GetProperty("players")[0];
        Check(birdAtDeath.TryGetProperty("deathFrame", out _) && birdAtDeath.TryGetProperty("impact", out _)
            && score == birdAtDeath.GetProperty("score").GetInt32() && score >= 4
            && flaps == seq && result.GetProperty("level").GetInt32() >= spawned && spawned > 1,
            "solo checkpoint and terminal collision report the real score, flaps and difficulty advancement");
        var progress = result.GetProperty("progress");
        Check(progress.GetProperty("xpGained").GetInt64() == Accounts.XpForRun(score)
            && progress.GetProperty("levelBefore").GetInt32() == 0 && progress.GetProperty("level").GetInt32() == 1
            && result.GetProperty("board").GetProperty("best").GetInt32() == score,
            "solo result reports progression and board data for the authenticated account");
        var eligiblePipes = Math.Max(0, score - 10);
        var expectedCoins = 25 + (eligiblePipes == 0 ? 0 : Math.Min(25, 2 + eligiblePipes + eligiblePipes / 25 * 5));
        Check(progress.GetProperty("coinsGained").GetInt64() == expectedCoins
            && accounts.GetWallet("SoloPilot")?.Coins == expectedCoins, "only the confirmed solo score awards coins");
    }

    using (var hard = new WsClient())
    {
        int id = await Join(hard, "hard", cookie);
        await hard.Send(new Protocol.FlapMsg { RoundId = id, Seq = 1 });
        await hard.RecvType("soloResult");
        await hard.CloseOutput(timeout.Token);
    }

    using var http = new GameTestClient { BaseAddress = new Uri(url) };
    http.DefaultRequestHeaders.Add("Cookie", cookie);
    var legacy = await http.PostAsJsonAsync("/api/score", new { score = 999999, flaps = 999999, difficulty = "easy" });
    Check(legacy.StatusCode == HttpStatusCode.Gone
        && leaderboard.Best("SoloPilot", Leaderboard.ScoreMode.SinglePlayerEasy)?.Score == score
        && leaderboard.Best("SoloPilot", Leaderboard.ScoreMode.SinglePlayerHard)?.Score == 0
        && accounts.GetProfile("SoloPilot") is { Level: 1 } profile && profile.Xp == initialXp + Accounts.XpForRun(score)
        && stats.GetUser("SoloPilot")?.Flaps == flaps + 1 && stats.Flaps == flaps + 2,
        "retries award only their own result, mode boards stay separate, and forged outcomes cannot change saved data");

    // Admin spectating of a solo run over /ws/admin/spectate: the observer
    // socket replays the player's stream (rebuild, live checkpoints, terminal
    // result), and the run ending — or being abandoned — ends the view.
    // Runs last: these extra SoloPilot runs would otherwise skew the exact
    // flap/XP counts asserted above.
    {
        var adminCookie = $"{Accounts.CookieName}={admin.Token}";
        Uri ObserveUri(int runId) => new(url.Replace("http", "ws") + "/ws/admin/spectate?id=solo-" + runId);
        async Task<WsClient> Observe(int runId)
        {
            var observer = new WsClient();
            await observer.Connect(ObserveUri(runId), adminCookie);
            await observer.Send(new Protocol.JoinMsg
            {
                Name = "Matt", Version = Protocol.MultiplayerVersion, Build = Bootstrap.ResolveVersion(),
            });
            return observer;
        }

        using (var missing = new WsClient())
        {
            var refused = false;
            try { await missing.Connect(ObserveUri(999999), adminCookie); }
            catch (WebSocketException) { refused = true; }
            Check(refused, "spectating an unknown run id is refused");
        }

        using (var player = new WsClient())
        {
            int id = await Join(player, "easy", cookie);
            await player.Send(new Protocol.FlapMsg { RoundId = id, Seq = 1 });
            await player.RecvType("soloState");   // the run is live now

            using var observer = await Observe(id);
            var start = await observer.RecvType("soloStart");
            Check(start.GetProperty("roundId").GetInt32() == id
                && start.GetProperty("tuning").GetProperty("birdX").GetDouble() == 90,
                "an admin observer receives the run's rebuild with its server tuning");
            await observer.Send(new Protocol.PingMsg { T = 7 });
            await observer.RecvType("pong");
            var state = await observer.RecvType("soloState", predicate: m =>
                m.GetProperty("state").GetProperty("frame").GetInt32() > 0);
            Check(state.GetProperty("state").GetProperty("players")[0].GetProperty("name").GetString() == "SoloPilot"
                && state.GetProperty("state").GetProperty("frame").GetInt32() > 0
                && (await ActiveGames()).EnumerateArray().Single().GetProperty("players").GetArrayLength() == 1,
                "the observer is replayed into the live run from a current checkpoint without joining the roster");

            // The player never flaps again: the bird dies and both views end.
            var playerResult = (await player.RecvType("soloResult")).GetProperty("result");
            var observed = await observer.RecvType("soloResult");
            Check(observed.GetProperty("result").GetProperty("score").GetInt32() == playerResult.GetProperty("score").GetInt32()
                && observed.GetProperty("state").GetProperty("players")[0].TryGetProperty("deathFrame", out _),
                "the spectated run ends on the same terminal frame and result the player received");
            var closed = false;
            try { await observer.RecvType("soloState", 3000); }
            catch (InvalidOperationException) { closed = true; }   // the server closed the view after the result
            Check(closed && (await ActiveGames()).GetArrayLength() == 0,
                "the observer socket closes after the run ends and the run leaves Active Games");
            await player.CloseOutput(timeout.Token);
        }

        using (var player = new WsClient())
        {
            int id = await Join(player, "easy", cookie);
            await player.Send(new Protocol.FlapMsg { RoundId = id, Seq = 1 });
            await player.RecvType("soloState");
            using var observer = await Observe(id);
            await observer.RecvType("soloStart");
            // The player vanishes mid-run: no result is committed, but the
            // observer's view still ends.
            await player.CloseOutput(timeout.Token);
            var ended = await observer.RecvType("error");
            Check(ended.GetProperty("reason").GetString() == "That run has ended.",
                "an abandoned run tells its observer the run ended");
        }
    }

    await app.StopAsync();
}

Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} TEST(S) FAILED");
return failures == 0 ? 0 : 1;

// ---- tiny WebSocket test client ----
file sealed class WsClient : IDisposable
{
    private readonly ClientWebSocket _ws = new();

    public async Task Connect(Uri uri)
    {
        _ws.Options.SetRequestHeader(ClientBuild.Header, await GameTestClient.ReadBuild(uri));
        await _ws.ConnectAsync(uri, CancellationToken.None);
    }

    /// <summary>Connect with a raw Cookie header (mirrors a signed-in browser's WS handshake).</summary>
    public Task Connect(Uri uri, string cookie)
    {
        _ws.Options.SetRequestHeader("Cookie", cookie);
        return Connect(uri);
    }

    public Task Send(Protocol.Message msg) => SendRaw(Protocol.Serialize(msg));

    public async Task SendRaw(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    public async Task<JsonElement> RecvType(string type, int timeoutMs = 8000, Func<JsonElement, bool>? predicate = null)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (true)
        {
            var sb = new StringBuilder();
            while (true)
            {
                var buf = new byte[16 * 1024];
                WebSocketReceiveResult r;
                try { r = await _ws.ReceiveAsync(buf, cts.Token); }
                catch (OperationCanceledException) { throw new TimeoutException($"timed out waiting for '{type}'"); }
                if (r.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException("server closed");
                sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                if (r.EndOfMessage) break;
            }
            using var doc = JsonDocument.Parse(sb.ToString());
            if (doc.RootElement.GetProperty("type").GetString() == type && (predicate?.Invoke(doc.RootElement) ?? true))
                return doc.RootElement.Clone();
        }
    }

    public Task CloseOutput(CancellationToken token) =>
        _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Test closed the run", token);

    public void Dispose() { _ws.Dispose(); }
}
