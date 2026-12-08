namespace Imperial2030.Server.Configuration;

public enum DatabaseProviderKind
{
    InMemory,
    Sqlite,
    Postgres,
    SqlServer
}

/// <summary>
/// Selects which EF Core provider backs <c>ApplicationDbContext</c> from startup mode, an optional
/// explicit <c>Database:Provider</c> override, and the <c>DefaultConnection</c> string.
/// </summary>
public static class DatabaseProviderSelector
{
    public const string ProviderConfigKey = "Database:Provider";
    public const string SqliteProviderName = "Sqlite";
    public const string PostgresProviderName = "Postgres";
    public const string PostgreSqlProviderName = "PostgreSQL";
    public const string SqlServerProviderName = "SqlServer";

    public static DatabaseProviderKind Resolve(
        bool isTrainingMode,
        string? connectionString,
        string? explicitProvider = null)
    {
        if (isTrainingMode) return DatabaseProviderKind.InMemory;

        if (!string.IsNullOrWhiteSpace(explicitProvider))
        {
            var normalized = explicitProvider.Trim();
            if (normalized.Equals(SqliteProviderName, StringComparison.OrdinalIgnoreCase))
                return DatabaseProviderKind.Sqlite;
            if (normalized.Equals(PostgresProviderName, StringComparison.OrdinalIgnoreCase)
                || normalized.Equals(PostgreSqlProviderName, StringComparison.OrdinalIgnoreCase))
                return DatabaseProviderKind.Postgres;
            if (normalized.Equals(SqlServerProviderName, StringComparison.OrdinalIgnoreCase))
                return DatabaseProviderKind.SqlServer;
        }

        if (string.IsNullOrWhiteSpace(connectionString)
            || connectionString.Contains(".db", StringComparison.OrdinalIgnoreCase))
        {
            return DatabaseProviderKind.Sqlite;
        }

        if (IsPostgresConnectionString(connectionString))
        {
            return DatabaseProviderKind.Postgres;
        }

        return DatabaseProviderKind.SqlServer;
    }

    private static bool IsPostgresConnectionString(string connectionString)
    {
        var trimmed = connectionString.Trim();
        if (trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Standard Npgsql keyword/value format: "Host=...;Port=5432;Database=...;Username=...;Password=..."
        // SQL Server uses "Server=" or "Data Source=" and never uses "Host=" or "Username=".
        foreach (var part in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim();
            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Username", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
