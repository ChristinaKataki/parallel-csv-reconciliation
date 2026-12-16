using CsvReconciliation.Core.Ports;
using CsvReconciliation.Core.Application;

namespace CsvReconciliation.Infrastructure;

/// <summary>Finds the CSV files of the two folders and decides which ones are compared with each other.</summary>
public sealed class FileSystemPairProvider(IRunLog log) : IFilePairProvider
{
    public IReadOnlyList<FilePair> Discover(string folderA, string folderB, PairingMode mode)
    {
        var a = Scan(folderA);
        var b = Scan(folderB);

        // The task expects five files per folder. Anything else is only a warning: we continue with what we found.
        if (a.Count != 5 || b.Count != 5)
            log.Warn($"expected five CSVs per folder; found A={a.Count} B={b.Count}; continuing with discovered files");

        var pairs = PairFiles(a, b, mode);
        // Check before workers start writing. Two different pairs can produce the
        // same folder if a filename already contains the "__vs__" separator.
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "reconcile.log", "global-summary.json", "global-summary.json.tmp", "report.html"
        };
        foreach (var pair in pairs)
        {
            var folder = FileReportWriter.FolderFor(pair.Name);
            if (folder.Length == 0 || folder.EndsWith('.') || folder.EndsWith(' ') || !folders.Add(folder))
                throw new InvalidDataException($"Invalid or conflicting report folder '{folder}'. Rename the input CSV files.");
        }
        return pairs;
    }

    private static FilePair[] PairFiles(Dictionary<string, string> a, Dictionary<string, string> b, PairingMode mode)
    {
        // Mode "all": every A file against every B file. Orders.csv x Invoices.csv is named "Orders__vs__Invoices.csv",
        // and that name is also used for its output folder.
        if (mode == PairingMode.All)
            return (from x in a.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
                    from y in b.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
                    select new FilePair($"{Path.GetFileNameWithoutExtension(x.Key)}__vs__{Path.GetFileNameWithoutExtension(y.Key)}.csv",
                        x.Value, y.Value)).ToArray();

        // Mode "filename" (default): same name in both folders. A name found on one side only gives a pair with a
        // null path on the other side, which is later reported as a "missing file".
        return a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => new FilePair(name, a.GetValueOrDefault(name), b.GetValueOrDefault(name)))
            .ToArray();
    }

    /// <summary>Returns file name -> full path for the .csv files directly inside the folder (no sub-folders).</summary>
    private static Dictionary<string, string> Scan(string directory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (!string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase)) continue;
            if (!result.TryAdd(Path.GetFileName(path), path))
                throw new InvalidDataException("Ambiguous CSV filenames differing only by case.");
        }
        return result;
    }
}
