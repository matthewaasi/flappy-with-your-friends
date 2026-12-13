using System.Net;
using FlappyServer.Persistence.Entities;

namespace FlappyServer;

public static partial class Bootstrap
{
    private sealed record ReplaySearch(string? Player, string? Address, Guid? Before);

    private static void MapReplays(WebApplication app, Accounts accounts, ReplayStore? store)
    {
        app.MapPost("/api/admin/replays/search", async (HttpContext ctx, ReplaySearch filters) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            if (store is null) return ReplayUnavailable();
            var player = filters.Player?.Trim();
            var address = filters.Address?.Trim();
            string? addressHash = null;
            if (!string.IsNullOrEmpty(address))
            {
                if (!store.CanSearchAddress) return Results.BadRequest(new { error = "Guest IP search is disabled on this server." });
                if (address.Length > 64 || !IPAddress.TryParse(address, out var parsed))
                    return Results.BadRequest(new { error = "Enter a valid IPv4 or IPv6 address." });
                addressHash = store.HashAddress(parsed);
            }

            string? identity = null;
            if (!string.IsNullOrEmpty(player))
            {
                var profile = accounts.GetProfile(player);
                if (profile is null) return Results.Json(new { games = Array.Empty<object>(), more = false, ipSearch = store.CanSearchAddress });
                identity = accounts.CrewIdentity(profile.Name);
            }

            var (games, more) = await store.SearchAsync(identity, addressHash, filters.Before, ctx.RequestAborted);
            return Results.Json(new { games = games.Select(ReplayDetails), more, ipSearch = store.CanSearchAddress });
        });

        app.MapGet("/api/admin/replays/{id:guid}", async (HttpContext ctx, Guid id) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            if (store is null) return ReplayUnavailable();
            var game = await store.FindAsync(id, ctx.RequestAborted);
            if (game is null) return Results.NotFound();
            var audit = accounts.Audit;
            var entry = audit.Begin(ResolveAccountName(ctx, accounts)!, "Open replay", id.ToString(), "");
            audit.Finish(entry, "Authorized");
            return Results.Json(ReplayDetails(game));
        });

        app.MapGet("/api/admin/replays/{id:guid}/chunks/{index:int:min(0)}", async (HttpContext ctx, Guid id, int index) =>
        {
            if (RequireAdmin(ctx, accounts) is { } denied) return denied;
            if (store is null) return ReplayUnavailable();
            var data = await store.ChunkAsync(id, index, ctx.RequestAborted);
            if (data is null) return Results.NotFound();
            ctx.Response.Headers.ContentEncoding = "gzip";
            return Results.Bytes(data, "application/json");
        });
    }

    private static IResult ReplayUnavailable() => Results.Json(new { error = "Replay storage is unavailable." }, statusCode: 503);

    private static object ReplayDetails(GameReplay game) => new
    {
        game.Id, game.StartedUtc, game.Mode, game.Build, game.Format, game.TickRate, game.ChunkFrames,
        game.PipeWidth, game.LastFrame, game.LastChunk, game.Status, game.ForfeitedPlayerId,
        players = game.Players.OrderBy(p => p.PlayerId).Select(p => new
        {
            p.PlayerId, p.Name, p.IsNpc, guest = p.AccountIdentity is null && !p.IsNpc,
        }),
    };
}
