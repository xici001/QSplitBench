"""Recalculate holdout summaries and check that the winner was fixed before the holdout."""
import csv
import json
import math
import statistics
import sys
from collections import defaultdict
from pathlib import Path


def require(condition, message):
    if not condition:
        raise ValueError(message)


def audit(path):
    data = json.loads(path.read_text(encoding="utf-8"))
    rows = data["rows"]
    result = data["result"]
    require(data["source"] in ("GGUF", "Synthetic"), "input kind")
    for phase in ("search", "holdout"):
        n = data["settings"][phase + "Rounds"]
        samples = data[phase]
        groups = defaultdict(list)
        for sample in samples:
            groups[sample["cpuRows"]].append(sample)
            require(0 < sample["wallMs"] < math.inf, "invalid duration")
        summaries = data["sweep"] if phase == "search" else [result[k] for k in ("cpu", "gpu", "mixed")]
        require(set(groups) == {p["cpuRows"] for p in summaries}, "missing candidate")
        for point in summaries:
            measured = groups[point["cpuRows"]]
            require(sorted(s["round"] for s in measured) == list(range(1, n + 1)), "rounds")
            times = sorted(s["wallMs"] for s in measured)
            require(math.isclose(statistics.median(times), point["medianMs"]), "median")
            require(times[math.ceil(.95 * n) - 1] == point["p95Ms"], "p95")
    best = min((p for p in data["sweep"] if 0 < p["cpuRows"] < rows), key=lambda p: p["medianMs"])
    require(best["cpuRows"] == result["mixed"]["cpuRows"], "wrong holdout candidate")
    solo = min(result["gpu"]["medianMs"], result["cpu"]["medianMs"])
    ratio = solo / result["mixed"]["medianMs"]
    require(math.isclose(ratio, result["speedup"]), "speedup")
    choose = "GPU" if solo == result["gpu"]["medianMs"] else "CPU"
    if ratio >= 1.03 and result["lower"] > 1.02:
        choose = "Mixed"
    require(choose == result["recommendation"], "decision")
    require(result["recommendedCpuRows"] == result[choose.lower()]["cpuRows"], "CPU share")
    raw = path.with_suffix(".csv")
    if raw.is_file():
        with raw.open(newline="", encoding="utf-8") as f:
            observed = list(csv.DictReader(f))
        expected = [(phase, s) for phase in ("search", "holdout") for s in data[phase]]
        require(len(observed) == len(expected), "CSV length")
        for row, (phase, s) in zip(observed, expected):
            require(row["phase"] == phase and int(row["round"]) == s["round"], "CSV phase")
            require(int(row["cpu_rows"]) == s["cpuRows"] and int(row["gpu_rows"]) == rows - s["cpuRows"], "CSV split")
            for field in ("wall", "worker", "shader"):
                text = row[field + "_ms"]
                require((float(text) if text else None) == s[field + "Ms"], "CSV duration")
    print(f"{path.name:22} {len(data['holdout'])//3:3} triplets   {ratio:.3f}x   {choose}")


if __name__ == "__main__":
    paths = [Path(p) for p in sys.argv[1:]] or sorted(Path("docs/runs").glob("*.json"))
    require(paths, "Supply JSON reports or run in the repository root")
    for report in paths:
        audit(report)
