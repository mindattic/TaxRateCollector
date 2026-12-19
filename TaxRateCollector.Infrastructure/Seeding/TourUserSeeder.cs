using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TaxRateCollector.Core.Entities;
using TaxRateCollector.Infrastructure.Data;

namespace TaxRateCollector.Infrastructure.Seeding;

/// <summary>
/// Development only (TRC-T335): makes sure the Auto.GamePlay TourGroup's throwaway account exists, so the tour can
/// sign in. The account comes from the "TaxRateCollector" entry of %APPDATA%\MindAttic\TourGroup\logins.json
/// (<c>{ "TaxRateCollector": { "user": "...", "password": "..." } }</c>); no credential lives in the repo.
/// </summary>
public static class TourUserSeeder
{
    public const string EntryName = "TaxRateCollector";

    public static string LoginsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MindAttic", "TourGroup", "logins.json");

    private static readonly (string Code, string Name)[] States =
        [("WA", "Washington"), ("OR", "Oregon"), ("TX", "Texas")];

    public static async Task SeedAsync(AppDbContext db, UserManager<IdentityUser> userManager)
    {
        var account = ReadAccount(LoginsPath);
        if (account is null) return;
        var (email, password) = account.Value;

        var user = await userManager.FindByEmailAsync(email);
        if (user == null)
        {
            user = new IdentityUser { UserName = email, Email = email, EmailConfirmed = true };
            var result = await userManager.CreateAsync(user, password);
            if (!result.Succeeded)
            {
                Console.WriteLine($"[seed] Failed to create tour user {email}: {string.Join(", ", result.Errors.Select(e => e.Description))}");
                return;
            }
            Console.WriteLine($"[seed] Created tour user: {email}");
        }
        else if (!await userManager.CheckPasswordAsync(user, password))
        {
            await userManager.RemovePasswordAsync(user);
            await userManager.AddPasswordAsync(user, password);
            Console.WriteLine($"[seed] Reset tour user password: {email}");
        }

        if (await userManager.IsLockedOutAsync(user))
            await userManager.SetLockoutEndDateAsync(user, null);
        await userManager.ResetAccessFailedCountAsync(user);

        var subscriber = await db.Subscribers.FirstOrDefaultAsync(s => s.UserId == user.Id);
        if (subscriber != null) return;

        subscriber = new Subscriber
        {
            UserId = user.Id,
            FullName = "Tour Demo",
            AddressLine1 = "123 Demo Street",
            City = "Demo City",
            StateCode = States[0].Code,
            ZipCode = "00000",
            IsActive = true,
            CreatedAt = DateTime.UtcNow.ToString("o")
        };
        db.Subscribers.Add(subscriber);
        await db.SaveChangesAsync();

        foreach (var (code, name) in States)
        {
            db.SubscribedStates.Add(new SubscribedState
            {
                SubscriberId = subscriber.Id,
                StateCode = code,
                StateName = name,
                IsActive = true,
                StartDate = DateTime.UtcNow.ToString("o")
            });
        }
        await db.SaveChangesAsync();
    }

    private static (string Email, string Password)? ReadAccount(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(entry.Name, EntryName, StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.Value.ValueKind != JsonValueKind.Object) return null;
                var user = entry.Value.TryGetProperty("user", out var u) ? u.GetString() : null;
                var password = entry.Value.TryGetProperty("password", out var p) ? p.GetString() : null;
                if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password)) return null;
                return (user, password);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            Console.WriteLine($"[seed] Could not read tour account from {path}: {ex.Message}");
        }
        return null;
    }
}
