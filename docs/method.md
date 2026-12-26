# Measurement protocol

For a packed matrix W with R rows and C columns, each path produces the same FP32 vector y = W x. The vector x is drawn once from a seeded uniform distribution scaled by 1/√C. For a candidate with c CPU rows, the GPU writes rows [0, R − c) and the CPU writes [R − c, R). There is no approximation from partitioning the rows.

## Kernels and checks

The [GGUF reader](../src/Core/Gguf.cs) bounds variable-length metadata, checks tensor offsets and reads one eligible matrix into packed host memory. Memory is also allocated for the full GPU copy, the input vectors, outputs and staging buffers. The 256 MiB limit applies to one packed matrix. The implementation makes no zero-copy assumption about unified memory.

| Layout | Values per block | Packed bytes | Main operation |
| --- | ---: | ---: | --- |
| Q4_0 | 32 | 18 | Split each byte into two 4-bit lanes, subtract 8 and multiply by the FP16 scale. |
| Q8_0 | 32 | 34 | Sign-extend each byte and multiply by the FP16 scale. |
| Q4_K | 256 | 144 | Unpack eight pairs of 6-bit scale and minimum coefficients. Combine with two block-wide FP16 factors and the 4-bit samples. |

The CPU SIMD loop consumes eight packed bytes at a time and accumulates products with fused multiply-add. The GPU uses one thread group per row, storing partial sums in group-shared memory. Each reduction step synchronizes all lanes. The shader handles unaligned 32-bit reads in the 18- and 34-byte blocks. The group sizes 32, 64, 128 and 256 are software parameters, independent of the device's hardware wave size.

A separately indexed scalar decoder computes double-precision dot products. Before accepting any sample, each output must be finite and satisfy

```text
abs(y_test − y_ref) ≤ 0.000002 + 0.00002 × sum_j abs(W_ij × x_j)
```

This bound accounts for cancellation within a dot product. The report includes the maximum absolute error and largest relative L2 error across iterations. The CI self-test includes scale-packing fixtures, single-column probes, odd block counts, every group width and uneven CPU/GPU partitions. The optional `tests/reference.py` regenerates the external check values using NumPy and `gguf==0.19.0`.

References for the layouts are the [GGUF specification](https://github.com/ggml-org/ggml/blob/master/docs/gguf.md) and [GGUF quantization definitions](https://github.com/ggml-org/llama.cpp/blob/master/gguf-py/gguf/quants.py).

## What is timed

- **Wall time** starts before GPU submission or CPU signaling. The main thread submits the GPU work and output staging copy, flushes the queue, starts any CPU workers, waits for GPU readback and then joins the CPU result. Inactive paths are bypassed. The mixed path includes the overhead of the full staging copy and the host copy of the active output prefix.
- **Worker time** runs from signaling until the last CPU worker finishes its rows. The threads are persistent and use static partitions. Thread creation is outside timing.
- **Shader time** uses [Direct3D timestamp and disjoint queries](https://learn.microsoft.com/en-us/windows/win32/api/d3d11/ne-d3d11-d3d11_query) bracketing the dispatch. It excludes host submission and output copying. Disjoint, invalid or zero-length readings are omitted from device medians and recorded as null. Wall time remains the decision metric.

GPU memory and both input vectors stay resident. Model parsing, input upload, code compilation, shader creation, correctness checks and timestamp retrieval are outside wall timing. GPU work and CPU work overlap, so their individual times should not be summed. Tiered compilation is disabled to reduce changes in generated code during the sweep.

## Search and independent confirmation

1. In auto mode, try one worker and approximately 25%, 50%, 75% and 100% of up to 32 available logical processors. A fixed thread count is also accepted. Calibrate the four shader group widths. Each configuration gets four warmups and seven measured samples. Keep each device's lowest median.
2. Sweep both endpoints and tenths of the matrix. Include the CPU share predicted by the ratio of the GPU median to the sum of both medians. This is an initial guess that ignores contention. Run three shuffled rounds after warmup.
3. Add candidates around the best interior split at ±2.5, ±5 and ±7.5 percentage points. Warm each candidate once and randomize candidate order in every search round. Choose the lowest mixed median. All rounding is to whole rows.
4. Freeze the mixed candidate. Collect new matched triplets of CPU-only, GPU-only and that mixed candidate. Shuffle order within each triplet. The cards and recommendation use only these holdout timings. P95 is the nearest-rank 95th percentile.
5. Compute speedup as min(median CPU, median GPU) / median mixed. Draw 2,500 bootstrap samples of whole triplets with replacement using a fixed seed. Recompute the faster solo median within each sample. Use the 2.5th and 97.5th empirical percentiles.
6. Recommend the mixed split only for speedup ≥ 1.03 and lower interval bound > 1.02. Otherwise use the faster solo median. These thresholds are conservative defaults, not universal physical constants. P95 is reported separately and does not influence the rule.

The bootstrap treats rounds as exchangeable. Changes in clock rate, thermal state or competing workloads can invalidate that assumption. Repeat the whole process. The search does not optimize mixed-specific thread counts, partition across layers or measure data transfers between model stages. No end-to-end inference speedup is implied.
