using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TaxRateCollector.Core.Entities;
using TaxRateCollector.Core.Enums;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Infrastructure.Services;
using TaxRateCollector.UnitTests.Helpers;

namespace TaxRateCollector.UnitTests.ServiceTests;

/// <summary>
/// ZipImportService: skipped ZIPs, state codes from the county FIPS (territories too), idempotent re-runs,
/// jurisdiction linking, USPS city override / fallback and the USPS-validated flags (TRC-T4).
/// The crosswalk cache files live in the static Vault cache folder, so the fixture runs alone and clears them.
/// </summary>
[TestFixture, NonParallelizable]
public class ZipImportServiceTests
{
    private const string CountyHeader = "GEOID_ZCTA5_20|GEOID_COUNTY_20|NAMELSAD_COUNTY_20|AREALAND_PART";
    private const string PlaceHeader = "GEOID_ZCTA5_20|NAMELSAD_PLACE_20|AREALAND_PART";

    private sealed class NamedStoreFactory(string name) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => InMemoryDb.Create(name);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    }

    /// <summary>Answers USPS CityStateLookup calls from a zip→city table; an Error element for zips in <c>errors</c>, a 500 for a batch holding a zip in <c>failing</c>.</summary>
    private sealed class UspsHandler(Dictionary<string, string> cities, ISet<string>? errors = null, ISet<string>? failing = null)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var xml = Uri.UnescapeDataString(request.RequestUri!.Query);
            var zips = Regex.Matches(xml, @"<Zip5>(\d{5})</Zip5>").Select(m => m.Groups[1].Value).ToList();
            if (failing != null && zips.Any(failing.Contains))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            var body = "<CityStateLookupResponse>" + string.Concat(zips.Select((z, i) =>
                errors != null && errors.Contains(z)
                    ? $"<ZipCode ID=\"{i}\"><Error><Description>Invalid Zip Code.</Description></Error></ZipCode>"
                    : cities.TryGetValue(z, out var c)
                        ? $"<ZipCode ID=\"{i}\"><Zip5>{z}</Zip5><City>{c}</City><State>XX</State></ZipCode>"
                        : $"<ZipCode ID=\"{i}\"><Error><Description>Not found.</Description></Error></ZipCode>"))
                + "</CityStateLookupResponse>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [SetUp]
    public void SetUp() => ClearCache();

    [TearDown]
    public void TearDown() => ClearCache();

    private static void ClearCache()
    {
        foreach (var f in new[] { "census_zcta_county.txt", "census_zcta_place.txt" })
        {
            var path = Path.Combine(SettingsService.CacheDirectory, f);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>Writes the two crosswalk caches so the importer never downloads. Rows: (zip, countyFips, countyName).</summary>
    private static void Crosswalks(
        (string Zip, string CountyFips, string CountyName)[] counties, (string Zip, string Place)[] places)
    {
        Directory.CreateDirectory(SettingsService.CacheDirectory);
        File.WriteAllText(Path.Combine(SettingsService.CacheDirectory, "census_zcta_county.txt"),
            CountyHeader + "\n" + string.Join("\n", counties.Select(c => $"{c.Zip}|{c.CountyFips}|{c.CountyName}|100")));
        File.WriteAllText(Path.Combine(SettingsService.CacheDirectory, "census_zcta_place.txt"),
            PlaceHeader + "\n" + string.Join("\n", places.Select(p => $"{p.Zip}|{p.Place}|100")));
    }

    private static ZipImportService NewService(NamedStoreFactory factory, string? uspsKey = null, HttpMessageHandler? http = null) =>
        new(factory, new FakeHttpClientFactory(http ?? new FakeHttpMessageHandler()), TestLamp.Service(uspsKey: uspsKey));

    private static async Task Seed(NamedStoreFactory factory, params Jurisdiction[] rows)
    {
        await using var db = factory.CreateDbContext();
        db.Jurisdictions.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static Jurisdiction J(JurisdictionType type, string name, string fips, string state) =>
        new() { JurisdictionType = type, JurisdictionName = name, FipsCode = fips, StateCode = state };

    private static async Task<Dictionary<string, ZipCodeRecord>> Zips(NamedStoreFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.ZipCodes.ToDictionaryAsync(z => z.ZipCode);
    }

    [Test]
    public async Task Import_ZipAbsentFromCountyCrosswalk_IsSkippedAndCounted()
    {
        Crosswalks([("94110", "06075", "San Francisco County")], [("94110", "San Francisco city"), ("99999", "Nowhere CDP")]);
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());

        var result = await NewService(factory).ImportAsync();

        var zips = await Zips(factory);
        Assert.That(result.Total, Is.EqualTo(2));
        Assert.That(result.Imported, Is.EqualTo(1));
        Assert.That(result.Skipped, Is.EqualTo(1));
        Assert.That(result.Errors, Is.EqualTo(0));
        Assert.That(zips.Keys, Is.EquivalentTo(new[] { "94110" }));
    }

    [Test]
    public async Task Import_StateCodeComesFromFirstTwoCountyFipsDigits_IncludingTerritories()
    {
        Crosswalks(
            [("90001", "06037", "Los Angeles County"), ("00601", "72001", "Adjuntas Municipio"),
             ("96910", "66010", "Guam"), ("00820", "78010", "St. Croix"), ("12345", "99001", "Unknown")],
            []);
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());

        await NewService(factory).ImportAsync();

        var zips = await Zips(factory);
        Assert.That(zips["90001"].StateCode, Is.EqualTo("CA"));
        Assert.That(zips["90001"].StateFips, Is.EqualTo("06"));
        Assert.That(zips["00601"].StateCode, Is.EqualTo("PR"));
        Assert.That(zips["96910"].StateCode, Is.EqualTo("GU"));
        Assert.That(zips["00820"].StateCode, Is.EqualTo("VI"));
        Assert.That(zips["12345"].StateCode, Is.EqualTo(""), "an unmapped state FIPS gives a blank code");
        Assert.That(zips["90001"].CountyFips, Is.EqualTo("06037"));
        Assert.That(zips["90001"].CountyName, Is.EqualTo("Los Angeles County"));
        Assert.That(zips["90001"].Source, Is.EqualTo("Census"));
    }

    [Test]
    public async Task Import_RunTwice_DoesNotReAddImportedZips()
    {
        Crosswalks([("90001", "06037", "Los Angeles County"), ("90002", "06037", "Los Angeles County")],
            [("90001", "Los Angeles city"), ("90002", "Los Angeles city")]);
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var svc = NewService(factory);

        var first = await svc.ImportAsync();
        var second = await svc.ImportAsync();

        Assert.That(first.Imported, Is.EqualTo(2));
        Assert.That(second.Total, Is.EqualTo(0));
        Assert.That(second.Imported, Is.EqualTo(0));
        Assert.That(await svc.GetImportedCountAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task Import_LinksStateCountyAndCityJurisdictions_ByFipsAndNormalizedCityName()
    {
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var state = J(JurisdictionType.State, "Missouri", "29", "MO");
        var county = J(JurisdictionType.County, "St. Louis County", "29189", "MO");
        var city = J(JurisdictionType.City, "St. Louis", "2965000", "MO");
        var sameNameOtherState = J(JurisdictionType.City, "St. Louis", "2600001", "MI");
        await Seed(factory, state, county, city, sameNameOtherState);
        // "ST LOUIS CDP" loses its suffix, then punctuation/case are ignored: matches "St. Louis" in MO only.
        Crosswalks([("63101", "29189", "St. Louis County"), ("63999", "29189", "St. Louis County")],
            [("63101", "ST LOUIS CDP"), ("63999", "Unlisted Town")]);

        await NewService(factory).ImportAsync();

        var zips = await Zips(factory);
        Assert.That(zips["63101"].StateJurisdictionId, Is.EqualTo(state.Id));
        Assert.That(zips["63101"].CountyJurisdictionId, Is.EqualTo(county.Id));
        Assert.That(zips["63101"].CityJurisdictionId, Is.EqualTo(city.Id));
        Assert.That(zips["63101"].PrimaryCity, Is.EqualTo("ST LOUIS"));
        Assert.That(zips["63999"].StateJurisdictionId, Is.EqualTo(state.Id));
        Assert.That(zips["63999"].CityJurisdictionId, Is.Null, "no city jurisdiction matches the name");
    }

    [Test]
    public async Task Import_UspsCityOverridesCensusPlace_ErrorsAndFailedBatchesFallBackToCensus()
    {
        // Seven ZIPs sort into two USPS batches of five: 10001-10005 (one fails) and 10006-10007.
        var zipNames = Enumerable.Range(1, 7).Select(i => $"1000{i}").ToArray();
        Crosswalks(zipNames.Select(z => (z, "36061", "New York County")).ToArray(),
            zipNames.Select(z => (z, "Census" + z)).ToArray());
        var usps = new UspsHandler(
            zipNames.ToDictionary(z => z, z => "Usps" + z),
            errors: new HashSet<string> { "10007" },
            failing: new HashSet<string> { "10003" });
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());

        await NewService(factory, uspsKey: "usps-key", http: usps).ImportAsync();

        var zips = await Zips(factory);
        Assert.That(zips["10006"].PrimaryCity, Is.EqualTo("Usps10006"));
        Assert.That(zips["10006"].Source, Is.EqualTo("USPS+Census"));
        Assert.That(zips["10007"].PrimaryCity, Is.EqualTo("Census10007"), "an Error element falls back to Census");
        Assert.That(zips["10007"].Source, Is.EqualTo("Census"));
        foreach (var z in new[] { "10001", "10002", "10003", "10004", "10005" })
        {
            Assert.That(zips[z].PrimaryCity, Is.EqualTo("Census" + z), "a failed batch falls back to Census");
            Assert.That(zips[z].Source, Is.EqualTo("Census"));
        }
    }

    [Test]
    public async Task Import_WithoutUspsKey_NeverCallsUsps_AndUsesCensusPlace()
    {
        Crosswalks([("10001", "36061", "New York County")], [("10001", "New York city")]);
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var usps = new UspsHandler(new() { ["10001"] = "Manhattan" });

        await NewService(factory, uspsKey: null, http: usps).ImportAsync();

        var zip = (await Zips(factory))["10001"];
        Assert.That(zip.PrimaryCity, Is.EqualTo("New York"));
        Assert.That(zip.Source, Is.EqualTo("Census"));
    }

    [Test]
    public async Task Import_CityJurisdictionsConfirmedByUsps_GetValidatedAndTimestamped()
    {
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var confirmed = J(JurisdictionType.City, "Shelbyville", "1", "IL");
        var censusOnly = J(JurisdictionType.City, "Springfield", "2", "IL");
        var untouched = J(JurisdictionType.City, "Capital City", "3", "IL");
        await Seed(factory, confirmed, censusOnly, untouched);
        // 62701: USPS says Shelbyville (overrides Census Springfield). 62702: USPS has no answer, Census Springfield links.
        Crosswalks([("62701", "17167", "Sangamon County"), ("62702", "17167", "Sangamon County")],
            [("62701", "Springfield city"), ("62702", "Springfield city")]);
        var usps = new UspsHandler(new() { ["62701"] = "Shelbyville" });
        var before = DateTime.UtcNow.AddSeconds(-1);

        await NewService(factory, uspsKey: "usps-key", http: usps).ImportAsync();

        await using var db = factory.CreateDbContext();
        var rows = await db.Jurisdictions.ToDictionaryAsync(j => j.JurisdictionName);
        Assert.That(rows["Shelbyville"].UspsValidated, Is.True);
        Assert.That(rows["Shelbyville"].UspsValidatedAt, Is.GreaterThan(before));
        Assert.That(rows["Springfield"].UspsValidated, Is.False, "Census-only link is not USPS-confirmed");
        Assert.That(rows["Springfield"].UspsValidatedAt, Is.Null);
        Assert.That(rows["Capital City"].UspsValidated, Is.False);
    }

    [Test]
    public async Task Import_ResultCountsMatchTheRowsWritten_AndClearCacheForcesRead()
    {
        Crosswalks([("90001", "06037", "Los Angeles County"), ("90002", "06037", "Los Angeles County")],
            [("90001", "Los Angeles city"), ("90002", "Los Angeles city"), ("11111", "Ghost CDP"), ("22222", "Phantom CDP")]);
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var svc = NewService(factory);
        var reports = new List<TaxRateCollector.Core.Interfaces.ZipImportProgress>();

        var result = await svc.ImportAsync(new Progress<TaxRateCollector.Core.Interfaces.ZipImportProgress>(reports.Add));

        Assert.That(result.Total, Is.EqualTo(4));
        Assert.That(result.Imported, Is.EqualTo(2));
        Assert.That(result.Skipped, Is.EqualTo(2));
        Assert.That(result.Errors, Is.EqualTo(0));
        Assert.That(result.Imported + result.Skipped + result.Errors, Is.EqualTo(result.Total));
        Assert.That(await svc.GetImportedCountAsync(), Is.EqualTo(result.Imported));

        svc.ClearCache();
        Assert.That(File.Exists(Path.Combine(SettingsService.CacheDirectory, "census_zcta_county.txt")), Is.False);
        Assert.That(File.Exists(Path.Combine(SettingsService.CacheDirectory, "census_zcta_place.txt")), Is.False);
    }
}
