using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using FlappyCore;
using FlappyServer.Persistence;
using FlappyServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlappyServer;

internal sealed class ReplayStore : IDisposable
{
    private const int PageSize = 25;
    private const string Recording = "Recording";
    private readonly GameDatabase database;
    private readonly Channel<Write> pending = Channel.CreateUnbounded<Write>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource stop = new();
    private readonly Task writer;
    private readonly byte[]? addressKey;
    private readonly HashSet<IPAddress> trustedProxies;

    public ReplayStore(GameDatabase database)
    {
        this.database = database;
        string? configuredKey = Environment.GetEnvironmentVariable("FLAPPY_REPLAY_IP_KEY");
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            addressKey = Convert.FromBase64String(configuredKey);
            if (addressKey.Length < 32)
                throw new InvalidOperationException("FLAPPY_REPLAY_IP_KEY must contain at least 32 base64-encoded bytes.");
        }
        trustedProxies = (Environment.GetEnvironmentVariable("FLAPPY_REPLAY_TRUSTED_PROXIES") ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(address => Normalize(IPAddress.Parse(address))).ToHashSet();

        // The game owns a database lease. Any open recording here belongs to a
        // previous process, and its committed chunks are ready for playback.
        using var db = database.OpenReplayContext();
        db.GameReplays.Where(game => game.Status == Recording)
            .ExecuteUpdate(change => change.SetProperty(game => game.Status, "Interrupted"));
        writer = DrainAsync();
    }

    internal bool CanSearchAddress => addressKey is not null;

    internal string? GuestAddress(HttpContext context)
    {
        if (addressKey is null || context.Connection.RemoteIpAddress is not { } remote) return null;
        var address = Normalize(remote);
        if (trustedProxies.Contains(address))
        {
            // Trust only the immediate, configured peer and the hop it appended.
            string forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
            if (!IPAddress.TryParse(forwarded[(forwarded.LastIndexOf(',') + 1)..].Trim(), out var client)) return null;
            address = Normalize(client);
        }
        return HashAddress(address);
    }

    internal string? HashAddress(IPAddress address) => addressKey is null ? null
        : Convert.ToHexString(HMACSHA256.HashData(addressKey, Normalize(address).GetAddressBytes()));

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public ReplayRecording Begin(string mode, string build, GameplayTuning tuning, ReplayParticipant[] players,
        Protocol.RoundStateMsg first)
    {
        var game = new GameReplay
        {
            Id = Guid.NewGuid(), StartedUtc = DateTime.UtcNow, Mode = mode, Build = build,
            TickRate = GameSim.TickRate, Format = ReplayRecording.Format, PipeWidth = tuning.PipeWidth,
            ChunkFrames = ReplayRecording.ChunkFrames, Status = Recording, Players = [.. players],
        };
        var recording = new ReplayRecording(this, game, first.Frame);
        recording.Start(first);
        return recording;
    }

    private sealed record Write(Guid Id, ReplayRecording.Block Block, GameReplay? Game, string? Status, int? ForfeitedPlayerId);

    internal void Start(GameReplay game, ReplayRecording.Block block) => Enqueue(new(game.Id, block, game, null, null));
    internal void Save(Guid id, ReplayRecording.Block block, string? status = null, int? forfeitedPlayerId = null) =>
        Enqueue(new(id, block, null, status, forfeitedPlayerId));

    private void Enqueue(Write write)
    {
        if (!pending.Writer.TryWrite(write)) ServerLog.Error($"Replay writer is closed for {write.Id}.");
    }

    private async Task DrainAsync()
    {
        try
        {
            await foreach (var write in pending.Reader.ReadAllAsync(stop.Token))
            {
                var data = write.Block.Encode();
                int delay = 250;
                while (true)
                {
                    try
                    {
                        await PersistAsync(write, data, stop.Token);
                        break;
                    }
                    catch (Exception error) when (error is NpgsqlException or DbUpdateException or IOException or TimeoutException)
                    {
                        ServerLog.Error($"Replay {write.Id} chunk {write.Block.Index} could not be written. Retrying: {error.GetBaseException().Message}");
                        await Task.Delay(delay, stop.Token);
                        delay = Math.Min(delay * 2, 5000);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            ServerLog.Error("The replay writer stopped before all pending chunks were committed.");
        }
    }

    private async Task PersistAsync(Write write, byte[] data, CancellationToken cancellation)
    {
        await using var db = database.OpenReplayContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellation);
        if (write.Game is { } game && !await db.GameReplays.AnyAsync(row => row.Id == game.Id, cancellation))
        {
            db.GameReplays.Add(game);
            await db.SaveChangesAsync(cancellation);
        }

        // A retry after an uncertain commit must never move the replay backwards.
        int changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE flappy_game_replays
            SET "LastChunk" = {write.Block.Index}, "LastFrame" = {write.Block.LastFrame},
                "Status" = {write.Status ?? Recording}, "ForfeitedPlayerId" = {write.ForfeitedPlayerId}
            WHERE "Id" = {write.Id} AND "Status" = {Recording} AND "LastChunk" <= {write.Block.Index}
            """, cancellation);
        if (changed != 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO flappy_replay_chunks ("ReplayId", "Index", "Data") VALUES ({write.Id}, {write.Block.Index}, {data})
                ON CONFLICT ("ReplayId", "Index") DO UPDATE SET "Data" = EXCLUDED."Data"
                """, cancellation);
        }
        await transaction.CommitAsync(cancellation);
    }

    internal async Task<(GameReplay[] Games, bool More)> SearchAsync(string? account, string? address, Guid? before,
        CancellationToken cancellation)
    {
        await using var db = database.OpenReplayContext();
        var query = db.GameReplays.AsNoTracking();
        if (account is not null) query = query.Where(game => game.Players.Any(p => p.AccountIdentity == account));
        if (address is not null) query = query.Where(game => game.Players.Any(p => p.GuestAddress == address));
        if (before is { } id)
        {
            var cursor = await db.GameReplays.Where(game => game.Id == id).Select(game => new { game.Id, game.StartedUtc })
                .SingleOrDefaultAsync(cancellation);
            if (cursor is null) return ([], false);
            query = query.Where(game => game.StartedUtc < cursor.StartedUtc ||
                (game.StartedUtc == cursor.StartedUtc && game.Id.CompareTo(cursor.Id) < 0));
        }
        var rows = await query.OrderByDescending(game => game.StartedUtc).ThenByDescending(game => game.Id)
            .Take(PageSize + 1).Include(game => game.Players).ToArrayAsync(cancellation);
        return (rows.Take(PageSize).ToArray(), rows.Length > PageSize);
    }

    internal async Task<GameReplay?> FindAsync(Guid id, CancellationToken cancellation)
    {
        await using var db = database.OpenReplayContext();
        return await db.GameReplays.AsNoTracking().Include(game => game.Players).SingleOrDefaultAsync(game => game.Id == id, cancellation);
    }

    internal async Task<byte[]?> ChunkAsync(Guid id, int index, CancellationToken cancellation)
    {
        await using var db = database.OpenReplayContext();
        return await db.ReplayChunks.Where(chunk => chunk.ReplayId == id && chunk.Index == index).Select(chunk => chunk.Data)
            .SingleOrDefaultAsync(cancellation);
    }

    public void Dispose()
    {
        pending.Writer.TryComplete();
        stop.CancelAfter(TimeSpan.FromSeconds(8));
        writer.GetAwaiter().GetResult();
        stop.Dispose();
    }
}
