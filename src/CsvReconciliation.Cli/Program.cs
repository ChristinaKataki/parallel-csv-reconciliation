using CsvReconciliation.Core.Ports;
using CsvReconciliation.Core.Application;
using CsvReconciliation.Infrastructure;

namespace CsvReconciliation.Cli;

/// <summary>The command-line entry point: reads the arguments, wires the pieces together, runs, prints the result.</summary>
public static class Program
{
    /// <summary>Connects Ctrl+C to a cancellation token, so the run stops cleanly instead of being killed.</summary>
    public static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += handler;
        try { return Run(args, Console.Out, Console.Error, cancellation.Token); }
        finally { Console.CancelKeyPress -= handler; }
    }

    /// <summary>
    /// Runs the tool and returns the exit code: 0 = the run finished (even if records were unmatched or files missing),
    /// 1 = invalid arguments or at least one pair failed, 130 = cancelled.
    /// The output streams are parameters so the tests can call this method directly.
    /// </summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token = default)
    {
        if (args.Length == 1 && (args[0] is "--help" or "-h")) { stdout.WriteLine(CliOptions.Help); return 0; }

        string? workspace = null;  // temporary folder for the chunks; always removed at the end
        FileRunLog? log = null;
        try
        {
            // 1. Read and check the settings.
            var options = CliOptions.Parse(args);
            var request = new ReconciliationRequest(Path.GetFullPath(options.FolderA), Path.GetFullPath(options.FolderB),
                JsonMatchingRuleLoader.Load(options.Config), options.Threads, options.Delimiter, options.HasHeader,
                options.ChunkSize, options.Pairing);
            request.Validate();
            if (!Directory.Exists(request.FolderA) || !Directory.Exists(request.FolderB)) throw new ArgumentException("Both input folders must exist.");

            // 2. Prepare the output. It must be a NEW folder, so an earlier run is never overwritten.
            var output = Path.GetFullPath(options.Output);
            if (Directory.Exists(output) || File.Exists(output)) throw new ArgumentException("Output path must not already exist.");
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(output);
            log = new FileRunLog(Path.Combine(output, "reconcile.log"));
            workspace = Path.Combine(output, ".work-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);

            // 3. Wire the pieces together (the "composition root"): this is the one place that chooses the real
            //    implementations. The engine itself only knows the interfaces.
            IReconcileFolders engine = new ReconcileFolders(new FileSystemPairProvider(log), new CsvRecordReader(),
                new DiskRunStore(workspace), new FileReportWriter(output, workspace), log);

            // 4. Run, then print a short result to the console.
            var summary = engine.Execute(request, token);
            stdout.WriteLine($"Reconciliation | {summary.Pairs.Count} file pairs | {summary.DegreeOfParallelism} workers");
            stdout.WriteLine($"Matched: {summary.Matched:N0} | Only A: {summary.OnlyInA:N0} | Only B: {summary.OnlyInB:N0}");
            stdout.WriteLine($"Skipped: {summary.SkippedA + summary.SkippedB:N0} | Missing files: {summary.MissingFiles} | Failed pairs: {summary.FailedPairs}");
            foreach (var pair in summary.Pairs)
                stdout.WriteLine($"  {pair.File,-30} {pair.Status,-12} matched={pair.Matched?.ToString() ?? "-"} onlyA={pair.OnlyInA?.ToString() ?? "-"} onlyB={pair.OnlyInB?.ToString() ?? "-"}");
            stdout.WriteLine($"Elapsed: {summary.ProcessingMilliseconds:N0} ms | Output: {output}");

            // Missing files, skipped rows and unmatched records are results to report, not failures of the run.
            return summary.FailedPairs > 0 ? 1 : 0;
        }
        catch (OperationCanceledException) { log?.Warn("run cancelled"); stderr.WriteLine("Cancelled."); return 130; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Expected problems (bad arguments, unreadable config...): a clear message, no stack trace.
            log?.Error($"{ex.GetType().Name}: {ex.Message}");
            stderr.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            // Always remove the temporary chunk files and close the log, whatever happened.
            if (workspace is not null && Directory.Exists(workspace))
            {
                try { Directory.Delete(workspace, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { log?.Warn("temporary workspace cleanup failed"); stderr.WriteLine("Warning: remove the temporary workspace manually."); }
            }
            log?.Dispose();
        }
    }
}
