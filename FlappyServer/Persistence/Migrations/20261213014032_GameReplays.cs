using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlappyServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GameReplays : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "flappy_game_replays",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StartedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Mode = table.Column<string>(type: "text", nullable: false),
                    Build = table.Column<string>(type: "text", nullable: false),
                    Format = table.Column<int>(type: "integer", nullable: false),
                    TickRate = table.Column<int>(type: "integer", nullable: false),
                    ChunkFrames = table.Column<int>(type: "integer", nullable: false),
                    PipeWidth = table.Column<double>(type: "double precision", nullable: false),
                    LastFrame = table.Column<int>(type: "integer", nullable: false),
                    LastChunk = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    ForfeitedPlayerId = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_flappy_game_replays", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "flappy_replay_chunks",
                columns: table => new
                {
                    ReplayId = table.Column<Guid>(type: "uuid", nullable: false),
                    Index = table.Column<int>(type: "integer", nullable: false),
                    Data = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_flappy_replay_chunks", x => new { x.ReplayId, x.Index });
                    table.ForeignKey(
                        name: "FK_flappy_replay_chunks_flappy_game_replays_ReplayId",
                        column: x => x.ReplayId,
                        principalTable: "flappy_game_replays",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "flappy_replay_participants",
                columns: table => new
                {
                    ReplayId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlayerId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    AccountIdentity = table.Column<string>(type: "text", nullable: true),
                    GuestAddress = table.Column<string>(type: "text", nullable: true),
                    IsNpc = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_flappy_replay_participants", x => new { x.ReplayId, x.PlayerId });
                    table.ForeignKey(
                        name: "FK_flappy_replay_participants_flappy_game_replays_ReplayId",
                        column: x => x.ReplayId,
                        principalTable: "flappy_game_replays",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_flappy_game_replays_StartedUtc_Id",
                table: "flappy_game_replays",
                columns: new[] { "StartedUtc", "Id" },
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "IX_flappy_replay_participants_AccountIdentity_ReplayId",
                table: "flappy_replay_participants",
                columns: new[] { "AccountIdentity", "ReplayId" });

            migrationBuilder.CreateIndex(
                name: "IX_flappy_replay_participants_GuestAddress_ReplayId",
                table: "flappy_replay_participants",
                columns: new[] { "GuestAddress", "ReplayId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "flappy_replay_chunks");

            migrationBuilder.DropTable(
                name: "flappy_replay_participants");

            migrationBuilder.DropTable(
                name: "flappy_game_replays");
        }
    }
}
