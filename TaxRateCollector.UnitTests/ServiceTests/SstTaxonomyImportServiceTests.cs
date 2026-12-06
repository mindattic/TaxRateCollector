using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TaxRateCollector.Infrastructure.Data;
using TaxRateCollector.Infrastructure.Seeding;
using TaxRateCollector.Infrastructure.Services;
using TaxRateCollector.UnitTests.Helpers;
using UglyToad.PdfPig.Writer;
using TaxRateCollector.Core.Entities;

namespace TaxRateCollector.UnitTests.ServiceTests;

/// <summary>
/// SstTaxonomyImportService: the category-tree write (roots first, children over passes, upsert by
/// case-insensitive name, PDF definitions into Description) and ImportAsync's failure results (TRC-T5).
/// </summary>
[TestFixture]
public class SstTaxonomyImportServiceTests
{
    /// <summary>Hands out a fresh context per call over one named in-memory store (the service disposes each).</summary>
    private sealed class NamedStoreFactory(string name) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => InMemoryDb.Create(name);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    }

    private static SstTaxonomyImportService NewService(
        IDbContextFactory<AppDbContext> factory, SettingsService? settings = null, HttpMessageHandler? http = null) =>
        new(factory, new FakeHttpClientFactory(http ?? new FakeHttpMessageHandler()),
            settings ?? TestLamp.Service(), NullLogger<SstTaxonomyImportService>.Instance);

    private static Task<int> Write(SstTaxonomyImportService svc, Dictionary<string, string> pdf)
    {
        var m = typeof(SstTaxonomyImportService).GetMethod("WriteCategoriesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task<int>)m.Invoke(svc, [pdf, CancellationToken.None])!;
    }

    private static Dictionary<string, string> NoPdf() => new(StringComparer.OrdinalIgnoreCase);

    [Test]
    public async Task Write_InsertsEveryDefinition_WithRootsParentless_AndChildrenPointingAtTheirParentsId()
    {
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var count = await Write(NewService(factory), NoPdf());

        await using var db = factory.CreateDbContext();
        var rows = await db.TaxCategories.ToListAsync();
        var byName = rows.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);

        Assert.That(count, Is.EqualTo(SstTaxonomyData.Definitions.Count));
        Assert.That(rows, Has.Count.EqualTo(SstTaxonomyData.Definitions.Count));
        foreach (var def in SstTaxonomyData.Definitions)
        {
            var row = byName[def.Name];
            if (def.ParentName == null)
                Assert.That(row.ParentId, Is.Null, def.Name);
            else
                Assert.That(row.ParentId, Is.EqualTo(byName[def.ParentName].Id), def.Name);
            Assert.That(row.IsLeaf, Is.EqualTo(def.IsLeaf), def.Name);
            Assert.That(row.SortOrder, Is.EqualTo(def.Sort), def.Name);
            Assert.That(row.Description, Is.EqualTo(def.KnownDescription), def.Name);
        }
    }

    [Test]
    public async Task Write_RunTwice_UpdatesDescriptionsInsteadOfDuplicatingRows()
    {
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var svc = NewService(factory);
        await Write(svc, NoPdf());

        var withDef = SstTaxonomyData.Definitions.First(d => d.ParentName != null);
        var pdf = NoPdf();
        pdf[withDef.Name] = "Definition taken from the agreement PDF.";
        var count = await Write(svc, pdf);

        await using var db = factory.CreateDbContext();
        Assert.That(count, Is.EqualTo(SstTaxonomyData.Definitions.Count));
        Assert.That(await db.TaxCategories.CountAsync(), Is.EqualTo(SstTaxonomyData.Definitions.Count));
        Assert.That((await db.TaxCategories.SingleAsync(c => c.Name == withDef.Name)).Description,
            Is.EqualTo("Definition taken from the agreement PDF."));
    }

    [Test]
    public async Task Write_MatchesExistingCategoriesByNameIgnoringCase()
    {
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        await using (var seed = factory.CreateDbContext())
        {
            seed.TaxCategories.Add(new TaxCategory { Name = "GOODS", TopLevelType = "Goods", Description = "old" });
            await seed.SaveChangesAsync();
        }

        await Write(NewService(factory), NoPdf());

        await using var db = factory.CreateDbContext();
        var goods = await db.TaxCategories.Where(c => c.Name.ToLower() == "goods").ToListAsync();
        Assert.That(goods, Has.Count.EqualTo(1));
        Assert.That(goods[0].Description, Is.EqualTo(SstTaxonomyData.Definitions.First(d => d.Name == "Goods").KnownDescription));
        Assert.That(await db.TaxCategories.CountAsync(), Is.EqualTo(SstTaxonomyData.Definitions.Count));
    }

    [Test]
    public async Task Write_PdfDefinitionWinsOverKnownDescription_AndNameVariantsResolve()
    {
        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var pdf = NoPdf();
        pdf["Prepared Food"] = "From the PDF.";
        var amp = SstTaxonomyData.Definitions.First(d => d.Name.Contains('&') && d.ParentName != null);
        pdf[amp.Name.Replace("&", "and")] = "Ampersand variant from the PDF.";

        await Write(NewService(factory), pdf);

        await using var db = factory.CreateDbContext();
        Assert.That((await db.TaxCategories.SingleAsync(c => c.Name == "Prepared Food")).Description, Is.EqualTo("From the PDF."));
        Assert.That((await db.TaxCategories.SingleAsync(c => c.Name == amp.Name)).Description, Is.EqualTo("Ampersand variant from the PDF."));
    }

    [Test]
    public async Task Import_BlankAgreementUrl_ReturnsFailedResult_NotAnException()
    {
        var settings = TestLamp.Service(change: s => s.SstAgreementUrl = "  ");
        var svc = NewService(new NamedStoreFactory(Guid.NewGuid().ToString()), settings);

        var result = await svc.ImportAsync();

        Assert.That(result.Success, Is.False);
        Assert.That(result.CategoriesCreated, Is.EqualTo(0));
        Assert.That(result.Error, Does.Contain("not configured"));
    }

    [Test]
    public async Task Import_PdfWithoutAppendixC_ReturnsFailedResult_AndWritesNothing()
    {
        const string url = "https://example.test/ssuta.pdf";
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
        builder.AddPage(595, 842).AddText("Article I general provisions only", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
        var http = new FakeHttpMessageHandler();
        http.Register(url, builder.Build(), "application/pdf");

        var factory = new NamedStoreFactory(Guid.NewGuid().ToString());
        var svc = NewService(factory, TestLamp.Service(change: s => s.SstAgreementUrl = url), http);

        var result = await svc.ImportAsync();

        Assert.That(result.Success, Is.False);
        Assert.That(result.Error, Does.Contain("Appendix C"));
        await using var db = factory.CreateDbContext();
        Assert.That(await db.TaxCategories.CountAsync(), Is.EqualTo(0));
    }
}
