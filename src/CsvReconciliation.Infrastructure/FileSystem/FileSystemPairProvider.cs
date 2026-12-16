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
