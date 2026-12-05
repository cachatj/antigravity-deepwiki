using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenDeepWiki.EFCore;

namespace OpenDeepWiki.Sqlite;

/// <summary>
/// Configures SQLite connections on open with WAL journaling, a 15-second busy timeout,
/// and NORMAL synchronous mode so UI log reads and parallel agent writes don't block or fail with SQLITE_BUSY.
/// </summary>
public sealed class SqliteWalPragmaInterceptor : DbConnectionInterceptor
{
    public static readonly SqliteWalPragmaInterceptor Instance = new();

    private const string PragmaSql =
        "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=15000; PRAGMA synchronous=NORMAL;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = PragmaSql;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = PragmaSql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public class SqliteDbContext(DbContextOptions<SqliteDbContext> options)
    : MasterDbContext(options)
{
}

/// <summary>
/// Factory for creating SqliteDbContext instances in parallel operations.
/// </summary>
public class SqliteContextFactory : IContextFactory
{
    private readonly IDbContextFactory<SqliteDbContext> _factory;

    public SqliteContextFactory(IDbContextFactory<SqliteDbContext> factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public IContext CreateContext()
    {
        return _factory.CreateDbContext();
    }
}

public static class SqliteServiceCollectionExtensions
{
    public static IServiceCollection AddOpenDeepWikiSqlite(
        this IServiceCollection services,
        string connectionString)
    {
        // Register pooled DbContext with WAL + busy_timeout interceptor for both normal DI and factory usage
        services.AddPooledDbContextFactory<SqliteDbContext>(
            options => options
                .UseSqlite(connectionString)
                .AddInterceptors(SqliteWalPragmaInterceptor.Instance));

        // Register IContext to resolve from the pool
        services.AddScoped<IContext>(sp =>
            sp.GetRequiredService<IDbContextFactory<SqliteDbContext>>().CreateDbContext());

        // Register IContextFactory
        services.AddSingleton<IContextFactory, SqliteContextFactory>();

        return services;
    }
}
