using System.Collections.Concurrent;
using System.Diagnostics;
using CsvReconciliation.Core.Domain;
using CsvReconciliation.Core.Ports;

namespace CsvReconciliation.Core.Application;

/// <summary>
/// The use case: reconcile every file pair of two folders.
///
/// The work is done in three phases, one after the other. Each phase is a single
/// <c>Parallel.ForEach</c> limited to <c>request.Threads</c> workers, so the worker limit is never exceeded
/// (no parallel loops are nested inside each other).
/// <list type="number">
/// <item><b>Read</b>: both sides of every pair are streamed from disk and cut into small unsorted chunks.</item>
/// <item><b>Sort</b>: the chunks of ALL pairs are sorted in parallel, so even one big pair keeps all workers busy.</item>
/// <item><b>Merge</b>: for each pair, the sorted chunks are merged and joined (A against B) and the results written.</item>
/// </list>
/// Why chunks and a merge? A big file never has to fit in memory: only one chunk (<c>ChunkSize</c> rows) does.
/// The dependencies (file discovery, CSV reading, chunk storage, report writing, logging) are passed in,
/// so this class knows nothing about CSV, disks or JSON.
/// </summary>
public sealed class ReconcileFolders(IFilePairProvider pairs, IRecordReader reader, IRunStore store,
    IReportWriter reports, IRunLog log) : IReconcileFolders
{
    // ---- Small data types used between the phases -------------------------------------------------------------

    /// <summary>What the read phase produces for one side (A or B) of a pair: its columns, row counts and chunk ids.</summary>
    private sealed record Side(string[] Columns, SideSummary Summary, string[] Runs);

    /// <summary>A pair whose two sides were read successfully.</summary>
    private sealed record Prepared(FilePair Pair, Side A, Side B);

    /// <summary>One unit of work of the sort phase: "sort this chunk". The chunk remembers where it came from.</summary>
    private sealed record SortJob(int Pair, bool IsA, int Index, string Run);

    /// <summary>The side of a missing file: no columns, no rows, no chunks.</summary>
    private static readonly Side Empty = new([], new(0, 0, 0), []);

    /// <summary>
    /// Everything the three phases share during one run. Arrays are indexed by pair number, and every worker
    /// writes only to its own slot, so no locking is needed for them.
    /// </summary>
    private sealed class RunState(ReconciliationRequest request, IReadOnlyList<FilePair> files,
        CancellationToken token, RecordOrder order, ExternalRuns runs)
    {
        public ReconciliationRequest Request { get; } = request;
        public IReadOnlyList<FilePair> Files { get; } = files;
        public CancellationToken Token { get; } = token;
        public RecordOrder Order { get; } = order;
        public ExternalRuns Runs { get; } = runs;

        /// <summary>The worker limit, applied to every phase.</summary>
        public ParallelOptions Options { get; } = new() { MaxDegreeOfParallelism = request.Threads, CancellationToken = token };

        /// <summary>Filled by the read phase; stays null for a pair that failed.</summary>
        public Prepared?[] Prepared { get; } = new Prepared?[files.Count];

        /// <summary>The final result of each pair. Every slot is filled when the run ends.</summary>
        public PairSummary?[] Summaries { get; } = new PairSummary?[files.Count];

        /// <summary>Pairs that failed (e.g. unreadable file) with the reason. The only structure written by several workers.</summary>
        public ConcurrentDictionary<int, string> Failures { get; } = new();

        /// <summary>Worker time spent per pair (in ticks), summed over all phases. Used for "processingMilliseconds".</summary>
        public long[] ActiveTicks { get; } = new long[files.Count];
    }

    // ---- The use case -----------------------------------------------------------------------------------------

    public GlobalSummary Execute(ReconciliationRequest request, CancellationToken cancellationToken = default)
    {
        request.Validate();
        var clock = Stopwatch.StartNew();

        // Find the file pairs to compare (by file name, or every A file against every B file).
        var files = pairs.Discover(request.FolderA, request.FolderB, request.Pairing);
        var order = new RecordOrder(request.Rule);
        var state = new RunState(request, files, cancellationToken, order, new ExternalRuns(store, order));

        log.Info($"START mode={ModeName(request.Pairing)} pairs={files.Count} threads={request.Threads} chunkSize={request.ChunkSize} " +
                 $"fields={string.Join('+', request.Rule.Fields)} caseSensitive={request.Rule.CaseSensitive} trim={request.Rule.Trim}");

        ReadPhase(state);
        SortPhase(state);
        MergePhase(state);
        return Summarize(state, clock);
    }

    // ---- Phase 1: read ----------------------------------------------------------------------------------------

    /// <summary>
    /// Every side (A or B) of every pair is its own job. That way the two files of one pair are read at the
    /// same time, and the shared worker limit still holds. Job 2i is side A of pair i, job 2i+1 is side B.
    /// </summary>
    private void ReadPhase(RunState s)
    {
        var sidesA = new Side?[s.Files.Count];
        var sidesB = new Side?[s.Files.Count];

        Parallel.ForEach(Enumerable.Range(0, s.Files.Count * 2), s.Options, job =>
        {
            var timer = Stopwatch.StartNew();
            var i = job / 2;
            var isA = job % 2 == 0;
            var side = isA ? "A" : "B";
            var pair = s.Files[i];
            log.Info($"pair-read START file={pair.Name} side={side}");
            try
            {
                if (s.Failures.ContainsKey(i)) return; // the other side already failed: skip the work
                var path = isA ? pair.A : pair.B;
                if (path is null) log.Warn($"missing file={pair.Name} side={side}");
                (isA ? sidesA : sidesB)[i] = ReadSide(path, s.Request, s.Token); // each job writes its own slot
            }
            catch (Exception ex) when (IsInputFailure(ex))
            {
                // A bad file fails only its own pair. The other pairs carry on.
                s.Failures.TryAdd(i, ex.Message);
                log.Error($"pair-read FAILED file={pair.Name} side={side} error={ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Interlocked.Add(ref s.ActiveTicks[i], timer.Elapsed.Ticks);
                log.Info($"pair-read END file={pair.Name} side={side} elapsedMs={timer.ElapsedMilliseconds}");
            }
        });

        // Single-threaded bookkeeping: failed pairs get their summary now, good pairs move on to the sort phase.
        for (var i = 0; i < s.Files.Count; i++)
        {
            if (s.Failures.TryGetValue(i, out var error))
                s.Summaries[i] = Failed(s.Files[i], TimeSpan.FromTicks(s.ActiveTicks[i]).TotalMilliseconds, error);
            else
                s.Prepared[i] = new(s.Files[i], sidesA[i]!, sidesB[i]!);
        }
    }

    /// <summary>
    /// Streams one CSV file and writes its rows to disk in chunks of at most <c>ChunkSize</c> rows.
    /// Only the current chunk is held in memory. A null path (missing file) gives an empty side.
    /// </summary>
    private Side ReadSide(string? path, ReconciliationRequest request, CancellationToken token)
    {
        if (path is null) return Empty;
        var file = Path.GetFileName(path);

        using var source = reader.Open(path, request.Delimiter, request.HasHeader);
        var columns = source.Columns.ToArray();

        // Find the matching columns once per file. -1 means "this file has no such column".
        var binding = request.Rule.Bind(columns);
        if (binding.Contains(-1))
            log.Warn($"missing matching column file={file} columns={string.Join('|', columns)}; affected rows cannot match");

        var buffer = new List<RecordRow>(Math.Min(request.ChunkSize, 1024)); // the chunk being filled
        var chunks = new List<string>();                                     // ids of the chunks already on disk
        long total = 0, skipped = 0, missingKey = 0;

        foreach (var input in source.Read(token))
        {
            token.ThrowIfCancellationRequested();
            total++;

            // A malformed row (wrong number of fields, bad quotes) is logged and skipped.
            if (input.Values is null)
            {
                skipped++;
                log.Warn($"skipped malformed row file={file} line={input.Number} reason={input.Error}");
                continue;
            }

            // The key is what the matching rule compares. It is null when a key column is missing or empty.
            // Such rows are still kept: they are reported later as unmatched.
            var key = request.Rule.KeyFor(input.Values, binding);
            if (key is null) missingKey++;
            buffer.Add(new(total, input.Values, key));

            // Chunk full: write it to disk and start a new one.
            if (buffer.Count < request.ChunkSize) continue;
            chunks.Add(store.Write(buffer, token));
            buffer.Clear();
        }

        if (buffer.Count > 0) chunks.Add(store.Write(buffer, token)); // the last, partly filled chunk
        if (missingKey > 0) log.Warn($"rows without a usable key file={file} count={missingKey}; reported as unmatched");
        return new(columns, new(total, skipped, missingKey), chunks.ToArray());
    }

    // ---- Phase 2: sort ----------------------------------------------------------------------------------------

    /// <summary>Sorts every chunk of every pair. Each chunk is independent, so this parallelizes very well.</summary>
    private void SortPhase(RunState s)
    {
        Parallel.ForEach(SortJobs(s), s.Options, job =>
        {
            var timer = Stopwatch.StartNew();
            var pair = s.Prepared[job.Pair]!;
            var side = job.IsA ? "A" : "B";
            log.Info($"chunk-sort START file={pair.Pair.Name} side={side} chunk={job.Index}");
            try
            {
                if (s.Failures.ContainsKey(job.Pair)) return; // another chunk of this pair failed: skip
                var sorted = s.Runs.Sort(job.Run, s.Token);
                (job.IsA ? pair.A.Runs : pair.B.Runs)[job.Index] = sorted; // replace the unsorted id with the sorted one
            }
            catch (Exception ex) when (IsInputFailure(ex))
            {
                s.Failures.TryAdd(job.Pair, ex.Message);
                log.Error($"chunk-sort FAILED file={pair.Pair.Name} side={side} chunk={job.Index} error={ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Interlocked.Add(ref s.ActiveTicks[job.Pair], timer.Elapsed.Ticks);
                log.Info($"chunk-sort END file={pair.Pair.Name} side={side} chunk={job.Index} elapsedMs={timer.ElapsedMilliseconds}");
            }
        });
    }

    /// <summary>One job per chunk, taken from all pairs together (not pair by pair).</summary>
    private static IEnumerable<SortJob> SortJobs(RunState s)
    {
        for (var i = 0; i < s.Prepared.Length; i++)
        {
            if (s.Prepared[i] is not { } pair) continue; // this pair failed while reading
            for (var j = 0; j < pair.A.Runs.Length; j++) yield return new(i, true, j, pair.A.Runs[j]);
            for (var j = 0; j < pair.B.Runs.Length; j++) yield return new(i, false, j, pair.B.Runs[j]);
        }
    }

    // ---- Phase 3: merge and join ------------------------------------------------------------------------------

    /// <summary>One job per pair. The merge inside a pair is a single stream, so it stays on one worker.</summary>
    private void MergePhase(RunState s) =>
        Parallel.ForEach(Enumerable.Range(0, s.Files.Count), s.Options, i => MergePair(s, i));

    /// <summary>Merges the sorted chunks of one pair, joins A against B and writes the result files.</summary>
    private void MergePair(RunState s, int i)
    {
        if (s.Prepared[i] is not { } pair) return; // failed in the read phase; its summary already exists

        var timer = Stopwatch.StartNew();
        double ProcessingMs() => TimeSpan.FromTicks(Interlocked.Read(ref s.ActiveTicks[i]) + timer.Elapsed.Ticks).TotalMilliseconds;

        // A chunk failed in the sort phase: report the pair as failed and write no result files.
        if (s.Failures.TryGetValue(i, out var error))
        {
            s.Summaries[i] = Failed(pair.Pair, ProcessingMs(), error);
            return;
        }

        log.Info($"pair-merge START file={pair.Pair.Name}");
        try
        {
            // If there are more than 16 chunks per side, first merge them down to at most 16.
            var a = s.Runs.Compact(pair.A.Runs, s.Token);
            var b = s.Runs.Compact(pair.B.Runs, s.Token);

            // The report writer stages its files in a temporary folder and publishes them only on Complete().
            using var output = reports.Open(pair.Pair.Name, pair.A.Columns, pair.B.Columns, s.Request.Delimiter);

            // The core of the tool: two sorted streams (A and B) are walked side by side.
            long matched = 0, onlyA = 0, onlyB = 0;
            foreach (var match in SortedReconciler.Reconcile(
                         s.Runs.Merge(a, s.Token), s.Runs.Merge(b, s.Token), s.Order, s.Token))
            {
                output.Write(match);
                switch (match.Kind)
                {
                    case MatchKind.Matched: matched++; break;
                    case MatchKind.OnlyA: onlyA++; break;
                    case MatchKind.OnlyB: onlyB++; break;
                }
            }

            // Safety net: every valid row must have been counted exactly once on each side.
            if (matched + onlyA != pair.A.Summary.Valid || matched + onlyB != pair.B.Summary.Valid)
                throw new InvalidDataException("Reconciliation count invariant failed.");

            foreach (var id in a.Concat(b)) store.Delete(id); // chunks are no longer needed

            var summary = new PairSummary(pair.Pair.Name, Missing(pair.Pair) is null ? "completed" : "missingFile",
                Missing(pair.Pair), pair.A.Summary, pair.B.Summary, matched, onlyA, onlyB, ProcessingMs(), null);
            output.Complete(summary); // publish this pair's files
            s.Summaries[i] = summary;
            log.Info($"pair-merge RESULT file={pair.Pair.Name} matched={matched} onlyA={onlyA} onlyB={onlyB}");
        }
        catch (Exception ex) when (IsInputFailure(ex))
        {
            s.Summaries[i] = Failed(pair.Pair, ProcessingMs(), ex.Message);
            log.Error($"pair-merge FAILED file={pair.Pair.Name} error={ex.GetType().Name}: {ex.Message}");
        }
        finally { log.Info($"pair-merge END file={pair.Pair.Name} elapsedMs={timer.ElapsedMilliseconds}"); }
    }

    // ---- Summary ----------------------------------------------------------------------------------------------

    /// <summary>Runs after all workers have finished, on the calling thread: adds up the per-pair results.</summary>
    private GlobalSummary Summarize(RunState s, Stopwatch clock)
    {
        var result = s.Summaries.Select(x => x ?? throw new InvalidOperationException("Missing pair outcome.")).ToArray();
        foreach (var failed in result.Where(x => x.Status == "failed")) reports.WriteFailure(failed);

        // Totals only include pairs that finished; failed pairs have no counts.
        var ok = result.Where(x => x.Status != "failed").ToArray();
        var request = s.Request;
        var global = new GlobalSummary(ModeName(request.Pairing), request.Threads, request.ChunkSize, request.Rule.Fields.ToArray(),
            request.Rule.CaseSensitive, request.Rule.Trim, request.Delimiter.ToString(), request.HasHeader,
            ok.Sum(x => x.TotalInA!.Value), ok.Sum(x => x.TotalInB!.Value),
            ok.Sum(x => x.A!.Skipped), ok.Sum(x => x.B!.Skipped),
            ok.Sum(x => x.Matched!.Value), ok.Sum(x => x.OnlyInA!.Value), ok.Sum(x => x.OnlyInB!.Value),
            result.Count(x => x.MissingSide is not null), result.Count(x => x.Status == "failed"),
            clock.Elapsed.TotalMilliseconds, result);

        reports.WriteGlobal(global);
        log.Info($"END matched={global.Matched} onlyA={global.OnlyInA} onlyB={global.OnlyInB} " +
                 $"missingFiles={global.MissingFiles} failed={global.FailedPairs} elapsedMs={clock.ElapsedMilliseconds}");
        return global;
    }

    // ---- Small helpers ----------------------------------------------------------------------------------------

    /// <summary>The name written to the log and the summary for a pairing mode.</summary>
    private static string ModeName(PairingMode mode) => mode == PairingMode.All ? "all-vs-all" : "filename";

    /// <summary>"A" or "B" if that side's file is missing, otherwise null.</summary>
    private static string? Missing(FilePair pair) => pair.A is null ? "A" : pair.B is null ? "B" : null;

    private static PairSummary Failed(FilePair pair, double ms, string error) =>
        new(pair.Name, "failed", Missing(pair), null, null, null, null, null, ms, error);

    /// <summary>Errors caused by the input (unreadable or invalid file). They fail one pair, not the whole run.</summary>
    private static bool IsInputFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException;
}
