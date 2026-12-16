using System.Globalization;
using System.Text.Json;
using CsvHelper;
using CsvReconciliation.Cli;
using CsvReconciliation.Core.Application;

namespace CsvReconciliation.IntegrationTests;

[Trait("Category", "Large")]
public sealed class LargeDatasetReconciliationTests(LargeLedgerRuns runs) : IClassFixture<LargeLedgerRuns>
{
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ReportsAgreeWithExpectedCountsAndWorkspaceIsRemoved(int workers)
    {
        var output = runs.Output(workers);
        Assert.Empty(Directory.GetDirectories(output, ".work-*"));
        var summary = Read<GlobalSummary>(Path.Combine(output, "global-summary.json"));
        Assert.Equal(workers, summary.DegreeOfParallelism);
        Assert.Equal(500, summary.ChunkSize);
        Assert.Equal(5, summary.Pairs.Count);
        Assert.Equal(0, summary.FailedPairs);
        Assert.Equal(0, summary.MissingFiles);
        Assert.Equal(60_000, summary.TotalInA);
        Assert.Equal(60_000, summary.TotalInB);
        Assert.Equal(120, summary.SkippedA);
        Assert.Equal(120, summary.SkippedB);
        Assert.Equal(52_720, summary.Matched);
        Assert.Equal(7_160, summary.OnlyInA);
        Assert.Equal(7_160, summary.OnlyInB);

        CheckPair("Invoices", 11_200, 800);
        CheckPair("Payments", 10_000, 2_000);
        CheckPair("Refunds", 11_000, 1_000);
        CheckPair("Settlements", 11_520, 360, skipped: 120, missingKeys: 240);
        CheckPair("Transfers", 9_000, 3_000);

        void CheckPair(string name, long matched, long unmatchedPerSide, long skipped = 0, long missingKeys = 0)
        {
            var pair = Assert.Single(summary.Pairs, p => p.File == name + ".csv");
            Assert.Equal(pair, Read<PairSummary>(Path.Combine(output, name, "reconcile-summary.json")));
            Assert.Equal("completed", pair.Status);
            Assert.Equal(new SideSummary(12_000, skipped, missingKeys), pair.A);
            Assert.Equal(pair.A, pair.B);
            Assert.Equal(matched, pair.Matched);
            Assert.Equal(unmatchedPerSide, pair.OnlyInA);
            Assert.Equal(unmatchedPerSide, pair.OnlyInB);
        }
    }

    [Fact]
    public void AllFifteenCsvReportsAreIdenticalAcrossWorkerCounts()
    {
        foreach (var name in new[] { "Invoices", "Payments", "Refunds", "Settlements", "Transfers" })
        foreach (var file in new[] { "matched.csv", "only-in-folderA.csv", "only-in-folderB.csv" })
        {
            var serial = File.ReadAllBytes(Path.Combine(runs.Output(1), name, file));
            var parallel = File.ReadAllBytes(Path.Combine(runs.Output(4), name, file));
            Assert.NotEmpty(serial);
            Assert.True(serial.AsSpan().SequenceEqual(parallel), $"Worker count changed {name}/{file}");
        }
    }

    [Fact]
    public void BulkPaymentsMatchInInputOrderAcrossMergePasses()
    {
        var a = BulkPayments(Path.Combine(LargeLedgerRuns.Sample, "FolderA", "Payments.csv"), "Id");
        var b = BulkPayments(Path.Combine(LargeLedgerRuns.Sample, "FolderB", "Payments.csv"), "ID");
        Assert.Equal(11_000, a.Count);
        Assert.Equal(9_000, b.Count);

        var payments = Path.Combine(runs.Output(4), "Payments");
        var matched = Path.Combine(payments, "matched.csv");
        Assert.Equal(a.Take(b.Count), BulkPayments(matched, "A.Id", "A."));
        Assert.Equal(b, BulkPayments(matched, "B.Id", "B."));
        Assert.Equal(a.Skip(b.Count), BulkPayments(Path.Combine(payments, "only-in-folderA.csv"), "Id"));
    }

    // Amount distinguishes occurrences even though the entire group shares one key.
    private static List<string> BulkPayments(string file, string idColumn, string prefix = "")
    {
        using var csv = new CsvReader(File.OpenText(file), CultureInfo.InvariantCulture);
        csv.Read();
        csv.ReadHeader();
        var amounts = new List<string>();
        while (csv.Read())
        {
            var id = csv.GetField(idColumn)!.Trim();
            if (id.Equals("PAY-BULK", StringComparison.OrdinalIgnoreCase))
                amounts.Add(csv.GetField(prefix + "Amount")!);
        }
        return amounts;
    }

    private static T Read<T>(string file) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
}

// Share the two full CLI runs across all assertions.
public sealed class LargeLedgerRuns : IDisposable
{
    public static string Sample => Path.Combine(AppContext.BaseDirectory, "samples", "large");
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("large-ledgers-");
    public string Output(int workers) => Path.Combine(root.FullName, $"workers-{workers}");

    public LargeLedgerRuns()
    {
        try
        {
            foreach (var workers in new[] { 1, 4 })
            {
                // 24 chunks per input exceed the 16 runs that fit in a single merge.
                using var errors = new StringWriter();
                int code = Program.Run(["--folder-a", Path.Combine(Sample, "FolderA"),
                    "--folder-b", Path.Combine(Sample, "FolderB"), "--config", Path.Combine(Sample, "rule.json"),
                    "--output", Output(workers), "--threads", workers.ToString(), "--chunk-size", "500"],
                    TextWriter.Null, errors);
                Assert.True(code == 0, $"CLI exited with {code}. {errors}");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose() => root.Delete(true);
}
