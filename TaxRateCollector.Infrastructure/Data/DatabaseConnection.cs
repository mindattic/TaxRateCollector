using Microsoft.Extensions.Configuration;

namespace TaxRateCollector.Infrastructure.Data;

/// <summary>
/// Where TaxRateCollector's database connection string comes from (TRC-T218, part of M.ORCH-T3203).
/// <c>ConnectionStrings:TaxRateCollector</c> first: MindAttic Vault projects this node's Databases bucket entry of
/// that name (mindattic-01, login app_taxratecollector) through <c>AddMindAtticVaultFiles()</c>. The name is the app's
/// own so it can't collide with other apps' entries in that projection. <c>ConnectionStrings:DefaultConnection</c> is
/// still read as an explicit override (an environment variable or a hosting app setting). No code or appsettings
/// default points at a local SQL Server or LocalDB any more.
/// </summary>
public static class DatabaseConnection
{
    /// <summary>The Vault Databases entry and connection string name.</summary>
    public const string Name = "TaxRateCollector";

    /// <summary>The older name, honoured as an explicit override.</summary>
    public const string LegacyName = "DefaultConnection";

    /// <summary>The connection string to open, or throws naming both places it looked.</summary>
    public static string Resolve(IConfiguration configuration)
    {
        var value = configuration.GetConnectionString(Name);
        if (string.IsNullOrWhiteSpace(value)) value = configuration.GetConnectionString(LegacyName);
        if (!string.IsNullOrWhiteSpace(value)) return value;
        throw new InvalidOperationException(
            $"No database connection string: add a '{Name}' entry to MindAttic Vault's Databases bucket " +
            $"(%APPDATA%\\MindAttic\\Databases\\providers.json) or set ConnectionStrings:{Name}.");
    }
}
