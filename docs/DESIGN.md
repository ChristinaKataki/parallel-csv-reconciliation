# How CSV reconciliation works

The tool answers three questions for each pair of files. Which rows appear in
both files? Which appear only in folder A? Which appear only in folder B?

To follow along, run the [quick start](../README.md#quick-start). We'll use
`Invoices.csv` from [folder A](../samples/FolderA/Invoices.csv) and
[folder B](../samples/FolderB/Invoices.csv).

## What makes two rows a match?

The [sample rule](../samples/config/single-field.json) picks `InvoiceId` as the
**key**, the value used to find a partner for each row. Look at these three rows
in their original order.

| Folder | InvoiceId | Amount | Result |
|---|---|---:|---|
| A | INV-002 | 200 | Matches the row in B |
| A | INV-002 | 220 | Only in A |
| B | inv-002 | 201 | Matches the first row in A |

The rule ignores case, so `INV-002` and `inv-002` count as the same ID.
The amounts differ, but the rule only checks the ID. The report keeps the
original values so you can still see the difference.

**Each row gets at most one partner.** For repeated keys, the first occurrence
in A pairs with the first in B, then the second with the second, and so on.
Here B has no second occurrence, so the 220 row goes to `only-in-folderA.csv`.

A rule can also use two fields, called a **composite key**. For example, the
[large sample](../samples/large/rule.json) checks both `Id` and `Currency`.
The tool compares each field separately. An ID in EUR cannot match the same
ID in USD. If either field is missing or empty after applying the rule, the
row stays unmatched. Two blank IDs never match.

Column names always ignore case. For values, the rule controls case and
trimming spaces. The tool uses .NET's ordinal string comparison so the
computer's language settings don't change the result.

## Why sort the files first?

Imagine comparing two files with millions of rows. We could load one file
into a dictionary and look up each row from the other file. That works well
until the dictionary gets too big for memory.

We could split the data into groups by key, but what if almost every row has
the same key? We'd still have one enormous group. Instead, we split by **row
count** and use temporary files on disk. This approach is called **external
merge sort**.

1. **Read.** Save batches of valid rows, called chunks, to disk. With
   `--chunk-size 500`, a file with 12,000 valid rows produces 24 chunks.
2. **Sort.** Sort each chunk by key. For equal keys, use the original row
   number to keep duplicates in file order.
3. **Merge and compare.** Read the smallest available key from the sorted
   chunks on each side. This gives us two ordered streams of rows.

The comparison gets simpler once the rows are in order. Here's the full
invoice example, with IDs shortened to their last three digits.

| Current A | Current B | What happens next |
|---|---|---|
| 001 | 001 | Match and advance both sides. |
| 002 (200) | 002 (201) | Match and advance both sides. |
| 002 (220) | 003 | Only in A. Advance A and keep B at 003. |
| 003 | 003 | Match and advance both sides. |
| 005 | 004 | Only in B. Advance B and keep A at 005. |
| 005 | End of file | Only in A. |

The third step is the key idea. Once B reaches 003, **there can't be another
002 later in B**. We can write the unmatched row immediately. That also works
when thousands of rows share a key.

## How much memory and disk space does this use?

Opening every chunk at once would use too many file handles. The tool merges
up to 16 sorted files at a time. In the 24-chunk example, `Compact` merges
the first 16 into one file and the remaining eight into another. The final
comparison can then read from just two files on that side.

Smaller chunks reduce the rows each worker holds in memory, but create more
files and can require extra merge steps. Wide rows, buffers, the list of
chunk filenames and the number of workers also affect memory use. Temporary
files and reports can take several times the size of the original CSVs.

## Where does parallel processing help?

`--threads 4` lets up to four workers run at once. A worker handles one job
at a time. The size of a job changes with each phase.

| Phase | One job handles | With one pair and four workers |
|---|---|---|
| Read | One input file | Two workers can read A and B together. |
| Sort | One chunk | All four can sort if there are enough chunks. |
| Merge and compare | One file pair | One worker handles the pair, including `Compact`. |

With five pairs, four workers can merge four different pairs at once.
Each phase waits for the previous one to finish. This makes the worker limit
easy to enforce, though some workers may wait while a large file finishes.

Each pair has its own report writer. Workers take turns writing to the shared
log so messages stay intact. The tool adds up the totals after all pairs
finish. To see which jobs overlapped, compare the timestamps and thread IDs
on the `START` and `END` lines in `reconcile.log`.

## What happens when something goes wrong?

| Situation | What the tool does | Exit code |
|---|---|---|
| A file is missing | Reports the other file's valid rows as unmatched. | 0 |
| A row has the wrong number of fields | Logs the row, skips it and continues. | 0 |
| A file has duplicate column names or cannot be read | Records the error for that pair and continues with the others. | 1 |
| The configuration is invalid | Explains the error and stops. | 1 |
| You press Ctrl+C | Workers stop when they next check for cancellation. | 130 |

An exit code of 0 means the run completed successfully. Check
`global-summary.json` to see how many differences it found.

The tool writes each pair's reports in a temporary folder and moves them
into place together when complete. It requires a new output folder to protect
earlier results. A crash can leave a `.work-*` folder behind.

## Where should I start reading the code?

1. [Program.cs](../src/CsvReconciliation.Cli/Program.cs) reads the command
   line and connects the parts of the application.
2. [ReconcileFolders.cs](../src/CsvReconciliation.Core/Application/ReconcileFolders.cs)
   runs the three phases. Start with `Execute`.
3. [MatchingRule.cs](../src/CsvReconciliation.Core/Domain/MatchingRule.cs)
   builds the key for each row.
4. [ExternalRuns.cs](../src/CsvReconciliation.Core/Application/ExternalRuns.cs)
   sorts chunks and combines them in order.
5. [SortedReconciler.cs](../src/CsvReconciliation.Core/Domain/SortedReconciler.cs)
   decides which side to advance, just like the invoice table above.

The **Core** project owns the comparison rules. It describes what it needs
through interfaces. For example, `IRecordReader` describes how to get rows.
The **Infrastructure** project provides [CsvRecordReader](../src/CsvReconciliation.Infrastructure/Csv/CsvRecordReader.cs),
which handles CSV details such as quotes and line breaks. This separation
lets us test the matching rules with a few rows in memory without creating
files. This design is often called **ports and adapters**.
