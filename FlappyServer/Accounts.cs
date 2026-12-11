using FlappyServer.Persistence;
using FlappyServer.Persistence.Entities;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlappyCore;

namespace FlappyServer;

/// <summary>
/// Player accounts and sessions persist in PostgreSQL. Passwords are
/// stored as salted PBKDF2 hashes, never in plain text. A successful
/// sign-in opens a long-lived session token whose hash is stored with the
/// account, so a browser stays signed in across server restarts until the
/// player logs out. Never throws: an account problem must not take the game
/// down (failures surface as errors from the auth endpoints).
/// </summary>
public class Accounts
{
    public const int MaxNameLength = 16;
    public const int MinPasswordLength = 15;
    public const int MaxPasswordLength = 128;
    public const int MaxSessionsPerAccount = 10;
    public const string CookieName = "fwyf-session";

    private const int Pbkdf2Iterations = 100_000;
    private const int Pbkdf2SaltBytes = 16;
    private const int Pbkdf2HashBytes = 32;

    public sealed class Account
    {
        public string Name { get; set; } = "";
        public string? CrewIdentity { get; set; }
        public string PasswordHash { get; set; } = "";
        public List<Session> Sessions { get; set; } = new();
        /// <summary>Lifetime XP; the level is derived from it (never stored).</summary>
        public long Xp { get; set; }
        /// <summary>Id of the equipped bird skin (see Skins.cs).</summary>
        public string Skin { get; set; } = Skins.DefaultId;
        public BirdAccessory Accessories { get; set; }
        public long Coins { get; set; }
        public long CoinPipes { get; set; }
        public string[] OwnedCosmetics { get; set; } = [];
        public BirdAccessory EquippedCosmetics { get; set; }
        public string Theme { get; set; } = Customization.ClassicTheme;
        public HashSet<Guid> CoinAwardIds { get; set; } = [];
        public bool Admin { get; set; }
        public bool Banned { get; set; }
        internal long LoginWindow;
        internal int LoginAttempts;
    }

    public sealed class Session
    {
        public string TokenHash { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
    }

    /// <summary>Outcome of a sign-in attempt: name + session token on success, error message on failure.</summary>
    public sealed record AuthResult(string? Name, string Token, string? Error) { public bool Limited { get; init; } }

    /// <summary>Level/skin snapshot for one account (what /api/auth/me serves).</summary>
    public sealed record Profile(string Name, int Level, long Xp, long XpIntoLevel, long XpForNextLevel,
        string Skin, bool Admin, BirdAccessory Accessories, bool Banned = false,
        BirdAccessory EquippedCosmetics = BirdAccessory.None)
    {
        public Wallet? Wallet { get; init; }
        public BirdAccessory VisibleAccessories => Accessories | EquippedCosmetics;
    }
    public sealed record Wallet(long Coins, string[] Owned, BirdAccessory Equipped, string Theme);
    public sealed record UserPage(IReadOnlyList<Profile> Users, int Page, int Pages, int Total);
    public sealed record LevelEntry(string Name, int Level, long Xp, bool Admin = false);

    /// <summary>Result of crediting one run's XP to an account.</summary>
    public sealed record XpAward(int Score, long XpGained, int LevelBefore, int LevelAfter, long Xp, long XpIntoLevel,
        long XpForNextLevel, long CoinsGained = 0, long LevelBonus = 0)
    {
        public bool LevelUp => LevelAfter > LevelBefore;
        public Protocol.RunProgress Progress() => new(XpGained, LevelBefore, LevelAfter, XpIntoLevel, XpForNextLevel,
            CoinsGained, LevelBonus, LevelUp ? Skins.All.Where(s => !s.Special && s.UnlockLevel > LevelBefore &&
                s.UnlockLevel <= LevelAfter).Select(s => s.Name).ToArray() : []);
    }

    // ---- XP / level math ----
    // Levels run 0..999. Advancing from level L costs XpToNext(L) XP, so the
    // climb gets steadily longer. A run's XP grows superlinearly with the
    // score, so longer runs are worth distinctly more than several short ones.
    public const int MaxLevel = 999;
    public const long MaxEditableXp = 9_007_199_254_740_991; // Largest integer the browser can edit exactly.

    /// <summary>XP needed to go from `level` to `level + 1`.</summary>
    public static long XpToNext(int level) => 100 + 50L * Math.Clamp(level, 0, MaxLevel);

    /// <summary>Total XP required to reach `level` (level 0 = 0 XP).</summary>
    public static long XpForLevel(int level)
    {
        level = Math.Clamp(level, 0, MaxLevel);
        return 100L * level + 25L * level * (level - 1);
    }

    /// <summary>XP earned for one run of `score` pipes: score plus a quadratic bonus.</summary>
    public static long XpForRun(int score)
    {
        score = Math.Clamp(score, 0, Leaderboard.MaxScore);
        return score + (long)Math.Floor(score * (double)score / 20.0);
    }

    /// <summary>Highest level whose XP threshold the total has passed, capped at MaxLevel.</summary>
    public static int LevelForXp(long xp)
    {
        if (xp <= 0) return 0;
        int level = 0;
        while (level < MaxLevel && xp >= XpForLevel(level + 1)) level++;
        return level;
    }

    private readonly SnapshotStore _store;
    private readonly object _lock = new();
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, HashSet<LiveSession>> _connections = new();

    public Accounts() : this(new MemorySnapshot()) { }

    internal Accounts(SnapshotStore store)
    {
        _store = store;
        _rewardValues = StoreRewards.Fields.Concat(CoinPacks.Fields).ToDictionary(f => f.Key, f => f.DefaultValue);
        if (Database is { } dbStore)
            foreach (var row in dbStore.Read(db => db.Set<RewardSetting>().ToList()))
                _rewardValues[row.Key] = row.Value;
        var overrides = Database?.Read(db => db.Set<StorePrice>().ToDictionary(row => row.ItemId, row => row.Price));
        var orders = Database?.Read(db => db.Set<StoreOrder>().ToDictionary(row => row.Category, row => row.ItemIds)) ?? [];
        var pricedItems = Customization.Items.Select(item => item.IsStoreItem && overrides?.TryGetValue(item.Id, out var price) == true
            ? item with { Price = price } : item);
        _catalog = Customization.OrderStoreItems(pricedItems, orders);
        Load();
        _store.CompleteImport(() => JsonSerializer.Serialize(_accounts.Values.ToList()));
    }

    /// <summary>Create an account and open its first session.</summary>
    public AuthResult Signup(string? name, string? password) => CreateAccount(name, password, admin: false);

    internal AuthResult ProvisionAdmin(string name, string password) => CreateAccount(name, password, admin: true);

    private AuthResult CreateAccount(string? name, string? password, bool admin)
    {
        name = CleanName(name);
        password ??= "";
        if (name.Length == 0) return new AuthResult(null, "", "Pick a username.");
        if (ProfanityFilter.IsProfaneUsername(name))
            return new AuthResult(null, "", "Choose a username without profanity.");
        if (password.Length < MinPasswordLength) return new AuthResult(null, "", $"Use at least {MinPasswordLength} characters for your password.");
        if (password.Length > MaxPasswordLength) return new AuthResult(null, "", "Password is too long.");
        lock (_lock)
            if (_accounts.ContainsKey(name)) return new AuthResult(null, "", "That username is taken.");
        var hash = HashPassword(password);

        lock (_lock)
        {
            if (_accounts.ContainsKey(name))
                return new AuthResult(null, "", "That username is taken.");
            var acc = new Account { Name = name, CrewIdentity = Guid.NewGuid().ToString("N"), PasswordHash = hash, Admin = admin };
            var token = NewToken();
            acc.Sessions.Add(new Session { TokenHash = HashToken(token), CreatedUtc = DateTime.UtcNow });
            _accounts[name] = acc;
            if (!Save(acc, sessionsChanged: true))
            {
                _accounts.Remove(name);
                return new AuthResult(null, "", "Could not save the account.");
            }
            return new AuthResult(acc.Name, token, null);
        }
    }

    /// <summary>Verify credentials and open a new session.</summary>
    public AuthResult Login(string? name, string? password)
    {
        name = CleanName(name);
        password ??= "";
        if (name.Length == 0 || password.Length == 0)
            return new AuthResult(null, "", "Enter your username and password.");

        if (password.Length > MaxPasswordLength) return new AuthResult(null, "", "Wrong username or password.");
        Account candidate;
        lock (_lock)
        {
            if (!_accounts.TryGetValue(name, out candidate!)) return new AuthResult(null, "", "Wrong username or password.");
            long window = Environment.TickCount64 / 60000;
            if (candidate.LoginWindow != window) { candidate.LoginWindow = window; candidate.LoginAttempts = 0; }
            if (++candidate.LoginAttempts > 30) return new AuthResult(null, "", "Too many sign-in attempts.") { Limited = true };
        }
        if (!VerifyPassword(password, candidate.PasswordHash)) return new AuthResult(null, "", "Wrong username or password.");
        lock (_lock)
        {
            if (!_accounts.TryGetValue(name, out var acc) || !ReferenceEquals(acc, candidate))
                return new AuthResult(null, "", "Wrong username or password.");
            // Check the ban only after the password verifies, so the error
            // cannot be used to probe which accounts exist or are banned.
            if (acc.Banned) return new AuthResult(null, "", "This account has been banned.");
            var token = NewToken();
            if (_store is RelationalStore rows)
            {
                var sessions = rows.Query(db => SessionWrites.Open(db,acc.Name,HashToken(token),DateTime.UtcNow));
                if (sessions == null) return new AuthResult(null,"","Could not open the session.");
                rows.Sessions.ReplaceGroup(s => s.Account == acc.Name, sessions);
                var retained = sessions.Select(s => s.TokenHash).ToHashSet();
                foreach (var old in acc.Sessions.Where(s => !retained.Contains(s.TokenHash))) Disconnect(old.TokenHash);
                acc.Sessions = sessions.Select(s => new Session { TokenHash = s.TokenHash, CreatedUtc = s.CreatedUtc }).ToList();
                return new AuthResult(acc.Name,token,null);
            }
            var previous = acc.Sessions.ToList();
            acc.Sessions.Add(new Session { TokenHash = HashToken(token), CreatedUtc = DateTime.UtcNow });
            TrimSessions(acc);
            if (!Save(acc))
            {
                acc.Sessions = previous;
                return new AuthResult(null, "", "Could not save the session.");
            }
            foreach (var old in previous.Except(acc.Sessions)) Disconnect(old.TokenHash);
            return new AuthResult(acc.Name, token, null);
        }
    }

    /// <summary>Map a session token (cookie) to its account name; null when
    /// unknown or when the account has since been banned (a ban revokes every
    /// open session at once).</summary>
    public string? ResolveSession(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = HashToken(token);
        lock (_lock)
        {
            foreach (var acc in _accounts.Values)
                if (acc.Sessions.Any(s => s.TokenHash == hash)) return acc.Banned ? null : acc.Name;
        }
        return null;
    }

    internal sealed class LiveSession(Action<LiveSession> release) : IDisposable
    {
        private readonly CancellationTokenSource _closed = new();
        public CancellationToken Closed => _closed.Token;
        public bool Moderated { get; private set; }
        public void Revoke(bool moderated)
        {
            Moderated = moderated;
            _ = _closed.CancelAsync();
        }
        public void Dispose() { release(this); _closed.Dispose(); }
    }

    internal bool IsLastActiveAdmin(string name)
    {
        lock (_lock) return _accounts.TryGetValue(name, out var account) && account.Admin && !account.Banned
            && _accounts.Values.Count(a => a.Admin && !a.Banned) == 1;
    }

    internal string? CrewIdentity(string? name)
    {
        lock (_lock) return name != null && _accounts.TryGetValue(name, out var a) ? a.CrewIdentity ?? a.Name : name;
    }

    private readonly Dictionary<string, int> _playing = new(StringComparer.OrdinalIgnoreCase);

    private AdminAudit? _audit;
    internal AdminAudit Audit { get { lock (_lock) return _audit ??= new AdminAudit(Database); } }

    internal LiveSession? WatchSession(string? token, string name, bool requireAdmin = false)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = HashToken(token);
        lock (_lock)
        {
            if (!_accounts.TryGetValue(name, out var acc) || acc.Banned || (requireAdmin && !acc.Admin) || !acc.Sessions.Any(s => s.TokenHash == hash))
                return null;
            if (!_connections.TryGetValue(hash, out var watchers)) _connections.Add(hash, watchers = []);
            _playing[name] = _playing.GetValueOrDefault(name) + 1;
            var watch = new LiveSession(w =>
            {
                lock (_lock)
                {
                    if (--_playing[name] == 0) _playing.Remove(name);
                    watchers.Remove(w);
                    if (watchers.Count == 0 && _connections.GetValueOrDefault(hash) == watchers) _connections.Remove(hash);
                }
            });
            watchers.Add(watch);
            return watch;
        }
    }

    private void Disconnect(string hash, bool moderated = false)
    {
        if (_connections.Remove(hash, out var watchers))
            foreach (var watch in watchers) watch.Revoke(moderated);
    }

    internal void DisconnectAccount(string name)
    {
        lock (_lock)
            if (_accounts.TryGetValue(name, out var acc))
                foreach (var session in acc.Sessions) Disconnect(session.TokenHash, moderated: true);
    }

    public void Logout(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        var hash = HashToken(token);
        lock (_lock)
        {
            foreach (var acc in _accounts.Values)
            {
                var index = acc.Sessions.FindIndex(s => s.TokenHash == hash);
                if (index < 0) continue;
                var session = acc.Sessions[index];
                acc.Sessions.RemoveAt(index);
                if (!Save(acc, sessionsChanged: true))
                {
                    acc.Sessions.Insert(index, session);
                    throw new IOException("Could not revoke the session.");
                }
                Disconnect(hash);
                return;
            }
        }
    }

    public int Count { get { lock (_lock) return _accounts.Count; } }

    public List<LevelEntry> TopLevels(int n)
    {
        lock (_lock)
        {
            return _accounts.Values.OrderByDescending(account => account.Xp)
                .ThenBy(account => account.Name, StringComparer.OrdinalIgnoreCase)
                .Take(n)
                .Select(account => new LevelEntry(account.Name, LevelForXp(account.Xp), account.Xp, account.Admin))
                .ToList();
        }
    }

    /// <summary>Level/skin snapshot for an account, or null when no such account.</summary>
    public Profile? GetProfile(string? name)
    {
        name = CleanName(name);
        if (name.Length == 0) return null;
        lock (_lock)
        {
            if (!_accounts.TryGetValue(name, out var acc)) return null;
            return MakeProfile(acc);
        }
    }

    /// <summary>True when `name` belongs to a registered account
    /// (case-insensitive) — the leaderboard uses this to show users only.</summary>
    public bool IsRegistered(string? name)
    {
        name = CleanName(name);
        if (name.Length == 0) return false;
        lock (_lock) return _accounts.ContainsKey(name);
    }

    // ---- admins ----

    /// <summary>True when the account exists and carries the admin flag.</summary>
    public bool IsAdmin(string? name)
    {
        name = CleanName(name);
        if (name.Length == 0) return false;
        lock (_lock) return _accounts.TryGetValue(name, out var acc) && acc.Admin;
    }

    /// <summary>Every admin's account name, alphabetical (for the Admin menu).</summary>
    public List<string> AdminNames()
    {
        lock (_lock)
        {
            return _accounts.Values.Where(a => a.Admin)
                .Select(a => a.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public UserPage FindUsers(string? query, int page)
    {
        const int pageSize = 10;
        query = CleanName(query);
        lock (_lock)
        {
            var matching = _accounts.Values
                .Where(a => a.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            int pages = Math.Max(1, (matching.Length + pageSize - 1) / pageSize);
            page = Math.Clamp(page, 1, pages);
            return new(matching.Skip((page - 1) * pageSize).Take(pageSize).Select(MakeProfile).ToArray(),
                page, pages, matching.Length);
        }
    }

    public const BirdAccessory AvailableAccessories =
        BirdAccessory.DetroitCap | BirdAccessory.MagicWand | BirdAccessory.Liopleurodon |
        BirdAccessory.Bacon | BirdAccessory.Coffee;

    public Profile? GetAdminProfile(string? name)
    {
        lock (_lock) return _accounts.TryGetValue(CleanName(name), out var account) ? MakeAdminProfile(account) : null;
    }

    private static Profile MakeAdminProfile(Account account) => MakeProfile(account) with { Wallet = MakeWallet(account) };

    public Profile? UpdateUser(string? name, bool grantAdmin, BirdAccessory accessories, long? xp = null,
        Customization.AdminEdit? appearance = null, bool revokeAdmin = false, long? coins = null)
    {
        lock (_lock)
        {
            if (!_accounts.TryGetValue(CleanName(name), out var account)) return null;
            if (revokeAdmin && IsLastActiveAdmin(account.Name))
                throw new InvalidOperationException("Keep at least one active administrator.");
            var oldAccessories = account.Accessories;
            var oldAdmin = account.Admin;
            var oldXp = account.Xp;
            var oldSkin = account.Skin;
            var oldWallet = MakeWallet(account);
            if (coins.HasValue) account.Coins = coins.Value;
            account.Accessories = accessories;
            account.Admin = !revokeAdmin && (account.Admin || grantAdmin);
            if (xp is { } total)
            {
                account.Xp = total;
                if (Skins.Find(account.Skin) is { } skin && skin.UnlockLevel <= LevelForXp(oldXp) && skin.UnlockLevel > LevelForXp(total))
                    account.Skin = Skins.DefaultId;
            }
            // A special skin's accessory is its key: when the edit takes the
            // accessory away, the equipped bird falls back to the default.
            account.Skin = ResolveSkin(account.Skin, accessories);
            if (appearance != null)
            {
                if (appearance.Skin is { } id && Skins.Find(id) is { } skin)
                {
                    account.Skin = skin.Id;
                    account.Accessories |= skin.RequiresAccessory;
                }
                var owned = account.OwnedCosmetics.ToHashSet();
                foreach (var (itemId, granted) in appearance.Ownership ?? [])
                {
                    if (granted) owned.Add(itemId);
                    else
                    {
                        owned.Remove(itemId);
                        var item = Customization.Find(itemId)!;
                        account.EquippedCosmetics &= ~item.Accessory;
                        if (account.Theme == item.Id) account.Theme = Customization.ClassicTheme;
                    }
                }
                foreach (var (slot, selection) in appearance.Slots ?? [])
                {
                    var item = Customization.Find(selection);
                    if (slot == "theme") account.Theme = item!.Id;
                    else
                    {
                        foreach (var option in Customization.Items.Where(option => option.Slot == slot))
                            account.EquippedCosmetics &= ~option.Accessory;
                        if (item != null) account.EquippedCosmetics |= item.Accessory;
                    }
                    if (item is { Price: > 0 }) owned.Add(item.Id);
                }
                account.OwnedCosmetics = owned.ToArray();
            }
            if (!Save(account))
            {
                account.Accessories = oldAccessories;
                account.Admin = oldAdmin;
                account.Xp = oldXp;
                account.Coins = oldWallet.Coins;
                account.Skin = oldSkin;
                account.EquippedCosmetics = oldWallet.Equipped;
                account.Theme = oldWallet.Theme;
                account.OwnedCosmetics = oldWallet.Owned;
                throw new IOException("Could not save changes to the account.");
            }
            return MakeAdminProfile(account);
        }
    }

    /// <summary>
    /// Change an account's username (the Admin menu's rename). Sessions ride
    /// with the account, so a signed-in browser stays signed in under the new
    /// name. The new name must be free and pass the same checks as signup.
    /// Returns the updated profile, or an error message when the rename is
    /// rejected (a no-op rename — same name, different case — succeeds).
    /// </summary>
    public (Profile? Profile, string? Error) RenameUser(string? name, string? newName)
    {
        var from = CleanName(name);
        var to = CleanName(newName);
        if (to.Length == 0) return (null, "Pick a username.");
        if (ProfanityFilter.IsProfaneUsername(to))
            return (null, "Choose a username without profanity.");
        lock (_lock)
        {
            if (!_accounts.TryGetValue(from, out var account))
                return (null, $"No account named '{name}' yet — they need to sign up first.");
            if (string.Equals(account.Name, to, StringComparison.OrdinalIgnoreCase))
                return (MakeProfile(account), null);
            if (_accounts.ContainsKey(to))
                return (null, "That username is taken.");
            if (_playing.ContainsKey(from)) return (null, "Leave the active game or queue before renaming this player.");
            account.CrewIdentity ??= account.Name;
            var oldName = account.Name;
            _accounts.Remove(oldName);
            account.Name = to;
            _accounts[to] = account;
            if (!Save(account, oldName, sessionsChanged: true))
            {
                _accounts.Remove(to);
                account.Name = oldName;
                _accounts[oldName] = account;
                throw new IOException("Could not save changes to the account.");
            }
            return (MakeProfile(account), null);
        }
    }

    /// <summary>
    /// Promote an existing account to admin (the Admin menu's "add admin").
    /// The target must already have an account — you can't promote a name
    /// nobody has signed up with yet.
    /// </summary>
    public (bool Ok, string Name, string? Error) AddAdmin(string? name)
    {
        name = CleanName(name);
        if (name.Length == 0) return (false, "", "Pick a username to promote.");
        lock (_lock)
        {
            if (!_accounts.TryGetValue(name, out var acc))
                return (false, name, $"No account named '{name}' yet — they need to sign up first.");
            if (acc.Admin)
                return (false, acc.Name, $"{acc.Name} is already an admin.");
            acc.Admin = true;
            if (!Save(acc))
            {
                acc.Admin = false;
                return (false, acc.Name, "Could not persist admin access.");
            }
            return (true, acc.Name, null);
        }
    }

    /// <summary>
    /// Ban or unban an account (the Admin menu's ban button). Banning takes
    /// effect immediately: every open session stops resolving, so the player
    /// is signed out everywhere and cannot sign back in until the ban lifts.
    /// An admin cannot ban their own account.
    /// </summary>
    public (bool Ok, string? Error) SetBan(string? name, bool banned, string? actor)
    {
        name = CleanName(name);
        if (name.Length == 0) return (false, "Pick a user to ban.");
        if (string.Equals(name, CleanName(actor), StringComparison.OrdinalIgnoreCase))
            return (false, "You cannot ban your own account.");
        lock (_lock)
        {
            if (!_accounts.TryGetValue(name, out var acc))
                return (false, $"No account named '{name}' yet — they need to sign up first.");
            if (banned && IsLastActiveAdmin(acc.Name))
                return (false, "Keep at least one active administrator.");
            var wasBanned = acc.Banned;
            var sessions = acc.Sessions;
            if (banned || wasBanned) acc.Sessions = [];
            acc.Banned = banned;
            if (!Save(acc, sessionsChanged: banned || wasBanned))
            {
                acc.Sessions = sessions;
                acc.Banned = wasBanned;
                throw new IOException("Could not save changes to the account.");
            }
            if (banned || wasBanned) foreach (var session in sessions) Disconnect(session.TokenHash, moderated: true);
            return (true, null);
        }
    }

    /// <summary>
    /// Credit a completed run to the account (server-authoritative: only ever
    /// called with the session-resolved name). Returns null for guests.
    /// </summary>
    public XpAward? AwardXp(string? name, int score, Guid? coinAwardId = null, bool multiplayer = false, bool earnsXp = true,
        RunRewards? rules = null, bool earnsPipeCoins = true)
    {
        name = CleanName(name);
        if (name.Length == 0 || score < 0) return null;
        lock (_lock)
        {
            if (!_accounts.TryGetValue(name, out var acc) || acc.Banned) return null;
            try
            {
                if (coinAwardId is Guid id && (_store is RelationalStore rows
                    ? rows.Query(db => db.CoinAwardReceipts.Any(receipt => receipt.Id == id))
                    : acc.CoinAwardIds.Contains(id))) return null;
            }
            catch { return null; }

            var previousXp = acc.Xp;
            var previousCoins = acc.Coins;
            var previousPipes = acc.CoinPipes;
            var before = LevelForXp(previousXp);
            rules ??= RewardsFor(multiplayer ? "private" : "easy");
            var gained = earnsXp ? (long)decimal.Floor(XpForRun(score) * rules.XpMultiplier) : 0;
            acc.Xp = Math.Min(long.MaxValue / 2, previousXp + gained);
            var after = LevelForXp(acc.Xp);
            long levelBonus = 0;
            if (coinAwardId.HasValue)
            {
                if (earnsPipeCoins) (acc.Coins, acc.CoinPipes) = CoinTotals(acc, score, multiplayer, rules);
                levelBonus = Math.Min(MaxEditableXp - acc.Coins, rules.ScaleCoins((long)(after - before) * rules.CoinsPerLevel));
                acc.Coins += levelBonus;
            }
            if (coinAwardId is Guid receiptId && _store is not RelationalStore) acc.CoinAwardIds.Add(receiptId);
            if (!Save(acc, coinAwardId: coinAwardId))
            {
                acc.Xp = previousXp;
                acc.Coins = previousCoins;
                acc.CoinPipes = previousPipes;
                if (coinAwardId is Guid failedId) acc.CoinAwardIds.Remove(failedId);
                return null;
            }
            return new XpAward(score, gained, before, after, acc.Xp, acc.Xp - XpForLevel(after),
                after >= MaxLevel ? 0 : XpToNext(after), acc.Coins - previousCoins, levelBonus);
        }
    }

    private static (long Coins, long Pipes) CoinTotals(Account acc, int score, bool multiplayer, RunRewards rules)
    {
        if (score <= Customization.PipesBeforeCoins) return (acc.Coins, acc.CoinPipes);
        int pipes = Math.Min(score, Leaderboard.MaxScore) - Customization.PipesBeforeCoins;
        long totalPipes = Math.Min(long.MaxValue / 2, acc.CoinPipes + pipes);
        long milestones = totalPipes / Customization.PipesPerMilestone - acc.CoinPipes / Customization.PipesPerMilestone;
        long baseCoins = (multiplayer ? 3 : 2) + pipes + milestones * Customization.MilestoneCoins;
        long award = Math.Min(rules.MaxCoins, rules.ScaleCoins(baseCoins));
        return (Math.Min(MaxEditableXp, acc.Coins + award), totalPipes);
    }

    internal Protocol.CoinProgressMsg? CoinProgress(string? name, int roundId, int score, bool multiplayer, RunRewards? rules = null)
    {
        lock (_lock)
        {
            if (name is null || !_accounts.TryGetValue(name, out var acc) || acc.Banned) return null;
            rules ??= RewardsFor(multiplayer ? "private" : "easy");
            var (total, _) = CoinTotals(acc, score, multiplayer, rules);
            return new() { RoundId = roundId, Balance = total, Earned = total - acc.Coins };
        }
    }

    public Wallet? GetWallet(string name)
    {
        lock (_lock)
            return _accounts.TryGetValue(name, out var acc) && !acc.Banned ? MakeWallet(acc) : null;
    }

    private volatile Customization.Item[] _catalog;
    private readonly Dictionary<string, decimal> _rewardValues;
    internal RunRewards RewardsFor(string mode)
    {
        lock (_lock) return new((int)_rewardValues[mode + "Cap"], _rewardValues[mode + "Xp"], (int)_rewardValues["levelCoins"],
            _rewardValues[mode + "Coins"]);
    }

    internal object StoreCatalog(bool forAdmin = false)
    {
        object Describe(StoreRewards.Field f) => new { f.Key, f.Label, f.Group, f.Min, f.Step, f.Max, f.Optional, value = _rewardValues[f.Key] };
        lock (_lock)
        {
            bool enabled = _rewardValues[CoinPacks.EnabledKey] == 1;
            return new {
                items = _catalog, rewards = StoreRewards.Fields.Select(Describe).ToArray(), coinStoreEnabled = enabled,
                coinPacks = (enabled ? CoinPacks.Catalog : []).Select(p => new { p.Id, p.Name, coins = (int)_rewardValues[p.AmountKey],
                    priceUsd = _rewardValues[p.PriceKey], salePriceUsd = _rewardValues[p.SaleKey] > 0 ? _rewardValues[p.SaleKey] : (decimal?)null }).ToArray(),
                packFields = (forAdmin || enabled ? CoinPacks.Fields : []).Select(Describe).ToArray(),
                pipesBeforeCoins = Customization.PipesBeforeCoins, milestonePipes = Customization.PipesPerMilestone,
                milestoneCoins = Customization.MilestoneCoins
            };
        }
    }
    internal IReadOnlyList<Customization.Item> Catalog => _catalog;

    internal (string? Conflict, string? ValidationError) SaveStore(Dictionary<string, (int Previous, int Price)> prices,
        Dictionary<string, (string[] Previous, string[] ItemIds)> orders, AdminAuditEntry entry,
        Dictionary<string, (decimal Previous, decimal Value)> rewards)
    {
        lock (_lock)
        {
            var items = _catalog.Where(i => prices.ContainsKey(i.Id)).ToArray();
            if (items.Any(i => i.Price != prices[i.Id].Previous)) return ("a price", null);
            foreach (var (category, order) in orders)
                if (!_catalog.Where(i => Customization.StoreCategory(i) == category).Select(i => i.Id).SequenceEqual(order.Previous))
                    return ("the item order", null);

            if (rewards.Any(pair => _rewardValues[pair.Key] != pair.Value.Previous)) return ("a store setting", null);
            decimal ProposedValue(string key) => rewards.TryGetValue(key, out var edit) ? edit.Value : _rewardValues[key];
            foreach (var pack in CoinPacks.Catalog)
                if (ProposedValue(pack.SaleKey) >= ProposedValue(pack.PriceKey))
                    return (null, $"The sale price for {pack.Name} must be lower than its regular price.");
            var singlePrice = items.Length == 1 && orders.Count == 0 && rewards.Count == 0;
            var target = singlePrice ? items[0].Name : "Store";
            var fields = items.Select(i => $"{(singlePrice ? "Price" : i.Name)}: {i.Price} -> {prices[i.Id].Price} coins").ToList();
            foreach (var (category, order) in orders)
            {
                var label = category switch { "handhelds" => "Hand-held items", _ => char.ToUpperInvariant(category[0]) + category[1..] };
                fields.Add($"{label} order: {ItemNames(order.Previous)} -> {ItemNames(order.ItemIds)}");
            }
            foreach (var field in StoreRewards.Fields.Concat(CoinPacks.Fields))
                if (rewards.TryGetValue(field.Key, out var change)) fields.Add($"{field.Group} {field.Label}: {change.Previous} -> {change.Value}");
            var summary = string.Join(", ", fields);
            if (Database is { } database) database.Read(db =>
            {
                foreach (var item in items)
                {
                    var price = prices[item.Id].Price;
                    var row = db.Set<StorePrice>().Find(item.Id);
                    if (row == null) db.Add(new StorePrice { ItemId = item.Id, Price = price });
                    else row.Price = price;
                }
                foreach (var (category, order) in orders)
                {
                    var row = db.Set<StoreOrder>().Find(category);
                    if (row == null) db.Add(new StoreOrder { Category = category, ItemIds = order.ItemIds });
                    else row.ItemIds = order.ItemIds;
                }
                foreach (var (key, change) in rewards)
                {
                    var row = db.Set<RewardSetting>().Find(key);
                    if (row == null) db.Add(new RewardSetting { Key = key, Value = change.Value });
                    else row.Value = change.Value;
                }
                var log = db.Set<AdminAuditEntry>().Find(entry.Id) ?? throw new IOException("Missing store audit entry.");
                log.Target = target;
                log.Fields = summary;
                log.Result = "Succeeded";
                return db.SaveChanges();
            });
            else
            {
                entry.Fields = summary;
                Audit.Finish(entry, "Succeeded", target);
            }
            foreach (var (key, change) in rewards) _rewardValues[key] = change.Value;
            var pricedItems = _catalog.Select(i => prices.TryGetValue(i.Id, out var edit) ? i with { Price = edit.Price } : i);
            _catalog = Customization.OrderStoreItems(pricedItems, orders.ToDictionary(pair => pair.Key, pair => pair.Value.ItemIds));
            return (null, null);
        }
    }

    private static string ItemNames(IEnumerable<string> ids) =>
        string.Join(", ", ids.Select(id => Customization.Find(id)!.Name));

    public (Wallet? Wallet, string? Error) ChangeCustomization(string name, string? id, string? action, int? expectedPrice = null)
    {
        lock (_lock)
        {
            var item = _catalog.FirstOrDefault(i => i.Id == id);
            if (item is null) return (null, "Unknown customization item.");
            if (!_accounts.TryGetValue(name, out var acc) || acc.Banned) return (null, "Sign in to customize.");
            var owned = !item.IsStoreItem || acc.OwnedCosmetics.Contains(item.Id);
            var previous = MakeWallet(acc);
            switch (action)
            {
                case "buy":
                    if (owned) return (previous, null);
                    // Older clients displayed the original catalog price.
                    if (item.Price != (expectedPrice ?? Customization.Find(id)!.Price))
                        return (null, "The price changed. Review the new price and try again.");
                    if (acc.Coins < item.Price) return (null, InsufficientCoins);
                    acc.Coins -= item.Price;
                    acc.OwnedCosmetics = [.. acc.OwnedCosmetics, item.Id];
                    break;
                case "equip" when owned && item.Slot == "theme":
                    acc.Theme = item.Id;
                    break;
                case "equip" when owned:
                    foreach (var option in Customization.Items.Where(option => option.Slot == item.Slot))
                        acc.EquippedCosmetics &= ~option.Accessory;
                    acc.EquippedCosmetics |= item.Accessory;
                    break;
                case "remove" when owned && item.Slot != "theme":
                    acc.EquippedCosmetics &= ~item.Accessory;
                    break;
                case "equip" or "remove":
                    return (null, "That item is unavailable.");
                default:
                    return (null, "Unknown customization action.");
            }
            if (Save(acc)) return (MakeWallet(acc), null);
            acc.Coins = previous.Coins;
            acc.OwnedCosmetics = previous.Owned;
            acc.EquippedCosmetics = previous.Equipped;
            acc.Theme = previous.Theme;
            return (null, "Could not save your customization. Try again.");
        }
    }

    internal const string InsufficientCoins = "You need more coins for that item.";
    private static Wallet MakeWallet(Account acc) => new(acc.Coins, acc.OwnedCosmetics, acc.EquippedCosmetics, acc.Theme);

    /// <summary>
    /// Equip a skin, verified server-side: it must exist in the catalog, the
    /// account must have reached its unlock level, and a special skin's
    /// accessory must be granted. True when equipped.
    /// </summary>
    public bool SetSkin(string? name, string? skinId)
    {
        name = CleanName(name);
        var skin = Skins.Find(skinId);
        if (name.Length == 0 || skin is null) return false;
        lock (_lock)
        {
            if (!_accounts.TryGetValue(name, out var acc)) return false;
            if (skin.RequiresAccessory != BirdAccessory.None && (acc.Accessories & skin.RequiresAccessory) == 0)
                return false;
            if (LevelForXp(acc.Xp) < skin.UnlockLevel) return false;
            acc.Skin = skin.Id;
            Save(acc);
            return true;
        }
    }

    /// <summary>
    /// The equipped skin corrected to the default bird when the id is unknown
    /// or a special skin's required accessory is missing.
    /// </summary>
    private static string ResolveSkin(string? skin, BirdAccessory accessories)
    {
        var found = Skins.Find(skin);
        if (found is null) return Skins.DefaultId;
        return found.RequiresAccessory != BirdAccessory.None && (accessories & found.RequiresAccessory) == 0
            ? Skins.DefaultId
            : found.Id;
    }

    private static Profile MakeProfile(Account acc)
    {
        var level = LevelForXp(acc.Xp);
        return new Profile(acc.Name, level, acc.Xp,
            acc.Xp - XpForLevel(level),
            level >= MaxLevel ? 0 : XpToNext(level),
            ResolveSkin(acc.Skin, acc.Accessories),
            acc.Admin, acc.Accessories, acc.Banned, acc.EquippedCosmetics);
    }

    private void TrimSessions(Account acc)
    {
        if (acc.Sessions.Count <= MaxSessionsPerAccount) return;
        acc.Sessions = acc.Sessions
            .OrderByDescending(s => s.CreatedUtc)
            .Take(MaxSessionsPerAccount)
            .ToList();
    }

    private static string CleanName(string? name)
    {
        var s = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length > MaxNameLength ? s[..MaxNameLength] : s;
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(Pbkdf2SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, Pbkdf2HashBytes);
        return $"pbkdf2${Pbkdf2Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static bool VerifyPassword(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2" || !int.TryParse(parts[1], out var iterations))
            return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch { return false; }
    }

    internal GameDatabase? Database => (_store as RelationalStore)?.Database;
    internal object SyncRoot => _lock;
    internal void ReloadAfterRollback()
    {
        _accounts.Clear();
        if (_store is RelationalStore store) store.ResetMarker();
        Load();
    }

    private void Load()
    {
        try
        {
            if (_store is RelationalStore rows)
            {
                var sessions = rows.Query(rows.Sessions.Load).OrderBy(s => s.Position).ToLookup(s => s.Account);
                foreach (var a in rows.Query(rows.Accounts.Load))
                {
                    var accessories = (BirdAccessory)a.Accessories & AvailableAccessories;
                    _accounts.Add(a.Name, new Account
                    {
                        Name = a.Name, CrewIdentity = a.CrewIdentity ?? a.Name, PasswordHash = a.PasswordHash, Xp = a.Xp, Admin = a.Admin,
                        Banned = a.Banned ?? false, Accessories = accessories, Skin = ResolveSkin(a.Skin, accessories),
                        Coins = a.Coins, CoinPipes = a.CoinPipes, OwnedCosmetics = a.OwnedCosmetics,
                        EquippedCosmetics = (BirdAccessory)a.EquippedCosmetics, Theme = a.Theme,
                        Sessions = sessions[a.Name].Select(s => new Session { TokenHash = s.TokenHash, CreatedUtc = s.CreatedUtc }).ToList()
                    });
                }
                return;
            }
            if (_store.Read() is not { } snapshot) return;
            var list = JsonSerializer.Deserialize<List<Account>>(snapshot);
            if (list is null) return;
            foreach (var acc in list)
            {
                var name = CleanName(acc.Name);
                if (name.Length == 0 || string.IsNullOrEmpty(acc.PasswordHash)) continue;
                var accessories = acc.Accessories & AvailableAccessories;
                _accounts[name] = new Account
                {
                    Name = name,
                    CrewIdentity = acc.CrewIdentity ?? name,
                    PasswordHash = acc.PasswordHash,
                    Sessions = acc.Sessions?.Where(s => !string.IsNullOrEmpty(s.TokenHash)).ToList() ?? new List<Session>(),
                    Xp = Math.Max(0, acc.Xp),
                    // A restored file that lost a special skin's accessory
                    // falls back to the default bird rather than stranding it.
                    Skin = ResolveSkin(acc.Skin, accessories),
                    Accessories = accessories,
                    Coins = acc.Coins,
                    CoinPipes = acc.CoinPipes,
                    OwnedCosmetics = acc.OwnedCosmetics,
                    EquippedCosmetics = acc.EquippedCosmetics,
                    Theme = acc.Theme,
                    CoinAwardIds = acc.CoinAwardIds,
                    Admin = acc.Admin,
                    Banned = acc.Banned,
                };
                TrimSessions(_accounts[name]);
            }
        }
        catch when (_store.IsFixture) { /* corrupt or unreadable fixture: start fresh rather than crash */ }
    }

    private bool Save(Account? changed = null, string? oldName = null, bool sessionsChanged = false, Guid? coinAwardId = null)
    {
        try
        {
            if (_store is RelationalStore rows && changed != null)
            {
                var account = new FlappyAccount
                {
                    Name = changed.Name, CrewIdentity = changed.CrewIdentity, PasswordHash = changed.PasswordHash, Xp = changed.Xp, Skin = changed.Skin,
                    Admin = changed.Admin, Accessories = (int)changed.Accessories, Banned = changed.Banned,
                    Coins = changed.Coins, CoinPipes = changed.CoinPipes, OwnedCosmetics = changed.OwnedCosmetics,
                    EquippedCosmetics = (int)changed.EquippedCosmetics, Theme = changed.Theme
                };
                var sessions = changed.Sessions.Select((session, index) => new FlappySession
                {
                    Account = changed.Name, Position = index + 1, TokenHash = session.TokenHash, CreatedUtc = session.CreatedUtc
                }).ToList();
                rows.Save(db =>
                {
                    if (coinAwardId is Guid id) db.CoinAwardReceipts.Add(new CoinAwardReceipt { Id = id });
                    var accounts = rows.Accounts.StageChanges(db,[account],oldName == null ? [] : [oldName]);
                    if (!sessionsChanged) return accounts;
                    var removed = db.FlappySessions.Where(s => s.Account == changed.Name || s.Account == oldName)
                        .Select(s => new { s.Account, s.Position }).AsEnumerable().Select(s => (s.Account, s.Position))
                        .Except(sessions.Select(s => (s.Account,s.Position)));
                    var tokens = rows.Sessions.StageChanges(db,sessions,removed);
                    return () => { accounts(); tokens(); };
                });
            }
            else _store.Write(JsonSerializer.Serialize(_accounts.Values.ToList()));
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Error($"Account save failed ({ex.GetBaseException().GetType().Name}).");
            return false;
        }
    }
}
