# Design rationale

## Architecture decisions

### ADR-001 — Ports and adapters, without framework ceremony

The use case is independent of CSV syntax and disk layout. Inbound port `IReconcileFolders` is invoked by the CLI; outbound ports model source enumeration, run storage, file discovery, reporting and logging. Domain contains pure comparison and merge logic. Infrastructure implements the ports. Manual constructor injection keeps the dependency graph visible. Alternatives such as a hosted application, generic repository or mediator provide little benefit for one use case.

### ADR-002 — External sort–merge instead of a whole-file hash index

A whole-file dictionary is fast for small inputs but memory grows with the indexed side. Hash partitioning avoids loading the entire dataset only if partitions remain reasonably balanced; repeated hot keys can defeat that assumption. External merge sort works independently of key distribution. Phase 1 writes chunks of at most C valid rows per side. Phase 2 sorts chunks independently. Phase 3 compacts sorted runs with fan-in F=16 and merges A and B lazily. Duplicate keys are matched one-to-one in original sequence order. Each equal-key run needs constant lookahead rather than a list of all duplicates.

For N valid records across both sides, P configured workers, C records per chunk, and R initial runs, chunk sorting costs O(N log C) comparisons. Merge passes cost O(N log F * ceil(log_F R)) comparisons in the loose worst case; the final join is linear aside from the k-way merge heap. Disk traffic is proportional to N times the number of passes. The number of concurrently buffered records is approximately O(P*C + P*F) plus run descriptors and parser/writer buffers; actual bytes depend on field sizes. Temporary disk usage can exceed the input size by several times (JSON Lines overhead plus overlapping runs and reports). There is no claim of a hard byte limit or guaranteed speedup.

### ADR-003 — One global parallelism budget

Three sequential phase barriers avoid nested `Parallel` loops. Phase 1 runs every side (A or B) of every file pair as its own job, phase 2 flattens chunk jobs across all file pairs, and phase 3 merges independent pairs in parallel. Each phase has `MaxDegreeOfParallelism = P`. TPL chooses physical scheduling, and workers are not pinned to OS threads. Independent sort jobs update distinct array slots; phase barriers establish visibility. Each pair tracks its own first failure and cumulative worker time using atomic updates. Each output writer has a single owner; the shared log serializes writes with a lock. Global aggregation happens only after the workers finish. Parallelism is measurable through UTC START/END log events and managed thread IDs.

This is deliberately not a fully pipelined producer/consumer graph: barriers trade additional temporary I/O and phase wait time for a transparent concurrency cap, deterministic execution, simpler cancellation and less synchronization. A bounded channel pipeline could be considered if benchmarks justify the complexity.

### ADR-004 — Explicit matching semantics

The specification is silent on duplicate and null/blank matching semantics. We use multiset, one-to-one matching (min(countA,countB) per key), treat missing/empty components as unmatchable and use ordinal comparison for locale-independent results. Header identity is case-insensitive even when matching values are case-sensitive. Key components are compared individually; concatenation with a delimiter would allow collisions. Original row values are preserved.

### ADR-005 — Fail locally and publish complete pair results

Each pair writes to a staging directory and is moved into the output directory only after all its writers succeed. A failed pair gets a failure summary containing the error message, which is also written to the log; the other pairs complete normally. The global summary is written last. Cancellation is cooperative. A crash can leave the temporary `.work-*` folder behind, and output directories must be new so earlier results are never overwritten.

### ADR-006 — Exit codes reflect run failures, not data differences

Missing files, skipped rows and unmatched records are expected reconciliation results, so they are reported in the summaries and the log and the exit code stays `0`. Only invalid input or a failed pair returns `1`.
