using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaxRateCollector.Core.Entities;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Infrastructure.Seeding;
using TaxRateCollector.UnitTests.WorkerTests;

namespace TaxRateCollector.UnitTests.ServiceTests;

public class DemoSubscriberSeederTests
{
    private const string West = "demo.west@taxratecollector.com";
    private const string East = "demo.east@taxratecollector.com";

    private SqliteDbFactory _factory = null!;
    private AppDbContext _db = null!;
    private ServiceProvider _sp = null!;

    [TearDown]
    public void TearDown()
    {
        _db?.Dispose();
        _sp?.Dispose();
        _factory?.Dispose();
    }

    private UserManager<IdentityUser> Build(string? rejectEmail = null)
    {
        _factory = new SqliteDbFactory();
        _db = _factory.CreateDbContext();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_db);
        // The app's password rules (Program.cs): the defaults demand a symbol, which the demo password lacks.
        services.AddIdentityCore<IdentityUser>(o => o.Password.RequireNonAlphanumeric = false)
            .AddEntityFrameworkStores<AppDbContext>();
        if (rejectEmail != null)
            services.AddSingleton<IUserValidator<IdentityUser>>(new RejectEmailValidator(rejectEmail));
        _sp = services.BuildServiceProvider();
        return _sp.GetRequiredService<UserManager<IdentityUser>>();
    }

    private sealed class RejectEmailValidator(string email) : IUserValidator<IdentityUser>
    {
        public Task<IdentityResult> ValidateAsync(UserManager<IdentityUser> manager, IdentityUser user)
            => Task.FromResult(string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)
                ? IdentityResult.Failed(new IdentityError { Code = "Rejected", Description = "rejected for test" })
                : IdentityResult.Success);
    }

    [Test]
    public async Task FirstRun_CreatesFiveUsersSubscribersAndStates()
    {
        var um = Build();
        await DemoSubscriberSeeder.SeedAsync(_db, um);

        Assert.That(await _db.Users.CountAsync(), Is.EqualTo(5));
        Assert.That(await _db.Subscribers.CountAsync(), Is.EqualTo(5));
        Assert.That(await _db.SubscribedStates.CountAsync(), Is.EqualTo(5 + 15 + 20 + 12 + 9));

        var west = await um.FindByEmailAsync(West);
        Assert.That(west, Is.Not.Null);
        Assert.That(await um.CheckPasswordAsync(west!, "Demo1234"), Is.True);
        Assert.That(west!.EmailConfirmed, Is.True);

        var sub = await _db.Subscribers.SingleAsync(s => s.UserId == west.Id);
        Assert.That(sub.FullName, Is.EqualTo("West Coast Demo"));
        Assert.That(sub.StateCode, Is.EqualTo("WA"));
        Assert.That(sub.IsActive, Is.True);
        var codes = await _db.SubscribedStates.Where(s => s.SubscriberId == sub.Id).Select(s => s.StateCode).ToListAsync();
        Assert.That(codes, Is.EquivalentTo(new[] { "WA", "OR", "CA", "AK", "HI" }));
    }

    [Test]
    public async Task SecondRun_IsIdempotent()
    {
        var um = Build();
        await DemoSubscriberSeeder.SeedAsync(_db, um);
        await DemoSubscriberSeeder.SeedAsync(_db, um);

        Assert.That(await _db.Users.CountAsync(), Is.EqualTo(5));
        Assert.That(await _db.Subscribers.CountAsync(), Is.EqualTo(5));
        Assert.That(await _db.SubscribedStates.CountAsync(), Is.EqualTo(61));
    }

    [Test]
    public async Task ExistingSubscriber_OnlyGetsMissingStates_CaseInsensitive()
    {
        var um = Build();
        var user = new IdentityUser { UserName = West, Email = West };
        Assert.That((await um.CreateAsync(user, "Demo1234")).Succeeded, Is.True);
        var sub = new Subscriber { UserId = user.Id, FullName = "Pre-existing", CreatedAt = "x" };
        _db.Subscribers.Add(sub);
        await _db.SaveChangesAsync();
        _db.SubscribedStates.AddRange(
            new SubscribedState { SubscriberId = sub.Id, StateCode = "wa", StateName = "lower" },
            new SubscribedState { SubscriberId = sub.Id, StateCode = "Or", StateName = "mixed" });
        await _db.SaveChangesAsync();

        await DemoSubscriberSeeder.SeedAsync(_db, um);

        var states = await _db.SubscribedStates.Where(s => s.SubscriberId == sub.Id).ToListAsync();
        Assert.That(states, Has.Count.EqualTo(5));
        Assert.That(states.Count(s => string.Equals(s.StateCode, "WA", StringComparison.OrdinalIgnoreCase)), Is.EqualTo(1));
        Assert.That(states.Count(s => string.Equals(s.StateCode, "OR", StringComparison.OrdinalIgnoreCase)), Is.EqualTo(1));
        Assert.That(states.Select(s => s.StateCode).Where(c => c is "CA" or "AK" or "HI"), Has.Count.EqualTo(3));
        Assert.That(await _db.Subscribers.CountAsync(s => s.UserId == user.Id), Is.EqualTo(1));
        Assert.That((await _db.Subscribers.FindAsync(sub.Id))!.FullName, Is.EqualTo("Pre-existing"));
    }

    [Test]
    public async Task FailedCreate_IsSkipped_OthersStillSeeded()
    {
        var um = Build(rejectEmail: East);
        await DemoSubscriberSeeder.SeedAsync(_db, um);

        Assert.That(await um.FindByEmailAsync(East), Is.Null);
        Assert.That(await _db.Users.CountAsync(), Is.EqualTo(4));
        Assert.That(await _db.Subscribers.CountAsync(), Is.EqualTo(4));
        Assert.That(await _db.SubscribedStates.CountAsync(), Is.EqualTo(61 - 15));
    }
}
