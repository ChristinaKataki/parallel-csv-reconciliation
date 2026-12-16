using CsvReconciliation.Core.Application;

namespace CsvReconciliation.Core.Ports;

/// <summary>
/// Inbound port: the single thing this library can do. Any front end (the command line, a test, a web service)
/// calls it the same way.
/// </summary>
public interface IReconcileFolders
{
    /// <summary>Compares the files of the two folders and writes the reports. Throws <see cref="OperationCanceledException"/> if cancelled.</summary>
    GlobalSummary Execute(ReconciliationRequest request, CancellationToken cancellationToken = default);
}
