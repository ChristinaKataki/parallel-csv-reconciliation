using System.Globalization;
using CsvReconciliation.Core.Application;

namespace CsvReconciliation.Cli;

/// <summary>The command-line settings, and the code that reads them from the arguments.</summary>
public sealed record CliOptions(string FolderA, string FolderB, string Config, string Output,
    int Threads, char Delimiter, bool HasHeader, int ChunkSize, PairingMode Pairing = PairingMode.Filename)
{
    /// <summary>The text printed by --help.</summary>
    public const string Help = """
        CSV Reconciliation Engine | .NET 10
        Usage:
          reconcile --folder-a <path> --folder-b <path> --config <json> [options]
        Options:
          --output <path>       New output directory (default: ./reconcile-<UTC>-<id>)
          --threads <1..64>    Maximum active workers (default: up to 4)
          --delimiter <char>   CSV delimiter (default: comma; use tab for TSV)
          --no-header          Input CSVs have no header; use Column1, Column2, ...
          --chunk-size <n>     Records per sort chunk, 1..100000 (default: 10000)
          --pairing <mode>     filename (default): Orders.csv with Orders.csv
                               all: every file in A against every file in B
          --help               Show usage
        """;

    /// <summary>
    /// Turns the arguments into options. Throws <see cref="ArgumentException"/> with a readable message
    /// for unknown, duplicated, missing or invalid arguments.
    /// </summary>
    public static CliOptions Parse(string[] args)
    {
        // Every option except --no-header comes as a pair: "--name value".
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var hasHeader = true;
        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (key == "--no-header")
            {
                if (!hasHeader) throw new ArgumentException("Duplicate --no-header.");
                hasHeader = false;
                continue;
            }
            if (key is not ("--folder-a" or "--folder-b" or "--config" or "--output" or "--threads" or "--delimiter" or "--chunk-size" or "--pairing"))
                throw new ArgumentException($"Unknown argument: {key}");
            if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Missing value for {key}.");
            if (!values.TryAdd(key, args[i])) throw new ArgumentException($"Duplicate argument: {key}");
        }

        // Small helpers to read the collected values.
        string Required(string key) => values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"Required argument: {key}");
        int Number(string key, int fallback) => !values.TryGetValue(key, out var value) ? fallback
            : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed
            : throw new ArgumentException($"Expected an integer for {key}.");

        // The delimiter is one character, or the word "tab" (a tab is hard to type on a command line).
        var delimiter = values.GetValueOrDefault("--delimiter", ",");
        var separator = delimiter is "tab" or "\\t" ? '\t' : delimiter.Length == 1 ? delimiter[0]
            : throw new ArgumentException("Delimiter must be one character or 'tab'.");

        var pairing = values.GetValueOrDefault("--pairing", "filename").ToLowerInvariant() switch
        {
            "filename" => PairingMode.Filename,
            "all" => PairingMode.All,
            _ => throw new ArgumentException("--pairing must be 'filename' or 'all'.")
        };

        return new(Required("--folder-a"), Required("--folder-b"), Required("--config"),
            values.GetValueOrDefault("--output", $"reconcile-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"),
            Number("--threads", Math.Clamp(Environment.ProcessorCount, 1, 4)), separator, hasHeader,
            Number("--chunk-size", 10_000), pairing);
    }
}
