# QSplitBench

[Windows x64 download](https://github.com/xici001/QSplitBench/releases/latest) · [简体中文](README.zh-CN.md) · [Nine real-weight runs](docs/results.md) · [Methods](docs/method.md) · [CI](https://github.com/xici001/QSplitBench/actions/workflows/verify.yml)

**Does a quantized matrix run faster if the CPU and GPU work on it together?** Pick one GGUF tensor or a built-in matrix. QSplitBench runs it on each device, splits the output rows between them, then checks the best mixed split in a separate experiment.

![Desktop results for the built-in 72 MiB matrix](docs/desktop.png)

The example above used the built-in Q4_K matrix. [Its raw report](docs/runs/desktop.json) includes every search and holdout timing. The chart shows the search. The three numbers above it come from the holdout.

## Try it

1. Extract the **entire** [Windows ZIP](https://github.com/xici001/QSplitBench/releases/latest) into a writable folder. Keep the five native DLLs next to the executables. Open `QSplitBench.exe`.
2. Pause other heavy workloads. Click **Run benchmark**. The default desktop matrix uses 72 MiB of packed weights. You do not need a model download or an installed .NET runtime.
3. Hover over the chart for timings. Export JSON for all samples, CSV for analysis or PNG for a screenshot. Choose new filenames.
4. To test a real tensor, select **Local GGUF**, open a file and pick a supported matrix. Only the directory and selected weight range are read. No model code is executed.

The benchmark requires Windows x64, Direct3D 11 feature level 11.0 and the system shader compiler. The CPU uses AVX2 and FMA where available, with a scalar fallback. Only the Radeon 8060S has been tested on physical hardware so far. WARP runs correctness tests only.

## A real result that changed with matrix shape

Three independent processes tested each matrix on a Ryzen AI Max+ 392 with Radeon 8060S. Each process repeated its final comparison 51 times. Speedup is the median time of the faster solo device divided by the mixed median. Values below 1 mean splitting took longer.

| Packed format | Output rows × columns | Mixed speedup in three runs | Mixed recommendations |
| --- | ---: | --- | ---: |
| Q4_K | 19,968 × 6,656 | 1.103× · 1.078× · 1.108× | 2 / 3 |
| Q4_0 | 6,656 × 33,280 | 0.613× · 1.105× · 0.745× | 0 / 3 |
| Q8_0 | 1,280 × 5,120 | 0.909× · 0.980× · 1.035× | 0 / 3 |

Both format and shape changed. These results cannot isolate the effect of quantization. [Read the full table, uncertainty intervals and measurement limits](docs/results.md).

**Scope** · This measures one resident matrix-vector multiply with a fixed synthetic activation, including dispatch and host readback. It excludes model loading and activation upload. It cannot predict end-to-end tokens/s, and a row share cannot be used as a layer-offload percentage in an inference engine.

## Command line

Open PowerShell in the extracted folder. The default CLI shape is smaller than the desktop default. Specify dimensions explicitly to reproduce the desktop workload.

```powershell
.\qsplit.exe devices
.\qsplit.exe selftest --gpu
.\qsplit.exe run --type Q4_K --rows 16384 --cols 8192 --out trial
.\qsplit.exe list .\model.gguf
.\qsplit.exe run --gguf .\model.gguf --tensor blk.0.ffn_gate.weight --rounds 15 --holdout 51 --out gate
```

Omit `--tensor` to select the largest eligible tensor in that file. Use `--adapter N` to select a hardware adapter, `--threads N` to fix CPU worker count, or `--json` for machine-readable stdout. The `--out` prefix creates new JSON and CSV files. Runs are local and offline. Reports include hardware names and shapes. Model paths, tensor names and weight values are excluded from JSON and CSV. Check screenshots before sharing.

Supported input is little-endian GGUF v2/v3 with Q4_K, Q4_0 or Q8_0 matrices. Trailing singleton dimensions are accepted. Limits are 32–65,535 rows, up to 65,536 columns and 256 MiB per packed tensor. Multi-expert stacks and whole-model inference are out of scope.

## Implementation

- [CPU kernel](src/Core/Cpu.cs) unpacks blocks into registers and accumulates FP32 products using AVX2/FMA. Persistent workers own disjoint output rows.
- [GPU shader](src/Core/Gemv.hlsl) fuses unpacking and reduction. The [D3D11 backend](src/Core/D3D.cs) compiles HLSL for each group width and records GPU timestamps.
- [Search](src/Core/Bench.cs) calibrates CPU workers and GPU group size, then refines the row split. [Paired bootstrap](src/Core/Stats.cs) evaluates the locked candidate with 2,500 resamples.
- [Validation](src/Core/Check.cs) checks independent FP64 results and byte-layout fixtures. Every measured iteration checks every output row outside the timed region. [An independent Python audit](tests/audit.py) recomputes reported medians, P95, ratios and decisions.

## Build and check

Use the .NET 10 SDK. There are no third-party runtime dependencies. CPU self-tests and the report audit can run outside Windows.

```sh
dotnet run -c Release --project src/Cli -- selftest
python tests/audit.py
```

On Windows, `dotnet run -c Release --project src/Desktop` starts the UI. Run `.\scripts\build.ps1` to publish and verify the Windows ZIP on a machine with a hardware adapter. The script writes into a new folder under `artifacts`. The ZIP is unsigned. Compare `Get-FileHash` output with `SHA256SUMS.txt` on the release page.

[MIT](LICENSE) · [Report a reproducible issue](https://github.com/xici001/QSplitBench/issues/new)
