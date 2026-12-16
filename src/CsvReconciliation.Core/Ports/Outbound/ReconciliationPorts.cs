using CsvReconciliation.Core.Application;
using CsvReconciliation.Core.Domain;

namespace CsvReconciliation.Core.Ports;

// Outbound ports: what the Core needs from the outside world.
// The Core only knows these interfaces; the Infrastructure project provides the real implementations
// (CSV files, temporary files on disk, report files, a log file). This keeps the Core free of file and CSV details.

/// <summary>Finds which files to compare.</summary>
public interface IFilePairProvider
{
    /// <summary>Lists the file pairs of the two folders, according to the pairing mode.</summary>
    IReadOnlyList<FilePair> Discover(string folderA, string folderB, PairingMode mode);
}

/// <summary>An open input file. Read it once, from start to end.</summary>
public interface IRecordSource : IDisposable
{
    /// <summary>The column names (from the header, or Column1, Column2, ... when there is no header).</summary>
    IReadOnlyList<string> Columns { get; }

    /// <summary>Returns the rows one by one, without loading the whole file. Malformed rows have no Values.</summary>
    IEnumerable<InputRow> Read(CancellationToken cancellationToken);
}

/// <summary>Opens an input file as a stream of rows.</summary>
public interface IRecordReader
{
    IRecordSource Open(string source, char delimiter, bool hasHeader);
}

/// <summary>Temporary storage for chunks of rows ("runs") while sorting. Each run is identified by an id.</summary>
public interface IRunStore
{
    /// <summary>Stores the rows and returns the id of the new run.</summary>
    string Write(IEnumerable<RecordRow> rows, CancellationToken cancellationToken);

    /// <summary>Reads a run back, one row at a time.</summary>
    IEnumerable<RecordRow> Read(string id, CancellationToken cancellationToken);

    void Delete(string id);
}

/// <summary>The output of one file pair: matched / only-in-A / only-in-B files and the pair summary.</summary>
public interface IPairReport : IDisposable
{
    /// <summary>Writes one result row to the right output file.</summary>
    void Write(Match match);

    /// <summary>Writes the summary and publishes the pair's files. If never called, nothing is published.</summary>
    void Complete(PairSummary summary);
}

/// <summary>Creates the output files.</summary>
public interface IReportWriter
{
    /// <summary>Starts the report of one pair. The column lists of both sides are used to build the output columns.</summary>
    IPairReport Open(string pairName, IReadOnlyList<string> columnsA, IReadOnlyList<string> columnsB, char delimiter);

    /// <summary>Writes the summary of a pair that failed (there are no CSV files for it).</summary>
    void WriteFailure(PairSummary summary);

    /// <summary>Writes the summary of the whole run.</summary>
    void WriteGlobal(GlobalSummary summary);
}

/// <summary>The run log. Must be safe to call from several threads at once.</summary>
public interface IRunLog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}
