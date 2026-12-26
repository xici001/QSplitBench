using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace QSplit;

internal static unsafe class Simd
{
    public static bool Supported => Avx2.IsSupported && Fma.IsSupported;
    public static string Backend => Supported ? "AVX2 + FMA" : "Scalar FP32";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Scale(byte* p) => (float)Unsafe.ReadUnaligned<Half>(p);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Bytes(byte* p) =>
        Avx2.ConvertToVector256Int32(Sse2.LoadScalarVector128((ulong*)p).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Affine(Vector256<int> q, Vector256<float> d, Vector256<float> bias)
        => Fma.MultiplyAdd(Avx.ConvertToVector256Single(q), d, bias);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Coeff(byte* p, int group, float d, float min,
        out Vector256<float> scale, out Vector256<float> bias)
    {
        int a, b;
        if (group < 4)
        {
            a = p[group] & 63;
            b = p[group + 4] & 63;
        }
        else
        {
            int packed = p[group + 4];
            a = (packed & 15) | ((p[group - 4] >> 6) << 4);
            b = (packed >> 4) | ((p[group] >> 6) << 4);
        }
        scale = Vector256.Create(d * a);
        bias = Vector256.Create(-min * b);
    }

    private static float FourK(byte* p, float* x, int columns)
    {
        var lo = Vector256<float>.Zero;
        var hi = lo;
        var mask = Vector256.Create(15);
        for (int k = 0; k < columns; k += 256, p += 144)
        {
            float d = Scale(p), m = Scale(p + 2);
            for (int g = 0; g < 8; g += 2)
            {
                Coeff(p + 4, g, d, m, out var ld, out var lb);
                Coeff(p + 4, g + 1, d, m, out var hd, out var hb);
                byte* q = p + 16 + g * 16;
                float* v = x + k + g * 32;
                for (int offset = 0; offset < 32; offset += 8)
                {
                    var bytes = Bytes(q + offset);
                    var l = Affine(Avx2.And(bytes, mask), ld, lb);
                    var h = Affine(Avx2.ShiftRightLogical(bytes, 4), hd, hb);
                    lo = Fma.MultiplyAdd(l, Avx.LoadVector256(v + offset), lo);
                    hi = Fma.MultiplyAdd(h, Avx.LoadVector256(v + 32 + offset), hi);
                }
            }
        }
        return Vector256.Sum(lo + hi);
    }

    private static float Four(byte* p, float* x, int columns)
    {
        var lo = Vector256<float>.Zero;
        var hi = lo;
        var mask = Vector256.Create(15);
        var zero = Vector256.Create(8);
        for (int k = 0; k < columns; k += 32, p += 18)
        {
            var d = Vector256.Create(Scale(p));
            for (int i = 0; i < 16; i += 8)
            {
                var bytes = Bytes(p + 2 + i);
                var l = Avx.ConvertToVector256Single(Avx2.And(bytes, mask) - zero);
                var h = Avx.ConvertToVector256Single(Avx2.ShiftRightLogical(bytes, 4) - zero);
                lo = Fma.MultiplyAdd(l * d, Avx.LoadVector256(x + k + i), lo);
                hi = Fma.MultiplyAdd(h * d, Avx.LoadVector256(x + k + i + 16), hi);
            }
        }
        return Vector256.Sum(lo + hi);
    }

    private static float Eight(byte* p, float* x, int columns)
    {
        var sum = Vector256<float>.Zero;
        for (int k = 0; k < columns; k += 32, p += 34)
        {
            var d = Vector256.Create(Scale(p));
            for (int i = 0; i < 32; i += 8)
            {
                var q = Sse2.LoadScalarVector128((ulong*)(p + 2 + i)).AsSByte();
                var v = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(q));
                sum = Fma.MultiplyAdd(v * d, Avx.LoadVector256(x + k + i), sum);
            }
        }
        return Vector256.Sum(sum);
    }

    internal static void Compute(Matrix m, float[] dst, int first, int last)
    {
        if (first < 0 || last < first || last > m.Rows || dst.Length < last)
            throw new ArgumentOutOfRangeException(nameof(last));
        fixed (byte* w = m.Weights)
        fixed (float* x = m.Input)
        {
            for (int row = first; row < last; row++)
            {
                byte* block = w + row * m.Stride;
                if (Supported)
                {
                    dst[row] = m.Type switch
                    {
                        Quant.Q4_K => FourK(block, x, m.Columns),
                        Quant.Q4_0 => Four(block, x, m.Columns),
                        _ => Eight(block, x, m.Columns)
                    };
                }
                else
                {
                    float sum = 0;
                    for (int i = 0; i < m.Columns; i++) sum += (float)m.Decode(row, i) * x[i];
                    dst[row] = sum;
                }
            }
        }
    }
}

// Workers sleep between samples. No ThreadPool ramp-up is included in the timings.
internal sealed class CpuTeam : IDisposable
{
    private readonly Matrix matrix;
    private readonly float[] output;
    private readonly Thread[] threads;
    private readonly AutoResetEvent[] start;
    private readonly CountdownEvent done = new(0);
    private volatile bool stop;
    private int first;
    private long began;
    private long finished;
    private Exception? error;

    public CpuTeam(Matrix m, float[] dst, int count)
    {
        if (count < 1 || count > 128) throw new ArgumentOutOfRangeException(nameof(count));
        matrix = m;
        output = dst;
        start = Enumerable.Range(0, count).Select(_ => new AutoResetEvent(false)).ToArray();
        threads = Enumerable.Range(0, count).Select(i => new Thread(() => Loop(i))
        {
            IsBackground = true, Name = $"qsplit worker {i}"
        }).ToArray();
        foreach (Thread t in threads) t.Start();
    }

    private void Loop(int index)
    {
        while (true)
        {
            start[index].WaitOne();
            if (stop) return;
            int rows = matrix.Rows - first;
            try
            {
                Simd.Compute(matrix, output, first + rows * index / threads.Length,
                    first + rows * (index + 1) / threads.Length);
            }
            catch (Exception ex) { Interlocked.CompareExchange(ref error, ex, null); }
            finally
            {
                long end = Stopwatch.GetTimestamp();
                long prior;
                do
                {
                    prior = Interlocked.Read(ref finished);
                    if (end <= prior) break;
                } while (Interlocked.CompareExchange(ref finished, end, prior) != prior);
                done.Signal();
            }
        }
    }

    public void Begin(int startRow)
    {
        first = startRow;
        finished = 0;
        done.Reset(threads.Length);
        began = Stopwatch.GetTimestamp();
        foreach (var e in start) e.Set();
    }

    public double Wait()
    {
        done.Wait();
        if (error != null) throw new InvalidOperationException("A CPU worker failed.", error);
        return Stopwatch.GetElapsedTime(began, Interlocked.Read(ref finished)).TotalMilliseconds;
    }

    public void Dispose()
    {
        done.Wait();
        stop = true;
        foreach (var e in start) e.Set();
        foreach (var t in threads) t.Join();
        foreach (var e in start) e.Dispose();
        done.Dispose();
    }
}
