using CsvReconciliation.Core.Ports;
using System.Text.Json;
using CsvReconciliation.Core.Application;
using CsvReconciliation.Core.Domain;

namespace CsvReconciliation.Infrastructure;

/// <summary>
/// Keeps the chunks ("runs") of rows in temporary files, one file per run.
/// Each row is one line of JSON, so any CSV content (commas, quotes, line breaks) is stored without ambiguity.
/// Every run gets its own random id and file, so several workers can use the store at the same time.
/// </summary>
public sealed class DiskRunStore : IRunStore
{
    private readonly string directory;

    public DiskRunStore(string directory)
    {
        this.directory = directory;
        Directory.CreateDirectory(directory);
    }

    /// <summary>Writes the rows to a new file and returns its id. A half-written file is deleted on error.</summary>
    public string Write(IEnumerable<RecordRow> rows, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var path = PathFor(id);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
            using var writer = new StreamWriter(stream);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteLine(JsonSerializer.Serialize(row));
            }
            return id;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    /// <summary>Reads a run back one row at a time, so a whole run is never held in memory by the reader.</summary>
    public IEnumerable<RecordRow> Read(string id, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(PathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RecordRow? row;
            try { row = JsonSerializer.Deserialize<RecordRow>(line); }
            catch (JsonException) { throw new InvalidDataException("Invalid temporary sort record."); }
            yield return row ?? throw new InvalidDataException("Missing temporary sort record.");
        }
    }

    public void Delete(string id) => File.Delete(PathFor(id));

    private string PathFor(string id) => Path.Combine(directory, id + ".jsonl");
}
