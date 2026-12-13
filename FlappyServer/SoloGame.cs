using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FlappyCore;
using FlappyServer.Persistence.Entities;

namespace FlappyServer;

/// <summary>One authoritative run per socket. Only a server collision can finalize it.</summary>
internal sealed class SoloGame(Leaderboard leaderboard, Accounts accounts, Stats stats,
    GameplaySettings gameplay, string version)
{
    private const int SnapshotMs = 50;
    private const int InputDelayMs = 150;
    private const int MaxAheadFrames = GameSim.TickRate;
    /// <summary>Admin games list ids for solo runs are this prefix + the run id.</summary>
    private const string RunIdPrefix = "solo-";
    private int _nextRunId;
    private readonly ConcurrentDictionary<int, Run> _activeRuns = new();
    internal ReplayStore? Replays { get; init; }

    /// <summary>One live run: everything an admin observer needs to watch it
    /// (identity + the tuning/seed the client sim rebuilds from), the latest
    /// checkpoint for a mid-run arrival, and the subscribed observer sockets.
    /// All mutable members are guarded by the Run instance itself.</summary>
    private sealed class Run(int id, string difficulty, string playerName, bool playerAdmin,
        long seed, GameplayTuning tuning, int startYOffset)
    {
        public int Id { get; } = id;
        public string Difficulty { get; } = difficulty;
        public string PlayerName { get; } = playerName;
        public bool PlayerAdmin { get; } = playerAdmin;
        public long Seed { get; } = seed;
        public GameplayTuning Tuning { get; } = tuning;
        public int StartYOffset { get; } = startYOffset;
        /// <summary>Latest soloState checkpoint, replayed to an admin who
        /// arrives mid-run so the spectated view starts current.</summary>
        public string LatestSnapshot = "";
        /// <summary>Set once the run is over (terminal delivered or abandoned);
        /// guards admission against a run that ends mid-join.</summary>
        public bool Ended;
        /// <summary>Admin observer sockets subscribed to this run's stream.</summary>
        public readonly List<GameOutbox> Observers = new();
    }

    public GameHub.AdminGame[] ActiveGames() => _activeRuns.Values
        .Select(run => new GameHub.AdminGame($"solo-{run.Id}", run.Difficulty, Ranked: false, Private: false,
            InProgress: true, [new(run.PlayerName, Spectator: false, run.PlayerAdmin)])).ToArray();

    /// <summary>True when the id names a live solo run. The run may still end
    /// before the observer socket is admitted — <see cref="ObserveAsync"/>
    /// re-checks and reports that itself.</summary>
    public bool FindGame(string id) => FindRun(id) is not null;

    private Run? FindRun(string id) =>
        id.StartsWith(RunIdPrefix, StringComparison.Ordinal)
        && int.TryParse(id[RunIdPrefix.Length..], out var runId)
        && _activeRuns.TryGetValue(runId, out var run) ? run : null;

    /// <summary>
    /// Admin spectating of one live run: the observer socket receives the same
    /// stream the player sees (a soloStart rebuild, then every soloState
    /// snapshot, then the terminal soloResult) and can only listen — pings are
    /// the only inbound message answered. Mirrors GameHub.ObserveAsync.
    /// </summary>
    public async Task ObserveAsync(WebSocket socket, string id, string? accountName, CancellationToken requestAborted)
    {
        using var outbox = new GameOutbox(socket);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, outbox.Token);
        Task? writer = null;
        Run? run = null;
        try
        {
            using var joinTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            joinTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            var join = Protocol.Deserialize(await GameHub.ReceiveTextAsync(socket, joinTimeout.Token) ?? "") as Protocol.JoinMsg;
            var error = !accounts.IsAdmin(accountName) ? "Sign in as an admin."
                : GameHub.ValidateJoin(join, accountName, version, ranked: false);
            if (error is not null)
            {
                await GameHub.SendErrorAsync(socket, error);
                return;
            }

            if (FindRun(id) is { } found)
            {
                lock (found)
                {
                    if (!found.Ended)
                    {
                        found.Observers.Add(outbox);
                        run = found;
                        var startJson = JsonSerializer.Serialize(new
                        {
                            type = "soloStart", roundId = found.Id, seed = found.Seed,
                            tuning = found.Tuning, startYOffset = found.StartYOffset,
                        }, Protocol.Json);
                        outbox.Control(startJson, roundBoundary: false);
                        if (found.LatestSnapshot.Length > 0) outbox.Publish(found.LatestSnapshot);
                    }
                }
            }
            if (run is null)
            {
                await GameHub.SendErrorAsync(socket, "That run has ended.");
                return;
            }

            writer = outbox.WriteAsync();
            while (await GameHub.ReceiveTextAsync(socket, lifetime.Token) is { } line)
            {
                if (Protocol.Deserialize(line) is Protocol.PingMsg ping)
                    outbox.Control(Protocol.Serialize(new Protocol.PongMsg
                    {
                        T = ping.T, ServerTimeMs = Environment.TickCount64,
                    }), roundBoundary: false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (run is not null) lock (run) run.Observers.Remove(outbox);
            outbox.Stop();
            if (writer is not null) await writer;
        }
    }

    public async Task PlayAsync(WebSocket socket, string? account, CancellationToken requestAborted, string? guestKey = null,
        string? replayAddress = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        using var joinTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        joinTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        Task<string?>? input = null;
        Run? activeRun = null;
        ReplayRecording? replay = null;
        Func<Protocol.RoundStateMsg>? captureReplay = null;
        try
        {
            var line = await GameHub.ReceiveTextAsync(socket, joinTimeout.Token);
            if (line is null) return;
            var join = Protocol.Deserialize(line) as Protocol.SoloJoinMsg;
            if (join?.Difficulty is not ("easy" or "hard") || join.Build != version)
            {
                await GameHub.SendErrorAsync(socket, "Solo play requires the current game build and a valid difficulty. Reload to play.");
                return;
            }

            string? name = account ?? GuestName(join.Name);
            var tuning = gameplay.ForMode(join.Difficulty);
            long seed = Random.Shared.NextInt64(1L << 32);
            int startYOffset = Random.Shared.Next(-tuning.StartYSpread, tuning.StartYSpread + 1);
            int roundId = Interlocked.Increment(ref _nextRunId);
            var coinAwardId = Guid.NewGuid();
            var rewards = accounts.RewardsFor(join.Difficulty);
            var appearance = accounts.GetProfile(account);
            var sim = new GameSim(seed, tuning) { StartYOffset = startYOffset, WideViewport = true };
            sim.Reset();
            await SendAsync(socket, new { type = "soloStart", roundId, seed, tuning, startYOffset }, lifetime.Token);

            // Wait for the opening flap before starting the simulation clock.
            using var readyTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            readyTimeout.CancelAfter(TimeSpan.FromMinutes(5));
            while (true)
            {
                var readyLine = await GameHub.ReceiveTextAsync(socket, readyTimeout.Token);
                if (readyLine is null) return;
                if (Protocol.Deserialize(readyLine) is Protocol.FlapMsg { Seq: 1, ControlEpoch: 0 } flap
                    && flap.RoundId == roundId)
                    break;
            }

            // The browser starts on its first tap. Give later taps room to arrive
            // before their frame, even when the connection's delay varies.
            long nextSnapshot = Environment.TickCount64;
            int lastCoinScore = -1;
            long startedAt = nextSnapshot + InputDelayMs;
            int lastReceived = 1;
            int lastScheduledFrame = 0;
            int flapFrame = 0;
            var recent = new Queue<int>();
            var pending = new Queue<(int Seq, int Frame)>();
            FlapRate.TryAccept(recent, 0);
            sim.Flap();
            var run = new Run(roundId, join.Difficulty, name ?? "Guest", accounts.IsAdmin(account),
                seed, tuning, startYOffset);
            activeRun = run;
            _activeRuns[roundId] = run;
            if (Replays is { } replays)
            {
                captureReplay = Capture;
                replay = replays.Begin(join.Difficulty, version, tuning, [new ReplayParticipant
                {
                    PlayerId = 0, Name = run.PlayerName, AccountIdentity = accounts.CrewIdentity(account), GuestAddress = replayAddress,
                }], Capture());
            }

            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(8));
            var tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
            input = GameHub.ReceiveTextAsync(socket, lifetime.Token);
            while (!lifetime.IsCancellationRequested)
            {
                await Task.WhenAny(input, tick);
                // A known close wins over an outstanding simulation tick.
                string? command = null;
                if (input.IsCompleted)
                {
                    command = await input;
                    if (command is null) return;
                    input = GameHub.ReceiveTextAsync(socket, lifetime.Token);
                }

                long now = Environment.TickCount64;
                if (command is not null && Protocol.Deserialize(command) is Protocol.FlapMsg flap
                    && flap.RoundId == roundId && flap.ControlEpoch == 0 && flap.Seq > 0 && flap.Seq - 1 == lastReceived)
                {
                    lastReceived = flap.Seq;
                    if (flap.Frame >= 0 && flap.Frame <= (long)sim.Frame + MaxAheadFrames)
                    {
                        // Late taps can affect the next unstepped frame. Keep accepted
                        // taps in sequence even if their requested frames go backward.
                        int frame = Math.Max(Math.Max(flap.Frame, sim.Frame), lastScheduledFrame);
                        if (FlapRate.TryAccept(recent, frame))
                        {
                            lastScheduledFrame = frame;
                            pending.Enqueue((flap.Seq, frame));
                        }
                    }
                }

                long target = Math.Min((now - startedAt) * GameSim.TickRate / 1000, (long)sim.Frame + GameSim.TickRate);
                while (sim.State == GameSim.Phase.Playing)
                {
                    while (pending.TryPeek(out var next) && next.Frame <= sim.Frame)
                    {
                        pending.Dequeue();
                        sim.Flap();
                        flapFrame = sim.Frame;
                    }
                    if (sim.Frame >= target) break;
                    sim.Step();
                }
                if (sim.State == GameSim.Phase.Dead)
                {
                    // Only this loop can commit, and it exits after the terminal
                    // state. Sending the result is independent of saving it.
                    if (lifetime.IsCancellationRequested || (input.IsCompleted && await input is null))
                    {
                        // The player is gone before the result could land: the
                        // observers' view still ends, without a result.
                        RetireRun(run, terminalJson: null);
                        return;
                    }
                    var final = Capture();
                    replay?.Record(final);
                    replay?.Finish("Completed");
                    replay = null;
                    var result = SaveResult(sim, join.Difficulty, account, account ?? guestKey, coinAwardId, rewards);
                    var terminal = JsonSerializer.Serialize(new { type = "soloResult", state = final, result }, Protocol.Json);
                    RetireRun(run, terminal);
                    await SendAsync(socket, terminal, lifetime.Token);
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Run over", closeTimeout.Token);
                    await input.WaitAsync(closeTimeout.Token);
                    return;
                }

                if (now >= nextSnapshot)
                {
                    if (account is not null && lastCoinScore != sim.Score)
                    {
                        lastCoinScore = sim.Score;
                        if (accounts.CoinProgress(account, roundId, sim.Score, multiplayer: false, rules: rewards) is { } coins)
                            await SendAsync(socket, coins, lifetime.Token);
                    }
                    // One serialization feeds the player socket and every admin
                    // observer: the checkpoint is identical for all of them.
                    var state = Capture();
                    replay?.Record(state);
                    var snapshot = JsonSerializer.Serialize(new { type = "soloState", state }, Protocol.Json);
                    await SendAsync(socket, snapshot, lifetime.Token);
                    PublishSnapshot(run, snapshot);
                    nextSnapshot = now + SnapshotMs;
                }
                if (tick.IsCompleted)
                {
                    await tick;
                    tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
                }
            }

            Protocol.RoundStateMsg Capture() => new()
            {
                RoundId = roundId, Frame = sim.Frame, ServerTimeMs = Environment.TickCount64,
                Course = sim.CaptureCourse(),
                Players = [new(0, name ?? "", appearance?.Skin ?? Skins.DefaultId, sim.WorldX, sim.BirdY, sim.BirdV, sim.BirdAngle,
                    sim.Score, sim.State == GameSim.Phase.Dead ? sim.Frame : null,
                    pending.TryPeek(out var next) ? next.Seq - 1 : lastReceived, sim.Impact, Admin: appearance?.Admin == true,
                    FlapFrame: flapFrame, Accessories: appearance?.VisibleAccessories ?? BirdAccessory.None)],
            };
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // An interrupted run has no result unless its collision already committed.
        }
        finally
        {
            if (replay is not null && captureReplay is not null)
            {
                replay.Record(captureReplay());
                replay.Finish("Interrupted");
            }
            // An interrupted run (socket closed, server stopping) still ends the
            // observers' view; the death path already retired its own run.
            if (activeRun != null) RetireRun(activeRun, terminalJson: null);
            lifetime.Cancel();
            if (input is not null)
            {
                try { await input; }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    private static string? GuestName(string? name) =>
        name is { Length: 9 } && name.StartsWith("Bird", StringComparison.Ordinal)
            && name.AsSpan(4).IndexOfAnyExceptInRange('0', '9') < 0 ? name : null;

    private object SaveResult(GameSim sim, string difficulty, string? account, string? name, Guid coinAwardId, RunRewards rewards)
    {
        var mode = difficulty == "hard" ? Leaderboard.ScoreMode.SinglePlayerHard : Leaderboard.ScoreMode.SinglePlayerEasy;
        if (account is not null) leaderboard.Submit(account, sim.Score, mode);
        stats.RecordFlaps(name, sim.Flaps);
        var award = accounts.AwardXp(account, sim.Score, sim.Score > 0 ? coinAwardId : null, rules: rewards);
        var board = account is null ? null : new
        {
            best = leaderboard.Best(account, mode)?.Score,
            top = leaderboard.Top(1, mode, accounts.IsRegistered).FirstOrDefault()?.Score,
            rank = leaderboard.Rank(account, mode, accounts.IsRegistered),
        };
        return new
        {
            score = sim.Score, flaps = sim.Flaps, level = sim.Level, board,
            progress = award?.Progress(),
        };
    }

    /// <summary>
    /// Ends a run's observer view exactly once: the terminal frame (the same
    /// soloResult JSON the player received) or, when the run was abandoned
    /// before any result could land, a plain end notice. Each observer socket
    /// then closes after flushing its queue — the spectated run is over.
    /// </summary>
    private void RetireRun(Run run, string? terminalJson)
    {
        lock (run)
        {
            if (run.Ended) return;
            run.Ended = true;
            _activeRuns.TryRemove(run.Id, out _);
            var json = terminalJson
                ?? JsonSerializer.Serialize(new Protocol.ErrorMsg { Reason = "That run has ended." }, Protocol.Json);
            foreach (var observer in run.Observers)
            {
                observer.Control(json, roundBoundary: true);
                observer.RequestClose();
            }
        }
    }

    private void PublishSnapshot(Run run, string json)
    {
        lock (run)
        {
            run.LatestSnapshot = json;
            foreach (var observer in run.Observers) observer.Publish(json);
        }
    }

    private static async Task SendAsync(WebSocket socket, object message, CancellationToken token)
    {
        await SendAsync(socket, JsonSerializer.SerializeToUtf8Bytes(message, Protocol.Json), token);
    }

    private static async Task SendAsync(WebSocket socket, string json, CancellationToken token)
    {
        await SendAsync(socket, Encoding.UTF8.GetBytes(json), token);
    }

    private static async Task SendAsync(WebSocket socket, byte[] payload, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        await socket.SendAsync(payload, WebSocketMessageType.Text, true, timeout.Token);
    }
}
