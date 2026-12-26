# Three matrices, nine processes

A Ryzen AI Max+ 392 and a Radeon 8060S ran the Windows x64 release on Windows 11. Each trial started a new CLI process with automatic CPU thread selection, 15 search rounds and 51 holdout rounds. The order was Q4_K, Q4_0, Q8_0 repeated three times. Each link opens the raw JSON, including unsuccessful mixed trials.

| Run | Workers / lanes | CPU ms | GPU ms | CPU rows in mix | Mixed ms | Speedup | 95% interval | Pick |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |
| [Q4_0 #1](runs/study-q40-1.json) | 24 / 64 | 3.7966 | 0.8533 | 1,014 | 1.3911 | 0.613× | 0.520–0.875 | GPU |
| [Q4_0 #2](runs/study-q40-2.json) | 24 / 64 | 2.8641 | 0.9132 | 998 | 0.8262 | 1.105× | 0.915–1.495 | GPU |
| [Q4_0 #3](runs/study-q40-3.json) | 24 / 64 | 4.1925 | 0.8570 | 1,000 | 1.1496 | 0.745× | 0.532–0.895 | GPU |
| [Q4_K #1](runs/study-q4k-1.json) | 24 / 64 | 1.5752 | 0.6315 | 3,647 | 0.5725 | 1.103× | 1.039–1.167 | Mixed |
| [Q4_K #2](runs/study-q4k-2.json) | 24 / 64 | 1.5502 | 0.6366 | 4,789 | 0.5903 | 1.078× | 1.016–1.143 | GPU |
| [Q4_K #3](runs/study-q4k-3.json) | 12 / 64 | 1.6698 | 0.6568 | 3,994 | 0.5926 | 1.108× | 1.023–1.155 | Mixed |
| [Q8_0 #1](runs/study-q80-1.json) | 24 / 256 | 0.1467 | 0.1023 | 160 | 0.1125 | 0.909× | 0.845–0.991 | GPU |
| [Q8_0 #2](runs/study-q80-2.json) | 12 / 64 | 0.1209 | 0.0954 | 128 | 0.0973 | 0.980× | 0.926–1.020 | GPU |
| [Q8_0 #3](runs/study-q80-3.json) | 18 / 256 | 0.1380 | 0.1003 | 64 | 0.0969 | 1.035× | 0.997–1.068 | GPU |

The times above are holdout medians, including synchronization and host readback. Maximum relative L2 error across these nine reports was 7.241e-7. The bootstrap interval describes variability within a run. The differences between processes demonstrate further variability.

### What the measurements support

- **Q4_K, 19,968 × 6,656.** The mixed median beat both standalone medians in all three processes. Only two intervals cleared the decision threshold. The number of CPU rows selected also varied.
- **Q4_0, 6,656 × 33,280.** The second process showed a positive point estimate, with uncertainty spanning a slowdown. The other two observed clear slowdowns.
- **Q8_0, 1,280 × 5,120.** The fastest solo device finished in about a tenth of a millisecond. One apparent mixed win was too small to survive the decision rule.

The same type can perform differently at a different shape or on another machine. Driver activity, power policy, clock changes, scheduling, CPU worker startup within a sample and memory contention all contribute. No hardware counters were recorded, so these runs do not isolate a cause.

### Reproduce the procedure

The private model weights are excluded. For equivalent shapes with seeded synthetic weights, run this PowerShell loop from a writable directory beside the extracted CLI.

```powershell
foreach ($i in 1..3) {
    .\qsplit.exe run --type Q4_K --rows 19968 --cols 6656 --rounds 15 --holdout 51 --out "k-$i"
    .\qsplit.exe run --type Q4_0 --rows 6656 --cols 33280 --rounds 15 --holdout 51 --out "four-$i"
    .\qsplit.exe run --type Q8_0 --rows 1280 --cols 5120 --rounds 15 --holdout 51 --out "eight-$i"
}
```

For actual weights use `qsplit run --gguf model.gguf --tensor NAME --rounds 15 --holdout 51 --out run1`. Choose a new output name for each process.

Run `python tests/audit.py` in the repository root to recompute the summary statistics from the included data. Pass JSON filenames to check other runs. A sibling CSV is compared sample by sample when present. The audit checks that the reported interval and point estimate imply the recorded decision. It does not independently recompute the bootstrap bounds.

[How the benchmark works](method.md) · [Back to README](../README.md)
