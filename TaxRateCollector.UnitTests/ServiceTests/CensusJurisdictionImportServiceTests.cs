using Microsoft.EntityFrameworkCore;
using TaxRateCollector.Core.Entities;
using TaxRateCollector.Core.Enums;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Infrastructure.Services;
using TaxRateCollector.UnitTests.Helpers;

namespace TaxRateCollector.UnitTests.ServiceTests;

/// <summary>
/// CensusJurisdictionImportService through ImportAsync: counties under their state, cities parented via the ZCTA
/// place-to-county map or the first county of the state, re-parenting against the crosswalk and ZIP re-linking (TRC-T3).
/// The census cache lives under the test Vault roots (TestVaultRoots), never the real AppData; each test seeds
/// or clears those files so no download happens unless the test is about it.
/// </summary>
[TestFixture]
public class CensusJurisdictionImportServiceTests
{
    private const string Header = "USPS|GEOID|GEOIDFQ|ANSICODE|NAME|ALAND\n";

    private static readonly string[] CacheFiles =
        ["census_counties.txt", "census_places.txt", "census_zcta_county.txt", "census_zcta_place.txt"];

    private sealed class NamedStoreFactory(string name) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => InMemoryDb.Create(name);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    }

    [SetUp]
    public void SetUp() => ClearCache();

    [TearDown]
    public void TearDown() => ClearCache();

    private static void ClearCache()
    {
        foreach (var f in CacheFiles)
        {
            var path = Path.Combine(SettingsService.CacheDirectory, f);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static string Counties() => Header +
        "AL|01001|0500000US01001|0|Autauga County|1\n" +
        "AL|01003|0500000US01003|0|Baldwin County|1\n" +
        "TX|48201|0500000US48201|0|Harris County|1\n" +
        "PR|72001|0500000US72001|0|Adjuntas Municipio|1\n";

    private static string Places() => Header +
        "AL|0100100|1600000US0100100|0|Abbeville|25|A|1\n" +
        "AL|0100124|1600000US0100124|0|Adamsville|25|A|1\n" +
        "TX|4835000|1600000US4835000|0|Houston|25|A|1\n" +
        "TX|4800001|1600000US4800001|0|Smith-Town|25|A|1\n" +
        "PR|7200000|1600000US7200000|0|San Juan|25|A|1\n";

    private const string ZctaCounty =
        "GEOID_ZCTA5_20|GEOID_COUNTY_20|AREALAND_PART\n35004|01001|10\n77001|48201|5\n";

    private const string ZctaPlace =
        "GEOID_ZCTA5_20|GEOID_PLACE_20|AREALAND_PART\n35004|0100100|10\n77001|4835000|5\n";

    private static void Seed(string? zctaPlace = null)
    {
        Directory.CreateDirectory(SettingsService.CacheDirectory);
        void W(string f, string c) => File.WriteAllText(Path.Combine(SettingsService.CacheDirectory, f), c);
        W("census_counties.txt", Counties());
        W("census_places.txt", Places());
        W("census_zcta_county.txt", ZctaCounty);
        W("census_zcta_place.txt", zctaPlace ?? ZctaPlace);
    }

    private static CensusJurisdictionImportService NewService(IDbContextFactory<AppDbContext> factory) =>
        new(factory, new FakeHttpClientFactory(new FakeHttpMessageHandler()), TestLamp.Service());

    /// <summary>States AL and TX, the existing Baldwin county, and a Houston city wrongly parented to the Texas state row.</summary>
    private static async Task<(int AlId, int TxId)> SeedDb(NamedStoreFactory factory)
    {
        await using var db = factory.CreateDbContext();
        var al = new Jurisdiction { JurisdictionType = JurisdictionType.State, JurisdictionName = "Alabama", StateCode = "AL", FipsCode = "01" };
        var tx = new Jurisdiction { JurisdictionType = JurisdictionType.State, JurisdictionName = "Texas", StateCode = "TX", FipsCode = "48" };
        db.Jurisdictions.AddRange(al, tx);
        await db.SaveChangesAsync();
        db.Jurisdictions.Add(new Jurisdiction
        {
            JurisdictionType = JurisdictionType.County, JurisdictionName = "Baldwin County",
            StateCode = "AL", FipsCode = "01003", ParentId = al.Id,
        });
        db.Jurisdictions.Add(new Jurisdiction
        {
            JurisdictionType = JurisdictionType.City, JurisdictionName = "Houston",
            StateCode = "TX", FipsCode = "4835000", ParentId = tx.Id,
        });
        await db.SaveChangesAsync();
        return (al.Id, tx.Id);
    }

    private static async Task<Jurisdiction> Get(NamedStoreFactory factory, string fips, JurisdictionType type)
    {
        await using var db = factory.CreateDbContext();
        return await db.Jurisdictions.SingleAsync(j => j.FipsCode == fips && j.JurisdictionType == type);
    }

    [Test]
    public async Task Counties_AreCreatedUnderTheirState_ExistingFipsAndUnseededStatesAreSkipped()
    {
        Seed();
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var (alId, txId) = await SeedDb(factory);

        var result = await NewService(factory).ImportAsync();

        Assert.That(result.CountiesCreated, Is.EqualTo(2));
        Assert.That(result.CountiesSkipped, Is.EqualTo(2));
        Assert.That((await Get(factory, "01001", JurisdictionType.County)).ParentId, Is.EqualTo(alId));
        Assert.That((await Get(factory, "48201", JurisdictionType.County)).ParentId, Is.EqualTo(txId));
        await using var db = factory.CreateDbContext();
        Assert.That(await db.Jurisdictions.CountAsync(j => j.FipsCode == "01003"), Is.EqualTo(1));
        Assert.That(await db.Jurisdictions.CountAsync(j => j.FipsCode == "72001"), Is.EqualTo(0));
    }

    [Test]
    public async Task Cities_UseTheZctaPlaceCountyMap_ElseAnyCountyOfTheirState_AndTerritoriesWithoutACountyAreSkipped()
    {
        Seed();
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        await SeedDb(factory);

        var result = await NewService(factory).ImportAsync();

        // Abbeville, Adamsville, Smith-Town created; existing Houston and San Juan (no PR county) skipped.
        Assert.That(result.CitiesCreated, Is.EqualTo(3));
        Assert.That(result.CitiesSkipped, Is.EqualTo(2));

        var autauga = await Get(factory, "01001", JurisdictionType.County);
        var harris = await Get(factory, "48201", JurisdictionType.County);
        Assert.That((await Get(factory, "0100100", JurisdictionType.City)).ParentId, Is.EqualTo(autauga.Id), "mapped");

        var adamsville = await Get(factory, "0100124", JurisdictionType.City);
        await using var db = factory.CreateDbContext();
        var parent = await db.Jurisdictions.SingleAsync(j => j.Id == adamsville.ParentId);
        Assert.That(parent.JurisdictionType, Is.EqualTo(JurisdictionType.County));
        Assert.That(parent.StateCode, Is.EqualTo("AL"), "unmapped falls back to a county in the same state");

        Assert.That((await Get(factory, "4800001", JurisdictionType.City)).ParentId, Is.EqualTo(harris.Id), "only TX county");
        Assert.That(await db.Jurisdictions.CountAsync(j => j.FipsCode == "7200000"), Is.EqualTo(0));
    }

    [Test]
    public async Task Reparent_MovesCitiesWhoseParentDisagreesWithTheCrosswalk()
    {
        Seed();
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var (_, txId) = await SeedDb(factory);
        Assert.That((await Get(factory, "4835000", JurisdictionType.City)).ParentId, Is.EqualTo(txId));

        await NewService(factory).ImportAsync();

        var harris = await Get(factory, "48201", JurisdictionType.County);
        Assert.That((await Get(factory, "4835000", JurisdictionType.City)).ParentId, Is.EqualTo(harris.Id));
    }

    [Test]
    public async Task Reparent_WithAnEmptyCrosswalk_LeavesExistingParentsAlone()
    {
        Seed(zctaPlace: "GEOID_ZCTA5_20|GEOID_PLACE_20|AREALAND_PART\n");
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var (_, txId) = await SeedDb(factory);

        await NewService(factory).ImportAsync();

        Assert.That((await Get(factory, "4835000", JurisdictionType.City)).ParentId, Is.EqualTo(txId));
        // With no map every new city takes a county of its own state.
        var abbeville = await Get(factory, "0100100", JurisdictionType.City);
        await using var db = factory.CreateDbContext();
        var parent = await db.Jurisdictions.SingleAsync(j => j.Id == abbeville.ParentId);
        Assert.That(parent.StateCode, Is.EqualTo("AL"));
    }

    [Test]
    public async Task RelinkZips_FillsOnlyNullLinks_ByFipsAndPunctuationInsensitiveCityName_AndCountsChangedZips()
    {
        Seed();
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        await SeedDb(factory);
        await using (var db = factory.CreateDbContext())
        {
            db.ZipCodes.AddRange(
                new ZipCodeRecord { ZipCode = "35004", StateCode = "AL", CountyFips = "01001", PrimaryCity = "Abbeville" },
                new ZipCodeRecord { ZipCode = "35005", StateCode = "AL", CountyFips = "01001", PrimaryCity = "ADAMSVILLE", CountyJurisdictionId = 777 },
                new ZipCodeRecord { ZipCode = "77001", StateCode = "TX", CountyFips = "99999", PrimaryCity = "Smithtown" },
                new ZipCodeRecord { ZipCode = "77002", StateCode = "TX", CountyFips = "48201", PrimaryCity = "Houston", CountyJurisdictionId = 777, CityJurisdictionId = 778 },
                new ZipCodeRecord { ZipCode = "77003", StateCode = "TX", CountyFips = "99999", PrimaryCity = "Nowhere" });
            await db.SaveChangesAsync();
        }

        var result = await NewService(factory).ImportAsync();

        Assert.That(result.ZipsRelinked, Is.EqualTo(3));
        await using var check = factory.CreateDbContext();
        var zips = await check.ZipCodes.ToDictionaryAsync(z => z.ZipCode);
        var autauga = await Get(factory, "01001", JurisdictionType.County);

        Assert.That(zips["35004"].CountyJurisdictionId, Is.EqualTo(autauga.Id));
        Assert.That(zips["35004"].CityJurisdictionId, Is.EqualTo((await Get(factory, "0100100", JurisdictionType.City)).Id));
        Assert.That(zips["35005"].CountyJurisdictionId, Is.EqualTo(777), "existing county link kept");
        Assert.That(zips["35005"].CityJurisdictionId, Is.EqualTo((await Get(factory, "0100124", JurisdictionType.City)).Id), "case-insensitive");
        Assert.That(zips["77001"].CountyJurisdictionId, Is.Null, "no county with that FIPS");
        Assert.That(zips["77001"].CityJurisdictionId, Is.EqualTo((await Get(factory, "4800001", JurisdictionType.City)).Id), "Smith-Town matches Smithtown");
        Assert.That(zips["77002"].CountyJurisdictionId, Is.EqualTo(777));
        Assert.That(zips["77002"].CityJurisdictionId, Is.EqualTo(778), "existing city link kept");
        Assert.That(zips["77003"].CountyJurisdictionId, Is.Null);
        Assert.That(zips["77003"].CityJurisdictionId, Is.Null);
    }

    [Test]
    public async Task MissingCacheFiles_AreDownloadedThroughTheHttpFactory()
    {
        var http = new FakeHttpMessageHandler();
        http.Register("https://fake.test/counties.txt", Counties(), "text/plain");
        http.Register("https://fake.test/places.txt", Places(), "text/plain");
        http.Register("https://fake.test/zcta-county.txt", ZctaCounty, "text/plain");
        http.Register("https://fake.test/zcta-place.txt", ZctaPlace, "text/plain");
        var settings = TestLamp.Service(change: s =>
        {
            s.CensusCountyGazUrl = "https://fake.test/counties.txt";
            s.CensusPlaceGazUrl = "https://fake.test/places.txt";
            s.CensusZctaCountyUrl = "https://fake.test/zcta-county.txt";
            s.CensusZctaPlaceUrl = "https://fake.test/zcta-place.txt";
        });
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        await SeedDb(factory);

        var result = await new CensusJurisdictionImportService(factory, new FakeHttpClientFactory(http), settings).ImportAsync();

        Assert.That(result.CountiesCreated, Is.EqualTo(2));
        Assert.That(result.CitiesCreated, Is.EqualTo(3));
        Assert.That(File.Exists(Path.Combine(SettingsService.CacheDirectory, "census_counties.txt")), Is.True);
    }
}
