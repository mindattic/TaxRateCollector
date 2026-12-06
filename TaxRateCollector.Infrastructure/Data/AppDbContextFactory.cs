using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using MindAttic.Vault.Configuration;

namespace TaxRateCollector.Infrastructure.Data;

/// <summary>
/// Design-time factory for <c>dotnet ef</c>. Opens the same database the app does (TRC-T218):
/// <c>ConnectionStrings:TaxRateCollector</c> from MindAttic Vault's Databases bucket (mindattic-01), or an
/// explicit <c>ConnectionStrings__TaxRateCollector</c> / <c>ConnectionStrings__DefaultConnection</c> environment
/// variable, which wins over Vault. See <see cref="DatabaseConnection"/>.
/// </summary>
public class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddMindAtticVaultFiles()
            .AddInMemoryCollection(EnvironmentOverrides())
            .Build();
        var connStr = DatabaseConnection.Resolve(configuration);

        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connStr, sql => sql.EnableRetryOnFailure())
            .Options;
        return new AppDbContext(opts);
    }

    /// <summary>The ConnectionStrings__&lt;Name&gt; environment variables that are set, as configuration keys.</summary>
    private static IEnumerable<KeyValuePair<string, string?>> EnvironmentOverrides()
    {
        foreach (var name in new[] { DatabaseConnection.Name, DatabaseConnection.LegacyName })
        {
            var value = Environment.GetEnvironmentVariable("ConnectionStrings__" + name);
            if (!string.IsNullOrWhiteSpace(value))
                yield return new($"ConnectionStrings:{name}", value);
        }
    }
}
