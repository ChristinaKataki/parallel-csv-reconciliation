using CsvReconciliation.Core.Domain;

namespace CsvReconciliation.Core.Application;

/// <summary>How the files of the two folders are paired.</summary>
public enum PairingMode
{
    /// <summary>Orders.csv in A is compared with Orders.csv in B (the default).</summary>
    Filename,

    /// <summary>Every file in A is compared with every file in B.</summary>
    All
}

/// <summary>Everything the use case needs to know to run: the folders, the matching rule and the settings.</summary>
public sealed record ReconciliationRequest(string FolderA, string FolderB, MatchingRule Rule,
    int Threads = 4, char Delimiter = ',', bool HasHeader = true, int ChunkSize = 10_000,
    PairingMode Pairing = PairingMode.Filename)
{
    /// <summary>Throws <see cref="ArgumentException"/> if a setting is out of range.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(FolderA);
        ArgumentException.ThrowIfNullOrWhiteSpace(FolderB);
        ArgumentNullException.ThrowIfNull(Rule);
        if (Threads is < 1 or > 64) throw new ArgumentException("Threads must be between 1 and 64.");
        if (ChunkSize is < 1 or > 100_000) throw new ArgumentException("Chunk size must be between 1 and 100000.");
        if (Delimiter is '\r' or '\n' or '\0' or '"') throw new ArgumentException("Invalid CSV delimiter.");
    }
}

/// <summary>Two files to compare. A or B is null when the file exists only on the other side.</summary>
public sealed record FilePair(string Name, string? A, string? B);

/// <summary>
/// One row as read from a CSV file. <see cref="Values"/> is null when the row is malformed,
/// and then <see cref="Error"/> says why. <see cref="Number"/> is the line/row number in the file.
/// </summary>
public sealed record InputRow(long Number, string[]? Values, string? Error = null);

/// <summary>Row counts for one side of a pair.</summary>
/// <param name="Total">Every row read, including malformed ones.</param>
/// <param name="Skipped">Malformed rows that were skipped.</param>
/// <param name="MissingKey">Valid rows whose key is empty or whose key column is missing (they can never match).</param>
public sealed record SideSummary(long Total, long Skipped, long MissingKey)
{
    /// <summary>Rows that were kept: <c>Total - Skipped</c>.</summary>
    public long Valid => Total - Skipped;
}

/// <summary>The result for one file pair. This is what ends up in <c>reconcile-summary.json</c>.</summary>
/// <param name="Status">"completed", "missingFile" (one side absent) or "failed".</param>
/// <param name="MissingSide">"A" or "B" when that file is absent, otherwise null.</param>
public sealed record PairSummary(string File, string Status, string? MissingSide,
    SideSummary? A, SideSummary? B, long? Matched, long? OnlyInA, long? OnlyInB,
    double ProcessingMilliseconds, string? Error)
{
    public long? TotalInA => A?.Total;
    public long? TotalInB => B?.Total;
}

/// <summary>The result of the whole run: the settings used, the totals over all pairs, and each pair's summary.</summary>
public sealed record GlobalSummary(string PairingMode, int DegreeOfParallelism, int ChunkSize,
    string[] MatchingFields, bool CaseSensitive, bool Trim, string Delimiter, bool HasHeader,
    long TotalInA, long TotalInB, long SkippedA, long SkippedB, long Matched, long OnlyInA, long OnlyInB,
    int MissingFiles, int FailedPairs, double ProcessingMilliseconds, IReadOnlyList<PairSummary> Pairs);
