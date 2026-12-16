# CSV Reconciliation Tool

Compare two folders of CSV files using one or two key columns. The tool writes matched and unmatched rows for each file pair, plus a summary of the whole run.

## Quick start

**1. Open a terminal** in the repository root, the folder containing `CsvReconciliation.sln`.
Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) if needed. Check that `dotnet --version` shows `10.x`.

**2. Run the included sample.** Copy this single line into PowerShell, Command Prompt or Bash. The first run downloads dependencies and builds the application automatically.

```sh
dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a samples/FolderA --folder-b samples/FolderB --config samples/config/single-field.json --threads 4
```

**3. Check the results.** Expect **9 matches, 5 rows only in A and 6 only in B**.
Find the folder printed after `Output:` in the terminal and open `report.html` in your browser.
For a row-by-row comparison, open `Invoices/matched.csv` in the same folder.

Each run creates a fresh `reconcile-*` folder. To choose a location, append `--output artifacts/demo` to the command. That folder must not already exist.

[Try the complex and large samples](#more-data-to-try) · [Compare worker counts](#compare-worker-counts) · [Run the tests](#9-tests) · [Use your own files](#3-command-line)

**Contents**

1. [What it does (with a worked example)](#1-what-it-does)
2. [Sample results and more datasets](#2-sample-results-and-more-datasets)
3. [Command line](#3-command-line)
4. [The matching rule (JSON)](#4-the-matching-rule-json)
5. [Output files](#5-output-files)
6. [Behaviour and edge cases](#6-behaviour-and-edge-cases)
7. [How it works inside](#7-how-it-works-inside)
8. [Code map](#8-code-map)
9. [Tests](#9-tests)
10. [Design decisions and limitations](#10-design-decisions-and-limitations)
11. [Troubleshooting](#11-troubleshooting)
12. [Glossary](#12-glossary)

---

## 1. What it does

Two departments send you a folder of CSV files each. The files should contain the same records, but they never quite do:
a name is typed in capitals, a value has a trailing space, a record is missing on one side. The tool answers, for every
pair of files: **which records are in both, which only in A, which only in B?**

### Worked example

`FolderA/Invoices.csv`

```csv
InvoiceId,Amount,Currency
INV-003,300,EUR
INV-001,100,EUR
INV-002,200,EUR
INV-002,220,EUR
INV-005,500,EUR
```

`FolderB/Invoices.csv`

```csv
InvoiceId,Amount,Currency
inv-002,201,EUR
INV-001,100,EUR
INV-004,400,EUR
INV-003,305,EUR
```

With the rule `{ "matchingFields": ["InvoiceId"], "caseSensitive": false, "trim": true }` the result is:

| Result | Records |
|---|---|
| **Matched (3)** | INV-001, INV-002 (`INV-002` vs `inv-002`, case is ignored), INV-003 (amounts differ, but only the key counts) |
| **Only in A (2)** | the second `INV-002` (A has two, B has only one), and `INV-005` |
| **Only in B (1)** | `INV-004` |

Notice that both `INV-002` rows in A cannot pair with the single `inv-002` in B. Each row is matched at most once
(see [Duplicates](#duplicates)). The numbers always add up: A has 3 + 2 = 5 rows and B has 3 + 1 = 4 rows.

### Feature list

- Two folders in, one JSON matching rule in. One or two key columns, case-insensitive by default, optional trimming.
- Files are paired **by file name** (default) or **every file in A against every file in B** (`--pairing all`). The
  mode used is written to the log.
- Several file pairs are processed in parallel, and large files are streamed in small chunks, so they never have to fit
  in memory. A single worker limit (`--threads`) applies to everything.
- Per pair: `matched.csv`, `only-in-folderA.csv`, `only-in-folderB.csv`, `reconcile-summary.json`.
- For the whole run: `global-summary.json`, `report.html` (a readable overview page) and `reconcile.log`.
- Bad input does not stop the run: malformed rows are skipped and logged, missing files are reported, different headers
  are tolerated, and one unreadable file fails only its own pair.

---

## 2. Sample results and more datasets

The [quick start](#quick-start) compares five file pairs using `InvoiceId`.

| File | Rows in A | Rows in B | Matched | Only A | Only B |
|---|---:|---:|---:|---:|---:|
| Adjustments.csv | 0 | 2 | 0 | 0 | 2 |
| Invoices.csv | 5 | 4 | 3 | 2 | 1 |
| Payments.csv | 2 | 3 | 2 | 0 | 1 |
| Refunds.csv | 3 | 2 | 1 | 2 | 1 |
| Transactions.csv | 4 | 4 | 3 | 1 | 1 |
| **Total** | **14** | **15** | **9** | **5** | **6** |

These numbers (and every expected output file) are stored in `samples/expected/`, and the integration test checks the tool's
output against them. The sample files cover: duplicate keys, case and whitespace differences, different column order and
schemas, a header-only file, quoted commas, escaped quotes and multi-line values.

### More data to try

Run either command from the repository root. Both use the same output layout as the quick start.

**[Complex sample](samples/complex/README.md)** tests missing files, malformed rows, blank keys and different headers. Expect 8 matches, 8 rows only in A and 7 only in B.

```sh
dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a samples/complex/FolderA --folder-b samples/complex/FolderB --config samples/config/id-field.json --threads 4 --chunk-size 2
```

### Composite key example

**[Large sample](samples/large/README.md)** compares 120,000 records by `Id` and `Currency`. Expect 52,720 matches, 7,160 unmatched rows per side and 240 skipped rows in total.

```sh
dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a samples/large/FolderA --folder-b samples/large/FolderB --config samples/large/rule.json --threads 4 --chunk-size 500
```

The [rule](samples/large/rule.json) uses `"matchingFields": ["Id", "Currency"]`.
Both fields must agree after trimming spaces and ignoring case.

Open the output folder printed by the command above. Look for `REF-00000` in the
three CSVs under `Refunds/`. The ID appears three times on each side.

| Currency | Folder A | Folder B | Where the row goes |
|---|---|---|---|
| GBP | 6.26 | 6.26 | `matched.csv` |
| USD | 3.13 | 3.13 | `matched.csv` |
| EUR | 0.00 | absent | `only-in-folderA.csv` |
| CHF | absent | 0.01 | `only-in-folderB.csv` |

**Try the same data with just the ID.** In the command above, replace
`samples/large/rule.json` with `samples/config/id-field.json`. Duplicate IDs now
pair in file order, so the first EUR row pairs with the CHF row. Amounts play
no role in either rule.

| Rule for Refunds.csv | Matched | Only A | Only B |
|---|---:|---:|---:|
| Id | 12,000 | 0 | 0 |
| Id + Currency | 11,000 | 1,000 | 1,000 |

### Compare worker counts

From the repository root, build once and time the same 120,000 records with different worker limits.
The optional benchmark needs Python 3 and uses only its standard library. On Windows, use `py -3` if `python3` is unavailable.

```sh
dotnet build src/CsvReconciliation.Cli -c Release
python3 scripts/benchmark.py --large --threads 1 2 4 8 --chunk-size 500 --repeats 3
```

The script runs one CLI process at a time and rotates the starting worker count each round.
It checks the expected match and unmatched counts, the worker limit and all 15 CSV files against the first run.
The table shows median elapsed time, speedup over one worker and input rows per second.
A speedup of `2.00x` means the run took half as long. Timing includes CLI startup and report writing.
Build time and result checks are excluded.

Each run uses temporary storage. The script saves detailed timings to `artifacts/benchmark.json`.
Use `--results path.json` to keep separate comparisons. Replace `--large` with `--rows 50000` to generate
ten CSVs with 50,000 rows each. CPU availability, disk speed and other activity affect the results.

### Generate additional data

- **`scripts/generate-large.ps1`**: generates five large file pairs (default 100,000 rows per file, scrambled order, with
  case and space differences on side B). The expected counts are known in advance and the script prints them, so you can
  check the tool's result:

  ```powershell
  ./scripts/generate-large.ps1 -Rows 200000 -OutDir artifacts/large
  dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a artifacts/large/FolderA --folder-b artifacts/large/FolderB --config samples/config/id-field.json --output artifacts/large-run --threads 4
  ```

  A smaller `--chunk-size` (for example 1000) creates more than 16 chunks per side, which also exercises the `Compact` step.

---

## 3. Command line

```text
reconcile --folder-a <path> --folder-b <path> --config <json> [options]
```

| Option | Meaning | Default |
|---|---|---|
| `--folder-a <path>` | Input folder A. Only `*.csv` files directly inside it are used (no sub-folders). | required |
| `--folder-b <path>` | Input folder B. | required |
| `--config <path>` | The JSON matching rule. See [section 4](#4-the-matching-rule-json). | required |
| `--output <path>` | Output folder. It must **not exist yet**. | `./reconcile-<UTC time>-<id>` |
| `--threads <1..64>` | Maximum number of jobs running at the same time. | the CPU core count, at most 4 |
| `--delimiter <char>` | The field separator. One character, or the word `tab`. | `,` |
| `--no-header` | The files have no header row. Columns are named `Column1`, `Column2`, ... | header present |
| `--chunk-size <1..100000>` | Rows per chunk. Larger = more memory, fewer temporary files. | `10000` |
| `--pairing <filename\|all>` | `filename`: same file name in both folders. `all`: every A file against every B file. | `filename` |
| `--help` | Print the usage text. | |

Unknown, duplicated or valueless options stop the run with a clear message (exit code 1) before anything is written.

### Examples

```sh
# Composite key using the included ledger sample
dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a samples/large/FolderA --folder-b samples/large/FolderB --config samples/large/rule.json --threads 4 --chunk-size 500

# Semicolon-separated files without a header row, 2 workers
dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a ./a --folder-b ./b --config samples/config/headerless.json --delimiter ";" --no-header --threads 2

# Tab-separated files
dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a ./a --folder-b ./b --config rule.json --delimiter tab

# Compare every file in A against every file in B
dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a ./a --folder-b ./b --config rule.json --pairing all
```

Sample rules are in `samples/config/`: `single-field.json`, `composite-field.json`, `case-sensitive.json` and `headerless.json`.

### Exit codes

| Code | Meaning |
|---|---|
| `0` | The run finished. Missing files, skipped rows and unmatched records are **results**, not failures. |
| `1` | Invalid arguments or config, or at least one file pair **failed**. |
| `130` | Cancelled with Ctrl+C. The tool stops cleanly and removes its temporary files. |

---

## 4. The matching rule (JSON)

The rule says **when two rows count as the same record**.

```json
{ "matchingFields": ["InvoiceId"], "caseSensitive": false, "trim": true }
```

```json
{ "matchingFields": ["FirstName", "LastName"], "caseSensitive": false, "trim": true }
```

| Property | Meaning | Default |
|---|---|---|
| `matchingFields` | One or two distinct column names that form the key. | required |
| `caseSensitive` | `false`: `ABC` equals `abc`. `true`: they differ. | `false` |
| `trim` | `true`: leading and trailing spaces are ignored. | `true` |

Details worth knowing:

- **Only the key columns are compared.** Other columns (Amount, Currency, ...) may differ and the rows still match.
- **Column names** in `matchingFields` are found in the file header **ignoring case**, and the column order in the file
  does not matter. The `caseSensitive` setting applies to the **values** only.
- **Two fields form a composite key.** The parts are compared one by one, never joined into one string, so
  `("ab", "c")` and `("a", "bc")` are different keys.
- **Comparison is "ordinal"**: it compares characters exactly, so results do not depend on the computer's language settings.
- **Output values are never changed.** Trimming and case only affect the comparison.
- **Typos are errors.** Unknown properties (for example `"casesensitiv"`) stop the run instead of being silently ignored.
  Property names themselves are not case-sensitive (`MatchingFields` also works). Comments and trailing commas are allowed.

---

## 5. Output files

```text
artifacts/demo/
├── reconcile.log            timestamped INFO / WARN / ERROR lines with thread ids
├── global-summary.json      settings, totals and the per-file breakdown
├── report.html              one self-contained page: match rate and a coloured bar per file pair
└── Invoices/                one folder per file pair
    ├── matched.csv          records in both files, A and B columns side by side
    ├── only-in-folderA.csv  records only in A
    ├── only-in-folderB.csv  records only in B
    └── reconcile-summary.json
```

### `matched.csv`

Both sides are written next to each other. Columns are prefixed with `A.` and `B.`:

```csv
A.InvoiceId,A.Amount,A.Currency,B.InvoiceId,B.Amount,B.Currency
INV-001,100,EUR,INV-001,100,EUR
INV-002,200,EUR,inv-002,201,EUR
INV-003,300,EUR,INV-003,305,EUR
```

### `only-in-folderA.csv` and `only-in-folderB.csv`

```csv
InvoiceId,Amount,Currency
INV-002,220,EUR
INV-005,500,EUR
```

If the two files have **different columns**, the output uses the union of both (all columns of A, then the extra columns
of B). A column that one side does not have is written as an empty value.

Rows are ordered by key, then by their original position in the file, so the output is identical for any `--threads` value.

### `reconcile-summary.json` (per pair)

```json
{
  "file": "Invoices.csv",
  "status": "completed",
  "missingSide": null,
  "a": { "total": 5, "skipped": 0, "missingKey": 0, "valid": 5 },
  "b": { "total": 4, "skipped": 0, "missingKey": 0, "valid": 4 },
  "matched": 3,
  "onlyInA": 2,
  "onlyInB": 1,
  "processingMilliseconds": 274.9,
  "error": null,
  "totalInA": 5,
  "totalInB": 4
}
```

| Field | Meaning |
|---|---|
| `status` | `completed`, `missingFile` (the file exists on one side only) or `failed` |
| `missingSide` | `"A"` or `"B"` for a missing file, otherwise `null` |
| `total` | every row read from that side, including malformed ones |
| `skipped` | malformed rows that were skipped |
| `missingKey` | valid rows whose key is empty or whose key column is missing (they can never match) |
| `valid` | `total - skipped` |
| `processingMilliseconds` | worker time spent on this pair across all phases |

For every successful pair these always hold:

```text
totalInA = skipped(A) + matched + onlyInA
totalInB = skipped(B) + matched + onlyInB
```

The tool checks this itself and fails the pair if it ever breaks.

### `global-summary.json`

Contains the settings used (`pairingMode`, `degreeOfParallelism`, `chunkSize`, `matchingFields`, `caseSensitive`, `trim`,
`delimiter`, `hasHeader`), the totals over all pairs (`totalInA`, `totalInB`, `skippedA`, `skippedB`, `matched`, `onlyInA`,
`onlyInB`, `missingFiles`, `failedPairs`), the wall-clock `processingMilliseconds` of the whole run, and a `pairs` array
with each pair's summary. Failed pairs are listed but add nothing to the totals.

### `reconcile.log`

One line per event: a UTC timestamp, a level, the id of the thread that wrote it, and the message.

```text
... [INFO] thread=2 START mode=filename pairs=5 threads=4 chunkSize=10000 fields=InvoiceId caseSensitive=False trim=True
... [INFO] thread=6 pair-read START file=Payments.csv side=A
... [INFO] thread=4 pair-read START file=Invoices.csv side=A
... [INFO] thread=7 pair-read END file=Invoices.csv side=A elapsedMs=231
... [WARN] thread=3 missing file=Refunds.csv side=B
... [WARN] thread=5 skipped malformed row file=Orders.csv line=42 reason=field count differs from header/schema
```

- The first line states the **pairing mode** (`mode=filename` or `mode=all-vs-all`).
- Every phase writes `START` and `END` lines (`pair-read`, `chunk-sort`, `pair-merge`). **Different `thread=` ids on
  overlapping START/END lines show that work runs in parallel.**
- Warnings: missing files, malformed rows, missing key columns, rows without a usable key, an unexpected number of files.
- Errors: a file that could not be read, with the reason. The pair fails and the run continues.

---

## 6. Behaviour and edge cases

### Pairing

- **Default (`filename`)**: files are paired by name, ignoring case. A name found in only one folder still gets a pair and
  is reported as `missingFile`; all its rows appear as unmatched.
- **`all`**: every A file against every B file (5 x 5 = 25 pairs for five files each). The output folders are named
  `<A>__vs__<B>`, for example `Orders__vs__Invoices`.
- The task expects five files per folder. A different count is logged as a warning, and the run continues.

### Duplicates

Rows with the same key are matched **one-to-one, in file order**. Three `INV-1` rows in A and two in B give two matched
rows and one only-in-A row. This is a deliberate choice (the task does not specify it): every record is accounted for
exactly once, and the totals add up.

### Missing or empty keys

A row with an empty key value, or from a file that has no such column, **never matches**. Two blanks are not a match.
Such rows are still counted and written as unmatched, and the log says how many there were.

### Malformed rows

A row with the wrong number of fields, or with broken quoting, is skipped and logged with its line number. It counts in
`total` and `skipped`, and is not written to the outputs.

### Different headers

The tool does not fail when the two files have different columns. It matches on the configured key columns and writes
the union of columns, with empty values where one side has no such column.

### Failures

- An **unreadable file** or an **invalid header** (empty or duplicate column names) fails **only that pair**. The error is
  written to the log and to the pair's summary, and the other pairs complete. The exit code is then `1`.
- A pair's files are written to a temporary folder and moved into place only when complete, so a failed pair never leaves
  partial CSVs.

### Cancelling

Press Ctrl+C. The tool stops its workers, removes its temporary files, and exits with code `130`.

---

## 7. How it works inside

### The problem

Comparing two big files normally means loading one into a dictionary. That needs memory proportional to the file.
This tool avoids that: it needs only a **fixed amount of memory** (about one chunk per active worker), however big the files are.
The price is temporary disk space and some extra disk reads and writes.

### The three phases

```text
Phase 1  READ     Each side (A and B) of each pair is streamed row by row and cut into chunks of --chunk-size
                  rows. Each full chunk is written to a temporary file on disk.
                      |
Phase 2  SORT     Every chunk, from every pair, is sorted in memory by its key and written back as a
                  sorted "run". Chunks are independent, so this runs fully in parallel.
                      |
Phase 3  MERGE    For each pair: the sorted runs of A are merged into one sorted stream, the same for B,
                  and the two streams are walked side by side (a merge join). Results are written
                  straight to the output files.
```

**The merge join** looks at the current row of A and the current row of B, both sorted by key:

```text
keys equal      -> matched,    move both forward
A key smaller   -> only in A,  move A forward
B key smaller   -> only in B,  move B forward
```

It never goes back, so it needs almost no memory. This is the same idea as merging two sorted decks of cards.

**The k-way merge** produces each sorted stream from the many sorted runs. A small priority queue (a min-heap) holds
the first row of every run. The smallest is output, then replaced by the next row from the same run. At most 16 runs are
merged at once; if there are more, they are first merged down in groups of 16 (`Compact`).

**Why sort at all?** Once both sides are sorted, matching needs only one pass and no lookups. Sorting is done in small
pieces on disk, so it also works for files bigger than memory (an "external merge sort").

### Parallelism

- Each phase is one `Parallel.ForEach` limited to `--threads`. The three phases run one after another, with no nested
  parallel loops, so the limit is never exceeded.
- Phase 1: every side of every pair is its own job (A and B of one pair are read at the same time).
- Phase 2: the chunks of **all** pairs go into one list and any free worker takes the next one, so even one huge file
  uses all workers.
- Phase 3: one job per pair. The merge inside a pair is a single stream, so it stays on one worker.
- The workers are threads from the normal .NET thread pool. `--threads` is a cap on how many run at once, not a number
  of threads the tool creates itself.

### Thread safety

- Each worker writes only to its own slot in an array or to its own pair's output files, so no locks are needed there.
- The few shared things are protected: the list of failed pairs is a `ConcurrentDictionary`, time counters use
  `Interlocked`, and the log writes inside a `lock`.
- The global summary is added up only after all workers have finished.

### Temporary files

Chunks are stored in a hidden folder `.work-<id>` inside the output folder, and the folder is deleted when the run ends
(also after an error or Ctrl+C). Each row is one line of JSON, so any CSV content can be stored safely.

---

## 8. Code map

```text
src/
  CsvReconciliation.Cli/               the command line
    Program.cs                         entry point; wires everything together; prints the result; exit codes
    CliOptions.cs                      reads and validates the command-line arguments
  CsvReconciliation.Core/              the logic (knows nothing about files or CSV)
    Application/
      ReconcileFolders.cs              the use case: runs the three phases
      ExternalRuns.cs                  sort a chunk, compact runs, k-way merge
      Models.cs                        request, summaries and other data types
    Domain/
      MatchingRule.cs                  the rule: builds the key of a row
      RecordOrder.cs                   the sort order: by key, then by original row number
      SortedReconciler.cs              the merge join of two sorted streams
    Ports/                             the interfaces the Core needs (reader, store, writer, log, pair finder)
  CsvReconciliation.Infrastructure/    the real implementations of those interfaces
    Csv/CsvRecordReader.cs             streams a CSV file row by row (CsvHelper library)
    FileSystem/DiskRunStore.cs         stores chunks in temporary files
    FileSystem/FileSystemPairProvider  finds the CSV files and builds the pairs
    Configuration/JsonMatchingRuleLoader.cs  reads the JSON rule
    Reporting/FileReportWriter.cs      writes the CSVs and JSON files
    Reporting/HtmlReportBuilder.cs     builds report.html
    Logging/FileRunLog.cs              writes reconcile.log
tests/
  CsvReconciliation.UnitTests/         rule parsing, comparison, CSV reading, merge logic
  CsvReconciliation.IntegrationTests/  complete runs on the 5-file sample fixture and on edge cases
samples/                               FolderA, FolderB, config/ rules, expected/ outputs
docs/                                  DESIGN.md (reasoning behind decisions), ACCEPTANCE.md (requirements mapping)
scripts/benchmark.py                   optional benchmark (needs Python 3)
```

**Reading order for a newcomer:** `Program.cs` -> `CliOptions.cs` -> `MatchingRule.cs` -> `ReconcileFolders.cs` ->
`ExternalRuns.cs` -> `SortedReconciler.cs` -> the report writer.

**Why three projects?** The Core defines what it needs as interfaces ("ports"), and the Infrastructure project provides
the real implementations ("adapters"). The Core therefore never touches files or CSV directly. Reading Excel instead of
CSV, for example, would mean writing one new reader class and changing one line in `Program.cs`. This style is called
*ports and adapters*, and the objects are passed in through the constructor (*dependency injection*, done by hand,
without a framework).

---

## 9. Tests

To build the whole solution separately, run `dotnet build -c Release`. The test command also builds it automatically.

```sh
dotnet test CsvReconciliation.sln -c Release
```

Append `--filter Category=Large` to run only the large sample tests or `--filter "Category!=Large"` to skip them.

| Area | Where | What is checked |
|---|---|---|
| Rule parsing | `MatchingTests` | defaults, composite rules, invalid JSON, unknown properties, property names ignoring case |
| Normalization and comparison | `MatchingTests` | case and trim, independently; composite keys do not collide; empty keys |
| Small reconciliation | `MatchingTests` | duplicates pair one-to-one; null keys never match; cancellation |
| CSV reading | `CsvReaderTests` | quoted commas and line breaks; wrong field count; bad quotes; no-header files |
| External sort | `ExternalRunsTests` | 300 runs merged over several rounds produce exactly the sorted order |
| Whole tool | `EndToEndTests` | the 5-file fixture with 1 and 4 workers against every expected file and count; missing files, bad rows and different headers; composite, header-less, semicolon input; a failing pair; `--pairing all`; the worker limit from the log; cancellation |

---

## 10. Design decisions and limitations

The reasoning is in [docs/DESIGN.md](docs/DESIGN.md). In short:

- **External merge sort instead of a hash index or hash partitioning.** A hash join is fast but needs memory for the
  indexed side. Hash partitioning only helps if the data is evenly spread; a very common key value would put most rows
  into one bucket. Sorting works whatever the data looks like.
- **One-to-one matching of duplicates.** The task does not say; this keeps the numbers consistent.
- **Phases with barriers** instead of a fully pipelined design: simpler, easier to reason about, and the worker limit
  is easy to guarantee.

Known limitations:

- The merge inside one pair runs on a single worker, and so does reading one file. One huge pair therefore does not
  speed up in phases 1 and 3, only in the sort phase. The grouping step `Compact` also runs its groups one after another.
- Temporary disk usage can be several times the size of the input.
- Each worker reads or sorts up to `--chunk-size` rows at once. Memory also depends on row width,
  merge buffers and the list of temporary filenames, which grows with the number of chunks.
- Each pair needs a unique output folder. Rename inputs if a folder conflicts with a report file
  (for example `report.html.csv`) or another pair in all-against-all mode.
- Only filename pairing and all-against-all pairing exist; there is no custom pairing list.
- Input is read as UTF-8 (a byte-order mark is detected). Output CSVs use the same delimiter as the input.

---

## 11. Troubleshooting

| Message or symptom | Cause and fix |
|---|---|
| `Output path must not already exist.` | Use a new `--output` name, or delete the old folder. |
| `Both input folders must exist.` | Check the `--folder-a` and `--folder-b` paths. |
| `Required argument: --config` | A required option is missing. Run with `--help`. |
| `Unknown argument: --thread` | A misspelled option. The tool stops before doing anything. |
| `Invalid matching-rule JSON: ...` | The JSON is broken or has an unknown property. The message says where. |
| `Supply one or two distinct, non-empty matching fields.` | `matchingFields` must have one or two different names. |
| `missing matching column file=... ` in the log | That file has no column with the configured name (check spelling, or `--no-header`). Its rows cannot match. |
| Everything is "only in A" and "only in B" | Wrong key column, wrong delimiter, or `--no-header` missing. Check the log warnings. |
| `CSV headers in ... must be non-empty and unique` | The header row has an empty or repeated column name. That pair fails; fix the file. |
| Exit code 1 but output exists | At least one pair failed. See `reconcile.log` and the pair's `reconcile-summary.json`. |
| The build downloads packages | Normal on the first build. The packages are cached afterwards. |

---

## 12. Glossary

| Term | Meaning here |
|---|---|
| **Pair** | Two files that are compared with each other, one from folder A and one from folder B |
| **Key** | The value(s) of the matching columns of one row. Rows with the same key are "the same record". |
| **Chunk** | A small group of rows (at most `--chunk-size`) that fits in memory |
| **Run** | A chunk that has been sorted and stored in a temporary file |
| **External merge sort** | Sorting data that is too big for memory: sort small chunks, then merge them |
| **K-way merge** | Merging k sorted runs at once into one sorted stream, using a min-heap |
| **Merge join** | Comparing two sorted streams in one pass to find matches |
| **Fan-in** | How many runs are merged at the same time (16 here) |
| **Worker** | A thread running one job; `--threads` caps how many run at once |
| **Phase barrier** | The point where all jobs of a phase must finish before the next phase starts |
| **Port / adapter** | An interface the Core needs / the class that implements it for real |
