using System.Net.WebSockets;
using System.Text;
using FlappyCore;

namespace FlappyServer;

/// <summary>
/// Competitive matchmaking: instead of one shared lobby, the matchmaker
/// queues signed-in players and spins up as many lobbies as the queue needs.
/// A lobby is grouped around its longest-waiting player and filled with the
/// CLOSEST ratings available (within <see cref="MatchWindow"/> points); once
/// a player has waited longer than <see cref="DefaultWidenAfter"/>, the
/// matchmaker gives up on close matches and deals them into the nearest
/// lobby that will take them, so nobody waits forever for a perfect match.
///
/// Lobbies live and die on demand: an emptied lobby is retired, and a lobby
/// left short-handed by a departure is topped up from the queue first, so a
/// player never ends up stranded waiting for lobbies that will never come.
/// Once matched, a player's lobby behaves exactly like any other Competitive
/// lobby (ready-up, rounds, ratings) — matchmaking only decides who flies
/// together.
/// </summary>
public sealed class Matchmaker : IDisposable
{
    /// <summary>Two ratings this many points apart still count as a close
    /// match.</summary>
    public const double MatchWindow = 300;

    /// <summary>How long a player waits for a close match before the search
    /// widens to any rating.</summary>
    public static readonly TimeSpan DefaultWidenAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultTick = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _admission = new(64);
    private readonly object _gate = new();
    private readonly List<Ticket> _queue = new();
    private readonly List<Lobby> _lobbies = new();
    private readonly HashSet<string> _activeAccounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string> _log;
    private readonly Leaderboard _leaderboard;
    private readonly Accounts _accounts;
    private readonly CrewRecords? _records;
    private readonly Stats? _stats;
    private readonly string? _serverVersion;
    private readonly GameplaySettings? _gameplay;
    private readonly Ratings _ratings;
    private readonly TimeSpan _widenAfter;
    private readonly TimeSpan _tick;
    private readonly CancellationToken _stopping;
    private readonly CancellationTokenSource _cts;
    private readonly Task _loop;
    private bool _disposed;

    /// <summary>One player waiting in the queue, from socket open to lobby
    /// handoff. `Dispatched` fires when a lobby has been found; the awaiting
    /// <see cref="AcceptAsync"/> then hands the socket to the lobby itself,
    /// so the socket's whole life stays owned by exactly one reader/writer.</summary>
    private sealed class Ticket
    {
        public required WebSocket Socket { get; init; }
        public required string? AccountName { get; init; }
        public required Protocol.JoinMsg Join { get; init; }
        public long EnqueuedAtMs { get; } = Environment.TickCount64;
        /// <summary>The player's Glicko-2 rating, snapshotted at queue time —
        /// the match is judged on the rating they brought with them.</summary>
        public double Rating { get; set; }
        // A ticket can accept a match between completed status writes. A blocked
        // peer cannot reserve the opponent another responsive ticket needs.
        public bool ReadyToPair { get; set; }
        public bool Widened { get; set; }
        public Lobby? Lobby { get; set; }
        public TaskCompletionSource<bool> Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lobby(GameHub hub)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public GameHub Hub { get; } = hub;
        public List<Ticket> Players { get; } = [];
        public long VacancySinceMs { get; set; }
    }

    public Matchmaker(Action<string> log, Leaderboard leaderboard, Accounts accounts,
        CrewRecords? records = null, Stats? stats = null, string? serverVersion = null,
        GameplaySettings? gameplay = null, Ratings? ratings = null,
        TimeSpan? widenAfter = null, TimeSpan? tick = null, CancellationToken stopping = default)
    {
        _log = log;
        _leaderboard = leaderboard;
        _accounts = accounts;
        _records = records;
        _stats = stats;
        _serverVersion = serverVersion;
        _gameplay = gameplay;
        _ratings = ratings ?? throw new ArgumentNullException(nameof(ratings));
        _widenAfter = widenAfter ?? DefaultWidenAfter;
        _tick = tick ?? DefaultTick;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _stopping = _cts.Token;
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>Players currently reachable: the queue plus everyone inside
    /// the live lobbies (for the online counter and /health).</summary>
    public int PlayerCount()
    {
        lock (_gate) return _queue.Count + _lobbies.Sum(l => l.Players.Count);
    }

    /// <summary>Live lobbies right now — the "as many as we need" count.</summary>
    public int LobbyCount() { lock (_gate) return _lobbies.Count; }
    public int QueueCount() { lock (_gate) return _queue.Count(t => t.Socket.State == WebSocketState.Open); }

    public GameHub.AdminGame[] ActiveGames()
    {
        Lobby[] lobbies;
        lock (_gate) lobbies = _lobbies.ToArray();
        return lobbies.Select(lobby => lobby.Hub.DescribeForAdmin(lobby.Id)).OfType<GameHub.AdminGame>().ToArray();
    }

    public GameHub? FindGame(string id)
    {
        lock (_gate) return _lobbies.Find(lobby => lobby.Id == id)?.Hub;
    }

    /// <summary>Skin/accessory/admin changes must reach players already
    /// matched into lobbies, the same way they reach the Unranked lobby.</summary>
    public void RefreshAppearance(string accountName)
    {
        Lobby[] lobbies;
        lock (_gate)
        {
            var ticket = _queue.Find(t => string.Equals(t.AccountName, accountName, StringComparison.OrdinalIgnoreCase));
            if (ticket != null) ticket.Rating = _ratings.Get(accountName).Rating;
            lobbies = _lobbies.ToArray();
        }
        foreach (var lobby in lobbies) lobby.Hub.RefreshAppearance(accountName);
    }

    /// <summary>
    /// Takes over a ranked-track WebSocket: validates the join (the same gate
    /// the lobby uses), queues the player, and blocks until a lobby has been
    /// found — then hands the socket to that lobby for the rest of the
    /// session. Returns when the lobby session ends (or immediately, for an
    /// invalid join / a player who goes away while queued).
    /// </summary>
    public async Task AcceptAsync(WebSocket socket, string? accountName, Func<bool>? moderated = null, CancellationToken revoked = default, CancellationToken requestAborted = default)
    {
        if (accountName is null || !_admission.Wait(0))
        {
            await GameHub.SendErrorAsync(socket, accountName is null ? "Competitive requires a signed-in account." : "Ranked admission is busy. Try again.");
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(revoked, requestAborted, _stopping, _cts.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        Protocol.JoinMsg? join;
        try
        {
            join = Protocol.Deserialize(await GameHub.ReceiveTextAsync(socket, deadline.Token) ?? "")
                as Protocol.JoinMsg;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            return;   // the player went away before joining
        }
        finally { _admission.Release(); }
        if (GameHub.ValidateJoin(join, accountName, _serverVersion, ranked: true) is { } error)
        {
            await GameHub.SendErrorAsync(socket, error);
            return;
        }

        var ticket = new Ticket
        {
            Socket = socket,
            AccountName = accountName,
            Join = join!,
            Rating = _ratings.Get(accountName).Rating,
        };
        bool admitted;
        int queued;
        lock (_gate)
        {
            admitted = _queue.Count < 256 && !revoked.IsCancellationRequested && _activeAccounts.Add(accountName!);
            if (admitted) _queue.Add(ticket);
            queued = _queue.Count;
        }
        if (!admitted)
        {
            await GameHub.SendErrorAsync(socket, queued >= 256 ? "Competitive queue is full." : "This account is already in Competitive.");
            return;
        }
        _log($"'{accountName}' entered the competitive queue. ({queued} waiting)");

        try
        {
            // Observe disconnects as soon as they happen. Hand the pending
            // read to the hub when matched so neither reader aborts the socket.
            var incoming = ReceiveQueuedAsync(socket);
            using var timer = new PeriodicTimer(_tick);
            var nextStatus = Task.FromResult(true);
            while (!ticket.Dispatched.Task.IsCompleted)
            {
                if (nextStatus.IsCompleted)
                {
                    int count;
                    lock (_gate)
                    {
                        if (ticket.Dispatched.Task.IsCompleted) break;
                        ticket.ReadyToPair = false;
                        count = _queue.Count;
                    }
                    var waited = Environment.TickCount64 - ticket.EnqueuedAtMs;
                    var status = Protocol.Serialize(new Protocol.MatchmakingMsg
                    {
                        Queued = count, WaitingMs = waited, Widened = waited >= _widenAfter.TotalMilliseconds
                    });
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(revoked, requestAborted, _cts.Token);
                    timeout.CancelAfter(SendTimeout);
                    await socket.SendAsync(Encoding.UTF8.GetBytes(status), WebSocketMessageType.Text, true, timeout.Token);
                    lock (_gate)
                    {
                        ticket.Widened = waited >= _widenAfter.TotalMilliseconds;
                        ticket.ReadyToPair = true;
                    }
                    nextStatus = timer.WaitForNextTickAsync().AsTask();
                }
                await Task.WhenAny(ticket.Dispatched.Task, incoming, nextStatus);
                if (incoming.IsCompleted)
                {
                    if (await incoming is null) return;
                    incoming = ReceiveQueuedAsync(socket);
                }
            }
            await ticket.Dispatched.Task;
            await ticket.Lobby!.Hub.HandleAsync(socket, accountName, ticket.Join, incoming, moderated, revoked: revoked);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            return;   // shut down, or the formation pass dropped a dead socket
        }
        finally
        {
            lock (_gate)
            {
                _queue.Remove(ticket);
                _activeAccounts.Remove(accountName!);
                if (ticket.Lobby is { } lobby)
                {
                    lobby.Players.Remove(ticket);
                    if (lobby.Players.Count == 1) lobby.VacancySinceMs = Environment.TickCount64;
                }
            }
        }
    }

    private static async Task<string?> ReceiveQueuedAsync(WebSocket socket)
    {
        try { return await GameHub.ReceiveTextAsync(socket, CancellationToken.None); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(_tick);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                RetireEmptyLobbies();
                FormLobbies();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Lobbies whose last player left are dropped — the next match
    /// simply spins up a fresh hub, so nothing accumulates while idle.</summary>
    private void RetireEmptyLobbies()
    {
        List<Lobby> empty;
        lock (_gate)
        {
            empty = _lobbies.Where(l => l.Players.Count == 0).ToList();
            foreach (var lobby in empty) _lobbies.Remove(lobby);
        }
        if (empty.Count > 0) _log("Retired an emptied competitive lobby.");
    }

    private void FormLobbies()
    {
        bool formed;
        do
        {
            formed = false;
            lock (_gate)
            {
                long now = Environment.TickCount64;
                // Sockets that closed while queued can never fly: drop them so
                // they stop blocking the players behind them, and release their
                // parked AcceptAsync so the connection is closed out.
                var stale = _queue.Where(t => t.Socket.State != WebSocketState.Open).ToArray();
                foreach (var ticket in stale)
                {
                    _queue.Remove(ticket);
                    ticket.Dispatched.TrySetCanceled();
                }

                var eligible = _queue.Where(t => t.ReadyToPair).ToArray();
                if (eligible.Length == 0) return;

                // The remaining player's replacement search starts when the seat opens.
                // As with a new pair, the longer of the two waits determines the window.
                foreach (var lobby in _lobbies.ToArray())
                {
                    if (lobby.Players.Count != 1 || !lobby.Hub.CanTopUp) continue;
                    var remainingRating = _ratings.Get(lobby.Players[0].AccountName).Rating;
                    var pick = eligible
                        .Where(t => Math.Abs(t.Rating - remainingRating) <= MatchWindow
                            || now - Math.Min(t.EnqueuedAtMs, lobby.VacancySinceMs) >= _widenAfter.TotalMilliseconds)
                        .OrderBy(t => Math.Abs(t.Rating - remainingRating))
                        .ThenBy(t => t.EnqueuedAtMs)
                        .FirstOrDefault();
                    if (pick is null) continue;
                    _queue.Remove(pick);
                    Dispatch(pick, lobby);
                    _log($"'{pick.AccountName}' topped up a short-handed competitive lobby.");
                    formed = true;
                    break;
                }
                if (formed) continue;

                // 2) New lobbies: the longest-waiting player seeds the next
                //    lobby, filled with the closest ratings available. Their
                //    wait decides how wide the search may be — past
                //    WidenAfter the window opens completely and the nearest
                //    opponents win, whatever the rating gap.
                foreach (var seed in eligible.OrderBy(t => t.EnqueuedAtMs))
                {
                    bool widened = seed.Widened;
                    double window = widened ? double.PositiveInfinity : MatchWindow;
                    var mates = eligible
                        .Where(t => !ReferenceEquals(t, seed) && Math.Abs(t.Rating - seed.Rating) <= window)
                        .OrderBy(t => Math.Abs(t.Rating - seed.Rating))
                        .ThenBy(t => t.EnqueuedAtMs)
                        .Take(Protocol.CompetitivePlayers - 1)
                        .ToArray();
                    if (mates.Length < Protocol.MinPlayers - 1) continue;   // seed waits on; try the next waiter

                    var group = new[] { seed }.Concat(mates).ToArray();
                    foreach (var ticket in group) _queue.Remove(ticket);
                    var lobby = new Lobby(CreateHub());
                    _lobbies.Add(lobby);
                    foreach (var ticket in group) Dispatch(ticket, lobby);
                    _log($"Matched {group.Length} players ({string.Join(", ", group.Select(t => t.AccountName))}) " +
                         $"into a new competitive lobby{(widened ? " — search widened." : ".")}");
                    formed = true;
                    break;   // re-snapshot the queue for the next lobby
                }
            }
        } while (formed);
    }

    /// <summary>Hands a ticket to its lobby: the parked <see cref="AcceptAsync"/>
    /// wakes and starts the lobby session on the socket. Called under _gate;
    /// the continuation runs on the thread pool.</summary>
    private static void Dispatch(Ticket ticket, Lobby lobby)
    {
        ticket.Lobby = lobby;
        lobby.Players.Add(ticket);
        ticket.Dispatched.TrySetResult(true);
    }

    internal ReplayStore? Replays { private get; init; }

    private GameHub CreateHub() =>
        new(_log, _leaderboard, _accounts, _records, _stats, _serverVersion, _gameplay, _ratings, stopping: _stopping) { Replays = Replays };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        List<Ticket> stranded;
        lock (_gate)
        {
            stranded = _queue.ToList();
            _queue.Clear();
        }
        // Nobody is coming for queued players anymore: release their
        // AcceptAsync so the hosting pipeline can close the sockets.
        foreach (var ticket in stranded) ticket.Dispatched.TrySetCanceled();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
        _cts.Dispose();
    }
}
