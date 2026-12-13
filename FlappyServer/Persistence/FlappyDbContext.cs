using System;
using System.Collections.Generic;
using FlappyServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FlappyServer.Persistence;

public partial class FlappyDbContext : DbContext
{
    public FlappyDbContext(DbContextOptions<FlappyDbContext> options)
        : base(options)
    {
    }

    public virtual DbSet<FlappyAccount> FlappyAccounts { get; set; }

    internal DbSet<CoinAwardReceipt> CoinAwardReceipts => Set<CoinAwardReceipt>();

    public virtual DbSet<FlappyChangelog> FlappyChangelogs { get; set; }

    public virtual DbSet<FlappyChat> FlappyChats { get; set; }

    public virtual DbSet<FlappyCrew> FlappyCrews { get; set; }

    public virtual DbSet<FlappyGameplay> FlappyGameplays { get; set; }

    public virtual DbSet<FlappyPlayerStat> FlappyPlayerStats { get; set; }

    public virtual DbSet<FlappyRankedDuel> FlappyRankedDuels { get; set; }

    public virtual DbSet<FlappyRating> FlappyRatings { get; set; }

    public virtual DbSet<FlappyScore> FlappyScores { get; set; }

    public virtual DbSet<FlappySession> FlappySessions { get; set; }

    public virtual DbSet<FlappySetting> FlappySettings { get; set; }

    public virtual DbSet<FlappyStat> FlappyStats { get; set; }

    public virtual DbSet<FlappyStoreState> FlappyStoreStates { get; set; }

    public DbSet<GuestDevice> GuestDevices => Set<GuestDevice>();
    internal DbSet<GameReplay> GameReplays => Set<GameReplay>();
    internal DbSet<ReplayParticipant> ReplayParticipants => Set<ReplayParticipant>();
    internal DbSet<ReplayChunk> ReplayChunks => Set<ReplayChunk>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GameReplay>(entity =>
        {
            entity.ToTable("flappy_game_replays");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.HasIndex(e => new { e.StartedUtc, e.Id }).IsDescending(true, true);
            entity.HasMany(e => e.Players).WithOne().HasForeignKey(e => e.ReplayId);
        });
        modelBuilder.Entity<ReplayParticipant>(entity =>
        {
            entity.ToTable("flappy_replay_participants");
            entity.HasKey(e => new { e.ReplayId, e.PlayerId });
            entity.HasIndex(e => new { e.AccountIdentity, e.ReplayId });
            entity.HasIndex(e => new { e.GuestAddress, e.ReplayId });
        });
        modelBuilder.Entity<ReplayChunk>(entity =>
        {
            entity.ToTable("flappy_replay_chunks");
            entity.HasKey(e => new { e.ReplayId, e.Index });
            entity.HasOne<GameReplay>().WithMany().HasForeignKey(e => e.ReplayId);
        });

        modelBuilder.Entity<FlappyAccount>(entity =>
        {
            entity.HasKey(e => e.Name).HasName("flappy_accounts_pkey");

            entity.ToTable("flappy_accounts");
            entity.Property(e => e.Theme).HasDefaultValue(Customization.ClassicTheme);
            entity.Property(e => e.OwnedCosmetics).HasDefaultValueSql("ARRAY[]::text[]");
        });

        modelBuilder.Entity<StorePrice>(entity =>
        {
            entity.ToTable("flappy_store_prices", t => t.HasCheckConstraint("store_price_nonnegative", "\"Price\" >= 0"));
            entity.HasKey(e => e.ItemId);
        });

        modelBuilder.Entity<RewardSetting>(entity =>
        {
            entity.ToTable("flappy_reward_settings");
            entity.HasKey(e => e.Key);
        });

        modelBuilder.Entity<StoreOrder>(entity =>
        {
            entity.ToTable("flappy_store_order");
            entity.HasKey(e => e.Category);
        });

        modelBuilder.Entity<CoinAwardReceipt>(entity =>
        {
            entity.ToTable("flappy_coin_awards");
            entity.Property(e => e.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<FlappyChangelog>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("flappy_changelog_pkey");

            entity.ToTable("flappy_changelog");

            entity.Property(e => e.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<FlappyChat>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("flappy_chat_pkey");

            entity.ToTable("flappy_chat");

            entity.Property(e => e.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<FlappyCrew>(entity =>
        {
            entity.HasKey(e => e.Crew).HasName("flappy_crews_pkey");

            entity.ToTable("flappy_crews");

            entity.Property(e => e.Crew).HasColumnName("crew");
        });

        modelBuilder.Entity<FlappyGameplay>(entity =>
        {
            entity.HasKey(e => e.Mode).HasName("flappy_gameplay_pkey");

            entity.ToTable("flappy_gameplay");

            entity.Property(e => e.Mode).HasColumnName("mode");
            entity.Property(e => e.BirdX).HasColumnName("birdX");
            entity.Property(e => e.FirstPipeLead).HasColumnName("firstPipeLead");
            entity.Property(e => e.FlapStrength).HasColumnName("flapStrength");
            entity.Property(e => e.GapReduction).HasColumnName("gapReduction");
            entity.Property(e => e.Gravity).HasColumnName("gravity");
            entity.Property(e => e.MaxFallSpeed).HasColumnName("maxFallSpeed");
            entity.Property(e => e.MaxGapShift).HasColumnName("maxGapShift");
            entity.Property(e => e.MaxSpeed).HasColumnName("maxSpeed");
            entity.Property(e => e.MinGap).HasColumnName("minGap");
            entity.Property(e => e.MinGapShift).HasColumnName("minGapShift");
            entity.Property(e => e.MinSpacing).HasColumnName("minSpacing");
            entity.Property(e => e.PipeMargin).HasColumnName("pipeMargin");
            entity.Property(e => e.PipeWidth).HasColumnName("pipeWidth");
            entity.Property(e => e.PipesPerLevel).HasColumnName("pipesPerLevel");
            entity.Property(e => e.SpacingReduction).HasColumnName("spacingReduction");
            entity.Property(e => e.SpeedGain).HasColumnName("speedGain");
            entity.Property(e => e.StartGap).HasColumnName("startGap");
            entity.Property(e => e.StartSpacing).HasColumnName("startSpacing");
            entity.Property(e => e.StartSpeed).HasColumnName("startSpeed");
            entity.Property(e => e.StartY).HasColumnName("startY");
            entity.Property(e => e.StartYspread).HasColumnName("startYSpread");
        });

        modelBuilder.Entity<FlappyPlayerStat>(entity =>
        {
            entity.HasKey(e => e.Player).HasName("flappy_player_stats_pkey");

            entity.ToTable("flappy_player_stats");

            entity.Property(e => e.Player).HasColumnName("player");
            entity.Property(e => e.Flaps).HasColumnName("flaps");
            entity.Property(e => e.Pipes).HasColumnName("pipes");
            entity.Property(e => e.Rounds).HasColumnName("rounds");
            entity.Property(e => e.Wins).HasColumnName("wins");
        });

        modelBuilder.Entity<FlappyRankedDuel>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("flappy_ranked_duels_pkey");

            entity.ToTable("flappy_ranked_duels", t => t.HasCheckConstraint("flappy_ranked_duels_Outcome_check", "\"Outcome\" BETWEEN 0 AND 4"));

            entity.HasIndex(e => new { e.PlayerOne, e.WhenUtc, e.Id }, "flappy_ranked_duels_player_one").IsDescending(false, true, true);

            entity.HasIndex(e => new { e.PlayerTwo, e.WhenUtc, e.Id }, "flappy_ranked_duels_player_two").IsDescending(false, true, true);

            entity.Property(e => e.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<FlappyRating>(entity =>
        {
            entity.HasKey(e => e.Name).HasName("flappy_ratings_pkey");

            entity.ToTable("flappy_ratings");
        });

        modelBuilder.Entity<FlappyScore>(entity =>
        {
            entity.HasKey(e => new { e.Mode, e.Name }).HasName("flappy_scores_pkey");

            entity.ToTable("flappy_scores");
        });

        modelBuilder.Entity<FlappySession>(entity =>
        {
            entity.HasKey(e => new { e.Account, e.Position }).HasName("flappy_sessions_pkey");

            entity.ToTable("flappy_sessions");

            entity.Property(e => e.Account).HasColumnName("account");
            entity.Property(e => e.Position).HasColumnName("position");

            entity.HasOne(d => d.AccountNavigation).WithMany(p => p.FlappySessions)
                .HasForeignKey(d => d.Account)
                .HasConstraintName("flappy_sessions_account_fkey");
        });

        modelBuilder.Entity<FlappySetting>(entity =>
        {
            entity.HasKey(e => e.Player).HasName("flappy_settings_pkey");

            entity.ToTable("flappy_settings");

            entity.Property(e => e.Player).HasColumnName("player");
            entity.Property(e => e.HideRankedHistory).HasDefaultValue(false);
            entity.Property(e => e.ChangelogReadId).HasDefaultValue(0L);
        });

        modelBuilder.Entity<FlappyStat>(entity =>
        {
            entity.HasKey(e => e.Singleton).HasName("flappy_stats_pkey");

            entity.ToTable("flappy_stats", t => t.HasCheckConstraint("flappy_stats_singleton_check", "singleton"));

            entity.Property(e => e.Singleton)
                .HasDefaultValue(true)
                .ValueGeneratedNever()
                .HasColumnName("singleton");
            entity.Property(e => e.Flaps).HasColumnName("flaps");
        });

        modelBuilder.Entity<FlappyStoreState>(entity =>
        {
            entity.HasKey(e => e.Name).HasName("flappy_store_state_pkey");

            entity.ToTable("flappy_store_state");

            entity.Property(e => e.Name).HasColumnName("name");
        });

        modelBuilder.Entity<AdminAuditEntry>(entity =>
        {
            entity.ToTable("flappy_admin_audit");
            entity.HasKey(e => e.Id);
        });

        modelBuilder.Entity<GuestDevice>(entity =>
        {
            entity.ToTable("flappy_guest_devices");
            entity.HasKey(e => e.TokenHash);
            entity.HasIndex(e => e.LastActiveUtc);
            entity.Property(e => e.LastActiveUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.DisplayName).HasMaxLength(16);
        });

        modelBuilder.Entity<CounterWriter>(entity =>
        {
            entity.ToTable("flappy_counter_writers");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<FlappyCore.NpcTuning>(entity =>
        {
            entity.ToTable("flappy_npc_settings", t => t.HasCheckConstraint("single_npc_settings", "\"Id\" = 1"));
            entity.Property(r => r.Names).HasDefaultValue(FlappyCore.NpcTuning.DefaultNames);
            entity.Property(r => r.MinExtraPipes).HasDefaultValue(3).ValueGeneratedNever();
            entity.Property(r => r.MaxExtraPipes).HasDefaultValue(5).ValueGeneratedNever();
            entity.Property<int>("Id").ValueGeneratedNever();
            entity.HasKey("Id");
        });

        OnModelCreatingPartial(modelBuilder);
    }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);
}
