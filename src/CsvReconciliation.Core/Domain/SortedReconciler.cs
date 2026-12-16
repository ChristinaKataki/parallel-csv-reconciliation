namespace CsvReconciliation.Core.Domain;

/// <summary>What happened to a record: found on both sides, or only on one.</summary>
public enum MatchKind { Matched, OnlyA, OnlyB }

/// <summary>One result of the comparison. For Matched both rows are set; otherwise only the side that has the row.</summary>
public sealed record Match(MatchKind Kind, RecordRow? A, RecordRow? B);

/// <summary>
/// The merge join: compares two lists that are ALREADY sorted by key and says, for every row,
/// whether it exists on both sides, only in A, or only in B.
///
/// Because both lists are sorted, we only ever look at the current row of each list and never go back:
///   keys equal   -> Matched, move both lists forward
///   A key smaller -> that A row has no partner: OnlyA, move A forward
///   B key smaller -> that B row has no partner: OnlyB, move B forward
/// So memory use is constant, however long the lists are.
///
/// Rows with equal keys are paired one-to-one in file order: three "X" rows in A and two in B give
/// two matches and one OnlyA. A row without a key (null) never matches, not even another null.
/// </summary>
public static class SortedReconciler
{
    public static IEnumerable<Match> Reconcile(IEnumerable<RecordRow> a, IEnumerable<RecordRow> b,
        RecordOrder order, CancellationToken cancellationToken = default)
    {
        using var left = a.GetEnumerator();
        using var right = b.GetEnumerator();
        var hasA = left.MoveNext();   // is there a current row in A?
        var hasB = right.MoveNext();  // is there a current row in B?

        while (hasA || hasB)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!hasA)
            {
                // A is finished: everything left in B has no partner.
                yield return new(MatchKind.OnlyB, null, right.Current);
                hasB = right.MoveNext();
            }
            else if (!hasB)
            {
                // B is finished: everything left in A has no partner.
                yield return new(MatchKind.OnlyA, left.Current, null);
                hasA = left.MoveNext();
            }
            else
            {
                var comparison = order.CompareKeys(left.Current.Key, right.Current.Key);
                if (comparison == 0 && left.Current.Key is not null)
                {
                    // Same key (and a real key): a match. Consume one row from each side.
                    yield return new(MatchKind.Matched, left.Current, right.Current);
                    hasA = left.MoveNext();
                    hasB = right.MoveNext();
                }
                else if (comparison <= 0)
                {
                    // A is smaller. (comparison == 0 with a null key also lands here: nulls never match.)
                    yield return new(MatchKind.OnlyA, left.Current, null);
                    hasA = left.MoveNext();
                }
                else
                {
                    // B is smaller.
                    yield return new(MatchKind.OnlyB, null, right.Current);
                    hasB = right.MoveNext();
                }
            }
        }
    }
}
