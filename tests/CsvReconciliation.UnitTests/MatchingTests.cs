using CsvReconciliation.Core.Domain;
using CsvReconciliation.Infrastructure;

namespace CsvReconciliation.UnitTests;

/// <summary>Unit tests for the matching rule: parsing the JSON, building keys, comparing, and the merge join.</summary>
public sealed class MatchingTests
{
    // Omitted properties get defaults (case-insensitive, trim on); two fields make a composite rule.
    [Fact]
    public void JsonDefaultsAndCompositeRuleAreParsed()
    {
        var defaults = JsonMatchingRuleLoader.Parse("""{"matchingFields":["InvoiceId"]}""");
        Assert.False(defaults.CaseSensitive);
        Assert.True(defaults.Trim);
        Assert.Equal("InvoiceId", Assert.Single(defaults.Fields));
        var composite = JsonMatchingRuleLoader.Parse("""{"matchingFields":["FirstName","LastName"],"caseSensitive":true,"trim":false}""");
        Assert.Equal(new[] { "FirstName", "LastName" }, composite.Fields);
        Assert.True(composite.CaseSensitive);
        Assert.False(composite.Trim);
    }

    // "MatchingFields" and "matchingFields" are both accepted.
    [Fact]
    public void PropertyNamesAreCaseInsensitive()
    {
        var rule = JsonMatchingRuleLoader.Parse("""{"MatchingFields":["Id"],"CaseSensitive":true}""");
        Assert.Equal("Id", Assert.Single(rule.Fields));
        Assert.True(rule.CaseSensitive);
    }

    // Invalid configurations must be rejected: no JSON object, no fields, a repeated field, three fields,
    // a null field, an unknown property (typo) and broken JSON.
    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"matchingFields\":[]}")]
    [InlineData("{\"matchingFields\":[\"Id\",\"id\"]}")]
    [InlineData("{\"matchingFields\":[\"Id\",\"A\",\"B\"]}")]
    [InlineData("{\"matchingFields\":[null]}")]
    [InlineData("{\"matchingFields\":[\"Id\"],\"typo\":true}")]
    [InlineData("{\"matchingFields\": [")]
    public void InvalidRulesAreRejected(string json) => Assert.Throws<InvalidDataException>(() => JsonMatchingRuleLoader.Parse(json));

    // Compares " abc " with "ABC". Equal only when case is ignored AND whitespace is trimmed;
    // turning either option the other way makes them different. Columns: caseSensitive, trim, expectedEqual.
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void CaseAndTrimAreIndependent(bool sensitive, bool trim, bool expected)
    {
        var rule = new MatchingRule(["Id"], sensitive, trim);
        var binding = rule.Bind(["id"]);
        var left = rule.KeyFor([" abc "], binding);
        var right = rule.KeyFor(["ABC"], binding);
        Assert.Equal(expected, new RecordOrder(rule).CompareKeys(left, right) == 0);
    }

    // Key fields are looked up by name, whatever the column order. ("c","a|b") and ("b|c","a") would be the same
    // text if the parts were joined with "|", but as separate parts they differ. Empty or missing parts give no key.
    [Fact]
    public void CompositeKeysDoNotCollideAndRespectFieldOrder()
    {
        var rule = new MatchingRule(["First", "Last"]);
        var order = new RecordOrder(rule);
        var indexes = rule.Bind(["Last", "First"]);
        Assert.Equal(new[] { 1, 0 }, indexes);
        Assert.NotEqual(0, order.CompareKeys(rule.KeyFor(["c", "a|b"], indexes), rule.KeyFor(["b|c", "a"], indexes)));
        Assert.Null(rule.KeyFor(["x", " "], indexes));
        Assert.Null(rule.KeyFor(["x"], rule.Bind(["First"])));
    }

    // Small reconciliation: A has "A" and "a" (the same key), B has one "a" -> exactly ONE match (the first A row),
    // the second A row is left over. Rows without a key never match, not even each other.
    [Fact]
    public void SortedMergePairsDuplicatesOneToOneAndNeverMatchesNullKeys()
    {
        var order = new RecordOrder(new MatchingRule(["Id"]));
        RecordRow Row(long seq, string? key) => new(seq, [key ?? ""], key is null ? null : [key]);
        var a = new[] { Row(1, "A"), Row(2, "a"), Row(3, "X"), Row(4, null) };
        var b = new[] { Row(1, "a"), Row(2, "B"), Row(3, null) };
        var matches = SortedReconciler.Reconcile(a, b, order).ToArray();
        var matched = Assert.Single(matches.Where(x => x.Kind == MatchKind.Matched));
        Assert.Equal(1L, matched.A!.Sequence);
        Assert.Equal(3, matches.Count(x => x.Kind == MatchKind.OnlyA));
        Assert.Equal(2, matches.Count(x => x.Kind == MatchKind.OnlyB));
    }

    // An already-cancelled token stops the merge immediately.
    [Fact]
    public void MergeObservesCancellation()
    {
        var order = new RecordOrder(new MatchingRule(["Id"]));
        var a = new[] { new RecordRow(1, ["A"], ["A"]) };
        Assert.Throws<OperationCanceledException>(() => SortedReconciler.Reconcile(a, [], order, new CancellationToken(true)).ToArray());
    }
}
