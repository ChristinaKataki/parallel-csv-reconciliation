# CSV reconciliation

Compare files with the same name in two folders. A JSON rule selects one or two
columns to match. The reports show both versions of each match and every
unmatched row.

## Try it

Install the .NET 10 SDK. From the repository root, run

```sh
dotnet build -c Release
dotnet test -c Release
dotnet run --project src/CsvReconciliation.Cli -c Release -- \
  --folder-a samples/folderA --folder-b samples/folderB \
  --config samples/config/single-field.json --threads 4 --output artifacts/demo
```

The five files on each side contain 14 and 15 data rows respectively.
Expect **9 matches, 5 only in A and 6 only in B**. Compare the CSVs with
[samples/expected](samples/expected). Use a new output directory each time
or omit `--output` to generate one.

Open `artifacts/demo/Invoices/matched.csv`. The first INV-002 in A matches
inv-002 in B despite the different amount. The second INV-002 goes to
`only-in-folderA.csv`. Each occurrence gets one partner in input order.

## Change the rule

```json
{"matchingFields":["FirstName","LastName"],"caseSensitive":false,"trim":true}
```

Both fields must agree. By default, comparisons ignore case and trim outer
whitespace. Reports preserve the original values. A missing column or empty
key component leaves that row unmatched. Header names always ignore case.

For semicolon-separated files without headers, use generated column names
such as `Column1`. For example, with your own input folders run

```sh
dotnet run --project src/CsvReconciliation.Cli -- \
  --folder-a ./a --folder-b ./b --config samples/config/headerless.json \
  --delimiter ";" --no-header --threads 2
```

The delimiter defaults to a comma. Use one character or `tab`. Output uses
the same delimiter and always includes headers. Choose 1–64 workers. The
default is the processor count capped at four.

## Read the reports

Each filename gets a folder, e.g. `Invoices/` for `Invoices.csv`.

- `matched.csv` shows A and B side by side. Each side uses the union of
  columns, leaving absent fields empty.
- `only-in-folderA.csv` and `only-in-folderB.csv` contain the remaining rows.
- `reconcile-summary.json` records counts, status and worker time, including
  both input reads. Total rows include skipped records.

At the root, `global-summary.json` includes the per-file breakdown, totals
excluding failed pairs, and elapsed time. Check `reconcile.log` for timestamps,
thread IDs, skipped rows and errors.

Only top-level CSVs are paired, ignoring filename case. Expect five files per
folder. Other counts produce a warning. A missing file leaves all rows on
the other side unmatched. Bad quoting or a wrong field count causes a record
to be skipped. An unclosed quote can absorb subsequent lines into that record.
Invalid headers or unreadable files fail the pair. Check the status before
using any files from a failed pair. Exit code 1 indicates an error. Unmatched
rows, missing files and skipped records still allow exit code 0.

## Follow one run

Start in [Program.cs](src/CsvReconciliation.Cli/Program.cs). It parses the
options and calls [Reconciliation.Run](src/CsvReconciliation.Cli/Reconciliation.cs).

1. [InputFile.Read](src/CsvReconciliation.Cli/InputFile.cs) streams records
   through CsvHelper. Each input gets a temporary SQLite database indexed by
   normalized key. This lets workers prepare both sides independently.
2. `Merge` walks two sorted inputs, keeping one current row from each.
   The smaller key is unmatched. Equal non-empty keys advance both inputs.
   SQLite preserves duplicate order through the row ID.
3. Each pair writes its own reports. Once all pairs finish, the program
   adds up the counts. Both phases use the same worker limit.

SQLite runs inside the process. Allow temporary disk space for all input
rows and their indexes until the run ends. This trades disk I/O for a
simple streaming comparison without a custom external sort.
