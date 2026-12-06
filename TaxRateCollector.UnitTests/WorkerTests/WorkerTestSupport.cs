using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TaxRateCollector.Infrastructure.Data;

namespace TaxRateCollector.UnitTests.WorkerTests;

/// <summary>
/// SQLite in-memory factory shared by the Worker tests (the EF InMemory provider cannot run
/// ExecuteUpdateAsync, which ScrapeJobWorker uses to claim a run). The open connection keeps the
/// ":memory:" database alive; dispose it with the test.
/// </summary>
internal sealed class SqliteDbFactory : IDbContextFactory<AppDbContext>, IDisposable
{
    private readonly DbContextOptions<AppDbContext> _opts;
    public SqliteConnection Connection { get; }

    public SqliteDbFactory(params IInterceptor[] interceptors)
    {
        Connection = new SqliteConnection("DataSource=:memory:");
        Connection.Open();
        _opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(Connection)
            .AddInterceptors(interceptors)
            .Options;
        using var ctx = new AppDbContext(_opts);
        ctx.Database.EnsureCreated();
    }

    public AppDbContext CreateDbContext() => new(_opts);
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(new AppDbContext(_opts));
    public void Dispose() => Connection.Dispose();
}
