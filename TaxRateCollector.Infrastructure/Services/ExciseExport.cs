using System.Globalization;
using System.Net;
using System.Text;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using TaxRateCollector.Core.Enums;
using TaxRateCollector.Infrastructure.Data;

namespace TaxRateCollector.Infrastructure.Services;

/// <summary>One current excise rate as the Jurisdictions page exports it (TRC-T116).</summary>
public sealed record ExciseExportRow(
    string Tier, string StateCode, string JurisdictionName, string FipsCode,
    ProductCategory ProductCategory, string Name,
    decimal Rate, RateBasis Basis, string Unit,
    string EffectiveDate, int EvidenceCount, string Evidence);

/// <summary>
/// The excise section of the Jurisdictions page's CSV, XLSX, SQL and HTML exports (TRC-T116): every
/// current excise rate (a TaxRate with a ProductCategory) the tree's excise panel shows, limited to the
/// same states as the general sales tax rows - admins see every state, subscribers only their own, and
/// a guest (no subscribed state) gets nothing.
/// </summary>
public static class ExciseExport
{
    public static readonly string[] Headers =
        ["Tier", "State", "Jurisdiction", "FIPS", "Product Category", "Name", "Rate", "Basis", "Unit",
         "Effective Date", "Evidence Count", "Evidence"];

    /// <summary>
    /// Loads the current excise rows: approved (AutoApprove), IsCurrent, in force on <paramref name="today"/>,
    /// on an active non-Country jurisdiction in a state the caller may export.
    /// </summary>
    public static async Task<List<ExciseExportRow>> LoadAsync(AppDbContext db, DateOnly today,
        bool isAdmin, IReadOnlySet<string> subscribedStateCodes, CancellationToken ct = default)
    {
        if (!isAdmin && subscribedStateCodes.Count == 0) return [];

        var rates = await db.TaxRates
            .Where(r => r.IsCurrent
                     && r.AutoApprove
                     && r.ProductCategory != null
                     && (r.EffectiveDate == null || r.EffectiveDate <= today)
                     && (r.ExpirationDate == null || r.ExpirationDate > today)
                     && r.Jurisdiction.IsActive
                     && r.Jurisdiction.JurisdictionType != JurisdictionType.Country)
            .Select(r => new
            {
                r.Id, r.Name, r.Rate, r.RateBasis, r.Unit, r.ProductCategory, r.EffectiveDate,
                r.Jurisdiction.JurisdictionType, r.Jurisdiction.StateCode,
                r.Jurisdiction.JurisdictionName, r.Jurisdiction.FipsCode,
            })
            .ToListAsync(ct);

        var allowed = rates
            .Where(r => isAdmin || subscribedStateCodes.Contains(r.StateCode))
            .ToList();
        if (allowed.Count == 0) return [];

        // Correlated subquery rather than rateIds.Contains (no parameter-count limit at scale).
        var docs = await db.SourceDocuments
            .Where(d => d.IsActive && db.TaxRates.Any(r => r.Id == d.TaxRateId && r.IsCurrent && r.ProductCategory != null))
            .Select(d => new { d.TaxRateId, d.SourceUrl, d.OriginalFileName, d.FileName })
            .ToListAsync(ct);
        var docsByRate = docs.GroupBy(d => d.TaxRateId).ToDictionary(g => g.Key, g => g.ToList());

        return allowed
            .Select(r =>
            {
                var rateDocs = docsByRate.GetValueOrDefault(r.Id) ?? [];
                var evidence = string.Join(" | ", rateDocs
                    .Select(d => !string.IsNullOrWhiteSpace(d.SourceUrl) ? d.SourceUrl
                               : !string.IsNullOrWhiteSpace(d.OriginalFileName) ? d.OriginalFileName
                               : d.FileName)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct());
                return new ExciseExportRow(
                    r.JurisdictionType.ToString(), r.StateCode, r.JurisdictionName, r.FipsCode,
                    r.ProductCategory!.Value, r.Name, r.Rate, r.RateBasis, r.Unit ?? "",
                    r.EffectiveDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
                    rateDocs.Count, evidence);
            })
            .OrderBy(r => r.StateCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => TierOrder(r.Tier))
            .ThenBy(r => r.JurisdictionName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.ProductCategory)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int TierOrder(string tier) =>
        Enum.TryParse<JurisdictionType>(tier, out var t) ? (int)t : int.MaxValue;

    private static bool IsPercent(RateBasis b) =>
        b is RateBasis.Percentage or RateBasis.PercentageOfWholesale;

    /// <summary>The rate as a number: percent (6.5 for 0.065) for a percentage basis, dollars otherwise.</summary>
    public static decimal RateValue(ExciseExportRow r) => IsPercent(r.Basis) ? r.Rate * 100 : r.Rate;

    /// <summary>Invariant text of <see cref="RateValue"/>: F3 for percent, F4 for dollars.</summary>
    public static string RateText(ExciseExportRow r) =>
        RateValue(r).ToString(IsPercent(r.Basis) ? "F3" : "F4", CultureInfo.InvariantCulture);

    /// <summary>The unit column: "%" (or "% of wholesale") for a percentage basis, the row's own unit otherwise.</summary>
    public static string UnitText(ExciseExportRow r) => r.Basis switch
    {
        RateBasis.Percentage => "%",
        RateBasis.PercentageOfWholesale => "% of wholesale",
        _ => r.Unit,
    };

    /// <summary>Human display: "6.500%" or "$0.2310 per pack".</summary>
    public static string RateDisplay(ExciseExportRow r) => IsPercent(r.Basis)
        ? $"{RateText(r)}%{(r.Basis == RateBasis.PercentageOfWholesale ? " of wholesale" : "")}"
        : $"${RateText(r)} {r.Unit}".Trim();

    private static string Csv(string s) =>
        s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;

    private static string Sql(string s) => $"'{s.Replace("'", "''")}'";

    /// <summary>
    /// The CSV excise section: a blank line, an "Excise Tax Rates" title line, the header and one line per row.
    /// Empty when there are no rows.
    /// </summary>
    public static string CsvSection(IReadOnlyList<ExciseExportRow> rows)
    {
        if (rows.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("Excise Tax Rates");
        sb.AppendLine(string.Join(",", Headers));
        foreach (var r in rows) sb.AppendLine(CsvLine(r));
        return sb.ToString();
    }

    public static string CsvLine(ExciseExportRow r) => string.Join(",",
        Csv(r.Tier), Csv(r.StateCode), Csv(r.JurisdictionName), Csv(r.FipsCode),
        Csv(r.ProductCategory.ToString()), Csv(r.Name), RateText(r), Csv(r.Basis.ToString()),
        Csv(UnitText(r)), Csv(r.EffectiveDate), r.EvidenceCount.ToString(CultureInfo.InvariantCulture),
        Csv(r.Evidence));

    /// <summary>The SQL excise section: an excise_tax_rates table and its INSERTs (just the table when there are no rows).</summary>
    public static string SqlSection(IReadOnlyList<ExciseExportRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("CREATE TABLE IF NOT EXISTS excise_tax_rates (");
        sb.AppendLine("  tier TEXT, state_code TEXT, jurisdiction TEXT, fips_code TEXT, product_category TEXT,");
        sb.AppendLine("  name TEXT, rate REAL, basis TEXT, unit TEXT, effective_date TEXT, evidence_count INTEGER, evidence TEXT");
        sb.AppendLine(");");
        if (rows.Count == 0) return sb.ToString();
        sb.AppendLine();
        sb.AppendLine("INSERT INTO excise_tax_rates VALUES");
        for (int i = 0; i < rows.Count; i++)
            sb.AppendLine($"  {SqlValues(rows[i])}{(i < rows.Count - 1 ? "," : ";")}");
        return sb.ToString();
    }

    public static string SqlValues(ExciseExportRow r) =>
        $"({Sql(r.Tier)},{Sql(r.StateCode)},{Sql(r.JurisdictionName)},{Sql(r.FipsCode)}," +
        $"{Sql(r.ProductCategory.ToString())},{Sql(r.Name)},{RateText(r)},{Sql(r.Basis.ToString())}," +
        $"{Sql(UnitText(r))},{Sql(r.EffectiveDate)},{r.EvidenceCount.ToString(CultureInfo.InvariantCulture)},{Sql(r.Evidence)})";

    /// <summary>The HTML excise section: a heading and a table (a "none" note when there are no rows).</summary>
    public static string HtmlSection(IReadOnlyList<ExciseExportRow> rows)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder();
        sb.AppendLine("<h2 style=\"margin-top:2rem\">Excise Tax Rates</h2>");
        sb.AppendLine($"<p class=\"meta\">{rows.Count:N0} current excise rates</p>");
        if (rows.Count == 0) return sb.ToString();
        sb.AppendLine("<table class=\"excise\"><thead><tr>");
        foreach (var h in new[] { "Tier", "State", "Jurisdiction", "FIPS", "Product Category", "Name", "Rate", "Basis", "Effective Date", "Evidence" })
            sb.Append($"<th>{h}</th>");
        sb.AppendLine("</tr></thead><tbody>");
        foreach (var r in rows)
        {
            var evidence = r.EvidenceCount > 0
                ? $"<span class=\"ok\">● {r.EvidenceCount}</span> {E(r.Evidence)}"
                : "<span class=\"missing\">○ None</span>";
            sb.AppendLine($"<tr class=\"{E(r.Tier.ToLowerInvariant())}\">" +
                $"<td><span class=\"badge badge-{E(r.Tier)}\">{E(r.Tier)}</span></td>" +
                $"<td>{E(r.StateCode)}</td>" +
                $"<td>{E(r.JurisdictionName)}</td>" +
                $"<td>{E(r.FipsCode)}</td>" +
                $"<td>{E(r.ProductCategory.ToString())}</td>" +
                $"<td>{E(r.Name)}</td>" +
                $"<td>{E(RateDisplay(r))}</td>" +
                $"<td>{E(r.Basis.ToString())}</td>" +
                $"<td>{E(r.EffectiveDate)}</td>" +
                $"<td>{evidence}</td></tr>");
        }
        sb.AppendLine("</tbody></table>");
        return sb.ToString();
    }

    /// <summary>Adds the "Excise Taxes" worksheet (header row even when there are no rows).</summary>
    public static IXLWorksheet AddWorksheet(XLWorkbook wb, IReadOnlyList<ExciseExportRow> rows)
    {
        var ws = wb.Worksheets.Add("Excise Taxes");
        for (int i = 0; i < Headers.Length; i++)
        {
            var c = ws.Cell(1, i + 1);
            c.Value = Headers[i];
            c.Style.Font.Bold = true;
            c.Style.Fill.BackgroundColor = XLColor.FromHtml("#1a2332");
            c.Style.Font.FontColor = XLColor.White;
        }
        int row = 2;
        foreach (var r in rows)
        {
            ws.Cell(row, 1).Value = r.Tier;
            ws.Cell(row, 2).Value = r.StateCode;
            ws.Cell(row, 3).Value = r.JurisdictionName;
            ws.Cell(row, 4).Value = r.FipsCode;
            ws.Cell(row, 5).Value = r.ProductCategory.ToString();
            ws.Cell(row, 6).Value = r.Name;
            ws.Cell(row, 7).Value = (double)RateValue(r);
            ws.Cell(row, 8).Value = r.Basis.ToString();
            ws.Cell(row, 9).Value = UnitText(r);
            ws.Cell(row, 10).Value = r.EffectiveDate;
            ws.Cell(row, 11).Value = r.EvidenceCount;
            ws.Cell(row, 12).Value = r.Evidence;
            row++;
        }
        ws.Columns().AdjustToContents();
        return ws;
    }
}
