using Imperial2030.Server.Configuration;
using Imperial2030.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Imperial2030.Tests
{
    public class DbContextResolutionTests
    {
        [Fact]
        public void SqliteRegistration_ResolvesApplicationDbContextViaScope()
        {
            var services = new ServiceCollection();
            services.AddDbContext<SqliteApplicationDbContext>(opt =>
                opt.UseSqlite("Data Source=:memory:"));
            services.AddScoped<ApplicationDbContext>(sp => sp.GetRequiredService<SqliteApplicationDbContext>());

            var serviceProvider = services.BuildServiceProvider();
            using var scope = serviceProvider.CreateScope();

            var baseContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var sqliteContext = scope.ServiceProvider.GetRequiredService<SqliteApplicationDbContext>();

            Assert.NotNull(baseContext);
            Assert.NotNull(sqliteContext);
            Assert.Same(baseContext, sqliteContext);
        }

        [Fact]
        public void SqlServerRegistration_ResolvesApplicationDbContextViaScope()
        {
            var services = new ServiceCollection();
            services.AddDbContext<SqlServerApplicationDbContext>(opt =>
                opt.UseSqlServer("Server=localhost;Database=ImperialTest;Trusted_Connection=True;TrustServerCertificate=True;"));
            services.AddScoped<ApplicationDbContext>(sp => sp.GetRequiredService<SqlServerApplicationDbContext>());

            var serviceProvider = services.BuildServiceProvider();
            using var scope = serviceProvider.CreateScope();

            var baseContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var sqlServerContext = scope.ServiceProvider.GetRequiredService<SqlServerApplicationDbContext>();

            Assert.NotNull(baseContext);
            Assert.NotNull(sqlServerContext);
            Assert.Same(baseContext, sqlServerContext);
        }

        [Fact]
        public void PostgresRegistration_ResolvesApplicationDbContextViaScope()
        {
            var services = new ServiceCollection();
            services.AddDbContext<PostgresApplicationDbContext>(opt =>
                opt.UseNpgsql("Host=localhost;Port=5432;Database=imperial2030;Username=imperial;Password=test"));
            services.AddScoped<ApplicationDbContext>(sp => sp.GetRequiredService<PostgresApplicationDbContext>());

            var serviceProvider = services.BuildServiceProvider();
            using var scope = serviceProvider.CreateScope();

            var baseContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var postgresContext = scope.ServiceProvider.GetRequiredService<PostgresApplicationDbContext>();

            Assert.NotNull(baseContext);
            Assert.NotNull(postgresContext);
            Assert.Same(baseContext, postgresContext);
        }

        [Theory]
        [InlineData(true, "Host=localhost;Database=imperial2030", null, DatabaseProviderKind.InMemory)]
        [InlineData(false, null, null, DatabaseProviderKind.Sqlite)]
        [InlineData(false, "Data Source=/opt/imperial2030/imperial2030.db", null, DatabaseProviderKind.Sqlite)]
        [InlineData(false, "Host=postgres;Port=5432;Database=imperial2030;Username=imperial;Password=secret", null, DatabaseProviderKind.Postgres)]
        [InlineData(false, "postgresql://imperial:secret@postgres:5432/imperial2030", null, DatabaseProviderKind.Postgres)]
        [InlineData(false, "Server=sqlserver,1433;Database=Imperial2030;User Id=sa;Password=secret", null, DatabaseProviderKind.SqlServer)]
        [InlineData(false, "Server=custom;Database=imperial2030", "Postgres", DatabaseProviderKind.Postgres)]
        public void DatabaseProviderSelector_ResolvesExpectedProvider(
            bool isTrainingMode,
            string? connectionString,
            string? explicitProvider,
            DatabaseProviderKind expected)
        {
            var resolved = DatabaseProviderSelector.Resolve(isTrainingMode, connectionString, explicitProvider);
            Assert.Equal(expected, resolved);
        }
    }
}
