using System.Text.Json;

public class ReconciliationTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    string A => root.CreateSubdirectory("a").FullName;
    string B => root.CreateSubdirectory("b").FullName;
    string Output => Path.Combine(root.FullName, "output");

    public void Dispose() => root.Delete(true);

    [Fact]
    public void RuleDefaultsIgnoreCaseAndTrim()
    {
        var rule = Rule.Parse("""{"matchingFields":["First","Last"]}""");
        Assert.Equal(["First", "Last"], rule.MatchingFields);
        Assert.Equal(rule.Normalize(" Ada "), rule.Normalize("ada"));
        Assert.Null(rule.Normalize(" "));
        Assert.Equal("Ada", (rule with { CaseSensitive = true }).Normalize(" Ada "));
        Assert.Equal(" ADA ", (rule with { Trim = false }).Normalize(" Ada "));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("{}")]
    [InlineData("""{"matchingFields":["Id","id"]}""")]
    [InlineData("""{"matchingFields":[""]}""")]
    [InlineData("""{"matchingFields":["a","b","c"]}""")]
    [InlineData("""{"matchingFields":["a"],"trimm":true}""")]
    public void RejectsInvalidRules(string json)
    {
        var error = Record.Exception(() => Rule.Parse(json));
        Assert.True(error is JsonException or ArgumentException);
    }

    Summary[] Run() => Reconciliation.Run(new Options(A, B, new Rule(["Id"]), Output, 2, ",", true));

    string[] Report(string name) => File.ReadAllLines(Path.Combine(Output, "Orders", name + ".csv"));

    [Fact]
    public void DuplicatesMatchInOrderAndBlankKeysStayUnmatched()
    {
        File.WriteAllText(Path.Combine(A, "Orders.csv"), "Id,Price\n x ,1\nx,2\n,3\nbad\n");
        File.WriteAllText(Path.Combine(B, "orders.csv"), "Name,ID\nSue,X\nAnn,\n");
        var pair = Assert.Single(Run());
        Assert.Equal(1, pair.A.Skipped);
        Assert.Equal(1, pair.Matched);
        Assert.Equal(["A.Id,A.Price,A.Name,B.Id,B.Price,B.Name", "\" x \",1,,X,,Sue"], Report("matched"));
        Assert.Equal(["Id,Price,Name", ",3,", "x,2,"], Report("only-in-folderA"));
        Assert.Equal(["Id,Price,Name", ",,Ann"], Report("only-in-folderB"));
    }

    [Fact]
    public void BadHeaderDoesNotStopMissingFileOrMissingColumnReports()
    {
        File.WriteAllText(Path.Combine(A, "Bad.csv"), "ID,id\n1,2");
        File.WriteAllText(Path.Combine(A, "Alone.csv"), "Id\n1");
        File.WriteAllText(Path.Combine(A, "Orders.csv"), "Id\n1");
        File.WriteAllText(Path.Combine(B, "Orders.csv"), "Other\n1");
        var pairs = Run().ToDictionary(pair => pair.File);
        Assert.Equal("failed", pairs["Bad.csv"].Status);
        Assert.Equal("B", pairs["Alone.csv"].MissingSide);
        Assert.Equal(1, pairs["Alone.csv"].OnlyInA);
        Assert.Equal(1, pairs["Orders.csv"].B.MissingKey);
        Assert.Equal(0, pairs["Orders.csv"].Matched);
    }

    [Fact]
    public void HeaderlessCompositeKeysPreserveQuotedFields()
    {
        File.WriteAllText(Path.Combine(A, "Orders.csv"), "a|b;c\na;\"b;c\"\n");
        File.WriteAllText(Path.Combine(B, "Orders.csv"), "a;b|c\nA;\"b;c\"\n");
        var rule = new Rule(["Column1", "Column2"]);
        var pair = Assert.Single(Reconciliation.Run(new Options(A, B, rule, Output, 2, ";", false)));
        Assert.Equal(1, pair.Matched);
        Assert.Equal("a;\"b;c\";A;\"b;c\"", Report("matched")[1]);
    }

    [Fact]
    public void SkipsBadQuotesAndKeepsMultilineRows()
    {
        File.WriteAllText(Path.Combine(A, "Orders.csv"), "Id,Note\n1,bad\"quote\n2,\"line\nbreak\"\n");
        File.WriteAllText(Path.Combine(B, "Orders.csv"), "Id,Note\n2,ok\n");
        var pair = Assert.Single(Run());
        Assert.Equal(1, pair.A.Skipped);
        Assert.Equal(1, pair.Matched);
        Assert.Contains("2,\"line\nbreak\",2,ok", File.ReadAllText(Path.Combine(Output, "Orders", "matched.csv")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void FiveFileExampleMatchesAllExpectedReports(int threads)
    {
        string samples = Path.Combine(AppContext.BaseDirectory, "samples");
        var options = Options.Parse(["--folder-a", Path.Combine(samples, "folderA"),
            "--folder-b", Path.Combine(samples, "folderB"), "--output", Output,
            "--config", Path.Combine(samples, "config", "single-field.json"), "--threads", threads.ToString()]);
        var pairs = Reconciliation.Run(options);
        Assert.Equal(5, pairs.Length);
        Assert.All(pairs, pair => Assert.Equal("completed", pair.Status));
        var expected = Path.Combine(samples, "expected");
        var files = Directory.GetFiles(expected, "*.csv", SearchOption.AllDirectories);
        Assert.Equal(15, files.Length);
        foreach (var file in files)
        {
            var actual = Path.Combine(Output, Path.GetRelativePath(expected, file));
            Assert.Equal(File.ReadAllLines(file), File.ReadAllLines(actual));
        }
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(Output, "global-summary.json")));
        var totals = report.RootElement.GetProperty("totals");
        Assert.Equal(9, totals.GetProperty("matched").GetInt32());
        Assert.Equal(5, totals.GetProperty("onlyInA").GetInt32());
        Assert.Equal(6, totals.GetProperty("onlyInB").GetInt32());
    }
}
