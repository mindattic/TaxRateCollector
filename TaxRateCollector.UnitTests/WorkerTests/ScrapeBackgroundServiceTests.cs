using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TaxRateCollector.Core.Entities;
using TaxRateCollector.Core.Enums;
using TaxRateCollector.Core.Interfaces;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Infrastructure.Services;

namespace TaxRateCollector.UnitTests.WorkerTests;

[TestFixture]
public class ScrapeBackgroundServiceTests
{
    private sealed class FakeOrchestrator : IScrapeOrchestrator
    {
        public List<string> Calls { get; } = [];
        public Func<CancellationToken, Task>? OnCall { get; set; }
        public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<int> RunFullScrapeAsync(CancellationToken ct = default)
        {
            lock (Calls) Calls.Add("full");
            Entered.TrySetResult();
            if (OnCall != null) await OnCall(ct);
            return 1;
        }

        public async Task<int> ResumeAsync(int scrapeRunId, CancellationToken ct = default)
        {
            lock (Calls) Calls.Add($"resume:{scrapeRunId}");
            Entered.TrySetResult();
            if (OnCall != null) await OnCall(ct);
            return scrapeRunId;
        }

        public void ResetEntered() => Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int?> GetPausedRunIdAsync(CancellationToken ct = default) => Task.FromResult<int?>(null);
        public Task<int> RunBulkForStateAsync(string stateCode, int? taxCategoryId = null, bool needsReview = true, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private SqliteDbFactory _db = null!;
    private FakeOrchestrator _orch = null!;
    private ScrapeJobCoordinator _coordinator = null!;
    private ServiceProvider _sp = null!;
    private ScrapeWorkerService _worker = null!;

    [SetUp]
    public void SetUp()
    {
        _db = new SqliteDbFactory();
        _orch = new FakeOrchestrator();
        _coordinator = new ScrapeJobCoordinator();
        _sp = new ServiceCollection()
            .AddSingleton<IDbContextFactory<AppDbContext>>(_db)
            .AddSingleton<IScrapeOrchestrator>(_orch)
            .BuildServiceProvider();
        _worker = new ScrapeWorkerService(_coordinator, _sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ScrapeWorkerService>.Instance);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _worker.StopAsync(CancellationToken.None);
        _worker.Dispose();
        _sp.Dispose();
        _db.Dispose();
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private string[] CallsSnapshot() { lock (_orch.Calls) return [.. _orch.Calls]; }

    [Test]
    public async Task Start_RecoversRunningRunsToPaused_LeavesOthersAlone()
    {
        await using (var db = _db.CreateDbContext())
        {
            db.ScrapeRuns.AddRange(
                new ScrapeRun { StartedAt = "t", Status = ScrapeStatus.Running },
                new ScrapeRun { StartedAt = "t", Status = ScrapeStatus.Running },
                new ScrapeRun { StartedAt = "t", Status = ScrapeStatus.Completed });
            await db.SaveChangesAsync();
        }

        await _worker.StartAsync(CancellationToken.None);
        await WaitUntil(() =>
        {
            using var db = _db.CreateDbContext();
            return !db.ScrapeRuns.Any(r => r.Status == ScrapeStatus.Running);
        }, "orphaned runs recovered");

        await using var check = _db.CreateDbContext();
        Assert.That(check.ScrapeRuns.Count(r => r.Status == ScrapeStatus.Paused), Is.EqualTo(2));
        Assert.That(check.ScrapeRuns.Count(r => r.Status == ScrapeStatus.Completed), Is.EqualTo(1));
    }

    [Test]
    public async Task StartFullJob_CallsRunFullScrape_AndResetsRunning()
    {
        _coordinator.TryEnqueueStart();
        await _worker.StartAsync(CancellationToken.None);

        await WaitUntil(() => CallsSnapshot().Length == 1, "full scrape call");
        await WaitUntil(() => !_coordinator.IsRunning, "coordinator reset");
        Assert.That(CallsSnapshot(), Is.EqualTo(new[] { "full" }));
    }

    [Test]
    public async Task ResumeJobWithRunId_CallsResumeAsync()
    {
        _coordinator.TryEnqueueResume(42);
        await _worker.StartAsync(CancellationToken.None);

        await WaitUntil(() => CallsSnapshot().Length == 1, "resume call");
        await WaitUntil(() => !_coordinator.IsRunning, "coordinator reset");
        Assert.That(CallsSnapshot(), Is.EqualTo(new[] { "resume:42" }));
    }

    [Test]
    public async Task ResumeJobWithoutRunId_IsNoOp_AndWorkerKeepsGoing()
    {
        // TryEnqueueResume always carries an id, so write the id-less job through the channel directly.
        var writer = typeof(ScrapeJobCoordinator)
            .GetField("_channel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(_coordinator)!;
        var tryWrite = writer.GetType().GetProperty("Writer")!.GetValue(writer)!;
        var ok = (bool)tryWrite.GetType().GetMethod("TryWrite")!.Invoke(tryWrite, [new ScrapeJob(ScrapeJobType.Resume, null)])!;
        Assert.That(ok, Is.True);

        await _worker.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.That(CallsSnapshot(), Is.Empty);
        Assert.That(_coordinator.IsRunning, Is.False);

        // The loop is still alive: a following job is processed.
        _coordinator.TryEnqueueStart();
        await WaitUntil(() => CallsSnapshot().Length == 1, "next job after no-op");
    }

    [Test]
    public async Task Pause_CancelsToken_IsSwallowed_ResetsRunning_AndWorkerContinues()
    {
        _orch.OnCall = ct => Task.Delay(Timeout.Infinite, ct);
        _coordinator.TryEnqueueStart();
        await _worker.StartAsync(CancellationToken.None);

        await _orch.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntil(() => _coordinator.IsRunning, "coordinator running");

        _coordinator.RequestPause();
        await WaitUntil(() => !_coordinator.IsRunning, "coordinator reset after pause");

        // Worker survived the swallowed cancellation and takes the next job.
        _orch.OnCall = null;
        _coordinator.TryEnqueueResume(7);
        await WaitUntil(() => CallsSnapshot().Contains("resume:7"), "job after pause");
    }

    [Test]
    public async Task OrchestratorException_IsLogged_ResetsRunning_AndWorkerContinues()
    {
        _orch.OnCall = _ => throw new InvalidOperationException("boom");
        _coordinator.TryEnqueueStart();
        await _worker.StartAsync(CancellationToken.None);

        await WaitUntil(() => CallsSnapshot().Length == 1, "failing call");
        await WaitUntil(() => !_coordinator.IsRunning, "coordinator reset after exception");

        _orch.OnCall = null;
        _coordinator.TryEnqueueResume(9);
        await WaitUntil(() => CallsSnapshot().Contains("resume:9"), "job after exception");
    }

    [Test]
    public async Task RequestPause_WhenNothingRunning_DoesNothing()
    {
        await _worker.StartAsync(CancellationToken.None);
        Assert.DoesNotThrow(() => _coordinator.RequestPause());
        Assert.That(_coordinator.IsRunning, Is.False);
    }

    [Test]
    public async Task Scheduler_StoppedDuringStartupDelay_NeverRunsScrape()
    {
        var scheduler = new ScrapeSchedulerService(_sp.GetRequiredService<IServiceScopeFactory>(),
            new SettingsService(), NullLogger<ScrapeSchedulerService>.Instance);
        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.StopAsync(CancellationToken.None);
        scheduler.Dispose();

        Assert.That(CallsSnapshot(), Is.Empty);
    }
}
