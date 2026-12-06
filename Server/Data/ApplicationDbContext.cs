using Imperial2030.Server.Models;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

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
            entity.HasIndex(g => g.CreatedAt);
        });

        builder.Entity<Player>()
            .HasIndex(p => new { p.UserId, p.GameId });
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
