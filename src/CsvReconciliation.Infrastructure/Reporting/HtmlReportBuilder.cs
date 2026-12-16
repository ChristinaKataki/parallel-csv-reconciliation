using System.Globalization;
using System.Text;
using CsvReconciliation.Core.Application;

namespace CsvReconciliation.Infrastructure;

/// <summary>
/// Builds <c>report.html</c>: a single self-contained page (no scripts, no external files) that shows the overall
/// match rate and one coloured bar per file pair (green = matched, amber = only in A, blue = only in B).
/// </summary>
public static class HtmlReportBuilder
{
    public static string Build(GlobalSummary summary)
    {
        // One table row per file pair.
        var rows = new StringBuilder();
        foreach (var pair in summary.Pairs)
        {
            var matched = pair.Matched ?? 0;
            var onlyA = pair.OnlyInA ?? 0;
            var onlyB = pair.OnlyInB ?? 0;
            var total = Math.Max(matched + onlyA + onlyB, 1); // avoid dividing by zero for empty files

            // The bar: three segments whose widths are percentages of the pair's total.
            string Width(long value) => (value * 100.0 / total).ToString("0.##", CultureInfo.InvariantCulture) + "%";
            var bar = pair.Status == "failed"
                ? $"<span class=err>{Encode(pair.Error ?? "failed")}</span>"
                : $"<div class=bar><i class=m style='width:{Width(matched)}'></i><i class=a style='width:{Width(onlyA)}'></i><i class=b style='width:{Width(onlyB)}'></i></div>";

            rows.Append($"<tr><td>{Encode(pair.File)}</td><td>{Encode(pair.Status)}</td>" +
                        $"<td class=n>{matched:N0}</td><td class=n>{onlyA:N0}</td><td class=n>{onlyB:N0}</td><td>{bar}</td></tr>");
        }

        var matchRate = summary.Matched * 100.0 / Math.Max(summary.Matched + summary.OnlyInA + summary.OnlyInB, 1);

        // $$""" means: write {{x}} to insert a value, and a single { or } is plain text (needed for the CSS).
        return $$"""
            <!doctype html><html lang=en><meta charset=utf-8><meta name=viewport content="width=device-width,initial-scale=1">
            <title>Reconciliation report</title>
            <style>
            body{font:15px system-ui,sans-serif;max-width:900px;margin:2rem auto;padding:0 1rem;color:#222}
            h1{margin-bottom:.2rem}.sub{color:#666;margin-bottom:1.5rem}
            table{width:100%;border-collapse:collapse}td,th{padding:.45rem .6rem;border-bottom:1px solid #eee;text-align:left}
            .n{text-align:right;font-variant-numeric:tabular-nums}.bar{display:flex;height:14px;border-radius:7px;overflow:hidden;background:#eee;min-width:160px}
            .m{background:#2e9e6b}.a{background:#e0a030}.b{background:#4a7fd0}.err{color:#b00}
            .key i{display:inline-block;width:10px;height:10px;border-radius:50%;margin:0 .3rem 0 1rem}
            </style>
            <h1>{{matchRate:0.#}}% matched</h1>
            <div class=sub>{{summary.Matched:N0}} matched · {{summary.OnlyInA:N0}} only in A · {{summary.OnlyInB:N0}} only in B · {{summary.SkippedA + summary.SkippedB:N0}} skipped rows ·
            mode {{Encode(summary.PairingMode)}} · {{summary.DegreeOfParallelism}} workers · {{summary.ProcessingMilliseconds:N0}} ms</div>
            <table><tr><th>File<th>Status<th class=n>Matched<th class=n>Only A<th class=n>Only B<th>Share</tr>{{rows}}</table>
            <p class=key><i style="background:#2e9e6b"></i>matched<i style="background:#e0a030"></i>only in A<i style="background:#4a7fd0"></i>only in B</p>
            </html>
            """;
    }

    /// <summary>Escapes text for HTML, so file names or error messages cannot break the page.</summary>
    private static string Encode(string? text) => System.Net.WebUtility.HtmlEncode(text) ?? "";
}
