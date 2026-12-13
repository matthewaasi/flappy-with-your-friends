# Flappy database

Flappy uses PostgreSQL 18 and EF Core 10. The web process reads its connection string from `FLAPPY_POSTGRES`. One authoritative game process owns the active rooms and holds the Flappy advisory lease. Every image includes the web server and migration commands.

## Develop

Use the .NET 10 SDK, PostgreSQL 18, and a dedicated disposable database. Set `FLAPPY_POSTGRES` in your shell to that database. From the checkout root run:

```sh
dotnet tool restore
dotnet restore flappy.sln
dotnet run --project FlappyServer
```

Entities and mappings are in `FlappyServer/Persistence`. Change the model, add a named migration, and inspect its Up, Down and model snapshot. Preserve published migrations. For changes that remove data, document recovery or use an expand/backfill/contract sequence across compatible releases.

```sh
dotnet ef migrations add ChangeName --project FlappyServer --output-dir Persistence/Migrations
dotnet ef migrations has-pending-model-changes --project FlappyServer
dotnet ef migrations script PreviousName ChangeName --project FlappyServer
dotnet ef migrations script ChangeName PreviousName --project FlappyServer
```

Use full migration IDs with the image's `--migrate-to` command. Run the .NET suite with `FLAPPY_TEST_POSTGRES_MIGRATION` pointing to a **fresh disposable database**. Run the live JavaScript predictor suite with `FLAPPY_TEST_POSTGRES` pointing to a second fresh database. Both suites create persistent fixtures. Set `FLAPPY_TEST_BUILD_CONFIGURATION=Release` for a Release build.

```sh
dotnet build flappy.sln -c Release
dotnet run --project FlappyTest -c Release --no-build
node --test FlappyTest/netcode.test.mjs
```

For replay integration checks, set `FLAPPY_TEST_POSTGRES_REPLAYS` to a fresh disposable database and run `dotnet run --project FlappyTest -- --replays`. Run `node --test FlappyTest/replays.test.mjs` to check playback interpolation and scrubbing.

## Deploy an image

On normal startup, Flappy takes its exclusive database lease and applies pending schema migrations before serving traffic. An empty Flappy database is initialized automatically. A current database needs only the usual runtime grants. Startup stops if another game owns the lease, the migration history is incompatible, or a migration fails. A downgrade requires an explicit operator command.

For a single-login deployment, set `FLAPPY_POSTGRES` to the owner of the dedicated Flappy database and start the image. For deployments with a restricted game login, keep the owner-only migration and grant steps in the deployment pipeline. The staged procedure below supports rollback to the previous database. File-based installations should complete the one-time JSON import below before starting the game.

1. Pin both image digests and retain the previous container configuration, including its original database connection. With the candidate image and the migration login pointed at the active Flappy database, run `docker run --rm -e FLAPPY_POSTGRES "$IMAGE" --schema-status`. It reads the migration history and prints `current` or `migration-required`. Stop on an error. Attach the PostgreSQL Docker network if the connection uses a service hostname.
2. Drain players, prevent new connections, and stop the old app so its counters flush and it releases the writer lease. Take a restricted `pg_dump -Fc` of the Flappy database and verify it restores. Dumps contain password and session hashes. If the status was `migration-required` on an existing installation, restore the final dump into a **new, empty Flappy database**. Point the candidate migration job and runtime at that copy. Keep the previous image's database intact. On a new installation, use its empty Flappy database directly. Run `docker run --rm -e FLAPPY_POSTGRES "$IMAGE" --migrate` with the candidate database-owner connection where migration is required.
3. On an empty database, the job creates Genesis and subsequent migrations. On an existing PostgreSQL installation, it checks the Flappy tables, columns, defaults, constraints and indexes before recording Genesis. Resolve a drift report against a restored copy. Repeating a completed migration is safe. After an interrupted job, rerun the same image and inspect migration history.
4. Provision a separate login for the server. Grant it CONNECT on the Flappy database, USAGE on its schema, SELECT on `"__EFMigrationsHistory"`, and SELECT/INSERT/UPDATE/DELETE on the game tables it uses. The old-image compatibility marker table is `flappy_store_state`. The deployment owner applies grants to new tables before starting the candidate. Keep both passwords in the deployment secret store.
5. Start the candidate with the runtime connection and keep it out of traffic. To gate it inside the container, set `FLAPPY_ACTIVATION_FILE=/tmp/flappy-serving` to a path that starts absent. The candidate serves only `/ready` and `/health` until the file exists. Once both probes pass, create the file in that container and then open traffic. Check `/ready` for connectivity and the expected migration history, `/api/version` for the image revision, and `/health` for game health. Check sign-in, a saved session, a guest preference, solo and multiplayer results, and a restart on the test installation before promoting a release. Inspect leaderboard values by mode, ranks, crew records and global/player counter totals.

On a Linux Docker host, run `sh tools/test-schema-cutover.sh "$PREVIOUS_IMAGE" "$IMAGE"` before promoting a schema change. The rehearsal uses two local ORM game images and a disposable PostgreSQL 18 container. It verifies that an incompatible candidate exits and the previous image can serve its original data again.

## Admin replays

The server records each started solo run and multiplayer round in PostgreSQL, including guest players. Admins can find recordings under **Admin → Replays**. Recording starts when this version is deployed, and recordings are kept until an operator removes them.

Release 2.2.7 applies `20261213014032_GameReplays`, which creates the three replay tables without changing existing account or game data. After running `--migrate` with the migration login, grant a restricted runtime login access. Substitute your runtime role for `flappy_app`.

```sql
GRANT SELECT, INSERT, UPDATE ON flappy_game_replays, flappy_replay_participants, flappy_replay_chunks TO flappy_app;
```

Set `FLAPPY_REPLAY_IP_KEY` to a persistent base64-encoded secret of at least 32 random bytes to enable guest IP search. Keep the key in deployment secrets and back it up separately. Changing it breaks IP lookups for recordings made with the old key. With the key unset, all games are still recorded and the guest IP filter is disabled.

Behind a reverse proxy, set `FLAPPY_REPLAY_TRUSTED_PROXIES` to the comma-separated IP addresses of the immediate proxies that connect to Flappy. Configure each trusted proxy to append the actual incoming client address as the rightmost `X-Forwarded-For` value, or overwrite the header with that address. For a direct connection, leave this setting empty. Verify the configured path with a guest game and an exact IP search before relying on the filter.

## Rollback

Downgrading past `20261213014032_GameReplays` drops the recordings. Include the replay tables in regular database backups.

With separate migration and runtime logins, the `StoreRewards` migration requires `SELECT, INSERT, UPDATE` on `flappy_reward_settings` for the runtime login. Apply that grant after migrating and before starting the new image. Downgrading past this migration drops reward overrides.

If a candidate fails before admission, stop it and restart the previous image with its retained database connection. Check both `/ready` and `/health` before reopening traffic. Verify an existing session and a game write on the test installation. The original pre-ORM PostgreSQL image exposes only `/health` and uses its original owner connection for startup DDL. If the candidate admitted players or activation is uncertain, preserve its database and reconcile new writes before switching back.

For a schema downgrade, stop writers, take a fresh backup, and use the **newer** image with `--migrate-to 20261209191558_Genesis` or another supported full ID. Review the scripts in `FlappyServer/Persistence/Sql`. Downgrading to Genesis drops the new device identity and counter retry tables. Returning to the earlier image on the expanded schema preserves those tables. Genesis is the adoption floor. Recover a pre-Genesis installation by restoring the verified dump into a separate database and switching the connection after validation. Account for writes made since that dump before switching.

The `ChangelogIdHistory` migration keeps the highest deleted publication ID so later posts appear unread, even after a restart. Downgrading past this migration drops that marker. A database backup taken before deletion is required to recover deleted entry text.

The `CustomizationCoins` migration adds account wallets, cosmetic ownership and equipped selections, and the `flappy_coin_awards` table. Apply the migration and grant the game login access to that table before starting the new image. Downgrading to 2.1.6 requires moving the schema back to `20261209203116_ChangelogIdHistory` and drops coin balances, purchases, equipped cosmetics, themes, and award receipts. Keep a database backup to recover that data.

## One-time JSON import

Existing PostgreSQL installations adopt their rows in place. For a file-based installation, stop the old game, retain a separate recovery backup, and mount the **active legacy directory read-write** at `/app/data` in the migration container. Run the same release image and migration login as the normal deployment:

```sh
docker run --rm -e FLAPPY_POSTGRES --mount "type=bind,src=$LEGACY_DATA_DIR,dst=/app/data" "$IMAGE" --migrate
```

For a different mount point, use `--migrate --legacy-dir /path/to/working-copy`. After applying the schema, the command imports into empty game tables, verifies counts and SHA-256 file hashes, and commits the rows and receipts together. Only then does it delete the recognized source files. The recognized names are `accounts.json`, `settings.json`, `chat.json`, `changelog.json`, `endurance.json`, `gameplay.json`, `ratings.json`, `leaderboard.json`, and `flaps.json`.

If cleanup is interrupted, rerun the same command with the working directory mounted. Matching receipts allow cleanup to resume. A populated database with unverified files requires reconciliation before deletion. Remove the mount after successful cleanup.

For an import from a read-only backup, `--import-json /legacy` preserves the source. A subsequent migration with a matching writable working copy can clean it using the recorded receipts. The standalone `--cleanup-import /path/to/working-copy` command is also available for cleanup only.

## Scaling

Use a writable primary endpoint for the game and migration job. Database updates use transactions, best-score upserts, per-player ranked finalization locks, and additive counter batches with a per-writer retry sequence. The authoritative process keeps room state and service caches in memory and holds one PostgreSQL session lease. After loss of that session, restart the game against the writable primary. Adding database standbys is compatible with this arrangement. Multiple active game processes require distributed room ownership, matchmaking, notifications and cache coordination before lifting the lease. Keep authentication and immediate read-after-write operations on the primary.

## Provision the first administrator

After migration and before starting the game, run the image with `--create-admin NAME` using the runtime database login. Supply the new account's password as one line on standard input through your secret manager. The command takes the same exclusive database lease as the game and refuses an existing username. Existing installations retain the admin flags already stored in PostgreSQL. Public signup always creates a regular player. A signed-in admin can grant another existing player access through the admin panel.

## Guest retention and admin history

Guest enrollment allows 20 new devices per source and 120 overall per minute, up to 50,000 stored devices. Existing devices can still load their settings at the limit. Activity is refreshed at most hourly. Startup and hourly expiry remove the device and its settings together after 90 inactive days. Existing devices start their retention period at migration time.

The Store Prices migration adds `flappy_store_prices`. Grant the runtime login SELECT, INSERT and UPDATE on this table. Rows override the built-in coin prices. Rolling back this migration restores catalog defaults and preserves player inventories and the audit history.

The Store Order migration adds `flappy_store_order`. Grant the runtime login SELECT, INSERT and UPDATE on this table. Rolling back this migration restores the default display order for accessories and themes.

The Quick Play NPC Settings migration adds `flappy_npc_settings`. Grant the runtime login SELECT, INSERT and UPDATE on this table. The NPC Name Pool migration adds the editable names to the same row. To preserve NPC overrides across a downgrade, export NPC Settings from the admin panel and import the file after upgrading again.

The admin Audit Log lists privileged edits newest first. A pending entry means the action began and its outcome has not been confirmed. Grant the runtime login SELECT, INSERT and UPDATE on flappy_admin_audit and USAGE on its identity sequence. Secrets and release-note bodies are excluded. Rolling this migration back removes audit history, guest activity dates, and stable crew identity mappings. Retain the migrated database when rolling back after admitting players.

Crew records keep a stable account identity across renames. Verified roster names follow the account. Legacy rosters that stored only display text remain historical and confer no account badge. New account passwords accept 15–128 UTF-16 code units. Existing password hashes remain valid.
