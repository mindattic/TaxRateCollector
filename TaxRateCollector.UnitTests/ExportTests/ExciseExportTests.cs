using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using TaxRateCollector.Core.Entities;
using TaxRateCollector.Core.Enums;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Infrastructure.Services;

namespace TaxRateCollector.UnitTests.ExportTests;

/// <summary>
/// The excise section of the Jurisdictions page exports (TRC-T116): which current excise rows
/// ExciseExport.LoadAsync returns under the guest / subscriber / admin state limits, and how the
/// CSV, XLSX, SQL and HTML sections write them.
/// </summary>
[TestFixture]
public class ExciseExportTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);
    private static readonly HashSet<string> NoStates = new(StringComparer.OrdinalIgnoreCase);

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static async Task<int> AddRunAsync(AppDbContext db)
    {
        var run = new ScrapeRun { StartedAt = DateTime.UtcNow.ToString("o"), Status = ScrapeStatus.Manual };
        db.ScrapeRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private static async Task<Jurisdiction> AddJurisdictionAsync(AppDbContext db, string stateCode, string name,
        JurisdictionType type = JurisdictionType.State, bool isActive = true)
    {
        var j = new Jurisdiction
        {
            JurisdictionType = type,
            JurisdictionName = name,
            StateCode = stateCode,
            FipsCode = Guid.NewGuid().ToString("N")[..5],
            IsActive = isActive,
        };
        db.Jurisdictions.Add(j);
        await db.SaveChangesAsync();
        return j;
    }

    private static async Task<TaxRate> AddRateAsync(AppDbContext db, int jurisdictionId, int runId,
        ProductCategory? category, decimal rate = 0.2310m, RateBasis basis = RateBasis.FlatPerUnit,
        string unit = "per pack", string name = "Cigarette Excise", bool isCurrent = true, bool autoApprove = true,
        DateOnly? effective = null, DateOnly? expires = null)
    {
        var r = new TaxRate
        {
            JurisdictionId = jurisdictionId,
            ScrapeRunId = runId,
            Name = name,
            Rate = rate,
            RateBasis = basis,
            Unit = unit,
            ProductCategory = category,
            IsCurrent = isCurrent,
            AutoApprove = autoApprove,
            EffectiveDate = effective ?? new DateOnly(2025, 1, 1),
            ExpirationDate = expires,
            ScrapedAt = DateTime.UtcNow.ToString("o"),
        };
        db.TaxRates.Add(r);
        await db.SaveChangesAsync();
        return r;
    }

    private static async Task AddDocAsync(AppDbContext db, int rateId, string url = "", string original = "",
        bool isActive = true)
    {
        db.SourceDocuments.Add(new SourceDocument
        {
            TaxRateId = rateId,
            SourceType = SourceType.Pdf,
            SourceUrl = url,
            OriginalFileName = original,
            FileName = $"{Guid.NewGuid():N}.pdf",
            FetchedAt = DateTime.UtcNow.ToString("o"),
            ContentHash = Guid.NewGuid().ToString("N"),
            IsActive = isActive,
        });
        await db.SaveChangesAsync();
    }

    private static ExciseExportRow Row(string name = "Cigarette Excise", decimal rate = 0.2310m,
        RateBasis basis = RateBasis.FlatPerUnit, string unit = "per pack", int evidenceCount = 1,
        string evidence = "https://tax.example.gov/cig.pdf", string jurisdiction = "Illinois") =>
        new("State", "IL", jurisdiction, "17", ProductCategory.Cigarettes, name, rate, basis, unit,
            "2025-01-01", evidenceCount, evidence);

    // ── LoadAsync: which rows ─────────────────────────────────────────────────

    [Test]
    public async Task Load_Admin_ReturnsCurrentExciseRowWithEvidence()
    {
        await using var db = CreateDb();
        var run = await AddRunAsync(db);
        var il = await AddJurisdictionAsync(db, "IL", "Illinois");
        var rate = await AddRateAsync(db, il.Id, run, ProductCategory.Cigarettes);
        await AddDocAsync(db, rate.Id, url: "https://tax.example.gov/cig.pdf");
        await AddDocAsync(db, rate.Id, original: "notice.pdf");
        await AddDocAsync(db, rate.Id, url: "https://inactive.example.gov", isActive: false);

        var rows = await ExciseExport.LoadAsync(db, Today, isAdmin: true, NoStates);

        Assert.That(rows, Has.Count.EqualTo(1));
        var r = rows[0];
        Assert.Multiple(() =>
        {
            Assert.That(r.StateCode, Is.EqualTo("IL"));
            Assert.That(r.JurisdictionName, Is.EqualTo("Illinois"));
            Assert.That(r.Tier, Is.EqualTo("State"));
            Assert.That(r.ProductCategory, Is.EqualTo(ProductCategory.Cigarettes));
            Assert.That(r.Rate, Is.EqualTo(0.2310m));
            Assert.That(r.Basis, Is.EqualTo(RateBasis.FlatPerUnit));
            Assert.That(r.EffectiveDate, Is.EqualTo("2025-01-01"));
            Assert.That(r.EvidenceCount, Is.EqualTo(2));
            Assert.That(r.Evidence, Does.Contain("https://tax.example.gov/cig.pdf"));
            Assert.That(r.Evidence, Does.Contain("notice.pdf"));
            Assert.That(r.Evidence, Does.Not.Contain("inactive"));
        });
    }

    [Test]
    public async Task Load_SalesTaxRow_IsNotAnExciseRow()
    {
        await using var db = CreateDb();
        var run = await AddRunAsync(db);
        var il = await AddJurisdictionAsync(db, "IL", "Illinois");
        await AddRateAsync(db, il.Id, run, category: null, rate: 0.0625m, basis: RateBasis.Percentage, unit: "");

        Assert.That(await ExciseExport.LoadAsync(db, Today, true, NoStates), Is.Empty);
    }

    [Test]
    public async Task Load_SkipsRetiredPendingExpiredFutureAndInactiveJurisdiction()
    {
        await using var db = CreateDb();
        var run = await AddRunAsync(db);
        var il = await AddJurisdictionAsync(db, "IL", "Illinois");
        var gone = await AddJurisdictionAsync(db, "IL", "Old County", JurisdictionType.County, isActive: false);
        await AddRateAsync(db, il.Id, run, ProductCategory.Beer, name: "Retired", isCurrent: false);
        await AddRateAsync(db, il.Id, run, ProductCategory.Beer, name: "Pending", autoApprove: false);
        await AddRateAsync(db, il.Id, run, ProductCategory.Beer, name: "Expired", expires: Today);
        await AddRateAsync(db, il.Id, run, ProductCategory.Beer, name: "Future", effective: Today.AddDays(1));
        await AddRateAsync(db, gone.Id, run, ProductCategory.Beer, name: "Inactive jurisdiction");
        await AddRateAsync(db, il.Id, run, ProductCategory.Beer, name: "Live");

        var rows = await ExciseExport.LoadAsync(db, Today, true, NoStates);

        Assert.That(rows.Select(r => r.Name), Is.EqualTo(new[] { "Live" }));
    }

    [Test]
    public async Task Load_CountryTier_Excluded_LikeTheSalesTaxRows()
    {
        await using var db = CreateDb();
        var run = await AddRunAsync(db);
        var us = await AddJurisdictionAsync(db, "US", "United States", JurisdictionType.Country);
        await AddRateAsync(db, us.Id, run, ProductCategory.Cigarettes, name: "Federal");

        Assert.That(await ExciseExport.LoadAsync(db, Today, true, NoStates), Is.Empty);
    }

    [Test]
    public async Task Load_Subscriber_GetsOnlySubscribedStates()
    {
        await using var db = CreateDb();
        var run = await AddRunAsync(db);
        var il = await AddJurisdictionAsync(db, "IL", "Illinois");
        var cook = await AddJurisdictionAsync(db, "IL", "Cook", JurisdictionType.County);
        var tx = await AddJurisdictionAsync(db, "TX", "Texas");
        await AddRateAsync(db, il.Id, run, ProductCategory.Cigarettes, name: "IL cig");
        await AddRateAsync(db, cook.Id, run, ProductCategory.Cigarettes, name: "Cook cig");
        await AddRateAsync(db, tx.Id, run, ProductCategory.Cigarettes, name: "TX cig");

        var subscribed = new HashSet<string>(["il"], StringComparer.OrdinalIgnoreCase);
        var rows = await ExciseExport.LoadAsync(db, Today, isAdmin: false, subscribed);

        Assert.That(rows.Select(r => r.Name), Is.EqualTo(new[] { "IL cig", "Cook cig" }),
            "State tier sorts before County; Texas is not subscribed.");
    }

    [Test]
    public async Task Load_Guest_GetsNothing()
    {
        await using var db = CreateDb();
        var run = await AddRunAsync(db);
        var il = await AddJurisdictionAsync(db, "IL", "Illinois");
        await AddRateAsync(db, il.Id, run, ProductCategory.Cigarettes);

        Assert.That(await ExciseExport.LoadAsync(db, Today, isAdmin: false, NoStates), Is.Empty);
    }

    [Test]
    public async Task Load_Admin_GetsEveryState_SortedByState()
    {
        await using var db = CreateDb();
        var run = await AddRunAsync(db);
        var tx = await AddJurisdictionAsync(db, "TX", "Texas");
        var il = await AddJurisdictionAsync(db, "IL", "Illinois");
        await AddRateAsync(db, tx.Id, run, ProductCategory.Wine, name: "TX wine");
        await AddRateAsync(db, il.Id, run, ProductCategory.Wine, name: "IL wine");

        var rows = await ExciseExport.LoadAsync(db, Today, true, NoStates);

        Assert.That(rows.Select(r => r.StateCode), Is.EqualTo(new[] { "IL", "TX" }));
    }

    // ── Rate formatting ───────────────────────────────────────────────────────

    [Test]
    public void Rate_FlatBasis_IsDollarsWithUnit()
    {
        var r = Row();
        Assert.Multiple(() =>
        {
            Assert.That(ExciseExport.RateText(r), Is.EqualTo("0.2310"));
            Assert.That(ExciseExport.UnitText(r), Is.EqualTo("per pack"));
            Assert.That(ExciseExport.RateDisplay(r), Is.EqualTo("$0.2310 per pack"));
        });
    }

    [Test]
    public void Rate_PercentageBasis_IsPercent()
    {
        var r = Row(rate: 0.065m, basis: RateBasis.Percentage, unit: "");
        Assert.Multiple(() =>
        {
            Assert.That(ExciseExport.RateValue(r), Is.EqualTo(6.5m));
            Assert.That(ExciseExport.RateText(r), Is.EqualTo("6.500"));
            Assert.That(ExciseExport.UnitText(r), Is.EqualTo("%"));
            Assert.That(ExciseExport.RateDisplay(r), Is.EqualTo("6.500%"));
        });
    }

    [Test]
    public void Rate_PercentageOfWholesale_SaysWholesale()
    {
        var r = Row(rate: 0.75m, basis: RateBasis.PercentageOfWholesale, unit: "");
        Assert.That(ExciseExport.RateDisplay(r), Is.EqualTo("75.000% of wholesale"));
        Assert.That(ExciseExport.UnitText(r), Is.EqualTo("% of wholesale"));
    }

    // ── CSV ───────────────────────────────────────────────────────────────────

    [Test]
    public void Csv_NoRows_EmptySection()
    {
        Assert.That(ExciseExport.CsvSection([]), Is.Empty);
    }

    [Test]
    public void Csv_Section_HasTitleHeaderAndRow()
    {
        var lines = ExciseExport.CsvSection([Row()]).Split(Environment.NewLine);
        Assert.Multiple(() =>
        {
            Assert.That(lines[0], Is.Empty, "a blank line separates it from the sales tax rows");
            Assert.That(lines[1], Is.EqualTo("Excise Tax Rates"));
            Assert.That(lines[2], Is.EqualTo(string.Join(",", ExciseExport.Headers)));
            Assert.That(lines[3], Is.EqualTo(
                "State,IL,Illinois,17,Cigarettes,Cigarette Excise,0.2310,FlatPerUnit,per pack,2025-01-01,1,https://tax.example.gov/cig.pdf"));
        });
    }

    [Test]
    public void Csv_CommaAndQuoteInName_AreQuoted()
    {
        var line = ExciseExport.CsvLine(Row(name: "Beer, \"draft\"", jurisdiction: "St. Louis, City"));
        Assert.That(line, Does.Contain("\"Beer, \"\"draft\"\"\""));
        Assert.That(line, Does.Contain("\"St. Louis, City\""));
    }

    // ── SQL ───────────────────────────────────────────────────────────────────

    [Test]
    public void Sql_Section_CreatesTableAndInserts()
    {
        var sql = ExciseExport.SqlSection([Row(), Row(name: "Second")]);
        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("CREATE TABLE IF NOT EXISTS excise_tax_rates"));
            Assert.That(sql, Does.Contain("INSERT INTO excise_tax_rates VALUES"));
            Assert.That(sql, Does.Contain("'Cigarettes','Cigarette Excise',0.2310,'FlatPerUnit','per pack','2025-01-01',1,'https://tax.example.gov/cig.pdf'),"));
            Assert.That(sql.TrimEnd(), Does.EndWith(");"));
        });
    }

    [Test]
    public void Sql_NoRows_NoInsertStatement()
    {
        var sql = ExciseExport.SqlSection([]);
        Assert.That(sql, Does.Contain("CREATE TABLE IF NOT EXISTS excise_tax_rates"));
        Assert.That(sql, Does.Not.Contain("INSERT"));
    }

    [Test]
    public void Sql_ApostropheEscaped()
    {
        Assert.That(ExciseExport.SqlValues(Row(jurisdiction: "Prince George's")), Does.Contain("'Prince George''s'"));
    }

    // ── HTML ──────────────────────────────────────────────────────────────────

    [Test]
    public void Html_Section_ListsRateBasisAndEvidence()
    {
        var html = ExciseExport.HtmlSection([Row()]);
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("Excise Tax Rates"));
            Assert.That(html, Does.Contain("<td>Cigarettes</td>"));
            Assert.That(html, Does.Contain("<td>$0.2310 per pack</td>"));
            Assert.That(html, Does.Contain("<td>FlatPerUnit</td>"));
            Assert.That(html, Does.Contain("https://tax.example.gov/cig.pdf"));
        });
    }

    [Test]
    public void Html_EncodesText_AndMarksMissingEvidence()
    {
        var html = ExciseExport.HtmlSection([Row(name: "<script>", evidenceCount: 0, evidence: "")]);
        Assert.That(html, Does.Contain("&lt;script&gt;"));
        Assert.That(html, Does.Not.Contain("<script>"));
        Assert.That(html, Does.Contain("○ None"));
    }

    // ── XLSX ──────────────────────────────────────────────────────────────────

    [Test]
    public void Xlsx_AddsExciseWorksheet()
    {
        using var wb = new XLWorkbook();
        var ws = ExciseExport.AddWorksheet(wb, [Row(rate: 0.065m, basis: RateBasis.Percentage, unit: "")]);
        Assert.Multiple(() =>
        {
            Assert.That(ws.Name, Is.EqualTo("Excise Taxes"));
            Assert.That(ws.Cell(1, 5).GetString(), Is.EqualTo("Product Category"));
            Assert.That(ws.Cell(2, 5).GetString(), Is.EqualTo("Cigarettes"));
            Assert.That(ws.Cell(2, 7).GetDouble(), Is.EqualTo(6.5).Within(1e-9));
            Assert.That(ws.Cell(2, 8).GetString(), Is.EqualTo("Percentage"));
            Assert.That(ws.Cell(2, 9).GetString(), Is.EqualTo("%"));
            Assert.That(ws.Cell(2, 11).GetDouble(), Is.EqualTo(1));
            Assert.That(ws.Cell(2, 12).GetString(), Is.EqualTo("https://tax.example.gov/cig.pdf"));
        });
    }
}
