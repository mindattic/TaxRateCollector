using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaxRateCollector.Core.Entities;
using TaxRateCollector.Core.Enums;
using TaxRateCollector.Core.Interfaces;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Worker;

namespace TaxRateCollector.UnitTests.WorkerTests;

[TestFixture]
public class ScrapeJobWorkerTests
{
    private sealed class FakeScraper(Func<int, RateScrapeReport> onScrape) : IRecursiveRateScraper
    {
        public List<int> Scraped { get; } = [];
        public Task<RateScrapeReport> ScrapeAsync(int rootJurisdictionId, RateScrapeOptions options, CancellationToken ct = default)
        {
            Scraped.Add(rootJurisdictionId);
            return Task.FromResult(onScrape(rootJurisdictionId));
        }
    }

    /// <summary>Simulates another worker winning the race: flips the run to Running just before the claim UPDATE.</summary>
    private sealed class RaceInterceptor : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
            => Steal(command, result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
            => ValueTask.FromResult(Steal(command, result));

        private static InterceptionResult<int> Steal(DbCommand command, InterceptionResult<int> result)
        {
            if (command.CommandText.StartsWith("UPDATE \"ScrapeRuns\"", StringComparison.Ordinal))
            {
                using var other = command.Connection!.CreateCommand();
                other.CommandText = $"UPDATE \"ScrapeRuns\" SET \"Status\" = {(int)ScrapeStatus.Running}";
                other.ExecuteNonQuery();
            }
            return result;
        }
    }

    private static ScrapeJobWorker MakeWorker(IDbContextFactory<AppDbContext> factory, IRecursiveRateScraper scraper)
    {
        var services = new ServiceCollection();
        services.AddSingleton(factory);
        services.AddSingleton(scraper);
        return new ScrapeJobWorker(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ScrapeJobWorker>.Instance);
    }

    private static async Task<int> AddStateAsync(AppDbContext db, string code, bool active = true,
        JurisdictionType type = JurisdictionType.State)
    {
        var j = new Jurisdiction { JurisdictionName = code, FipsCode = code, StateCode = code, JurisdictionType = type, IsActive = active };
        db.Jurisdictions.Add(j);
        await db.SaveChangesAsync();
        return j.Id;
    }

    private static async Task<int> AddRunAsync(AppDbContext db, string startedAt, ScrapeStatus status = ScrapeStatus.Pending)
    {
        var r = new ScrapeRun { StartedAt = startedAt, Status = status };
        db.ScrapeRuns.Add(r);
        await db.SaveChangesAsync();
        return r.Id;
    }

    private static RateScrapeReport Report(int found = 0, int created = 0, params string[] errors)
        => new(1, found, created, 0, errors);

    [Test]
    public async Task ClaimsOnlyOldestPendingRun()
    {
        using var factory = new SqliteDbFactory();
        int newer, older;
        await using (var db = factory.CreateDbContext())
        {
            await AddStateAsync(db, "AL");
            newer = await AddRunAsync(db, "2026-02-01T00:00:00.0000000Z");
            older = await AddRunAsync(db, "2026-01-01T00:00:00.0000000Z");
        }

        await MakeWorker(factory, new FakeScraper(_ => Report(1, 1))).ProcessPendingRunsAsync(CancellationToken.None);

        await using var check = factory.CreateDbContext();
        Assert.That((await check.ScrapeRuns.FindAsync(older))!.Status, Is.EqualTo(ScrapeStatus.Completed));
        Assert.That((await check.ScrapeRuns.FindAsync(newer))!.Status, Is.EqualTo(ScrapeStatus.Pending));
    }

    [Test]
    public async Task NoPendingRun_ScrapesNothing()
    {
        using var factory = new SqliteDbFactory();
        await using (var db = factory.CreateDbContext())
        {
            await AddStateAsync(db, "AL");
            await AddRunAsync(db, "2026-01-01T00:00:00.0000000Z", ScrapeStatus.Completed);
        }
        var scraper = new FakeScraper(_ => Report());

        await MakeWorker(factory, scraper).ProcessPendingRunsAsync(CancellationToken.None);

        Assert.That(scraper.Scraped, Is.Empty);
    }

    [Test]
    public async Task ClaimAffectingZeroRows_DoesNothing()
    {
        using var factory = new SqliteDbFactory(new RaceInterceptor());
        int runId;
        await using (var db = factory.CreateDbContext())
        {
            await AddStateAsync(db, "AL");
            runId = await AddRunAsync(db, "2026-01-01T00:00:00.0000000Z");
        }
        var scraper = new FakeScraper(_ => Report(1, 1));

        await MakeWorker(factory, scraper).ProcessPendingRunsAsync(CancellationToken.None);

        Assert.That(scraper.Scraped, Is.Empty);
        await using var check = factory.CreateDbContext();
        var run = (await check.ScrapeRuns.FindAsync(runId))!;
        Assert.That(run.Status, Is.EqualTo(ScrapeStatus.Running), "the other worker's claim is left untouched");
        Assert.That(run.CompletedAt, Is.Null);
    }

    [Test]
    public async Task ScrapesOnlyActiveStates()
    {
        using var factory = new SqliteDbFactory();
        int active;
        await using (var db = factory.CreateDbContext())
        {
            active = await AddStateAsync(db, "AL");
            await AddStateAsync(db, "AK", active: false);
            await AddStateAsync(db, "Cty", type: JurisdictionType.County);
            await AddRunAsync(db, "2026-01-01T00:00:00.0000000Z");
        }
        var scraper = new FakeScraper(_ => Report());

        await MakeWorker(factory, scraper).ProcessPendingRunsAsync(CancellationToken.None);

        Assert.That(scraper.Scraped, Is.EqualTo(new[] { active }));
    }

    [Test]
    public async Task StateException_IsCountedAndRemainingStatesStillScrape()
    {
        using var factory = new SqliteDbFactory();
        int bad, good, runId;
        await using (var db = factory.CreateDbContext())
        {
            bad = await AddStateAsync(db, "AL");
            good = await AddStateAsync(db, "AK");
            runId = await AddRunAsync(db, "2026-01-01T00:00:00.0000000Z");
        }
        var scraper = new FakeScraper(id => id == bad ? throw new InvalidOperationException("boom") : Report(3, 2));

        await MakeWorker(factory, scraper).ProcessPendingRunsAsync(CancellationToken.None);

        Assert.That(scraper.Scraped, Is.EqualTo(new[] { bad, good }));
        await using var check = factory.CreateDbContext();
        var run = (await check.ScrapeRuns.FindAsync(runId))!;
        Assert.That(run.Status, Is.EqualTo(ScrapeStatus.Completed), "laws were created, so errors alone do not fail the run");
        Assert.That(run.ErrorCount, Is.EqualTo(1));
        Assert.That(run.ChangesDetected, Is.EqualTo(2));
        Assert.That(run.CompletedAt, Is.Not.Null);
    }

    [Test]
    public async Task ErrorsAndZeroLawsCreated_MarksRunFailed()
    {
        using var factory = new SqliteDbFactory();
        int runId;
        await using (var db = factory.CreateDbContext())
        {
            await AddStateAsync(db, "AL");
            await AddStateAsync(db, "AK");
            runId = await AddRunAsync(db, "2026-01-01T00:00:00.0000000Z");
        }
        var scraper = new FakeScraper(id => id % 2 == 0 ? throw new InvalidOperationException("boom") : Report(0, 0, "e1", "e2"));

        await MakeWorker(factory, scraper).ProcessPendingRunsAsync(CancellationToken.None);

        await using var check = factory.CreateDbContext();
        var run = (await check.ScrapeRuns.FindAsync(runId))!;
        Assert.That(run.Status, Is.EqualTo(ScrapeStatus.Failed));
        Assert.That(run.ErrorCount, Is.EqualTo(3));
        Assert.That(run.ChangesDetected, Is.EqualTo(0));
    }

    [Test]
    public async Task NoErrorsAndZeroLawsCreated_MarksRunCompleted()
    {
        using var factory = new SqliteDbFactory();
        int runId;
        await using (var db = factory.CreateDbContext())
        {
            await AddStateAsync(db, "AL");
            runId = await AddRunAsync(db, "2026-01-01T00:00:00.0000000Z");
        }

        await MakeWorker(factory, new FakeScraper(_ => Report(5, 0))).ProcessPendingRunsAsync(CancellationToken.None);

        await using var check = factory.CreateDbContext();
        var run = (await check.ScrapeRuns.FindAsync(runId))!;
        Assert.That(run.Status, Is.EqualTo(ScrapeStatus.Completed));
        Assert.That(run.ErrorCount, Is.EqualTo(0));
        Assert.That(run.ChangesDetected, Is.EqualTo(0));
    }
}
