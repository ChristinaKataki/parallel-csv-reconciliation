# Requirements mapping

| Requirement | Where |
|---|---|
| Two folders, five CSVs each | `FileSystemPairProvider`; a different count logs a warning and continues |
| JSON rule: single or composite field, case sensitivity, trim | `MatchingRule`, `JsonMatchingRuleLoader`, `samples/config/`, `MatchingTests` |
| Optional settings: output, threads, delimiter, header | `CliOptions`, `ReconciliationRequest` |
| Pair by filename; report missing files and continue | `FileSystemPairProvider`, `missingFile` status, integration test |
| Parallel file pairs | Phases 1 and 3 in `ReconcileFolders` |
| Streaming and workers within a pair | Chunked reads to disk, parallel chunk sorting, streaming k-way merge (`ExternalRuns`, `SortedReconciler`) |
| Degree of parallelism and thread safety | One `Parallel.ForEach` per phase with `MaxDegreeOfParallelism`; per-pair writers; locked log; worker cap asserted in the integration test |
| `matched.csv`, `only-in-folderA.csv`, `only-in-folderB.csv`, `reconcile-summary.json` | `FileReportWriter` |
| Global summary and per-file breakdown | `global-summary.json` (`GlobalSummary`) |
| Log with timestamps, warnings and errors | `FileRunLog` (`reconcile.log`) |
| Malformed rows logged and skipped | `CsvRecordReader`, `ReconcileFolders.ReadSide` |
| Different headers: match on configured fields; missing columns empty | Union schema in `FileReportWriter` |
| Failed file reads logged | `pair-read FAILED` / `pair-merge FAILED` entries with the error message |
| Unit tests: rule parsing, normalization, small-file reconciliation | `MatchingTests`, `CsvReaderTests`, `ExternalRunsTests` |
| Integration test on a 5-file fixture | `EndToEndTests` (1 and 4 workers; all 15 expected CSVs and counts) |
| Optional all-against-all mode | `--pairing all`; the log records `mode=all-vs-all` (`AllPairingComparesEveryFile…` test) |
| Readable overview of results | `report.html` written next to `global-summary.json` |
