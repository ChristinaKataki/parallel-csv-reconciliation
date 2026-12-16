using CsvReconciliation.Core.Ports;
using CsvReconciliation.Core.Domain;

namespace CsvReconciliation.Core.Application;

/// <summary>
/// External merge sort: sorts data that is too big for memory by working on small "runs" stored on disk.
/// A run is a list of rows kept in a temporary file, identified by an id.
///
/// How it works:
/// 1. <see cref="Sort"/> sorts one small chunk in memory and writes it back as a sorted run.
/// 2. <see cref="Compact"/> reduces many runs to at most <see cref="FanIn"/> runs, if there are more than that.
/// 3. <see cref="Merge"/> reads up to <see cref="FanIn"/> sorted runs and produces ONE sorted stream of rows,
///    without ever loading the runs into memory (it only keeps the current row of each run).
/// </summary>
public sealed class ExternalRuns(IRunStore store, RecordOrder order)
{
    /// <summary>Maximum number of runs merged at the same time (each open run needs a file handle and a buffer).</summary>
    public const int FanIn = 16;

    /// <summary>Sorts one chunk in memory and returns the id of the sorted run. The unsorted chunk is deleted.</summary>
    public string Sort(string id, CancellationToken token)
    {
        var rows = store.Read(id, token).ToList(); // a chunk is small by design (ChunkSize rows)
        token.ThrowIfCancellationRequested();
        rows.Sort(order);                          // ordered by key, then by original row number
        var sorted = store.Write(rows, token);
        store.Delete(id);
        return sorted;
    }

    /// <summary>
    /// While more than <see cref="FanIn"/> runs remain, merges them in groups of 16 into bigger runs.
    /// Example: 40 runs become 3 runs (16 + 16 + 8 merged). Does nothing when there are 16 runs or fewer.
    /// </summary>
    public IReadOnlyList<string> Compact(IReadOnlyList<string> input, CancellationToken token)
    {
        var current = input.ToList();
        while (current.Count > FanIn)
        {
            var next = new List<string>();
            foreach (var group in current.Chunk(FanIn))
            {
                token.ThrowIfCancellationRequested();
                if (group.Length == 1) { next.Add(group[0]); continue; } // nothing to merge it with
                next.Add(store.Write(Merge(group, token), token));       // write one bigger sorted run
                foreach (var id in group) store.Delete(id);              // the small runs are no longer needed
            }
            current = next;
        }
        return current;
    }

    /// <summary>
    /// K-way merge of sorted runs into one sorted stream. The rows are produced lazily, one at a time.
    /// A priority queue (min-heap) holds the current first row of every run; the smallest one is output next,
    /// and then replaced by the following row of the same run.
    /// </summary>
    public IEnumerable<RecordRow> Merge(IReadOnlyList<string> ids, CancellationToken token)
    {
        if (ids.Count > FanIn) throw new ArgumentException("Too many input runs.", nameof(ids));
        var readers = new List<IEnumerator<RecordRow>>();
        var heap = new PriorityQueue<IEnumerator<RecordRow>, RecordRow>(order);
        try
        {
            // Open every run and put its first row in the heap.
            foreach (var id in ids)
            {
                var reader = store.Read(id, token).GetEnumerator();
                readers.Add(reader);
                if (reader.MoveNext()) heap.Enqueue(reader, reader.Current);
            }

            // Repeatedly take the smallest row, then refill the heap from the run it came from.
            while (heap.TryDequeue(out var reader, out var row))
            {
                token.ThrowIfCancellationRequested();
                yield return row;
                if (reader.MoveNext()) heap.Enqueue(reader, reader.Current);
            }
        }
        finally
        {
            foreach (var reader in readers) reader.Dispose(); // close all run files, even if the caller stops early
        }
    }
}
