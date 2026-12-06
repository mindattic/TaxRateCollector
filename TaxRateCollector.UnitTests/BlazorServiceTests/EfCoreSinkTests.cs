using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Events;
using Serilog.Parsing;
using TaxRateCollector.Blazor.Logging;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.UnitTests.WorkerTests;

namespace TaxRateCollector.UnitTests.BlazorServiceTests;

public class EfCoreSinkTests
{
    private static LogEvent Event(string template, LogEventLevel level = LogEventLevel.Information,
        Exception? ex = null, params LogEventProperty[] props)
        => new(new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(2)), level, ex,
            new MessageTemplateParser().Parse(template), props);

    private static IServiceProvider ProviderWith(IDbContextFactory<AppDbContext> factory)
        => new ServiceCollection().AddSingleton(factory).BuildServiceProvider();

    [Test]
    public void Emit_ProviderFactoryReturnsNull_DropsEventWithoutThrowing()
    {
        using var factory = new SqliteDbFactory();
        var sink = new EfCoreSink(() => null);
        Assert.DoesNotThrow(() => sink.Emit(Event("hello")));
        using var db = factory.CreateDbContext();
        Assert.That(db.LogEntries.Count(), Is.EqualTo(0));
    }

    [Test]
    public void Emit_NoDbContextFactoryRegistered_DropsEventWithoutThrowing()
    {
        var sink = new EfCoreSink(() => new ServiceCollection().BuildServiceProvider());
        Assert.DoesNotThrow(() => sink.Emit(Event("hello")));
    }

    [Test]
    public void Emit_WritesLevelRenderedMessageExceptionAndSourceContext()
    {
        using var factory = new SqliteDbFactory();
        var sink = new EfCoreSink(() => ProviderWith(factory));
        var ex = new InvalidOperationException("boom");
        var ev = Event("Hello {Name}", LogEventLevel.Warning, ex,
            new LogEventProperty("Name", new ScalarValue("World")),
            new LogEventProperty("SourceContext", new ScalarValue("My.Namespace.Thing")));

        sink.Emit(ev);

        using var db = factory.CreateDbContext();
        var row = db.LogEntries.Single();
        Assert.That(row.Level, Is.EqualTo("Warning"));
        Assert.That(row.Message, Is.EqualTo("Hello \"World\""));
        Assert.That(row.Exception, Does.Contain("InvalidOperationException").And.Contain("boom"));
        Assert.That(row.SourceContext, Is.EqualTo("My.Namespace.Thing"));
        Assert.That(row.Timestamp, Is.EqualTo(new DateTime(2026, 3, 4, 3, 6, 7, DateTimeKind.Utc)));
        Assert.That(row.Properties, Does.Contain("\"Name\"").And.Contain("\"SourceContext\""));
    }

    [Test]
    public void Emit_NoProperties_StoresNullPropertiesSourceContextAndException()
    {
        using var factory = new SqliteDbFactory();
        var sink = new EfCoreSink(() => ProviderWith(factory));

        sink.Emit(Event("plain"));

        using var db = factory.CreateDbContext();
        var row = db.LogEntries.Single();
        Assert.That(row.Properties, Is.Null);
        Assert.That(row.SourceContext, Is.Null);
        Assert.That(row.Exception, Is.Null);
        Assert.That(row.Message, Is.EqualTo("plain"));
        Assert.That(row.Level, Is.EqualTo("Information"));
    }

    [Test]
    public void Emit_SaveChangesFails_NeverThrows()
    {
        using var factory = new SqliteDbFactory(new ThrowingSaveInterceptor());
        var sink = new EfCoreSink(() => ProviderWith(factory));

        Assert.DoesNotThrow(() => sink.Emit(Event("will fail")));
    }

    private sealed class ThrowingSaveInterceptor : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
            => throw new DbUpdateException("db down");
    }
}
