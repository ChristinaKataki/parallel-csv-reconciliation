using CsvReconciliation.Core.Ports;
using System.Globalization;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;
using CsvReconciliation.Core.Application;
using CsvReconciliation.Core.Domain;

namespace CsvReconciliation.Infrastructure;

/// <summary>
/// Writes all output files into the output folder:
/// <code>
/// global-summary.json, report.html
/// &lt;PairName&gt;/matched.csv, only-in-folderA.csv, only-in-folderB.csv, reconcile-summary.json
/// </code>
/// </summary>
public sealed class FileReportWriter(string outputDirectory, string workspace) : IReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Output folder name of a pair: the file name without ".csv" (Invoices.csv gives Invoices).</summary>
    public static string FolderFor(string pairName) => Path.GetFileNameWithoutExtension(pairName);

    public IPairReport Open(string pairName, IReadOnlyList<string> columnsA, IReadOnlyList<string> columnsB, char delimiter)
        => new PairReport(outputDirectory, workspace, pairName, columnsA, columnsB, delimiter);

    /// <summary>A failed pair has no CSV output, only a summary that explains the error.</summary>
    public void WriteFailure(PairSummary summary)
    {
        var folder = Path.Combine(outputDirectory, FolderFor(summary.File));
        Directory.CreateDirectory(folder);
        WriteJson(Path.Combine(folder, "reconcile-summary.json"), summary);
    }

    public void WriteGlobal(GlobalSummary summary)
    {
        WriteJson(Path.Combine(outputDirectory, "global-summary.json"), summary);
        File.WriteAllText(Path.Combine(outputDirectory, "report.html"), HtmlReportBuilder.Build(summary));
    }

    /// <summary>Writes to a ".tmp" file first and renames it, so a half-written JSON file is never left behind.</summary>
    private static void WriteJson<T>(string path, T value)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions) + Environment.NewLine);
        WithRetry(() => File.Move(temporary, path));
    }

    /// <summary>
    /// Runs a rename, and tries again (up to 5 times, with a growing pause) if it fails with an I/O or "access denied" error.
    /// On Windows, antivirus software or the search indexer can briefly hold files that were just written,
    /// which makes renaming them fail for a few milliseconds. Without this retry, a pair could randomly fail.
    /// </summary>
    private static void WithRetry(Action rename)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { rename(); return; }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }

    /// <summary>
    /// The three CSV files of one pair. They are written into a temporary folder and moved into place only in
    /// <see cref="Complete"/>, so a pair that fails halfway never leaves partial output.
    /// </summary>
    private sealed class PairReport : IPairReport
    {
        private readonly string staging;      // temporary folder being written
        private readonly string destination;  // final folder, e.g. output/Invoices
        private readonly CsvWriter matched;
        private readonly CsvWriter onlyA;
        private readonly CsvWriter onlyB;
        private readonly int[] mapA;          // where each output column sits in an A row (-1 = A has no such column)
        private readonly int[] mapB;          // the same for B
        private bool closed;
        private bool published;

        public PairReport(string output, string workspace, string name, IReadOnlyList<string> a, IReadOnlyList<string> b, char delimiter)
        {
            destination = Path.Combine(output, FolderFor(name));
            staging = Path.Combine(workspace, "report-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);

            // Output columns = all columns of A, then those of B not already in A (names compared ignoring case).
            // Files with different headers therefore still work: a column one side lacks is written empty.
            var union = a.Union(b, StringComparer.OrdinalIgnoreCase).ToArray();
            mapA = Map(union, a);
            mapB = Map(union, b);

            var opened = new List<CsvWriter>();
            try
            {
                matched = OpenCsv("matched.csv");
                onlyA = OpenCsv("only-in-folderA.csv");
                onlyB = OpenCsv("only-in-folderB.csv");
                if (union.Length != 0)
                {
                    // matched.csv shows both sides next to each other: A.col1, A.col2, ..., B.col1, B.col2, ...
                    WriteRow(matched, union.Select(c => "A." + c).Concat(union.Select(c => "B." + c)));
                    WriteRow(onlyA, union);
                    WriteRow(onlyB, union);
                }
            }
            catch
            {
                foreach (var writer in opened) writer.Dispose();
                Directory.Delete(staging, recursive: true);
                throw;
            }

            CsvWriter OpenCsv(string file)
            {
                var writer = new CsvWriter(new StreamWriter(Path.Combine(staging, file)), new CsvConfiguration(CultureInfo.InvariantCulture)
                { Delimiter = delimiter.ToString() });
                opened.Add(writer);
                return writer;
            }
        }

        /// <summary>Sends one comparison result to the right file.</summary>
        public void Write(Match match)
        {
            switch (match.Kind)
            {
                case MatchKind.Matched:
                    WriteRow(matched, Project(match.A!, mapA).Concat(Project(match.B!, mapB)));
                    break;
                case MatchKind.OnlyA: WriteRow(onlyA, Project(match.A!, mapA)); break;
                case MatchKind.OnlyB: WriteRow(onlyB, Project(match.B!, mapB)); break;
            }
        }

        /// <summary>Everything was written: close the files, add the summary and move the folder into place.</summary>
        public void Complete(PairSummary summary)
        {
            CloseWriters();
            WriteJson(Path.Combine(staging, "reconcile-summary.json"), summary);
            WithRetry(() => Directory.Move(staging, destination)); // publish the whole pair at once
            published = true;
        }

        /// <summary>If the pair was never completed (an error happened), the temporary folder is removed.</summary>
        public void Dispose()
        {
            try { CloseWriters(); }
            finally { if (!published && Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        }

        private void CloseWriters()
        {
            if (closed) return;
            closed = true;
            try { matched.Dispose(); }
            finally { try { onlyA.Dispose(); } finally { onlyB.Dispose(); } }
        }

        /// <summary>For every output column, the index of the same-named column in one side's file (or -1).</summary>
        private static int[] Map(string[] union, IReadOnlyList<string> columns) => union.Select(name =>
        {
            for (var i = 0; i < columns.Count; i++)
                if (StringComparer.OrdinalIgnoreCase.Equals(name, columns[i])) return i;
            return -1;
        }).ToArray();

        /// <summary>Arranges one row's values into the output column order; missing columns become empty strings.</summary>
        private static IEnumerable<string> Project(RecordRow row, int[] map) => map.Select(i => i < 0 ? "" : row.Values[i]);

        private static void WriteRow(CsvWriter writer, IEnumerable<string> values)
        {
            foreach (var value in values) writer.WriteField(value);
            writer.NextRecord();
        }
    }
}
