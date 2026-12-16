#!/usr/bin/env python3
"""Generate deterministic data, run the real CLI, compare counts and observe concurrency.
No external Python packages. Requires a built Release .NET executable and free disk space.
"""
import argparse
import csv
import json
from pathlib import Path
import random
import re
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


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rows", type=int, default=100_000, help="Rows per CSV (10 CSVs total)")
    parser.add_argument("--threads", type=int, nargs="+", default=[1, 2, 4])
    parser.add_argument("--chunk-size", type=int, default=10_000)
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--results", type=Path, default=ROOT / "artifacts/benchmark.json")
    args = parser.parse_args()
    if args.rows < 1 or args.repeats < 1:
        parser.error("rows and repeats must be positive")
    if not DLL.is_file():
        parser.error("Build Release first: dotnet build CsvReconciliation.sln -c Release")
    results = []
    with tempfile.TemporaryDirectory(prefix="reconcile-benchmark-") as temp:
        import shutil
        base = Path(temp)
        expected = fixture(base, args.rows)
        for threads in args.threads:
            samples = []
            for i in range(args.repeats):
                out = base / f"out-{threads}-{i}"
                started = time.perf_counter()
                subprocess.run(["dotnet", str(DLL), "--folder-a", str(base / "A"), "--folder-b", str(base / "B"),
                                "--config", str(CONFIG), "--output", str(out), "--threads", str(threads),
                                "--chunk-size", str(args.chunk_size)], check=True)
                wall = time.perf_counter() - started
                summary = json.loads((out / "global-summary.json").read_text())
                actual = tuple(summary[k] for k in ("matched", "onlyInA", "onlyInB"))
                if actual != expected:
                    raise RuntimeError(f"Expected {expected}, got {actual}")
                peak, phases = peak_workers((out / "reconcile.log").read_text())
                if peak > threads:
                    raise RuntimeError(f"Concurrency cap exceeded: {peak} > {threads}")
                samples.append(dict(wallSeconds=wall, engineMilliseconds=summary["processingMilliseconds"],
                                    peakWorkers=peak, peakByPhase=phases, counts=actual))
                shutil.rmtree(out)
            results.append(dict(threads=threads, medianSeconds=statistics.median(s["wallSeconds"] for s in samples),
                                runs=samples))
    baseline = next((r["medianSeconds"] for r in results if r["threads"] == 1), None)
    for result in results:
        result["speedupVsOneWorker"] = baseline / result["medianSeconds"] if baseline else None
        result["inputRowsPerSecond"] = 10 * args.rows / result["medianSeconds"]
    args.results.parent.mkdir(parents=True, exist_ok=True)
    args.results.write_text(json.dumps(dict(rowsPerCsv=args.rows, inputRows=10 * args.rows,
                                           chunkSize=args.chunk_size, results=results), indent=2) + "\n")
    print(json.dumps(results, indent=2))


if __name__ == "__main__":
    main()
