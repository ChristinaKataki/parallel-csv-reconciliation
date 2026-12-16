# Complex sample set

Five files per folder, built to hit the tricky cases. Run it with the rule `samples/config/id-field.json`
(key column `Id`, case-insensitive, trimmed):

```sh
dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a samples/complex/FolderA --folder-b samples/complex/FolderB --config samples/config/id-field.json --output artifacts/complex --chunk-size 2
```

`--chunk-size 2` forces many tiny chunks, so the sorting and merging really happen even on this small data.

The expected numbers below were worked out **by hand** before the tool was run, and an integration test
(`ComplexSampleMatchesHandComputedCounts`) checks the tool against them.

| Pair | What it tests | Rows A | Rows B | Skipped (A) | Matched | Only A | Only B | Status |
|---|---|---:|---:|---:|---:|---:|---:|---|
| Customers.csv | key differs by case (`c002`/`C002`) and spaces (` C003 `/`C003`); a duplicate key in A; quoted comma and escaped quotes; Greek text | 6 | 5 | 0 | 4 | 2 | 1 | completed |
| Orders.csv | a row with too many fields, a row with broken quoting, and blank keys on both sides (blank keys never match) | 6 | 4 | 2 | 2 | 2 | 2 | completed |
| Invoices.csv | different column order and different columns (`Amount` only in A, `Note` only in B) | 3 | 3 | 0 | 2 | 1 | 1 | completed |
| Payments.csv | the file exists in A only | 3 | 0 | 0 | 0 | 3 | 0 | missingFile |
| Refunds.csv | the file exists in B only | 0 | 2 | 0 | 0 | 0 | 2 | missingFile |
| Empty.csv | A has a header and no rows | 0 | 1 | 0 | 0 | 0 | 1 | completed |
| **Total** | | **18** | **15** | **2** | **8** | **8** | **7** | 2 missing files |

Check: in A, skipped 2 + matched 8 + only A 8 = 18. In B, skipped 0 + matched 8 + only B 7 = 15.

Note that there are six pairs: Payments exists only in A and Refunds only in B, so each folder still holds five files.
