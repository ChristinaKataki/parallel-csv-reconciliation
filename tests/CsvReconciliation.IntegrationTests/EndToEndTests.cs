using System.Text.Json;
using CsvReconciliation.Cli;
using CsvReconciliation.Infrastructure;

namespace CsvReconciliation.IntegrationTests;

/// <summary>
/// Integration tests: run the whole tool (the same entry point as the command line) on real files in a temporary
/// folder and check the output files, the summaries and the log.
/// </summary>
public sealed class EndToEndTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "reconcile-test-" + Guid.NewGuid().ToString("N"));
    private static string Samples => Path.Combine(AppContext.BaseDirectory, "samples");

    // The main acceptance test: the 5-file sample folders, run with 1 and with 4 workers (and tiny chunks, so the
    // sorting and merging really happen). Every output CSV and every count must equal the expected files,
    // the log must show the phases and the mode, the worker limit must hold, and no temp folder may remain.
    [Fact]
    public void FiveFileFixtureMatchesEveryExpectedCsvAndSummaryForOneAndFourWorkers()
    {
        foreach (var threads in new[] { 1, 4 })
        {
            var output = Path.Combine(root, "run-" + threads);
            var code = Run(Path.Combine(Samples, "FolderA"), Path.Combine(Samples, "FolderB"),
                Path.Combine(Samples, "config", "single-field.json"), output, "--threads", threads.ToString(), "--chunk-size", "2");
            Assert.Equal(0, code);
            using var actual = ReadJson(Path.Combine(output, "global-summary.json"));
            using var expected = ReadJson(Path.Combine(Samples, "expected", "counts.json"));
            CheckCounts(expected.RootElement, actual.RootElement);
            var byFile = actual.RootElement.GetProperty("pairs").EnumerateArray().ToDictionary(p => p.GetProperty("file").GetString()!);
            Assert.Equal(5, byFile.Count);
            foreach (var pair in expected.RootElement.GetProperty("pairs").EnumerateArray())
            {
                var name = pair.GetProperty("file").GetString()!;
                var folder = Path.GetFileNameWithoutExtension(name);
                CheckCounts(pair, byFile[name]);
                using var pairSummary = ReadJson(Path.Combine(output, folder, "reconcile-summary.json"));
                CheckCounts(pair, pairSummary.RootElement);
                foreach (var csv in new[] { "matched.csv", "only-in-folderA.csv", "only-in-folderB.csv" })
                    Assert.Equal(CsvRows(Path.Combine(Samples, "expected", folder, csv)), CsvRows(Path.Combine(output, folder, csv)));
            }
            var log = File.ReadAllText(Path.Combine(output, "reconcile.log"));
            Assert.Contains("pair-read START", log);
            Assert.Contains("chunk-sort START", log);
            Assert.Contains("pair-merge START", log);
            Assert.Contains("thread=", log);
            Assert.Contains("mode=filename", log);
            AssertWorkerBudget(log, threads);
            Assert.Empty(Directory.GetDirectories(output, ".work-*"));
        }
    }

    // A file that exists only in A, rows with a wrong field count or an empty key, and files whose headers differ:
    // none of these may stop the run. Each is reported (counts and log) and the valid records are still reconciled.
    [Fact]
    public void MissingFileMissingKeyAndMalformedRowsAreReportedWithoutLosingValidRecords()
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Id"]}""");
        File.WriteAllText(Path.Combine(a, "Missing.csv"), "Id,Note\n1,left\n");
        File.WriteAllText(Path.Combine(a, "Different.csv"), "Id,Note\n1,alpha\n2,wrong,width\n,empty\n");
        File.WriteAllText(Path.Combine(b, "Different.csv"), "Other,Note\n1,beta\n");
        Assert.Equal(0, Run(a, b, config, output));
        using var summary = ReadJson(Path.Combine(output, "global-summary.json"));
        var json = summary.RootElement;
        Assert.Equal(4L, json.GetProperty("totalInA").GetInt64());
        Assert.Equal(1L, json.GetProperty("skippedA").GetInt64());
        Assert.Equal(3L, json.GetProperty("onlyInA").GetInt64());
        Assert.Equal(1L, json.GetProperty("onlyInB").GetInt64());
        Assert.Equal(0L, json.GetProperty("matched").GetInt64());
        Assert.Equal(1, json.GetProperty("missingFiles").GetInt32());
        var rows = CsvRows(Path.Combine(output, "Different", "only-in-folderB.csv"));
        Assert.Equal("[\"\",\"beta\",\"1\"]", rows[1]);
        var log = File.ReadAllText(Path.Combine(output, "reconcile.log"));
        Assert.Contains("missing file=Missing.csv side=B", log);
        Assert.Contains("skipped malformed row file=Different.csv", log);
        Assert.Contains("missing matching column file=Different.csv", log);
    }

    // Two-field key, no header row, ";" delimiter, one row per chunk: case and spaces are ignored for matching.
    [Fact]
    public void CompositeHeaderlessSemicolonInputWorksAcrossChunks()
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Column1","Column2"],"trim":true}""");
        File.WriteAllText(Path.Combine(a, "People.csv"), " Alice ;Smith;1\nBob;Jones;2\nAlice;SMITH;3\n");
        File.WriteAllText(Path.Combine(b, "People.csv"), "alice;smith;4\nBob;JONES;5\n");
        Assert.Equal(0, Run(a, b, config, output, "--delimiter", ";", "--no-header", "--chunk-size", "1"));
        using var summary = ReadJson(Path.Combine(output, "global-summary.json"));
        Assert.Equal(2L, summary.RootElement.GetProperty("matched").GetInt64());
        Assert.Equal(1L, summary.RootElement.GetProperty("onlyInA").GetInt64());
        Assert.Equal(0L, summary.RootElement.GetProperty("onlyInB").GetInt64());
    }

    // A file with an invalid header (duplicate column names) fails only its own pair: exit code 1, an error summary
    // and no partial CSVs for that pair, while the good pair still completes. Running again into the same output
    // folder is refused and leaves the first run's results untouched.
    [Fact]
    public void InvalidHeaderFailsOnlyAffectedPairAndExistingOutputIsNeverOverwritten()
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Id"]}""");
        File.WriteAllText(Path.Combine(a, "Bad.csv"), "Id,id\n1,1\n");
        File.WriteAllText(Path.Combine(b, "Bad.csv"), "Id\n1\n");
        File.WriteAllText(Path.Combine(a, "Good.csv"), "Id\n1\n");
        File.WriteAllText(Path.Combine(b, "Good.csv"), "Id\n1\n");
        Assert.Equal(1, Run(a, b, config, output));
        using var summary = ReadJson(Path.Combine(output, "global-summary.json"));
        Assert.Equal(1, summary.RootElement.GetProperty("failedPairs").GetInt32());
        Assert.Equal(1L, summary.RootElement.GetProperty("matched").GetInt64());
        Assert.False(File.Exists(Path.Combine(output, "Bad", "matched.csv")));
        Assert.True(File.Exists(Path.Combine(output, "Bad", "reconcile-summary.json")));
        Assert.Contains("must be non-empty and unique", File.ReadAllText(Path.Combine(output, "reconcile.log")));
        var original = File.ReadAllText(Path.Combine(output, "global-summary.json"));
        Assert.Equal(1, Run(a, b, config, output));
        Assert.Equal(original, File.ReadAllText(Path.Combine(output, "global-summary.json")));
    }

    [Fact]
    public void AllPairingComparesEveryFileAgainstEveryFileAndWritesHtmlReport()
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Id"]}""");
        File.WriteAllText(Path.Combine(a, "X.csv"), "Id\n1\n2\n");
        File.WriteAllText(Path.Combine(b, "Y.csv"), "Id\n2\n3\n");
        File.WriteAllText(Path.Combine(b, "Z.csv"), "Id\n1\n");
        Assert.Equal(0, Run(a, b, config, output, "--pairing", "all"));
        using var summary = ReadJson(Path.Combine(output, "global-summary.json"));
        Assert.Equal("all-vs-all", summary.RootElement.GetProperty("pairingMode").GetString());
        Assert.Equal(2, summary.RootElement.GetProperty("pairs").GetArrayLength());
        Assert.Equal(2L, summary.RootElement.GetProperty("matched").GetInt64());
        Assert.True(File.Exists(Path.Combine(output, "X__vs__Y", "matched.csv")));
        Assert.True(File.Exists(Path.Combine(output, "X__vs__Z", "matched.csv")));
        Assert.Contains("mode=all-vs-all", File.ReadAllText(Path.Combine(output, "reconcile.log")));
        var html = File.ReadAllText(Path.Combine(output, "report.html"));
        Assert.Contains("X__vs__Y.csv", html);
    }

    // The "complex" sample set (samples/complex). The expected numbers were worked out by hand, before the tool was
    // run, and are explained in samples/complex/README.md. Tiny chunks force real sorting and merging.
    [Fact]
    public void ComplexSampleMatchesHandComputedCounts()
    {
        var output = Path.Combine(root, "complex");
        var code = Run(Path.Combine(Samples, "complex", "FolderA"), Path.Combine(Samples, "complex", "FolderB"),
            Path.Combine(Samples, "config", "id-field.json"), output, "--threads", "4", "--chunk-size", "2");
        Assert.Equal(0, code);
        using var summary = ReadJson(Path.Combine(output, "global-summary.json"));
        var json = summary.RootElement;

        // Whole run: totalA, totalB, skippedA, matched, onlyA, onlyB, missing files, failed pairs.
        Assert.Equal(18L, json.GetProperty("totalInA").GetInt64());
        Assert.Equal(15L, json.GetProperty("totalInB").GetInt64());
        Assert.Equal(2L, json.GetProperty("skippedA").GetInt64());
        Assert.Equal(8L, json.GetProperty("matched").GetInt64());
        Assert.Equal(8L, json.GetProperty("onlyInA").GetInt64());
        Assert.Equal(7L, json.GetProperty("onlyInB").GetInt64());
        Assert.Equal(2, json.GetProperty("missingFiles").GetInt32());
        Assert.Equal(0, json.GetProperty("failedPairs").GetInt32());

        // Each pair: status, matched, onlyA, onlyB.
        var expected = new Dictionary<string, (string Status, long Matched, long OnlyA, long OnlyB)>
        {
            ["Customers.csv"] = ("completed", 4, 2, 1),
            ["Orders.csv"] = ("completed", 2, 2, 2),
            ["Invoices.csv"] = ("completed", 2, 1, 1),
            ["Payments.csv"] = ("missingFile", 0, 3, 0),
            ["Refunds.csv"] = ("missingFile", 0, 0, 2),
            ["Empty.csv"] = ("completed", 0, 0, 1),
        };
        var pairs = json.GetProperty("pairs").EnumerateArray().ToDictionary(p => p.GetProperty("file").GetString()!);
        Assert.Equal(expected.Count, pairs.Count);
        foreach (var (file, want) in expected)
        {
            Assert.Equal(want.Status, pairs[file].GetProperty("status").GetString());
            Assert.Equal(want.Matched, pairs[file].GetProperty("matched").GetInt64());
            Assert.Equal(want.OnlyA, pairs[file].GetProperty("onlyInA").GetInt64());
            Assert.Equal(want.OnlyB, pairs[file].GetProperty("onlyInB").GetInt64());
        }

        // Different headers: B's only unmatched Invoices row is written with the union of the columns
        // (Id, Amount, Currency, Note); the Amount that B does not have is empty.
        var onlyB = File.ReadAllLines(Path.Combine(output, "Invoices", "only-in-folderB.csv"));
        Assert.Equal("Id,Amount,Currency,Note", onlyB[0]);
        Assert.Equal("I9,,EUR,new", onlyB[1]);
    }

    // One big pair with 2 workers: the A side and the B side are read as separate jobs (both appear in the log),
    // and the number of active jobs never exceeds the 2 workers.
    [Fact]
    public void BothSidesOfOnePairAreReadAsSeparateJobsWithinTheWorkerBudget()
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Id"]}""");
        var rows = string.Join('\n', Enumerable.Range(0, 5000).Select(n => $"{n},x"));
        File.WriteAllText(Path.Combine(a, "Big.csv"), "Id,V\n" + rows + "\n");
        File.WriteAllText(Path.Combine(b, "Big.csv"), "Id,V\n" + rows + "\n");
        Assert.Equal(0, Run(a, b, config, output, "--threads", "2", "--chunk-size", "500"));
        using var summary = ReadJson(Path.Combine(output, "global-summary.json"));
        Assert.Equal(5000L, summary.RootElement.GetProperty("matched").GetInt64());
        var log = File.ReadAllText(Path.Combine(output, "reconcile.log"));
        Assert.Contains("pair-read START file=Big.csv side=A", log);
        Assert.Contains("pair-read START file=Big.csv side=B", log);
        AssertWorkerBudget(log, 2);
    }

    [Fact]
    public void UnknownPairingModeIsRejected()
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Id"]}""");
        Assert.Equal(1, Run(a, b, config, output, "--pairing", "bogus"));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void CancelledBeforeExecutionDoesNotCreateOutput()
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Id"]}""");
        var code = Program.Run(["--folder-a", a, "--folder-b", b, "--config", config,
            "--output", output], TextWriter.Null, TextWriter.Null, new CancellationToken(true));
        Assert.Equal(130, code);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("report.html.csv")]
    [InlineData("global-summary.json.csv")]
    [InlineData("reconcile.log.csv")]
    [InlineData("...csv")]
    public void InvalidReportFoldersAreRejectedBeforeWriting(string file)
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Id"]}""");
        File.WriteAllText(Path.Combine(a, file), "Id\n1");
        Assert.Equal(1, Run(a, b, config, output));
        Assert.Contains("conflicting report folder", File.ReadAllText(Path.Combine(output, "reconcile.log")));
        Assert.Empty(Directory.GetDirectories(output));
        Assert.False(File.Exists(Path.Combine(root, "reconcile-summary.json")));
    }

    [Fact]
    public void AllPairsRejectsDuplicateReportFoldersBeforeProcessing()
    {
        var (a, b, config, output) = Prepare("""{"matchingFields":["Id"]}""");
        foreach (var name in new[] { "x.csv", "x__vs__y.csv" })
            File.WriteAllText(Path.Combine(a, name), "Id\n1");
        foreach (var name in new[] { "y__vs__z.csv", "z.csv" })
            File.WriteAllText(Path.Combine(b, name), "Id\n1");

        Assert.Equal(1, Run(a, b, config, output, "--pairing", "all"));
        Assert.Contains("x__vs__y__vs__z", File.ReadAllText(Path.Combine(output, "reconcile.log")));
        Assert.Empty(Directory.GetDirectories(output));
    }

    // Reads the log in order and counts how many START entries have no END yet. That number is the number of jobs
    // running at the same time; it must never be above the configured thread count.
    private static void AssertWorkerBudget(string log, int threads)
    {
        var active = 0;
        foreach (var line in log.Split('\n'))
        {
            foreach (var phase in new[] { "pair-read", "chunk-sort", "pair-merge" })
            {
                if (line.Contains($" {phase} START ", StringComparison.Ordinal)) active++;
                if (line.Contains($" {phase} END ", StringComparison.Ordinal)) active--;
            }
            Assert.InRange(active, 0, threads);
        }
        Assert.Equal(0, active);
    }

    private (string A, string B, string Config, string Output) Prepare(string json)
    {
        var a = Path.Combine(root, "a"); var b = Path.Combine(root, "b");
        Directory.CreateDirectory(a); Directory.CreateDirectory(b);
        var config = Path.Combine(root, "rule.json"); File.WriteAllText(config, json);
        return (a, b, config, Path.Combine(root, "output"));
    }
    private static int Run(string a, string b, string config, string output, params string[] extra)
        => Program.Run(["--folder-a", a, "--folder-b", b, "--config", config, "--output", output, .. extra], TextWriter.Null, TextWriter.Null);
    private static JsonDocument ReadJson(string path) => JsonDocument.Parse(File.ReadAllText(path));
    private static void CheckCounts(JsonElement expected, JsonElement actual)
    {
        foreach (var key in new[] { "totalInA", "totalInB", "matched", "onlyInA", "onlyInB" })
            Assert.Equal(expected.GetProperty(key).GetInt64(), actual.GetProperty(key).GetInt64());
    }
    private static string[] CsvRows(string path)
    {
        using var source = new CsvRecordReader().Open(path, ',', true);
        return new[] { JsonSerializer.Serialize(source.Columns) }.Concat(source.Read(default).Select(r => JsonSerializer.Serialize(r.Values))).ToArray();
    }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
