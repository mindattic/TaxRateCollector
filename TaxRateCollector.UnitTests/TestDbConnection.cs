using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using MindAttic.Vault.Configuration;
using TaxRateCollector.Infrastructure.Data;

namespace TaxRateCollector.UnitTests;

internal static class TestDbConnection
{
    /// <summary>
    /// The development database's connection string, the way the app resolves it (TRC-T218, TRC-T114):
    /// <c>ConnectionStrings:TaxRateCollector</c> from MindAttic Vault's Databases bucket (mindattic-01), or a
    /// <c>ConnectionStrings__TaxRateCollector</c> / <c>ConnectionStrings__DefaultConnection</c> environment variable.
    /// Where none is configured, reading it skips the test or fixture, like an unreachable server (TRC-T280).
    /// </summary>
    public static string ConnectionString
    {
        get
        {
            var configuration = new ConfigurationBuilder()
                .AddMindAtticVaultFiles()
                .AddInMemoryCollection(EnvironmentOverrides())
                .Build();
            try
            {
                return DatabaseConnection.Resolve(configuration);
            }
            catch (InvalidOperationException ex)
            {
                Assert.Ignore($"Development database not configured: {ex.Message}");
                throw;
            }
        }
    }

    private static IEnumerable<KeyValuePair<string, string?>> EnvironmentOverrides()
    {
        foreach (var name in new[] { DatabaseConnection.Name, DatabaseConnection.LegacyName })
        {
            var value = Environment.GetEnvironmentVariable("ConnectionStrings__" + name);
            if (!string.IsNullOrWhiteSpace(value))
                yield return new($"ConnectionStrings:{name}", value);
        }
    }

    /// <summary>
    /// Opens the shared development database, or skips the fixture when it is not configured here or is
    /// unreachable (the server is offline or this machine cannot reach it) so neither is a test failure.
    /// </summary>
    public static SqlConnection OpenOrIgnore()
    {
        var conn = new SqlConnection(ConnectionString);
        try
        {
            conn.Open();
            return conn;
        }
        catch (SqlException ex)
        {
            conn.Dispose();
            Assert.Ignore($"Development database unavailable: {ex.Message}");
            throw;
        }
    }
}
