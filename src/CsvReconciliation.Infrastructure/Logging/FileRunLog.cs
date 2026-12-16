using CsvReconciliation.Core.Ports;
using CsvReconciliation.Core.Application;

namespace CsvReconciliation.Infrastructure;

/// <summary>
/// Writes <c>reconcile.log</c>. Every line has a UTC timestamp, a level (INFO/WARN/ERROR) and the id of the
/// thread that wrote it. The thread ids are how you can see in the log that work really runs in parallel.
/// </summary>
public sealed class FileRunLog : IRunLog, IDisposable
{
    private readonly object gate = new(); // many workers log at once; the lock keeps each line intact
    private readonly StreamWriter writer;

    /// <summary>Creates the file (fails if it exists) and flushes after each line, so the log survives a crash.</summary>
    public FileRunLog(string path) =>
        writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        // A file name containing a line break must not be able to fake an extra log line.
        message = message.Replace("\r", "\\r").Replace("\n", "\\n");
        lock (gate) writer.WriteLine($"{DateTimeOffset.UtcNow:O} [{level}] thread={Environment.CurrentManagedThreadId} {message}");
    }

    public void Dispose() { lock (gate) writer.Dispose(); }
}
