using System.Diagnostics;
using CsvReconciliation.Core.Domain;
using CsvReconciliation.Core.Ports;

namespace CsvReconciliation.Core.Application;

public sealed class ReconcileFolders(IFilePairProvider pairs, IRecordReader reader, IRunStore store,
    IReportWriter reports, IRunLog log) : IReconcileFolders
{
    public GlobalSummary Execute(ReconciliationRequest request, CancellationToken cancellationToken = default)
    {
        request.Validate();
        var clock = Stopwatch.StartNew();
        var files = pairs.Discover(request.FolderA, request.FolderB, request.Pairing);
        var work = files.Select(file => new PairWork(file)).ToArray();
        var order = new RecordOrder(request.Rule);
        var runs = new ExternalRuns(store, order);
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = request.Threads,
            CancellationToken = cancellationToken
        };

        log.Info($"START mode={ModeName(request.Pairing)} pairs={files.Count} threads={request.Threads} chunkSize={request.ChunkSize} " +
                 $"fields={string.Join('+', request.Rule.Fields)} caseSensitive={request.Rule.CaseSensitive} trim={request.Rule.Trim}");

        // Each loop finishes before the next starts. All three share the same worker limit.
        var inputs = work.SelectMany(pair => new[] { pair.A, pair.B }).ToArray();
        Parallel.ForEach(inputs, options, input =>
        {
            RunJob(input.Pair, "pair-read", $"side={input.Label}", _ =>
            {
                ReadSide(input, request, cancellationToken);
            });
        });

        Parallel.ForEach(SortJobs(inputs), options, job =>
        {
            var (input, index) = job;
            RunJob(input.Pair, "chunk-sort", $"side={input.Label} chunk={index}", _ =>
            {
                input.Runs[index] = runs.Sort(input.Runs[index], cancellationToken);
            });
        });

        Parallel.ForEach(work, options, pair =>
        {
            if (pair.Error == null)
            {
                RunJob(pair, "pair-merge", "", timer =>
                {
                    pair.Result = MergePair(pair, runs, order, request.Delimiter, timer, cancellationToken);
                });
            }
            if (pair.Error != null)
                pair.Result = Failed(pair.File, pair.Milliseconds, pair.Error);
        });

        var results = work.Select(pair => pair.Result ?? throw new InvalidOperationException("Missing pair outcome."));
        return Summarize(results.ToArray(), request, clock);
    }

    private sealed class Side(PairWork pair, string label, string? path)
    {
        public PairWork Pair { get; } = pair;
        public string Label { get; } = label;
        public string? Path { get; } = path;
        public string[] Columns { get; set; } = [];
        public SideSummary Summary { get; set; } = new(0, 0, 0);
        public string[] Runs { get; set; } = [];
    }

    private sealed class PairWork
    {
        public PairWork(FilePair file)
        {
            File = file;
            A = new Side(this, "A", file.A);
            B = new Side(this, "B", file.B);
        }

        public FilePair File { get; }
        public Side A { get; }
        public Side B { get; }
        public PairSummary? Result { get; set; }

        // Several workers can finish chunks of the same pair simultaneously.
        public volatile string? Error;
        public long ActiveTicks;
        public double Milliseconds => TimeSpan.FromTicks(ActiveTicks).TotalMilliseconds;
    }

    // A worker replaces only its own chunk. The next phase sees all sorted chunks.
    private static IEnumerable<(Side Input, int Index)> SortJobs(Side[] inputs)
    {
        foreach (var input in inputs)
        {
            if (input.Pair.Error != null) continue;
            for (int i = 0; i < input.Runs.Length; i++)
                yield return (input, i);
        }
    }

    // Log and time each job consistently. Keep the first failure and let other pairs continue.
    private void RunJob(PairWork pair, string phase, string details, Action<Stopwatch> action)
    {
        var timer = Stopwatch.StartNew();
        var label = $"file={pair.File.Name}" + (details.Length == 0 ? "" : " " + details);
        log.Info($"{phase} START {label}");
        try
        {
            if (pair.Error == null) action(timer);
        }
        catch (Exception ex) when (IsInputFailure(ex))
        {
            Interlocked.CompareExchange(ref pair.Error, ex.Message, null);
            log.Error($"{phase} FAILED {label} error={ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Add(ref pair.ActiveTicks, timer.Elapsed.Ticks);
            log.Info($"{phase} END {label} elapsedMs={timer.ElapsedMilliseconds}");
        }
    }

    private void ReadSide(Side side, ReconciliationRequest request, CancellationToken token)
    {
        var path = side.Path;
        if (path is null)
        {
            log.Warn($"missing file={side.Pair.File.Name} side={side.Label}");
            return;
        }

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
        side.Columns = columns;
        side.Summary = new(total, skipped, missingKey);
        side.Runs = chunks.ToArray();
    }

    private PairSummary MergePair(PairWork pair, ExternalRuns runs, RecordOrder order,
        char delimiter, Stopwatch timer, CancellationToken token)
    {
        // If there are more than 16 chunks per side, first merge them down to at most 16.
        var a = runs.Compact(pair.A.Runs, token);
        var b = runs.Compact(pair.B.Runs, token);

        // The report writer stages its files in a temporary folder and publishes them only on Complete().
        using var output = reports.Open(pair.File.Name, pair.A.Columns, pair.B.Columns, delimiter);

        // The core of the tool: two sorted streams (A and B) are walked side by side.
        long matched = 0, onlyA = 0, onlyB = 0;
        foreach (var match in SortedReconciler.Reconcile(
                     runs.Merge(a, token), runs.Merge(b, token), order, token))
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

        var missing = Missing(pair.File);
        var status = missing is null ? "completed" : "missingFile";
        var summary = new PairSummary(pair.File.Name, status, missing, pair.A.Summary, pair.B.Summary,
            matched, onlyA, onlyB, pair.Milliseconds + timer.Elapsed.TotalMilliseconds, null);
        output.Complete(summary); // publish this pair's files
        log.Info($"pair-merge RESULT file={pair.File.Name} matched={matched} onlyA={onlyA} onlyB={onlyB}");
        return summary;
    }

    private GlobalSummary Summarize(PairSummary[] result, ReconciliationRequest request, Stopwatch clock)
    {
        foreach (var failed in result.Where(x => x.Status == "failed")) reports.WriteFailure(failed);

        // Totals only include pairs that finished; failed pairs have no counts.
        var ok = result.Where(x => x.Status != "failed").ToArray();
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
