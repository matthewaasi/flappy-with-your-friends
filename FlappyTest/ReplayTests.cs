using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FlappyCore;
using FlappyServer;
using FlappyServer.Persistence;
using FlappyServer.Persistence.Entities;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

internal static class ReplayTests
{
    private const string Root = "/api/admin/replays";
    private const string GuestAddress = "2001:db8::5";
    private const string OtherAddress = "192.0.2.1";

    public static async Task Run(string connection, Action<bool, string> check)
    {
        Environment.SetEnvironmentVariable("FLAPPY_REPLAY_IP_KEY", Convert.ToBase64String(new byte[32]));
        Environment.SetEnvironmentVariable("FLAPPY_REPLAY_TRUSTED_PROXIES", "127.0.0.1");
        using var database = new GameDatabase(connection, migrateOnStartup: true);
        var accounts = new Accounts(new RelationalStore(database, "Accounts"));
        var adminAuth = accounts.ProvisionAdmin("ReplayAdmin", "replay-admin-test-password");
        var playerAuth = accounts.Signup("ReplayPlayer", "replay-player-test-password");
        var rivalAuth = accounts.Signup("ReplayRival", "replay-rival-test-password");
        var gameplay = new GameplaySettings();
        gameplay.SaveNpcs(NpcTuning.Default with { MinExtraPipes = 1, MaxExtraPipes = 1 });
        await using var app = Bootstrap.Create(url: "http://127.0.0.1:0", accounts: accounts, gameplay: gameplay);
        await app.StartAsync();
        var baseUri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var build = await GameTestClient.ReadBuild(baseUri);
        using var admin = Client(adminAuth.Token);
        using var player = Client(playerAuth.Token);
        using var guest = Client();

        using (var solo = await Connect("/ws/solo", address: $"{OtherAddress}, {GuestAddress}"))
        {
            await StartSolo(solo, "Bird12345", "easy");
            await Receive(solo, "soloResult");
        }

        using (var solo = await Connect("/ws/solo", playerAuth.Token))
        {
            await StartSolo(solo, "ReplayPlayer", "hard");
            await Receive(solo, "soloState");
            solo.Abort();
        }

        using (var first = await Connect("/ws", address: GuestAddress))
        using (var second = await Connect("/ws", rivalAuth.Token))
        {
            await Join(first, "GuestBird");
            await Join(second, "ReplayRival");
            await Ready(first, second);
            await Receive(first, "roundResult");
        }

        using (var first = await Connect("/ws?track=ranked", playerAuth.Token))
        using (var second = await Connect("/ws?track=ranked", rivalAuth.Token))
        {
            // Ranked join admission is parked while both tickets are forming.
            await Send(first, new Protocol.JoinMsg { Name = "ReplayPlayer", Build = Bootstrap.ResolveVersion(), Version = Protocol.MultiplayerVersion });
            await Send(second, new Protocol.JoinMsg { Name = "ReplayRival", Build = Bootstrap.ResolveVersion(), Version = Protocol.MultiplayerVersion });
            await Receive(first, "joined");
            await Receive(second, "joined");
            await Ready(first, second);
            await Receive(first, "roundState", message => message.GetProperty("frame").GetInt32() >= GameSim.CountdownTicks);
            first.Abort();
            await Receive(second, "roundResult");
        }

        var games = await Find(new { address = GuestAddress }, rows => rows.GetArrayLength() == 2 &&
            rows.EnumerateArray().All(g => g.GetProperty("status").GetString() == "Completed"));
        check(games.EnumerateArray().Select(g => g.GetProperty("mode").GetString()).Order().SequenceEqual(["easy", "quick"]),
            "guest IP finds both solo and multiplayer replays with a trusted proxy");
        check(games.EnumerateArray().Single(g => g.GetProperty("mode").GetString() == "quick")
            .GetProperty("players").EnumerateArray().Count(p => p.GetProperty("isNpc").GetBoolean()) == 2,
            "Quick Play replays retain NPCs alongside guests and signed-in players");
        check((await Find(new { address = OtherAddress })).GetArrayLength() == 0, "an untrusted forwarded hop does not tag a recording");

        var soloGame = games.EnumerateArray().Single(g => g.GetProperty("mode").GetString() == "easy");
        var replayId = soloGame.GetProperty("id").GetGuid();
        var detail = await admin.GetFromJsonAsync<JsonElement>($"{Root}/{replayId}");
        var chunk = await admin.GetFromJsonAsync<JsonElement>($"{Root}/{replayId}/chunks/0");
        var frames = chunk.GetProperty("frames");
        check(detail.GetProperty("players")[0].GetProperty("guest").GetBoolean() && !detail.ToString().Contains(GuestAddress) &&
            frames[0][0].GetInt32() == 0 && chunk.GetProperty("impacts").GetArrayLength() == 1 &&
            frames[frames.GetArrayLength() - 1][5][0][4].GetInt32() == 0,
            "a completed guest replay loads from chunk zero through its zero-score collision without leaking the IP");
        check((await guest.PostAsJsonAsync(Root + "/search", new { })).StatusCode == HttpStatusCode.Unauthorized &&
            (await player.GetAsync($"{Root}/{replayId}")).StatusCode == HttpStatusCode.Forbidden &&
            (await player.GetAsync($"{Root}/{replayId}/chunks/0")).StatusCode == HttpStatusCode.Forbidden,
            "replay search, metadata and chunks require an administrator");
        check(accounts.Audit.Page(null).Any(entry => entry.Action == "Open replay" && entry.Target == replayId.ToString()),
            "opening a replay adds an audit entry");

        var rename = accounts.RenameUser("ReplayPlayer", "RenamedPlayer");
        if (rename.Error != null) throw new InvalidOperationException(rename.Error);
        var renamed = await Find(new { player = "renamedplayer" }, rows => rows.GetArrayLength() == 2 &&
            rows.EnumerateArray().All(g => g.GetProperty("status").GetString() != "Recording"));
        check(renamed.EnumerateArray().Select(g => g.GetProperty("status").GetString()).Order().SequenceEqual(["Forfeit", "Interrupted"]) &&
            renamed.EnumerateArray().All(g => g.GetProperty("players").EnumerateArray().Any(p => p.GetProperty("name").GetString() == "ReplayPlayer")),
            "a player filter follows renames and retains an interrupted Hard run and a ranked forfeit");
        var before = games[0].GetProperty("id").GetGuid();
        check((await Find(new { address = GuestAddress, before })).GetArrayLength() == 1, "older pages exclude the cursor row");

        await Task.WhenAll(PlayPrivate(Protocol.Race), PlayPrivate(Protocol.Endurance));
        var privateGames = await Find(new { }, rows => rows.EnumerateArray().Count(g =>
            g.GetProperty("status").GetString() == "Completed" && g.GetProperty("mode").GetString() is Protocol.Race or Protocol.Endurance) == 2);
        var endurance = privateGames.EnumerateArray().Single(g => g.GetProperty("mode").GetString() == Protocol.Endurance);
        var crewChunk = await admin.GetFromJsonAsync<JsonElement>($"{Root}/{endurance.GetProperty("id").GetGuid()}/chunks/0");
        var crewFrames = crewChunk.GetProperty("frames").EnumerateArray().ToArray();
        check(crewFrames.Select(frame => frame[4].GetInt32()).Distinct().Count() == 2 &&
            crewFrames.All(frame => frame[5].GetArrayLength() == 1) && endurance.GetProperty("players").GetArrayLength() == 2,
            "private Race and Endurance are archived and the Endurance replay follows the recorded pilot handoff");

        await app.StopAsync();
        await CheckInterruptedRecording(database, check);

        GameTestClient Client(string? token = null)
        {
            var client = new GameTestClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip }) { BaseAddress = baseUri };
            if (token is not null) client.DefaultRequestHeaders.Add("Cookie", $"{Accounts.CookieName}={token}");
            return client;
        }

        async Task<ClientWebSocket> Connect(string path, string? token = null, string? address = null)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader(ClientBuild.Header, build);
            if (token is not null) socket.Options.SetRequestHeader("Cookie", $"{Accounts.CookieName}={token}");
            if (address is not null) socket.Options.SetRequestHeader("X-Forwarded-For", address);
            await socket.ConnectAsync(new UriBuilder(new Uri(baseUri, path)) { Scheme = "ws" }.Uri, CancellationToken.None);
            return socket;
        }

        async Task<JsonElement> Find(object filter, Func<JsonElement, bool>? ready = null)
        {
            for (int attempt = 0; ; attempt++)
            {
                using var response = await admin.PostAsJsonAsync(Root + "/search", filter);
                response.EnsureSuccessStatusCode();
                var rows = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("games");
                if (ready is null || ready(rows)) return rows;
                if (attempt == 100) throw new TimeoutException($"Replay writes did not finish: {rows}");
                await Task.Delay(50);
            }
        }

        async Task PlayPrivate(string mode)
        {
            const string password = "replay-test-room";
            using var host = await Connect("/ws");
            using var peer = await Connect("/ws");
            await Join(host, "PrivateHost", new(Mode: mode, Password: password));
            var listing = await admin.GetFromJsonAsync<JsonElement>("/api/lobbies");
            var lobbyId = listing.GetProperty("lobbies").EnumerateArray().Single(row => row.GetProperty("mode").GetString() == mode)
                .GetProperty("id").GetString();
            int peerId = await Join(peer, "PrivatePeer", new(Id: lobbyId, Password: password));
            await Ready(host, peer);
            if (mode == Protocol.Endurance)
            {
                var go = await Receive(host, "roundState", message => message.GetProperty("frame").GetInt32() >= GameSim.CountdownTicks);
                await Send(host, new Protocol.PassControlMsg
                {
                    RoundId = go.GetProperty("roundId").GetInt32(), PlayerId = peerId,
                    ControlEpoch = go.GetProperty("team").GetProperty("controlEpoch").GetInt32(),
                });
            }
            await Receive(host, "roundResult");
        }
    }

    private static async Task CheckInterruptedRecording(GameDatabase database, Action<bool, string> check)
    {
        const int boundary = ReplayRecording.ChunkFrames;
        var name = $"Recovery-{Guid.NewGuid():N}";
        using (var writer = new ReplayStore(database))
        {
            var recording = writer.Begin("easy", "earlier-build", GameplayTuning.Easy,
                [new ReplayParticipant { Name = name, AccountIdentity = name }], Frame(0));
            recording.Record(Frame(boundary - 12));
            recording.Record(Frame(boundary));
            // Simulate a process exit before the open chunk was finalized.
        }
        using var reader = new ReplayStore(database);
        var (rows, _) = await reader.SearchAsync(name, null, null, CancellationToken.None);
        var replay = rows.Single();
        var data = await reader.ChunkAsync(replay.Id, 0, CancellationToken.None) ?? throw new IOException("Missing replay chunk");
        using var archive = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var doc = await JsonDocument.ParseAsync(archive);
        check(replay.Status == "Interrupted" && replay.LastChunk == 0 && replay.LastFrame == boundary - 1 &&
            doc.RootElement.GetProperty("frames").GetArrayLength() == 3,
            "restart preserves committed samples and correctly bounds the available timeline");

        static Protocol.RoundStateMsg Frame(int tick) => new() { Frame = tick, Course = new(tick, 0, 0, []), Players = [] };
    }

    private static async Task StartSolo(ClientWebSocket socket, string name, string difficulty)
    {
        await Send(socket, new Protocol.SoloJoinMsg { Name = name, Difficulty = difficulty, Build = Bootstrap.ResolveVersion() });
        var start = await Receive(socket, "soloStart");
        await Send(socket, new Protocol.FlapMsg { RoundId = start.GetProperty("roundId").GetInt32(), Seq = 1 });
    }

    private static async Task<int> Join(ClientWebSocket socket, string name, Protocol.LobbySelection? lobby = null)
    {
        await Send(socket, new Protocol.JoinMsg { Name = name, Build = Bootstrap.ResolveVersion(), Version = Protocol.MultiplayerVersion, Lobby = lobby });
        return (await Receive(socket, "joined")).GetProperty("playerId").GetInt32();
    }

    private static Task Ready(ClientWebSocket first, ClientWebSocket second) =>
        Task.WhenAll(Send(first, new Protocol.ReadyMsg { Ready = true }), Send(second, new Protocol.ReadyMsg { Ready = true }));

    private static Task Send(ClientWebSocket socket, Protocol.Message message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(Protocol.Serialize(message)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> Receive(ClientWebSocket socket, string type, Func<JsonElement, bool>? predicate = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await GameHub.ReceiveTextAsync(socket, timeout.Token) is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var message = doc.RootElement;
            if (message.GetProperty("type").GetString() == type && (predicate?.Invoke(message) ?? true)) return message.Clone();
        }
        throw new IOException($"Replay test connection closed while waiting for {type}.");
    }
}
