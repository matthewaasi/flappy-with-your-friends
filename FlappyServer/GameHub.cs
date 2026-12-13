using System.Net.WebSockets;
using System.Text;
using FlappyCore;
using FlappyServer.Persistence.Entities;

namespace FlappyServer;

/// <summary>Runs the authoritative simulation for the multiplayer lobby.
/// One hub = one lobby. Passing a <see cref="Ratings"/> store turns the hub
/// into the COMPETITIVE track: signed-in accounts only, Race mode only, and
/// every finished round moves each player's Glicko-2 rating.</summary>
public sealed class GameHub(Action<string> log, Leaderboard leaderboard, Accounts accounts, CrewRecords? records = null,
    Stats? stats = null, string? serverVersion = null, GameplaySettings? gameplay = null, Ratings? ratings = null,
    string initialMode = Protocol.Race, bool allowModeChanges = true, CancellationToken stopping = default)
{
    private const int CountdownLeadMs = 600;
    private const int ReadyGraceMs = 250;
    private const int SnapshotIntervalMs = 50;
    private const int ResultsDelayFrames = GameSim.TickRate * 3 / 4;
    private const int MaxAheadFrames = 96;
    private const int MaxLateFrames = 60;

    private readonly object _gate = new();
    private readonly List<Client> _clients = new();
    // Admin observers are subscribers only. They never enter the player collection.
    private readonly List<GameOutbox> _observers = new();
    private readonly CrewRecords _records = records ?? new();
    private readonly Stats? _stats = stats;
    private readonly Ratings? _ratings = ratings;
    /// <summary>True on the Competitive hub: accounts only, Race only, ratings at stake.</summary>
    private readonly bool _ranked = ratings is not null;
    private int _nextPlayerId;
    private int _nextRoundId;
    private Round? _round;
    private bool _startScheduled;
    private int _startGeneration;
    private long? _autoStartAtMs;
    internal TimeSpan MajorityWait { get; init; } = TimeSpan.FromSeconds(10);
    private string _mode = initialMode;
    /// <summary>Competitive track: set when the lobby's round has ended and
    /// its sockets are being closed. The hub is dissolving — late joins (a
    /// requeue racing the lobby's retirement) are refused instead of landing
    /// in a dead lobby.</summary>
    private bool _lobbyOver;
    private bool _npcEligible;
    internal Random NpcDifficultyRandom { private get; init; } = Random.Shared;
    internal ReplayStore? Replays { private get; init; }

    private sealed class Client(int id, string name, string? accountName, GameOutbox? outbox)
    {
        public int Id { get; } = id;
        public string Name { get; } = name;
        public string? AccountName { get; } = accountName;
        public GameOutbox? Outbox { get; } = outbox;
        public bool IsNpc => Outbox is null;
        public string? ReplayAddress { get; init; }
        public string Skin = Skins.DefaultId;
        public BirdAccessory Accessories;
        public int? Level;
        public bool Spectator;
        public bool Ready;
        public int IdleAutoRounds;
        public int LastCoinScore = -1;
        public int Score;
        public bool Finished;
        /// <summary>Flaps this player registered in the current round
        /// (reset at round start; the results screen reports it per card).</summary>
        public int Flaps;
        /// <summary>Multiplayer race wins, all time — mirrored from the stats
        /// counters at join and refreshed after every round, so the lobby and
        /// results screens can show a per-player win total.</summary>
        public string? StatsKey;
        public int Wins;
        /// <summary>All-time multiplayer best captured at round start, so the
        /// round's score can be compared against it when the round ends
        /// (the leaderboard write may already have landed by then).</summary>
        public int PrevBest;
        /// <summary>Set when the finished round beat PrevBest; the results
        /// card badges it "Personal Best!". Reset at every round start.</summary>
        public bool NewBest;
        /// <summary>Stamped server-side from the session account at join —
        /// never trusted from the client (gates the force-start button).</summary>
        public bool IsAdmin;
        /// <summary>True on the Competitive track for a signed-in account:
        /// the card carries rating/rank and the round moves the rating.</summary>
        public bool Competitive;
        /// <summary>Current Glicko-2 rating (competitive track only).</summary>
        public double CompRating;
        /// <summary>Rating movement from the round that just ended.</summary>
        public double CompDelta;

        public Protocol.PlayerInfo Info() => new()
        {
            PlayerId = Id, Name = Name, Level = Level, Skin = Skin, IsNpc = IsNpc,
            Spectator = Spectator, Ready = Ready, Score = Score, Finished = Finished,
            Flaps = Flaps, Wins = Wins, Admin = IsAdmin, NewBest = NewBest, Accessories = Accessories,
            Rating = Competitive ? Math.Round(CompRating, 1) : null,
            Rank = Competitive ? BirdRanks.For(CompRating).Name : null,
            RatingDelta = Competitive ? Math.Round(CompDelta, 1) : null,
        };
    }

    private sealed class Round(int id, long seed, long startAtMs, string mode, GameplayTuning tuning, NpcTuning npcs, RunRewards rewards)
    {
        public int Id { get; } = id;
        public Guid DuelId { get; } = Guid.NewGuid();
        public long Seed { get; } = seed;
        public long StartAtMs { get; } = startAtMs;
        public string Mode { get; } = mode;
        public GameplayTuning Tuning { get; } = tuning;
        public NpcTuning Npcs { get; } = npcs;
        public RunRewards Rewards { get; } = rewards;
        public bool NpcsFinishing;
        public ReplayRecording? Replay;
        public bool ReplayInterrupted;
        public HashSet<Client> IdleCandidates { get; } = new();
        public Racer? Shared;
        public List<Client> Team { get; } = new();
        public int PilotId;
        public int ControlEpoch;
        public string? CrewKey;
        public string[] CrewMembers = [];
        public readonly Dictionary<string, int> CompletedBests = new(StringComparer.OrdinalIgnoreCase);
        public int CrewBest;
        public IEnumerable<Client> Participants => Shared is null ? Racers.Values.Select(r => r.Client) : Team;
        public int Frame;
        public int? ResultsFrame;
        public long LastSnapshotMs = startAtMs - CountdownLeadMs;
        public readonly Dictionary<int, Racer> Racers = new();
        public readonly Dictionary<string, Guid> CoinAwardIds = new(StringComparer.OrdinalIgnoreCase);

        public Guid? CoinAwardId(Client client) =>
            client.AccountName is { } name && CoinAwardIds.TryGetValue(name, out var id) ? id : null;
    }

    private readonly record struct Input(int Seq, int Frame);

    private sealed class Racer(Client client, GameSim sim)
    {
        public Client Client { get; } = client;
        public GameSim Sim { get; } = sim;
        public int? DeathFrame;
        public int? FlapFrame;
        public int LastReceived;
        public int LastScheduledFrame;
        public readonly Queue<Input> Pending = new();
        public readonly Queue<int> Recent = new();

        // Rejected inputs have no pending entry. A later rejection must never
        // acknowledge an earlier input that is still waiting for its tick.
        public int InputAck => Pending.TryPeek(out var next) ? next.Seq - 1 : LastReceived;

        public Protocol.BirdState Snapshot(Client? pilot = null) => new(Client.Id, Client.Name, Client.Skin,
            Sim.DeathWorldX ?? Sim.WorldX, Sim.BirdY, Sim.BirdV, Sim.BirdAngle, Sim.Score, DeathFrame, InputAck,
            Sim.Impact, (pilot ?? Client).IsAdmin, FlapFrame, (pilot ?? Client).Accessories, Client.IsNpc);
    }

    public int PlayerCount() { lock (_gate) return _clients.Count(c => !c.IsNpc); }

    internal void SetNpcEligibility(bool eligible)
    {
        lock (_gate)
        {
            if (_ranked || _mode != Protocol.Race || allowModeChanges) return;
            _npcEligible = eligible;
            ReconcileNpcs();
            BroadcastLobby();
            TryStartRound();
        }
    }

    // All membership and round mutations share the hub lock. New participants
    // wait in the spectator slot if the countdown or race is already underway.
    private void ReconcileNpcs()
    {
        int humans = _clients.Count(c => !c.IsNpc);
        var settings = gameplay?.Npcs ?? NpcTuning.Default;
        int desired = _npcEligible ? settings.Seats(humans) : 0;
        var birds = _clients.Where(c => c.IsNpc).ToArray();
        foreach (var bird in birds.Skip(desired))
        {
            _clients.Remove(bird);
            if (_round is { } round) RemoveFromRound(round, bird);
        }
        for (int i = birds.Length; i < desired; i++)
        {
            var pool = settings.Names.Split('\n');
            var available = pool.Except(_clients.Select(c => c.Name), StringComparer.OrdinalIgnoreCase).ToArray();
            var choices = available.Length > 0 ? available : pool;
            var bird = new Client(++_nextPlayerId, choices[Random.Shared.Next(choices.Length)], null, null)
            {
                Skin = i switch { 0 => "pigeon", 1 => "robin", _ => "cardinal" },
                Ready = _round is null, Spectator = _round is not null,
            };
            _clients.Add(bird);
        }
    }

    internal bool CanTopUp { get { lock (_gate) return !_lobbyOver && _round is null; } }

    public sealed record LobbyStatus(string? Host, string Mode, int Players, bool InProgress, GameplayTuning Settings, bool HostAdmin = false);
    public sealed record AdminPlayer(string Name, bool Spectator, bool Admin = false, bool IsNpc = false);
    public sealed record AdminGame(string Id, string Mode, bool Ranked, bool Private, bool InProgress, AdminPlayer[] Players);

    public LobbyStatus GetLobbyStatus()
    {
        lock (_gate)
        {
            var host = Host();
            return new(host?.Name, _mode, _clients.Count, _round is not null,
                _round?.Tuning ?? CurrentTuning(), host?.IsAdmin == true);
        }
    }

    public AdminGame? DescribeForAdmin(string id, bool isPrivate = false)
    {
        lock (_gate)
        {
            if (_lobbyOver || _clients.Count == 0) return null;
            return new(id, _mode, _ranked, isPrivate, _round is not null,
                _clients.Select(client => new AdminPlayer(client.Name, client.Spectator, client.IsAdmin, client.IsNpc)).ToArray());
        }
    }

    private GameplayTuning CurrentTuning()
    {
        // The Competitive track has its own tuning profile (admin-tunable),
        // independent of the Unranked Race settings.
        if (_ranked) return gameplay?.ForMode(Protocol.Competitive) ?? GameplayTuning.Race;
        return gameplay?.ForMode(_mode)
            ?? (_mode == Protocol.Endurance ? GameplayTuning.Endurance : GameplayTuning.Race);
    }

    /// <summary>
    /// The join gate, shared by the lobby and the Competitive matchmaker:
    /// protocol version, served release build, and the accounts-only ranked
    /// rule. Returns the error reason to send the client, or null when the
    /// join is valid. The matchmaker validates with this BEFORE queueing, so
    /// garbage never enters the matchmaking queue.
    /// </summary>
    internal static string? ValidateJoin(Protocol.JoinMsg? join, string? accountName, string? serverVersion, bool ranked)
    {
        if (join is null || string.IsNullOrWhiteSpace(join.Name)) return "Invalid join.";
        if (join.Version != Protocol.MultiplayerVersion)
            return "Multiplayer updated. Reload the page to join.";
        // Release-version gate: the client reports the build it was served
        // (stamped onto its script URL by the server). A stale or missing
        // build means outdated client code, so refuse the join and make the
        // player reload before they can play. serverVersion null = check off
        // (used by the test harness when it wants to exercise joins freely).
        if (serverVersion is not null && join.Build != serverVersion)
            return "New version available. Reload the page to play.";
        // The Competitive track is accounts-only: a guest has no rating to
        // attach, and a rating farm needs one identity per player.
        if (ranked && accountName is null)
            return "Competitive play is for signed-in accounts. Log in, then reload to fly.";
        return null;
    }

    /// <summary>Runs one player's lobby session. `preReadJoin` lets a caller
    /// that already consumed the socket's first message (the Competitive
    /// matchmaker, which validates before queueing) hand the join in instead
    /// of the hub reading it a second time.</summary>
    public async Task HandleAsync(WebSocket socket, string? accountName = null, Protocol.JoinMsg? preReadJoin = null,
        Task<string?>? firstInput = null, Func<bool>? moderated = null, string? guestKey = null,
        CancellationToken revoked = default, string? replayAddress = null)
    {
        using var outbox = new GameOutbox(socket);
        Client? client = null;
        Task writer = Task.CompletedTask;
        try
        {
            var first = (preReadJoin ?? Protocol.Deserialize(await ReceiveTextAsync(socket, outbox.Token) ?? ""))
                as Protocol.JoinMsg;
            if (first is null)
            {
                await SendErrorAsync(socket, "Invalid join.");
                return;
            }
            if (ValidateJoin(first, accountName, serverVersion, _ranked) is { } joinError)
            {
                await SendErrorAsync(socket, joinError);
                return;
            }
            var join = first;

            var name = (accountName ?? join.Name).Trim();
            if (name.Length > 16) name = name[..16];
            lock (_gate)
            {
                if (!revoked.IsCancellationRequested && !_lobbyOver && _clients.Count(c => !c.IsNpc) < (_ranked ? Protocol.CompetitivePlayers : Protocol.MaxPlayers))
                {
                    var profile = accounts.GetProfile(accountName);
                    client = new Client(++_nextPlayerId, name, accountName, outbox)
                    {
                        Spectator = _round is not null,
                        Level = profile?.Level,
                        Skin = profile?.Skin ?? Skins.DefaultId,
                        Accessories = profile?.VisibleAccessories ?? BirdAccessory.None,
                        IsAdmin = profile?.Admin == true,
                        StatsKey = accountName ?? guestKey,
                        ReplayAddress = replayAddress,
                        Wins = _stats?.GetUser(accountName ?? guestKey)?.Wins ?? 0,
                        Competitive = _ranked,
                        CompRating = _ranked && accountName is not null ? _ratings!.Get(accountName).Rating : 0,
                    };
                    _clients.Add(client);
                    ReconcileNpcs();
                    Send(client, new Protocol.JoinedMsg { PlayerId = client.Id, Version = Protocol.MultiplayerVersion });
                    BroadcastLobby(client);
                    TryStartRound();
                    if (_round is { } round)
                    {
                        SendStart(outbox, round, client);
                        outbox.Publish(Protocol.Serialize(Capture(round)));
                    }
                }
            }

            if (client is null)
            {
                await SendErrorAsync(socket, "Server full.");
                return;
            }
            writer = outbox.WriteAsync();
            log($"'{client.Name}' joined. ({PlayerCount()} online)");

            while (await (firstInput ?? ReceiveTextAsync(socket, outbox.Token)) is { } line)
            {
                firstInput = null;
                var message = Protocol.Deserialize(line);
                lock (_gate)
                {
                    if (revoked.IsCancellationRequested) break;
                    switch (message)
                    {
                        case Protocol.StartRoundMsg:
                            TryStartRound();
                            break;
                        case Protocol.AdminStartMsg:
                            ForceStartRound(client);
                            break;
                        case Protocol.ReadyMsg ready:
                            if (_ranked && ready.Spectate) break;
                            if (!ready.Spectate || _round is null)
                            {
                                client.Spectator = ready.Spectate;
                                client.Ready = ready.Ready && !ready.Spectate;
                                if (client.Ready || ready.Spectate)
                                {
                                    client.IdleAutoRounds = 0;
                                    _round?.IdleCandidates.Remove(client);
                                }
                            }
                            BroadcastLobby();
                            TryStartRound();
                            break;
                        case Protocol.FlapMsg flap:
                            ReceiveFlap(client, flap);
                            break;
                        case Protocol.SetModeMsg mode:
                            if (allowModeChanges && !_ranked && _round is null && client == Host()
                                && mode.Mode is Protocol.Race or Protocol.Endurance
                                && mode.Mode != _mode)
                            {
                                _mode = mode.Mode;
                                foreach (var peer in _clients) peer.Ready = false;
                                BroadcastLobby();
                                TryStartRound();
                            }
                            break;
                        case Protocol.PassControlMsg pass:
                            ReceivePass(client, pass);
                            break;
                        case Protocol.PingMsg ping:
                            Send(client, new Protocol.PongMsg { T = ping.T, ServerTimeMs = Environment.TickCount64 });
                            break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The socket closed or its writer timed out.
        }
        finally
        {
            outbox.Stop();
            if (client is not null)
            {
                lock (_gate)
                {
                    _clients.Remove(client);
                    var cancelRanked = _ranked && (moderated?.Invoke() == true || stopping.IsCancellationRequested);
                    if (_round is { } round)
                    {
                        if (cancelRanked) CancelRound(round);
                        else RemoveFromRound(round, client);
                    }
                    else if (_ranked && !cancelRanked && !_lobbyOver && !client.Ready && _clients.Count == 1)
                        PublishResult(Guid.NewGuid(), [client, _clients[0]], null, client);
                    ReconcileNpcs();
                    BroadcastLobby();
                    if (_clients.Count == 0 && !_lobbyOver)
                    {
                        var closed = Protocol.Serialize(new Protocol.ErrorMsg { Reason = "That lobby has closed." });
                        foreach (var observer in _observers)
                        {
                            observer.Control(closed, roundBoundary: true);
                            observer.RequestClose();
                        }
                    }
                    TryStartRound();
                }
                log($"'{client.Name}' left. ({PlayerCount()} online)");
            }
            await writer;
        }
    }

    public async Task ObserveAsync(WebSocket socket, string? accountName, CancellationToken requestAborted)
    {
        using var outbox = new GameOutbox(socket);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, outbox.Token);
        Task? writer = null;
        try
        {
            using var joinTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            joinTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            var join = Protocol.Deserialize(await ReceiveTextAsync(socket, joinTimeout.Token) ?? "") as Protocol.JoinMsg;
            var error = !accounts.IsAdmin(accountName) ? "Sign in as an admin."
                : ValidateJoin(join, accountName, serverVersion, _ranked);
            if (error is not null)
            {
                await SendErrorAsync(socket, error);
                return;
            }

            bool admitted = false;
            lock (_gate)
            {
                if (!_lobbyOver && _clients.Count > 0)
                {
                    _observers.Add(outbox);
                    admitted = true;
                    outbox.Control(Protocol.Serialize(new Protocol.JoinedMsg
                    {
                        PlayerId = 0, Version = Protocol.MultiplayerVersion,
                    }), roundBoundary: false);
                    outbox.Control(LobbySnapshot(), roundBoundary: false);
                    if (_round is { } round)
                    {
                        SendStart(outbox, round);
                        outbox.Publish(Protocol.Serialize(Capture(round)));
                    }
                }
            }
            if (!admitted)
            {
                await SendErrorAsync(socket, "That lobby has closed.");
                return;
            }

            writer = outbox.WriteAsync();
            while (await ReceiveTextAsync(socket, lifetime.Token) is { } line)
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
            lock (_gate) _observers.Remove(outbox);
            outbox.Stop();
            if (writer is not null) await writer;
        }
    }

    // All round state and outbox enqueues are serialized by _gate. Each socket
    // has its own writer and no network await runs under this lock.
    private void TryStartRound()
    {
        if (_round is not null || _lobbyOver) return;
        var seats = _clients.Where(c => !c.Spectator).ToArray();
        int humans = seats.Count(c => !c.IsNpc);
        bool enough = humans > 0 && seats.Length >= Protocol.MinPlayers;
        bool unanimous = enough && seats.All(c => c.Ready);
        bool majority = enough && !_ranked && !unanimous && seats.Count(c => !c.IsNpc && c.Ready) * 2 > humans;
        if (_startScheduled == unanimous && _autoStartAtMs.HasValue == majority) return;
        int generation = ++_startGeneration;
        _startScheduled = unanimous;
        _autoStartAtMs = majority ? Environment.TickCount64 + (long)MajorityWait.TotalMilliseconds : null;
        BroadcastLobby();
        if (unanimous || majority) _ = StartAfterReadyWindowAsync(generation, majority);
    }

    /// <summary>
    /// Admin override of the round start: fires immediately, regardless of
    /// ready state and the minimum player count — an admin alone in an empty
    /// lobby starts a solo race. IsAdmin is stamped server-side from the
    /// session account at join, so a forged adminStart from anyone else is a
    /// no-op (the red button is a convenience, not the gate).
    /// </summary>
    private void ForceStartRound(Client client)
    {
        if (!client.IsAdmin || _ranked || _round is not null) return;
        var entry = accounts.Audit.Begin(client.AccountName!, "Force start", _mode, "");
        client.Spectator = false;   // an admin pressing start is always a player
        client.Ready = true;
        _startScheduled = false;    // skip the ready grace window: admins mean it now
        BroadcastLobby();
        StartRoundIfReady(force: true);
        accounts.Audit.Finish(entry, _round == null ? "Rejected" : "Succeeded");
    }

    private async Task StartAfterReadyWindowAsync(int generation, bool majority)
    {
        // Ready and Join Next arrive on different sockets. Give in-flight
        // roster changes a short window before committing the round membership.
        await Task.Delay(majority ? MajorityWait : TimeSpan.FromMilliseconds(ReadyGraceMs));
        lock (_gate)
        {
            if (generation == _startGeneration) StartRoundIfReady(majority: majority);
        }
    }

    private void StartRoundIfReady(bool force = false, bool majority = false)
    {
        if (_round is not null) return;
        var players = _clients.Where(c => !c.Spectator).ToArray();
        // The force path is the admin override (see ForceStartRound): ready
        // state and the minimum player count do not apply. An admin alone in
        // an empty lobby starts a solo race.
        if (!force && (players.Length < Protocol.MinPlayers || (!majority && players.Any(c => !c.Ready)))) return;
        if (!players.Any(c => !c.IsNpc)) return;

        var tuning = CurrentTuning();
        var round = new Round(++_nextRoundId, (uint)Random.Shared.NextInt64(),
            Environment.TickCount64 + CountdownLeadMs, _mode, tuning, gameplay?.Npcs ?? NpcTuning.Default,
            accounts.RewardsFor(_ranked ? "ranked" : allowModeChanges ? "private" : "quick"));
        _round = round;
        _startGeneration++;
        _startScheduled = false;
        _autoStartAtMs = null;
        if (majority)
        {
            round.IdleCandidates.UnionWith(players.Where(c => !c.IsNpc && !c.Ready));
            players = players.OrderByDescending(c => c.Ready).ToArray();
        }
        if (round.Mode == Protocol.Endurance)
        {
            round.Team.AddRange(players);
            round.CrewKey = CrewRecords.Key(players.Select(p => (accounts.CrewIdentity(p.AccountName), p.Name)));
            round.CrewMembers = players.Select(p => CrewRecords.EncodeMember(p.Name, p.AccountName != null)).ToArray();
            round.CrewBest = _records.Best(round.CrewKey);
            round.Shared = CreateRacer(round, players[0], fixedDifficulty: true);
            round.Racers.Add(players[0].Id, round.Shared);
            round.PilotId = players[0].Id;
            round.ControlEpoch = 1;
        }
        else
        {
            foreach (var player in players)
                round.Racers.Add(player.Id, CreateRacer(round, player, fixedDifficulty: false));
        }
        foreach (var player in players)
            if (player.AccountName is { } name) round.CoinAwardIds.TryAdd(name, Guid.NewGuid());
        foreach (var client in _clients)
        {
            client.Score = 0;
            client.LastCoinScore = -1;
            client.Flaps = 0;
            client.Finished = false;
            client.Ready = false;
            client.NewBest = false;
            client.CompDelta = 0;
            if (client.Outbox is { } outbox) SendStart(outbox, round, client);
        }
        foreach (var observer in _observers) SendStart(observer, round);
        if (round.Shared is null)
        {
            // Race: snapshot each racer's all-time best BEFORE the round's
            // scores reach the leaderboard, so the results screen can tell a
            // personal best from a good-but-not-best run. Guests keep no
            // all-time board (leaderboard is users-only), so they never PR.
            foreach (var racer in round.Racers.Values)
                if (racer.Client.AccountName is not null)
                    racer.Client.PrevBest =
                        leaderboard.Best(racer.Client.Name, Leaderboard.ScoreMode.Multiplayer)?.Score ?? 0;
        }
        BroadcastLobby();
        Publish(round);
        log($"Round {round.Id} starting (seed {round.Seed}).");
        _ = RunRoundAsync(round);
    }

    public void RefreshAppearance(string? accountName)
    {
        lock (_gate)
        {
            var profile = accounts.GetProfile(accountName);
            if (profile is null) return;
            var connected = _clients.Where(c =>
                string.Equals(c.AccountName, profile.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (connected.Length == 0) return;
            foreach (var client in connected)
            {
                client.IsAdmin = profile.Admin;
                client.Level = profile.Level;
                client.Skin = profile.Skin;
                client.Accessories = profile.VisibleAccessories;
                if (_ranked) client.CompRating = _ratings!.Get(profile.Name).Rating;
            }
            BroadcastLobby();
            if (_round is { } round) Publish(round);
        }
    }

    private Client? Host() => _clients.FirstOrDefault(c => !c.Spectator && !c.IsNpc) ?? _clients.FirstOrDefault(c => !c.IsNpc);

    private Racer CreateRacer(Round round, Client client, bool fixedDifficulty)
    {
        int spread = round.Tuning.StartYSpread;
        var sim = new GameSim(round.Seed, round.Tuning)
        {
            StartYOffset = Random.Shared.Next(-spread, spread + 1),
            Spectate = true,
            FixedDifficulty = fixedDifficulty,
            NpcTargetScore = client.IsNpc ? NpcDifficultyRandom.Next(round.Npcs.MinScore, round.Npcs.MaxScore + 1) : null,
            NpcMissHigh = client.IsNpc && Random.Shared.Next(2) == 0,
            NpcSettings = round.Npcs,
        };
        sim.BeginMultiplayerRound(round.Seed);
        return new Racer(client, sim);
    }

    private static void SendStart(GameOutbox outbox, Round round, Client? client = null)
    {
        var racer = client is null ? null : round.Racers.GetValueOrDefault(client.Id);
        outbox.Control(Protocol.Serialize(new Protocol.RoundStartMsg
        {
            RoundId = round.Id, Mode = round.Mode, Tuning = round.Tuning, Seed = round.Seed, StartAtMs = round.StartAtMs,
            ServerTimeMs = Environment.TickCount64,
            Spectating = client is null || (round.Shared is null ? racer is null : !round.Team.Contains(client)),
            StartYOffset = (int)((round.Shared ?? racer)?.Sim.StartYOffset ?? 0),
        }), roundBoundary: true);
    }

    private void ReceiveFlap(Client client, Protocol.FlapMsg flap)
    {
        if (_round is not { } round || flap.RoundId != round.Id || flap.ControlEpoch != round.ControlEpoch) return;
        var racer = round.Shared is not null
            ? (client.Id == round.PilotId ? round.Shared : null)
            : round.Racers.GetValueOrDefault(client.Id);
        if (racer is null || flap.Seq <= 0 || flap.Seq - 1 != racer.LastReceived)
            return;

        racer.LastReceived = flap.Seq;
        if (racer.DeathFrame is not null || flap.Frame < GameSim.CountdownTicks
            || flap.Frame < (long)round.Frame - MaxLateFrames || flap.Frame > (long)round.Frame + MaxAheadFrames)
            return;

        // Late input runs at the next unstepped frame. Preserve sequence order
        // when a clock adjustment or a burst would otherwise reorder targets.
        int frame = Math.Max(Math.Max(flap.Frame, round.Frame), racer.LastScheduledFrame);
        if (!FlapRate.TryAccept(racer.Recent, frame)) return;

        racer.LastScheduledFrame = frame;
        racer.Pending.Enqueue(new Input(flap.Seq, frame));
        client.IdleAutoRounds = 0;
        round.IdleCandidates.Remove(client);
    }

    private void ReceivePass(Client client, Protocol.PassControlMsg pass)
    {
        if (_round is not { Shared: { DeathFrame: null } shared } round || pass.RoundId != round.Id
            || client.Id != round.PilotId || pass.ControlEpoch != round.ControlEpoch || pass.PlayerId == client.Id
            || !round.Team.Any(peer => peer.Id == pass.PlayerId)) return;
        TransferControl(round, shared, pass.PlayerId);
        client.IdleAutoRounds = 0;
        round.IdleCandidates.Remove(client);
        Publish(round);
    }

    private static void TransferControl(Round round, Racer shared, int pilotId)
    {
        // A handoff takes effect at the next unstepped tick. Commands from
        // the old control epoch cannot change the shared bird after this point.
        round.PilotId = pilotId;
        round.ControlEpoch++;
        shared.LastReceived = 0;
        shared.LastScheduledFrame = round.Frame;
        shared.Pending.Clear();
        var applied = shared.Recent.Where(frame => frame < round.Frame).ToArray();
        shared.Recent.Clear();
        foreach (var frame in applied) shared.Recent.Enqueue(frame);
    }

    private void RemoveFromRound(Round round, Client client)
    {
        if (_ranked && round.Racers.ContainsKey(client.Id))
        {
            // Once both runs end, their scores decide the result even if a
            // socket closes during the results delay or pending score writes.
            if (round.ResultsFrame is not null) return;
            long playAt = round.StartAtMs + GameSim.CountdownTicks * 1000 / GameSim.TickRate;
            if (Environment.TickCount64 >= playAt)
            {
                FinishRound(round, client);
                return;
            }
            CancelRound(round);
            return;
        }
        if (round.Shared is { } shared)
        {
            if (!round.Team.Remove(client)) return;
            if (round.Team.Count > 0)
            {
                if (client.Id == round.PilotId && shared.DeathFrame is null)
                    TransferControl(round, shared, round.Team[0].Id);
                Publish(round);
                return;
            }
        }
        else
        {
            if (round.Racers.Count == 1 && round.Racers.ContainsKey(client.Id)) round.Replay?.Record(Capture(round));
            if (!round.Racers.Remove(client.Id, out var departed)) return;
            if (round.Racers.Count > 0)
            {
                if (!client.IsNpc && departed.DeathFrame is null && round.Racers.Values.All(racer => racer.Client.IsNpc))
                    round.ReplayInterrupted = true;
                round.Replay?.Record(Capture(round));
                ScheduleResultsIfAllDead(round);
                return;
            }
        }

        CancelRound(round);
    }

    private void CancelRound(Round round)
    {
        if (round.Replay is { } replay)
        {
            if (round.Racers.Count > 0) replay.Record(Capture(round));
            replay.Finish("Interrupted");
        }
        _round = null;
        ReadyNpcsForNextRace();
        var canceled = Protocol.Serialize(new Protocol.RoundCanceledMsg { RoundId = round.Id });
        foreach (var peer in AllOutboxes()) peer.Control(canceled, roundBoundary: true);
    }

    private void ReadyNpcsForNextRace()
    {
        foreach (var bird in _clients.Where(c => c.IsNpc))
        {
            bird.Spectator = false;
            bird.Ready = true;
        }
    }

    private async Task RunRoundAsync(Round round)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(8));
        while (await timer.WaitForNextTickAsync())
        {
            lock (_gate)
            {
                if (_round != round) return;
                long now = Environment.TickCount64;
                long clockFrame = Math.Max(0, (now - round.StartAtMs) * GameSim.TickRate / 1000);
                long target = Math.Min(clockFrame, (long)round.Frame + GameSim.TickRate);
                while (round.Frame < target)
                {
                    Step(round);
                    ScheduleResultsIfAllDead(round);
                    if (round.Frame >= round.ResultsFrame) break;
                }

                if (round.Frame >= round.ResultsFrame)
                {
                    Publish(round);
                    break;
                }
                if (now - round.LastSnapshotMs >= SnapshotIntervalMs)
                {
                    round.LastSnapshotMs = now;
                    Publish(round);
                }
            }
        }

        lock (_gate) FinishRound(round);
    }

    // Both normal completion and departures hold _gate. Only the active
    // round can be finalized, and its duel ID also guards the database write.
    private void FinishRound(Round round, Client? quitter = null)
    {
        if (_round != round) return;
        var state = Capture(round);
        BeginReplay(round, state);
        round.Replay?.Record(state);
        var outcome = quitter is not null ? "Forfeit" : round.ReplayInterrupted ? "Interrupted" : "Completed";
        round.Replay?.Finish(outcome, quitter?.Id);
        PublishResult(round.DuelId, round.Participants.ToArray(), state, quitter, round);
    }

    private void RecordRun(Round round, Client? quitter, Dictionary<GameOutbox, Protocol.RunProgress> awards)
    {
        foreach (var (name, best) in round.CompletedBests)
            leaderboard.Submit(name, best, Leaderboard.ScoreMode.Multiplayer);
        if (round.CrewKey is { } crew && round.Shared is { } shared)
            _records.Submit(crew, shared.Sim.Score, round.CrewMembers);
        if (quitter is not null)
        {
            foreach (var racer in round.Racers.Values)
            {
                racer.Client.Score = racer.Sim.Score;
                racer.Client.Finished = true;
            }
        }
        else if (round.Shared is null)
        {
            // Race: credit XP, then the profile counters — rounds +1, the
            // run's pipes, and a win for whoever topped the board (ties
            // all count; a 0-0 round awards none).
            var top = round.Racers.Values.Count > 0 ? round.Racers.Values.Max(r => r.Sim.Score) : 0;
            var earnsCoins = top > 0 && round.Racers.Count >= Protocol.MinPlayers;
            foreach (var racer in round.Racers.Values)
            {
                var client = racer.Client;
                if (client.IsNpc) continue;
                var award = accounts.AwardXp(client.AccountName, racer.Sim.Score,
                    racer.Sim.Score > 0 ? round.CoinAwardId(client) : null, multiplayer: true, rules: round.Rewards, earnsPipeCoins: earnsCoins);
                if (award is not null)
                {
                    client.Level = award.LevelAfter;
                    if (client.Outbox is { } outbox) awards[outbox] = award.Progress();
                }
                _stats?.RecordRound(client.StatsKey, racer.Sim.Score, top > 0 && racer.Sim.Score == top);
                if (client.AccountName is not null && racer.Sim.Score > client.PrevBest)
                    client.NewBest = true;
            }
        }
        else
        {
            // Endurance: the crew shares one run — everyone gets the round,
            // nobody gets pipes or a win from it.
            foreach (var member in round.Team)
            {
                _stats?.RecordRound(member.StatsKey, 0, false);
                if (round.Team.Count < Protocol.MinPlayers || round.Shared.Sim.Score == 0) continue;
                var award = accounts.AwardXp(member.AccountName, round.Shared.Sim.Score, round.CoinAwardId(member),
                    multiplayer: true, rules: round.Rewards);
                if (award is not null)
                {
                    member.Level = award.LevelAfter;
                    if (member.Outbox is { } outbox) awards[outbox] = award.Progress();
                }
            }
        }
    }

    private void PublishResult(Guid duelId, Client[] players, Protocol.RoundStateMsg? state,
        Client? quitter, Round? round = null)
    {
        var awards = new Dictionary<GameOutbox, Protocol.RunProgress>();
        (Client One, Client Two, Protocol.HeadToHead Record)? rankedRecord = null;
        string? saveWarning = null;
        bool Save()
        {
            if (round is not null) RecordRun(round, quitter, awards);
            if (_ranked) rankedRecord = UpdateCompetitiveRatings(duelId, players[0], players[1], quitter);
            return true;
        }
        try
        {
            if (accounts.Database is not { } database) Save();
            else
            {
                // Match the admin editor's store-lock order before taking the database lease.
                lock (leaderboard.SyncRoot)
                lock (_records.SyncRoot)
                lock (_ratings?.SyncRoot ?? _gate)
                lock (_stats?.SyncRoot ?? _gate)
                lock (_stats?.CounterGate ?? _gate)
                lock (accounts.SyncRoot)
                {
                    // Preserve counters from earlier ticks before changing round totals.
                    _stats?.Flush(requireSuccess: true);
                    for (int attempt = 1; ; attempt++)
                    {
                        try
                        {
                            database.Atomic(() =>
                            {
                                if (!database.ClaimResult(duelId)) return false;
                                Save();
                                _stats?.Flush(requireSuccess: true);
                                return true;
                            });
                            break;
                        }
                        catch
                        {
                            leaderboard.ReloadAfterRollback();
                            _records.ReloadAfterRollback();
                            _ratings?.ReloadAfterRollback();
                            _stats?.ReloadAfterRollback();
                            accounts.ReloadAfterRollback();
                            awards.Clear();
                            rankedRecord = null;
                            foreach (var player in players)
                            {
                                player.CompDelta = 0;
                                player.NewBest = false;
                                player.Level = accounts.GetProfile(player.AccountName)?.Level;
                                if (_ranked) player.CompRating = _ratings!.Get(player.AccountName).Rating;
                            }
                            if (attempt == 2) throw;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log($"Round {duelId} persistence failed: {ex.GetBaseException().Message}");
            awards.Clear();
            rankedRecord = null;
            saveWarning = "The server could not confirm this result was saved.";
            foreach (var player in players)
            {
                player.CompDelta = 0;
                player.NewBest = false;
                player.Level = accounts.GetProfile(player.AccountName)?.Level;
                if (_ranked) player.CompRating = _ratings!.Get(player.AccountName).Rating;
            }
        }

        // Wins just changed for whoever topped the board: refresh every
        // player's mirrored counter so the standings and the next lobby
        // snapshot carry the new totals.
        foreach (var player in _clients)
            player.Wins = _stats?.GetUser(player.StatsKey)?.Wins ?? player.Wins;

        var standings = players.Select(c => c.Info())
            .OrderBy(p => p.PlayerId == quitter?.Id).ThenByDescending(p => p.Score).ToList();
        var result = new Protocol.RoundResultMsg
        {
            SaveWarning = saveWarning, State = state, Standings = standings, NextRoundInMs = 8000, ForfeitedPlayerId = quitter?.Id,
        };
        var publicResult = Protocol.Serialize(result);
        foreach (var peer in AllOutboxes())
        {
            result.Progress = awards.GetValueOrDefault(peer);
            result.CoinsGained = result.Progress is { CoinsGained: > 0 } reward ? reward.CoinsGained : null;
            if (rankedRecord is { } ranked && (peer == ranked.One.Outbox || peer == ranked.Two.Outbox))
            {
                result.RankedRecord = peer == ranked.One.Outbox ? ranked.Record
                    : new(ranked.Record.Losses, ranked.Record.Wins);
                peer.Control(Protocol.Serialize(result), roundBoundary: true);
            }
            else if (result.Progress is not null)
            {
                result.RankedRecord = null;
                peer.Control(Protocol.Serialize(result), roundBoundary: true);
            }
            else peer.Control(publicResult, roundBoundary: true);
        }
        log("Round over. " + string.Join(", ", standings.Select(p => $"{p.Name}: {p.Score}")));
        _round = null;
        if (_ranked)
        {
            // Competitive rounds are one-shot: after the standings land,
            // everyone is kicked out of the lobby. The client's results
            // screen offers Return to Menu / Requeue (a fresh search) —
            // nobody waits in a dead lobby for a rematch in place. The
            // outbox flushes the result first, then closes each socket;
            // the emptied lobby is retired by the matchmaker.
            _lobbyOver = true;
            foreach (var peer in AllOutboxes()) peer.RequestClose();
        }
        else
        {
            if (round is not null)
                foreach (var client in round.IdleCandidates)
                {
                    if (++client.IdleAutoRounds < 3) continue;
                    client.Spectator = true;
                    client.Ready = false;
                    client.IdleAutoRounds = 0;
                }
            ReadyNpcsForNextRace();
            BroadcastLobby();
            TryStartRound();
        }
    }

    private (Client One, Client Two, Protocol.HeadToHead Record)? UpdateCompetitiveRatings(Guid duelId, Client one, Client two, Client? quitter)
    {
        var outcome = quitter == one ? Ratings.DuelOutcome.PlayerOneForfeit
            : quitter == two ? Ratings.DuelOutcome.PlayerTwoForfeit
            : one.Score > two.Score ? Ratings.DuelOutcome.PlayerOneWin
            : one.Score < two.Score ? Ratings.DuelOutcome.PlayerTwoWin
            : Ratings.DuelOutcome.Draw;
        if (_ratings!.ApplyDuel(duelId, one.AccountName!, two.AccountName!, outcome) is not { } updates) return null;
        one.CompRating = updates.One.After.Rating;
        one.CompDelta = updates.One.Delta;
        two.CompRating = updates.Two.After.Rating;
        two.CompDelta = updates.Two.Delta;

        try
        {
            return (one, two, _ratings!.HeadToHead(one.AccountName!, two.AccountName!));
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or InvalidOperationException or IOException)
        {
            log($"Could not read ranked record for duel {duelId}: {ex.Message}");
            return null;
        }
    }

    private void ScheduleResultsIfAllDead(Round round)
    {
        if (round.ResultsFrame is not null || round.Racers.Values.Any(r => !r.Client.IsNpc && r.DeathFrame is null)) return;
        if (round.Racers.Values.Any(r => r.DeathFrame is null))
        {
            if (!round.NpcsFinishing)
            {
                round.NpcsFinishing = true;
                foreach (var racer in round.Racers.Values.Where(r => r.Client.IsNpc && r.DeathFrame is null))
                    racer.Sim.FinishNpcAfter(Random.Shared.Next(round.Npcs.MinExtraPipes, round.Npcs.MaxExtraPipes + 1));
            }
            return;
        }
        round.ResultsFrame = round.Frame + ResultsDelayFrames;
        round.LastSnapshotMs = Environment.TickCount64;
        Publish(round);
    }

    private void Step(Round round)
    {
        bool collision = false;
        foreach (var racer in round.Racers.Values)
        {
            int flaps = 0;
            if (racer.Sim.WantsNpcFlap())
            {
                racer.Sim.Flap();
                flaps++;
            }
            while (racer.Pending.TryPeek(out var input) && input.Frame <= round.Frame)
            {
                racer.Pending.Dequeue();
                if (racer.Sim.State == GameSim.Phase.Playing)
                {
                    racer.Sim.Flap();
                    flaps++;
                }
            }
            if (flaps > 0)
            {
                racer.FlapFrame = round.Frame;
                var pilot = round.Shared is null ? racer.Client : round.Team.First(c => c.Id == round.PilotId);
                pilot.Flaps += flaps;
                if (!pilot.IsNpc) _stats?.RecordFlaps(pilot.StatsKey, flaps);
                var sound = Protocol.Serialize(new Protocol.FlapSoundMsg { RoundId = round.Id });
                foreach (var peer in AllOutboxes())
                    if (peer != pilot.Outbox) peer.PlaySound(sound);
            }

            racer.Sim.Step(advanceCourse: round.ResultsFrame is null);
            if (racer.DeathFrame is null && racer.Sim.State == GameSim.Phase.Dead)
            {
                collision = true;
                racer.DeathFrame = racer.Sim.Frame;
                racer.Pending.Clear();
                int score = racer.Sim.Score;
                if (round.Shared is null)
                {
                    racer.Client.Finished = true;
                    racer.Client.Score = score;
                    // The leaderboard is users-only: guest scores never reach
                    // it. Their flaps/rounds/wins/pipes still count (Stats).
                    if (racer.Client.AccountName is not null)
                        round.CompletedBests[racer.Client.AccountName] = Math.Max(score, round.CompletedBests.GetValueOrDefault(racer.Client.AccountName));
                }
                else
                {
                    foreach (var member in round.Team) { member.Finished = true; member.Score = score; }
                }
            }
        }
        round.Frame++;
        if (Replays is not null && round.Frame == GameSim.CountdownTicks) BeginReplay(round, Capture(round));
        if (collision && round.Replay is { } replay) replay.Record(Capture(round));
    }

    private void BeginReplay(Round round, Protocol.RoundStateMsg state)
    {
        if (round.Replay is not null || Replays is not { } replays) return;
        var mode = _ranked ? "ranked" : !allowModeChanges ? "quick" : round.Mode;
        var players = round.Participants.Select(client => new ReplayParticipant
        {
            PlayerId = client.Id, Name = client.Name, IsNpc = client.IsNpc,
            AccountIdentity = accounts.CrewIdentity(client.AccountName), GuestAddress = client.ReplayAddress,
        }).ToArray();
        round.Replay = replays.Begin(mode, serverVersion ?? "unknown", round.Tuning, players, state);
    }

    private static Protocol.RoundStateMsg Capture(Round round) => new()
    {
        RoundId = round.Id, Frame = round.Frame, ServerTimeMs = Environment.TickCount64,
        Course = round.Racers.Values.First().Sim.CaptureCourse(),
        CourseStopFrame = round.ResultsFrame - ResultsDelayFrames,
        Players = round.Shared is { } shared
            ? [shared.Snapshot(round.Team.Find(c => c.Id == round.PilotId))]
            : round.Racers.Values.Select(r => r.Snapshot()).ToArray(),
        Team = round.Shared is null ? null : new(round.PilotId, round.ControlEpoch, round.Team.Select(c => c.Id).ToArray(), round.CrewBest),
    };

    private void Publish(Round round)
    {
        bool eligible = (round.Shared is null ? round.Racers.Count : round.Team.Count) >= Protocol.MinPlayers;
        foreach (var client in round.Participants)
        {
            if (client.AccountName is null) continue;
            int score = eligible ? (round.Shared ?? round.Racers[client.Id]).Sim.Score : 0;
            if (score == client.LastCoinScore) continue;
            client.LastCoinScore = score;
            if (accounts.CoinProgress(client.AccountName, round.Id, score, multiplayer: true, rules: round.Rewards) is { } progress)
                Send(client, progress);
        }
        var state = Capture(round);
        round.Replay?.Record(state);
        var json = Protocol.Serialize(state);
        foreach (var peer in AllOutboxes()) peer.Publish(json);
    }

    // All callers enumerate this inside the hub lock.
    private IEnumerable<GameOutbox> AllOutboxes() => _clients.Select(client => client.Outbox).OfType<GameOutbox>().Concat(_observers);

    private string LobbySnapshot() => Protocol.Serialize(new Protocol.LobbyMsg
        {
            Mode = _mode, HostId = Host()?.Id, Players = _clients.Select(c => c.Info()).ToList(),
            AutoStartAtMs = _autoStartAtMs, ServerTimeMs = Environment.TickCount64,
        });

    private void BroadcastLobby(Client? newcomer = null)
    {
        var json = LobbySnapshot();
        foreach (var client in _clients)
        {
            if (client == newcomer) client.Outbox?.Control(json, roundBoundary: false);
            else client.Outbox?.Lobby(json);
        }
        foreach (var observer in _observers) observer.Lobby(json);
    }

    private static void Send(Client client, Protocol.Message message, bool roundBoundary = false) =>
        client.Outbox?.Control(Protocol.Serialize(message), roundBoundary);

    internal static async Task SendErrorAsync(WebSocket socket, string reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var bytes = Encoding.UTF8.GetBytes(Protocol.Serialize(new Protocol.ErrorMsg { Reason = reason }));
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, timeout.Token);
    }

    internal static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken token)
    {
        // A complete input or join fits comfortably in this buffer. Decode
        // once, after all fragments arrive, to preserve split UTF-8 characters.
        var buffer = new byte[4096];
        int length = 0;
        while (length < buffer.Length)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(length), token);
            if (result.MessageType != WebSocketMessageType.Text) return null;
            length += result.Count;
            if (result.EndOfMessage) return Encoding.UTF8.GetString(buffer, 0, length);
        }
        return null;
    }
}
