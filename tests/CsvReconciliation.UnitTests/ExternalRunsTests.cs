using CsvReconciliation.Core.Application;
using CsvReconciliation.Core.Domain;
using CsvReconciliation.Infrastructure;

namespace CsvReconciliation.UnitTests;

/// <summary>Unit test for the external merge sort.</summary>
public sealed class ExternalRunsTests
{
    // 300 one-row runs are far more than the fan-in of 16, so Compact must merge in several rounds.
    // The final merge must return all rows in the exact order of an ordinary in-memory sort,
    // and only the compacted runs may remain on disk (no leftovers).
    [Fact]
    public void BoundedFanInMergeSortsAcrossSeveralPasses()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DiskRunStore(directory);
            var order = new RecordOrder(new MatchingRule(["Id"]));
            var engine = new ExternalRuns(store, order);
            var rows = Enumerable.Range(1, 300).Reverse().Select(i => new RecordRow(i, [$"{i % 7}"], [$"{i % 7}"])).ToArray();
            var ids = rows.Select(row => engine.Sort(store.Write([row], default), default)).ToArray();
            var compacted = engine.Compact(ids, default);
            Assert.InRange(compacted.Count, 1, ExternalRuns.FanIn);
            Assert.Equal(rows.OrderBy(r => r, order).Select(r => r.Sequence), engine.Merge(compacted, default).Select(r => r.Sequence));
            Assert.Equal(compacted.Count, Directory.GetFiles(directory).Length);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
