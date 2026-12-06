using MindAttic.Legion;
using MindAttic.Vault.Configuration;
using Microsoft.EntityFrameworkCore;
using Serilog;
using TaxRateCollector.Core.Interfaces;
using TaxRateCollector.Core.Options;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Infrastructure.Services;
using TaxRateCollector.Worker;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .CreateLogger();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog();

// Vault's %APPDATA%\MindAttic buckets, including the Databases bucket projected as ConnectionStrings:<Name> (TRC-T218).
builder.Configuration.AddMindAtticVaultFiles();
var connStr = DatabaseConnection.Resolve(builder.Configuration);

builder.Services.AddDbContextFactory<AppDbContext>(opts => opts.UseSqlServer(connStr, sql => sql.EnableRetryOnFailure()));

// LAMP (TRC-T29): same Vault settings and named keys as the site.
MindAttic.Vault.Credentials.KeyImporter.ImportAppScopedFor(AppSettings.AppId);
var settings = new SettingsService(null, builder.Configuration,
    MindAttic.Vault.Configuration.ConfigurationKeySelectorExtensions.CreateKeySelector(builder.Configuration, SettingsService.ClassifyLegionFailure));
settings.Load();
builder.Services.AddSingleton(settings);

builder.Services.AddHttpClient();
builder.Services.AddScoped<IDiscoveryService, DiscoveryService>();
builder.Services.AddTransient<Microsoft.Extensions.Options.IOptions<AnthropicOptions>>(sp =>
    Microsoft.Extensions.Options.Options.Create(sp.GetRequiredService<SettingsService>().Current.ToAnthropicOptions()));
builder.Services.AddLegionClient();
builder.Services.AddScoped<IRateLawExtractor, ClaudeRateLawExtractor>();
builder.Services.AddScoped<IRecursiveRateScraper, RecursiveRateScraper>();

builder.Services.AddHostedService<ScrapeJobWorker>();
builder.Services.AddHostedService<MonthlySchedulerService>();

var host = builder.Build();
await host.RunAsync();
