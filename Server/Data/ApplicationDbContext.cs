using Imperial2030.Server.Models;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Imperial2030.Server.Data;

public class ApplicationDbContext : IdentityDbContext<ApplicationUser>
{
    public ApplicationDbContext(DbContextOptions options) : base(options)
    {
    }

    public DbSet<Game> Games { get; set; } = default!;
    public DbSet<Player> Players { get; set; } = default!;
    public DbSet<Bond> Bonds { get; set; } = default!;
    public DbSet<NationState> NationStates { get; set; } = default!;
    public DbSet<TerritoryState> TerritoryStates { get; set; } = default!;
    public DbSet<Unit> Units { get; set; } = default!;
    public DbSet<GameAction> GameActions { get; set; } = default!;
    public DbSet<PlayerRankingStat> PlayerRankingStats { get; set; } = default!;

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);

        configurationBuilder.Properties<Enum>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<GameAction>()
            .HasIndex(a => new { a.GameId, a.OrderIndex });

        builder.Entity<Game>(entity =>
        {
            entity.Property(g => g.Status)
                .HasMaxLength(GameConstants.MaxGameStatusLength);
            entity.HasIndex(g => new { g.Status, g.CreatedAt });
            entity.HasIndex(g => new { g.Status, g.IsRankingProcessed });
            entity.HasIndex(g => new { g.Status, g.IsForked });
            entity.HasIndex(g => g.CreatedAt);
            entity.HasIndex(g => g.Name);
        });

        builder.Entity<Player>()
            .HasIndex(p => new { p.UserId, p.GameId });

        builder.Entity<PlayerRankingStat>(entity =>
        {
            entity.HasIndex(r => new { r.IsBot, r.ExcludesForked, r.PlayerKey })
                .IsUnique()
                .HasDatabaseName("IX_PlayerRankingStats_IsBot_ExcludesForked_PlayerKey");

            // Directional composite index matching the default leaderboard ORDER BY so SQLite,
            // SQL Server, and PostgreSQL serve slices via forward index scan with no temp sort.
            entity.HasIndex(r => new { r.IsBot, r.ExcludesForked, r.Wins, r.WinRate, r.AverageRank, r.AverageVp, r.DisplayName })
                .IsDescending(false, false, true, true, false, true, false)
                .HasDatabaseName("IX_PlayerRankingStats_Leaderboard");

            entity.HasIndex(r => new { r.IsBot, r.ExcludesForked, r.DisplayName })
                .HasDatabaseName("IX_PlayerRankingStats_IsBot_ExcludesForked_DisplayName");

            entity.HasIndex(r => new { r.IsBot, r.ExcludesForked, r.BestVp })
                .IsDescending(false, false, true)
                .HasDatabaseName("IX_PlayerRankingStats_IsBot_ExcludesForked_BestVp");
        });
    }
}

public class SqliteApplicationDbContext : ApplicationDbContext
{
    public SqliteApplicationDbContext(DbContextOptions<SqliteApplicationDbContext> options) : base(options)
    {
    }
}

public class SqlServerApplicationDbContext : ApplicationDbContext
{
    public SqlServerApplicationDbContext(DbContextOptions<SqlServerApplicationDbContext> options) : base(options)
    {
    }
}

public class PostgresApplicationDbContext : ApplicationDbContext
{
    public PostgresApplicationDbContext(DbContextOptions<PostgresApplicationDbContext> options) : base(options)
    {
    }
}

/// <summary>
/// Allows <c>dotnet ef migrations add ... --context PostgresApplicationDbContext</c> to run without a
/// live PostgreSQL instance or overriding <c>DefaultConnection</c>.
/// </summary>
public sealed class PostgresDesignTimeDbContextFactory : IDesignTimeDbContextFactory<PostgresApplicationDbContext>
{
    private const string DesignTimeConnectionString =
        "Host=localhost;Port=5432;Database=imperial2030_design;Username=postgres;Password=postgres";

    public PostgresApplicationDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<PostgresApplicationDbContext>();
        optionsBuilder.UseNpgsql(
            DesignTimeConnectionString,
            b => b.MigrationsAssembly(typeof(PostgresApplicationDbContext).Assembly.FullName));
        return new PostgresApplicationDbContext(optionsBuilder.Options);
    }
}
