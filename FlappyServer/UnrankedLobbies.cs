using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using FlappyCore;

namespace FlappyServer;

public sealed class UnrankedLobbies(Func<string, bool, GameHub> createHub, string? serverVersion = null)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Lobby> _lobbies = new(StringComparer.OrdinalIgnoreCase);
    private Lobby? _soleQuickPlay;
    private const int MaxPasswordLength = 64;

    private sealed class Lobby(string id, GameHub hub, LobbyPassword? password)
    {
        public string Id { get; } = id;
        public GameHub Hub { get; } = hub;
        public LobbyPassword? Password { get; } = password;
        // Includes callers that reserved a seat but have not entered the hub yet.
        public int Seats;
    }

    private sealed class LobbyPassword
    {
        private readonly byte[] _salt = RandomNumberGenerator.GetBytes(16);
        private readonly byte[] _hash;

        public LobbyPassword(string password) => _hash = Hash(password);

        public bool Matches(string? password) => password is { Length: > 0 and <= MaxPasswordLength }
            && CryptographicOperations.FixedTimeEquals(_hash, Hash(password));

        private byte[] Hash(string password) =>
            Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), _salt, 100_000, HashAlgorithmName.SHA256, 32);
    }

    // A seat belongs to a human admission, including the handoff to HandleAsync.
    internal sealed class Reservation(GameHub hub, Action release) : IDisposable
    {
        public GameHub Hub { get; } = hub;
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    public sealed record LobbyListing(string Id, string? Host, string Mode, int Players, int Capacity,
        bool Private, bool InProgress, GameplayTuning Settings, bool HostAdmin = false);

    public int PlayerCount()
    {
        lock (_gate) return _lobbies.Values.Sum(lobby => lobby.Seats);
    }

    public int QuickPlayPlayerCount()
    {
        lock (_gate) return _lobbies.Values.Where(lobby => lobby.Password is null).Sum(lobby => lobby.Seats);
    }

    public LobbyListing[] Browse()
    {
        Lobby[] lobbies;
        lock (_gate) lobbies = _lobbies.Values.Where(lobby => lobby.Password is not null).ToArray();
        return lobbies.Select(lobby =>
        {
            var state = lobby.Hub.GetLobbyStatus();
            return new LobbyListing(lobby.Id, state.Host, state.Mode, state.Players, Protocol.MaxPlayers,
                true, state.InProgress, state.Settings, state.HostAdmin);
        }).Where(lobby => lobby.Players > 0).ToArray();
    }

    public GameHub.AdminGame[] ActiveGames()
    {
        Lobby[] lobbies;
        lock (_gate) lobbies = _lobbies.Values.ToArray();
        return lobbies.Select(lobby => lobby.Hub.DescribeForAdmin(lobby.Id, lobby.Password is not null))
            .OfType<GameHub.AdminGame>().ToArray();
    }

    public GameHub? FindGame(string id)
    {
        lock (_gate) return _lobbies.GetValueOrDefault(id)?.Hub;
    }

    public void RefreshAppearance(string accountName)
    {
        Lobby[] lobbies;
        lock (_gate) lobbies = _lobbies.Values.ToArray();
        foreach (var lobby in lobbies) lobby.Hub.RefreshAppearance(accountName);
    }

    public async Task AcceptAsync(WebSocket socket, string? accountName, CancellationToken requestAborted = default,
        string? guestKey = null, CancellationToken revoked = default, string? replayAddress = null)
    {
        try
        {
            using var joinTimeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            joinTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            var join = Protocol.Deserialize(await GameHub.ReceiveTextAsync(socket, joinTimeout.Token) ?? "") as Protocol.JoinMsg;
            if (GameHub.ValidateJoin(join, accountName, serverVersion, ranked: false) is { } joinError)
            {
                await GameHub.SendErrorAsync(socket, joinError);
                return;
            }

            var (reservation, error) = Reserve(join!.Lobby);
            using var lobby = reservation;
            if (lobby is null)
            {
                await GameHub.SendErrorAsync(socket, error!);
                return;
            }
            await lobby.Hub.HandleAsync(socket, accountName, join, guestKey: guestKey, revoked: revoked, replayAddress: replayAddress);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The player left during admission or closed their lobby socket.
        }
    }

    internal (Reservation?, string?) Reserve(Protocol.LobbySelection? request)
    {
        if (request?.Mode is { } mode)
        {
            if (request.Id is not null || mode is not (Protocol.Race or Protocol.Endurance))
                return (null, "Choose an available lobby mode.");
            if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length > MaxPasswordLength)
                return (null, "Enter a password of 1 to 64 characters for a private lobby.");
            var password = new LobbyPassword(request.Password);
            lock (_gate) return (ReserveSeat(CreateLobby(mode, password)), null);
        }
        if (request?.Id is { } id)
        {
            Lobby? target;
            lock (_gate) _lobbies.TryGetValue(id, out target);
            if (target?.Password is not { } required) return (null, "That lobby has closed.");
            if (!required.Matches(request.Password))
                return (null, "Incorrect lobby password.");
            lock (_gate)
            {
                if (!_lobbies.TryGetValue(id, out var current) || current != target) return (null, "That lobby has closed.");
                if (target.Seats >= Protocol.MaxPlayers) return (null, "That lobby is full.");
                return (ReserveSeat(target), null);
            }
        }

        if (request is not null) return (null, "Choose an available lobby.");

        lock (_gate)
        {
            var open = _lobbies.Values.Where(lobby => lobby.Password is null && lobby.Seats < Protocol.MaxPlayers).ToArray();
            var target = open.Length > 0 ? open[Random.Shared.Next(open.Length)] : CreateLobby(Protocol.Race, null);
            return (ReserveSeat(target), null);
        }
    }

    private Lobby CreateLobby(string mode, LobbyPassword? password)
    {
        var id = Guid.NewGuid().ToString("N");
        var lobby = new Lobby(id, createHub(mode, password is not null), password);
        _lobbies.Add(id, lobby);
        if (password is null) UpdateQuickPlayEligibility();
        return lobby;
    }

    // Called inside the registry lock at creation/retirement. A Quick Play session
    // spans the ready room, countdown, race and results. Only humans reserve seats.
    private void UpdateQuickPlayEligibility()
    {
        var quick = _lobbies.Values.Where(lobby => lobby.Password is null).Take(2).ToArray();
        var eligible = quick.Length == 1 ? quick[0] : null;
        if (eligible == _soleQuickPlay) return;
        _soleQuickPlay?.Hub.SetNpcEligibility(false);
        _soleQuickPlay = eligible;
        eligible?.Hub.SetNpcEligibility(true);
    }

    public void RefreshNpcSettings()
    {
        lock (_gate) _soleQuickPlay?.Hub.SetNpcEligibility(true);
    }

    private Reservation ReserveSeat(Lobby lobby)
    {
        lobby.Seats++;
        return new(lobby.Hub, () =>
        {
            lock (_gate)
            {
                if (--lobby.Seats != 0) return;
                _lobbies.Remove(lobby.Id);
                if (lobby.Password is null) UpdateQuickPlayEligibility();
            }
        });
    }
}
