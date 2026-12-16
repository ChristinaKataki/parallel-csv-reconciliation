namespace CsvReconciliation.Core.Domain;

/// <summary>
/// One CSV row prepared for sorting and matching.
/// </summary>
/// <param name="Sequence">Position of the row in its file (1, 2, 3, ...). Used to keep equal keys in file order.</param>
/// <param name="Values">All the fields of the row, unchanged. They are written to the output as they were read.</param>
/// <param name="Key">The key built by <see cref="MatchingRule.KeyFor"/>, or null if the row has no usable key.</param>
public sealed record RecordRow(long Sequence, string[] Values, string[]? Key);

/// <summary>
/// The sort order of rows: first by key, then by original row number.
/// The same order is used for sorting chunks, merging chunks and joining A with B.
/// </summary>
public sealed class RecordOrder(MatchingRule rule) : IComparer<RecordRow>
{
    /// <summary>
    /// Compares two keys part by part, using the rule's case setting.
    /// A null key (no usable key) sorts AFTER every real key, so those rows end up at the end.
    /// </summary>
    public int CompareKeys(string[]? left, string[]? right)
    {
        if (left is null) return right is null ? 0 : 1;
        if (right is null) return -1;
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            var comparison = rule.Comparer.Compare(left[i], right[i]);
            if (comparison != 0) return comparison;
        }
        return left.Length.CompareTo(right.Length);
    }

    /// <summary>
    /// Orders rows by key; rows with equal keys keep their order from the file.
    /// That stable order is what makes duplicate keys pair up predictably (first with first, second with second).
    /// </summary>
    public int Compare(RecordRow? left, RecordRow? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1;
        if (right is null) return 1;
        var comparison = CompareKeys(left.Key, right.Key);
        return comparison != 0 ? comparison : left.Sequence.CompareTo(right.Sequence);
    }
}
