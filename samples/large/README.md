# Large ledger sample

Each folder contains five shuffled CSVs with 12,000 synthetic data records each.
Run from the repository root with a fresh output directory.

```sh
dotnet run --project src/CsvReconciliation.Cli -c Release -- \
  --folder-a samples/large/FolderA --folder-b samples/large/FolderB \
  --config samples/large/rule.json --output artifacts/large-demo \
  --threads 4 --chunk-size 500
```

The rule matches on both `Id` and `Currency`, ignoring case and surrounding spaces.
Folder B reorders the columns and replaces `Batch` with `Channel`. Amounts can
differ on matched rows. Chunks of 500 produce 24 runs per input, enough to
exercise the intermediate merge step.

| File | Matched | Only A | Only B | Skipped per side |
|---|---:|---:|---:|---:|
| Invoices | 11,200 | 800 | 800 | 0 |
| Payments | 10,000 | 2,000 | 2,000 | 0 |
| Refunds | 11,000 | 1,000 | 1,000 | 0 |
| Settlements | 11,520 | 360 | 360 | 120 |
| Transfers | 9,000 | 3,000 | 3,000 | 0 |
| **Total** | **52,720** | **7,160** | **7,160** | **120** |

- Invoices have partially overlapping ID ranges and small amount differences.
- Payments repeat `PAY-BULK` in EUR 11,000 times in A and 9,000 times in B.
  The last 2,000 occurrences in A stay unmatched.
- Refunds reuse IDs across currencies. In B, 1,000 EUR entries switch to CHF.
- Settlements deliberately omit a field on 120 rows per side. These are skipped.
  Another 240 records per side have an empty ID or currency and remain unmatched.
- Transfers include Greek text, accents, embedded quotes, commas and multiline
  memos. Count CSV records rather than physical lines.

## Automated checks

The regular test suite and CI include these checks. To run just the large
sample from the repository root, use `dotnet test -c Release --filter Category=Large`.
For a faster local run, use `dotnet test -c Release --filter 'Category!=Large'`.

The tests compare all 15 CSV reports byte for byte with one and four workers,
check the summaries against the table above, verify duplicate payment order
across merge passes and check that temporary work directories are removed.
