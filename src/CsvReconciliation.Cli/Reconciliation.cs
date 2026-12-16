using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;

public record Summary(string File, Counts A, Counts B, long Matched, string? MissingSide,
    string? Error, long ProcessingMilliseconds)
{
    public string Status => Error != null ? "failed" : MissingSide != null ? "missingFile" : "completed";
    public long OnlyInA => A.Valid - Matched;
    public long OnlyInB => B.Valid - Matched;
}

public static class Reconciliation
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Summary[] Run(Options options)
    {
        var clock = Stopwatch.StartNew();
        Directory.CreateDirectory(options.Output);
        using var log = TextWriter.Synchronized(File.CreateText(Path.Combine(options.Output, "reconcile.log")));
        void Log(string message) =>
            log.WriteLine($"{DateTime.UtcNow:O} thread {Environment.CurrentManagedThreadId} {message}");

        Dictionary<string, string> Files(string folder)
        {
            var files = Directory.EnumerateFiles(folder)
                .Where(path => Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
            if (files.Count != 5) Log($"WARN {folder} contains {files.Count} CSVs, expected 5");
            return files;
        }

        Log($"Pairing by filename with up to {options.Threads} workers");
        var a = Files(options.FolderA);
        var b = Files(options.FolderB);
        var names = a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        // Each pair must have a distinct folder inside the report directory.
        foreach (var name in names)
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            if (stem.TrimEnd(' ', '.') == "" ||
                stem.Equals("global-summary.json", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("reconcile.log", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Rename {name} to avoid an invalid report path.");
        }
        var results = new Summary[names.Length];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.Threads };

        // One shared limit for both phases. Each file can be prepared independently.
        var pairs = names.Select(name => (
            Name: name,
            A: new InputFile(a.GetValueOrDefault(name)),
            B: new InputFile(b.GetValueOrDefault(name)))).ToArray();
        var inputs = pairs.SelectMany(pair => new[] { pair.A, pair.B }).ToArray();
        try
        {
            Parallel.ForEach(inputs, parallel, input => input.Read(options, Log));
            Parallel.For(0, names.Length, parallel, i =>
            {
                var pair = pairs[i];
                results[i] = Compare(pair.Name, pair.A, pair.B, options, Log);
            });
        }
        finally
        {
            foreach (var input in inputs) input.Dispose();
        }

        var completed = results.Where(pair => pair.Error == null).ToArray();
        var totals = new
        {
            totalInA = completed.Sum(pair => pair.A.Total),
            totalInB = completed.Sum(pair => pair.B.Total),
            skippedA = completed.Sum(pair => pair.A.Skipped),
            skippedB = completed.Sum(pair => pair.B.Skipped),
            matched = completed.Sum(pair => pair.Matched),
            onlyInA = completed.Sum(pair => pair.OnlyInA),
            onlyInB = completed.Sum(pair => pair.OnlyInB),
            processingMilliseconds = clock.ElapsedMilliseconds
        };
        File.WriteAllText(Path.Combine(options.Output, "global-summary.json"),
            JsonSerializer.Serialize(new { totals, pairs = results }, Json));
        return results;
    }

    static Summary Compare(string name, InputFile a, InputFile b, Options options, Action<string> log)
    {
        var clock = Stopwatch.StartNew();
        log($"Comparing {name}");
        string? missing = a.Missing ? "A" : b.Missing ? "B" : null;
        if (missing != null) log($"WARN {name} missing file in {missing}");
        var stem = Path.GetFileNameWithoutExtension(name);
        string folder = Path.Combine(options.Output, stem);
        Directory.CreateDirectory(folder);
        string? error = a.Error ?? b.Error;
        long matched = 0;
        if (error == null)
        {
            try
            {
                matched = Merge(a, b, folder, options.Delimiter);
            }
            catch (Exception exception)
            {
                error = exception.Message;
                log($"ERROR {name} {error}");
            }
        }

        var result = new Summary(name, a.Counts, b.Counts, matched, missing, error,
            clock.ElapsedMilliseconds + a.ReadMilliseconds + b.ReadMilliseconds);
        File.WriteAllText(Path.Combine(folder, "reconcile-summary.json"), JsonSerializer.Serialize(result, Json));
        log($"Finished {name} {result.Status}");
        return result;
    }

    static long Merge(InputFile a, InputFile b, string folder, string delimiter)
    {
        var columns = a.Headers.Union(b.Headers, StringComparer.OrdinalIgnoreCase).ToArray();
        using var left = a.SortedRows(columns).GetEnumerator();
        using var right = b.SortedRows(columns).GetEnumerator();
        using var matched = Output(folder, delimiter, "matched.csv",
            columns.Select(c => "A." + c).Concat(columns.Select(c => "B." + c)));
        using var onlyA = Output(folder, delimiter, "only-in-folderA.csv", columns);
        using var onlyB = Output(folder, delimiter, "only-in-folderB.csv", columns);

        // Advance the smaller key. Equal, non-empty keys consume one row on each side.
        long count = 0;
        bool hasA = left.MoveNext();
        bool hasB = right.MoveNext();
        while (hasA && hasB)
        {
            var rowA = left.Current;
            var rowB = right.Current;
            int order = string.CompareOrdinal(rowA.Key, rowB.Key);
            if (rowA.Key == null || order < 0)
            {
                Write(onlyA, rowA.Fields);
                hasA = left.MoveNext();
            }
            else if (order > 0)
            {
                Write(onlyB, rowB.Fields);
                hasB = right.MoveNext();
            }
            else
            {
                Write(matched, rowA.Fields.Concat(rowB.Fields));
                count++;
                hasA = left.MoveNext();
                hasB = right.MoveNext();
            }
        }

        // Once one side ends, every remaining row is unmatched.
        while (hasA)
        {
            Write(onlyA, left.Current.Fields);
            hasA = left.MoveNext();
        }
        while (hasB)
        {
            Write(onlyB, right.Current.Fields);
            hasB = right.MoveNext();
        }
        return count;
    }

    static CsvWriter Output(string folder, string delimiter, string file, IEnumerable<string> header)
    {
        var writer = new CsvWriter(File.CreateText(Path.Combine(folder, file)),
            new CsvConfiguration(CultureInfo.InvariantCulture) { Delimiter = delimiter });
        Write(writer, header);
        return writer;
    }

    static void Write(CsvWriter writer, IEnumerable<string> fields)
    {
        foreach (var field in fields) writer.WriteField(field);
        writer.NextRecord();
    }
}
