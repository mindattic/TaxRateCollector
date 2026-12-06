using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaxRateCollector.Core.Entities;
using TaxRateCollector.Core.Enums;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Worker;

namespace TaxRateCollector.UnitTests.WorkerTests;

[TestFixture]
public class MonthlySchedulerServiceTests
{
    private static MonthlySchedulerService Make(IDbContextFactory<AppDbContext> factory)
    {
        var services = new ServiceCollection();
        services.AddSingleton(factory);
        return new MonthlySchedulerService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MonthlySchedulerService>.Instance);
    }

    private static DateTime Utc(int y, int m, int d, int h = 3) => new(y, m, d, h, 0, 0, DateTimeKind.Utc);

    private static async Task AddRunAsync(SqliteDbFactory factory, DateTime startedAt, ScrapeStatus status)
    {
        await using var db = factory.CreateDbContext();
        db.ScrapeRuns.Add(new ScrapeRun { StartedAt = startedAt.ToString("o"), Status = status });
        await db.SaveChangesAsync();
    }

    private static async Task<List<ScrapeRun>> RunsAsync(SqliteDbFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.ScrapeRuns.ToListAsync();
    }

    [Test]
    public async Task NotDayOne_QueuesNothing()
    {
        using var factory = new SqliteDbFactory();

        await Make(factory).TryQueueMonthlyRunAsync(Utc(2026, 3, 2), CancellationToken.None);

        Assert.That(await RunsAsync(factory), Is.Empty);
    }

    [Test]
    public async Task DayOne_QueuesOnePendingRun()
    {
        using var factory = new SqliteDbFactory();
        var now = Utc(2026, 3, 1);

        await Make(factory).TryQueueMonthlyRunAsync(now, CancellationToken.None);

        var runs = await RunsAsync(factory);
        Assert.That(runs, Has.Count.EqualTo(1));
        Assert.That(runs[0].Status, Is.EqualTo(ScrapeStatus.Pending));
        Assert.That(runs[0].StartedAt, Is.EqualTo(now.ToString("o")));
    }

    [Test]
    public async Task DayOne_SecondTickSameDay_DoesNotQueueAgain()
    {
        using var factory = new SqliteDbFactory();
        var service = Make(factory);

        await service.TryQueueMonthlyRunAsync(Utc(2026, 3, 1, 3), CancellationToken.None);
        await service.TryQueueMonthlyRunAsync(Utc(2026, 3, 1, 4), CancellationToken.None);

        Assert.That(await RunsAsync(factory), Has.Count.EqualTo(1));
    }

    [TestCase(ScrapeStatus.Pending)]
    [TestCase(ScrapeStatus.Running)]
    [TestCase(ScrapeStatus.Completed)]
    [TestCase(ScrapeStatus.Failed)]
    [TestCase(ScrapeStatus.Paused)]
    public async Task NonManualRunThisMonth_SuppressesQueueing(ScrapeStatus status)
    {
        using var factory = new SqliteDbFactory();
        await AddRunAsync(factory, Utc(2026, 3, 1, 0), status);

        await Make(factory).TryQueueMonthlyRunAsync(Utc(2026, 3, 1, 5), CancellationToken.None);

        Assert.That(await RunsAsync(factory), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ManualRunThisMonth_DoesNotSuppressQueueing()
    {
        using var factory = new SqliteDbFactory();
        await AddRunAsync(factory, Utc(2026, 3, 1, 0), ScrapeStatus.Manual);

        await Make(factory).TryQueueMonthlyRunAsync(Utc(2026, 3, 1, 5), CancellationToken.None);

        var runs = await RunsAsync(factory);
        Assert.That(runs, Has.Count.EqualTo(2));
        Assert.That(runs.Count(r => r.Status == ScrapeStatus.Pending), Is.EqualTo(1));
    }

    [Test]
    public async Task NonManualRunFromPreviousMonth_DoesNotSuppressQueueing()
    {
        using var factory = new SqliteDbFactory();
        await AddRunAsync(factory, Utc(2026, 2, 28, 23), ScrapeStatus.Completed);

        await Make(factory).TryQueueMonthlyRunAsync(Utc(2026, 3, 1, 5), CancellationToken.None);

        Assert.That(await RunsAsync(factory), Has.Count.EqualTo(2));
    }
}
