#!/usr/bin/env python3
"""Use generated data or the large sample, run the real CLI, compare counts and observe concurrency.
No external Python packages. Requires a built Release .NET executable and free disk space.
"""
import argparse
import csv
import hashlib
import json
from pathlib import Path
import random
import re
import shutil
import statistics
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "src/CsvReconciliation.Cli/bin/Release/net10.0/CsvReconciliation.Cli.dll"
CONFIG = ROOT / "samples/config/single-field.json"


def fixture(root, rows):
    rng = random.Random(42)
    overlap = rows * 8 // 10
    for folder in ("A", "B"):
        (root / folder).mkdir()
        for pair in range(5):
            keys = list(range(rows)) if folder == "A" else list(range(rows - overlap, 2 * rows - overlap))
            rng.shuffle(keys)
            with (root / folder / f"File{pair + 1}.csv").open("w", newline="", encoding="utf-8") as file:
                writer = csv.writer(file)
                writer.writerow(["InvoiceId", "Amount", "Currency"])
                writer.writerows((f"INV-{key:012d}", key % 10000, "EUR") for key in keys)
    return (5 * overlap, 5 * (rows - overlap), 5 * (rows - overlap))


def peak_workers(log):
    active = peak = 0
    phases = {}
    for line in log.splitlines():
        match = re.search(r" (pair-read|chunk-sort|pair-merge) (START|END) ", line)
        if not match:
            continue
        phase, event = match.groups()
        active += 1 if event == "START" else -1
        if active < 0:
            raise RuntimeError("Invalid START/END log sequence")
        peak = max(peak, active)
        phases[phase] = max(phases.get(phase, 0), active)
    if active:
        raise RuntimeError("Unbalanced START/END log events")
    return peak, phases


def report_hashes(output):
    files = list(output.glob("*/*.csv"))
    if len(files) != 15:
        raise RuntimeError(f"Expected 15 CSV reports, found {len(files)}")
    hashes = {}
    for path in files:
        digest = hashlib.sha256()
        with path.open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                digest.update(block)
        hashes[path.relative_to(output)] = digest.digest()
    return hashes


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    data = parser.add_mutually_exclusive_group()
    data.add_argument("--large", action="store_true", help="Use the included 120,000-row ledger sample")
    data.add_argument("--rows", type=int, default=100_000, help="Rows per CSV (10 CSVs total)")
    parser.add_argument("--threads", type=int, nargs="+", default=[1, 2, 4])
    parser.add_argument("--chunk-size", type=int, default=10_000)
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--results", type=Path, default=ROOT / "artifacts/benchmark.json")
    args = parser.parse_args()
    if args.large:
        args.rows = 12_000
    if len(set(args.threads)) != len(args.threads) or not all(1 <= n <= 64 for n in args.threads):
        parser.error("Use distinct thread counts from 1 to 64")
    if not 1 <= args.chunk_size <= 100_000:
        parser.error("Choose a chunk size from 1 to 100000")
    if args.rows < 1 or args.repeats < 1:
        parser.error("rows and repeats must be positive")
    if not DLL.is_file():
        parser.error("Build Release first: dotnet build CsvReconciliation.sln -c Release")
    results = []
    with tempfile.TemporaryDirectory(prefix="reconcile-benchmark-") as temp:
        base = Path(temp)
        if args.large:
            ledger = ROOT / "samples/large"
            a, b, config = ledger / "FolderA", ledger / "FolderB", ledger / "rule.json"
            expected = (52_720, 7_160, 7_160)
        else:
            a, b, config = base / "A", base / "B", CONFIG
            expected = fixture(base, args.rows)

        reference = None
        timings = {n: [] for n in args.threads}
        for i in range(args.repeats):
            # Rotate the starting worker count to spread out changes in machine load.
            start = i % len(args.threads)
            for threads in args.threads[start:] + args.threads[:start]:
                print(f"Round {i + 1}/{args.repeats}, {threads} worker(s)", flush=True)
                out = base / f"out-{threads}-{i}"
                started = time.perf_counter()
                subprocess.run(["dotnet", str(DLL), "--folder-a", str(a), "--folder-b", str(b),
                                "--config", str(config), "--output", str(out), "--threads", str(threads),
                                "--chunk-size", str(args.chunk_size)], check=True, stdout=subprocess.DEVNULL)
                wall = time.perf_counter() - started
                summary = json.loads((out / "global-summary.json").read_text(encoding="utf-8"))
                actual = tuple(summary[k] for k in ("matched", "onlyInA", "onlyInB"))
                if actual != expected:
                    raise RuntimeError(f"Expected {expected}, got {actual}")
                peak, phases = peak_workers((out / "reconcile.log").read_text(encoding="utf-8"))
                if peak > threads:
                    raise RuntimeError(f"Concurrency cap exceeded: {peak} > {threads}")
                hashes = report_hashes(out)
                if reference is None:
                    reference = hashes
                elif hashes != reference:
                    raise RuntimeError(f"CSV reports changed with {threads} workers in round {i + 1}")
                timings[threads].append(dict(
                    wallSeconds=wall, engineMilliseconds=summary["processingMilliseconds"],
                    peakWorkers=peak, peakByPhase=phases, counts=actual))
                shutil.rmtree(out)
        for threads, samples in timings.items():
            results.append(dict(threads=threads, medianSeconds=statistics.median(s["wallSeconds"] for s in samples),
                                runs=samples))
    baseline = next((r["medianSeconds"] for r in results if r["threads"] == 1), None)
    for result in results:
        result["speedupVsOneWorker"] = baseline / result["medianSeconds"] if baseline else None
        result["inputRowsPerSecond"] = 10 * args.rows / result["medianSeconds"]
    args.results.parent.mkdir(parents=True, exist_ok=True)
    args.results.write_text(json.dumps(dict(dataset="large" if args.large else "generated",
                                           rowsPerCsv=args.rows, inputRows=10 * args.rows,
                                           chunkSize=args.chunk_size, results=results), indent=2) + "\n")
    print("\nWorkers    Median    Speedup vs 1    Input rows/s")
    for result in results:
        ratio = result["speedupVsOneWorker"]
        speedup = f"{ratio:.2f}x" if ratio else "n/a"
        print(f"{result['threads']:7} {result['medianSeconds']:8.3f}s {speedup:>15} {result['inputRowsPerSecond']:15,.0f}")
    print(f"Verified counts and all 15 CSV reports. Details saved to {args.results}")


if __name__ == "__main__":
    main()
