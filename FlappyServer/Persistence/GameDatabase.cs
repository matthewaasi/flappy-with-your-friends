using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlappyServer.Persistence;

// The current lobby, session and scoreboard services keep process-local state.
// Fence those caches with the same lease used by the previous image during rollback.
internal sealed class GameDatabase : IDisposable
{
    private readonly NpgsqlConnection lease;
    private readonly DbContextOptions<FlappyDbContext> options;
    private readonly DbContextOptions<FlappyDbContext> replayOptions;
    private readonly object gate = new();

    private NpgsqlTransaction? transaction;
    private bool rollbackRequired;

    public T Atomic<T>(Func<T> operation)
    {
        lock (gate)
        {
            using var tx = lease.BeginTransaction();
            transaction = tx;
            rollbackRequired = false;
            try
            {
                var result = operation();
                if (rollbackRequired) throw new IOException("A database write failed during the account update.");
                tx.Commit();
                return result;
            }
            finally { transaction = null; }
        }
    }

    // The same receipt table fences per-account awards and whole-round commits.
    // Each kind receives its own independently generated UUID.
    internal bool ClaimResult(Guid id) => Read(db => db.Database.ExecuteSqlInterpolated(
        $"INSERT INTO flappy_coin_awards (\"Id\") VALUES ({id}) ON CONFLICT DO NOTHING") == 1);

    internal GameDatabase(string connectionString, bool migrateOnStartup = false)
    {
        replayOptions = new DbContextOptionsBuilder<FlappyDbContext>().UseNpgsql(connectionString).Options;
        lease = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        options = new DbContextOptionsBuilder<FlappyDbContext>().UseNpgsql(lease).Options;
        try
        {
            lease.Open();
            using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(710241835129)", lease);
            if (command.ExecuteScalar() is not true)
                throw new InvalidOperationException("Another Flappy server is using this database.");
            using var db = new FlappyDbContext(options);
            if (migrateOnStartup)
            {
                try { DatabaseMigration.ApplyUnderLease(db); }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
                {
                    throw new InvalidOperationException("The game login lacks database permissions. Run --migrate with the migration login and grant the game login access before restarting.", ex);
                }
            }
            else if (!db.Database.GetMigrations().SequenceEqual(db.Database.GetAppliedMigrations()))
                throw new InvalidOperationException("Database revision mismatch. Run this image with --migrate first.");
        }
        catch { lease.Dispose(); throw; }
    }

    // Replay traffic uses a pooled connection so chunk reads and writes do not
    // hold the connection lock used by the live game and account stores.
    internal FlappyDbContext OpenReplayContext()
    {
        if (lease.State != System.Data.ConnectionState.Open)
            throw new IOException("The game database lease was lost. Restart the server.");
        return new FlappyDbContext(replayOptions);
    }

    public T Read<T>(Func<FlappyDbContext, T> operation)
    {
        lock (gate)
        {
            // Reopening a broken lease would allow two servers to write from stale caches.
            if (lease.State != System.Data.ConnectionState.Open)
                throw new IOException("The game database lease was lost. Restart the server.");
            using var db = new FlappyDbContext(options);
            if (transaction != null) db.Database.UseTransaction(transaction);
            try { return operation(db); }
            catch { if (transaction != null) rollbackRequired = true; throw; }
        }
    }

    public void Dispose() { lock (gate) lease.Dispose(); }
}

internal sealed class EntityRows<TEntity, TKey>(Func<TEntity, TKey> key)
    where TEntity : class where TKey : notnull
{
    private Dictionary<TKey, TEntity> previous = new();

    internal void Remember(TEntity row) => previous[key(row)] = row;

    public void ReplaceGroup(Func<TEntity, bool> member, IEnumerable<TEntity> rows)
    {
        foreach (var id in previous.Where(e => member(e.Value)).Select(e => e.Key).ToList())
            previous.Remove(id);
        foreach (var row in rows) Remember(row);
    }

    public Action StageChanges(FlappyDbContext db, IEnumerable<TEntity> values, IEnumerable<TKey> removed)
    {
        var changed = values.ToArray();
        var deleted = removed.ToArray();
        foreach (var row in changed) Track(db, row);
        foreach (var id in deleted)
            if (previous.TryGetValue(id, out var old)) db.Entry(old).State = EntityState.Deleted;
        return () =>
        {
            foreach (var id in deleted) previous.Remove(id);
            foreach (var row in changed) Remember(row);
        };
    }

    private void Track(FlappyDbContext db, TEntity row)
    {
        if (previous.TryGetValue(key(row), out var old))
        {
            var entry = db.Entry(row);
            entry.State = EntityState.Unchanged;
            entry.OriginalValues.SetValues(old);
        }
        else db.Add(row);
    }

    public IReadOnlyCollection<TEntity> Load(FlappyDbContext db)
    {
        previous = db.Set<TEntity>().AsNoTracking().AsEnumerable().ToDictionary(key);
        return previous.Values;
    }

    // Only changes to tracked scalar fields and keys generate database writes.
    // Advance the local comparison point after the transaction commits.
    public Action Stage(FlappyDbContext db, IEnumerable<TEntity> values)
    {
        var next = values.ToDictionary(key);
        foreach (var row in next.Values) Track(db, row);
        foreach (var (id, old) in previous)
            if (!next.ContainsKey(id)) db.Entry(old).State = EntityState.Deleted;
        return () => previous = next;
    }
}
