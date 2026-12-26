using System.Buffers.Binary;
using System.Numerics;

namespace QSplit;

public enum Quant { Q4_0 = 2, Q8_0 = 8, Q4_K = 12 }

public sealed class Matrix
{
    public const int MaxBytes = 256 * 1024 * 1024;
    public int Rows { get; }
    public int Columns { get; }
    public int Stride { get; }
    public Quant Type { get; }
    public bool FromFile { get; }
    public int ByteCount => Stride * Rows;
    internal readonly byte[] Weights;
    internal readonly float[] Input;

    public static int RowBytes(Quant format, int columns)
    {
        int width = format == Quant.Q4_K ? 256 : 32;
        if (columns <= 0 || columns > 65536 || columns % width != 0)
            throw new ArgumentOutOfRangeException(nameof(columns), $"Use a multiple of {width}, up to 65536.");
        return columns / width * (format switch
        {
            Quant.Q4_0 => 18, Quant.Q8_0 => 34, Quant.Q4_K => 144,
            _ => throw new ArgumentException("Unsupported quantization.")
        });
    }

    internal Matrix(Quant type, int rows, int columns, bool fromFile)
    {
        Type = type;
        Columns = columns;
        Stride = RowBytes(type, columns);
        if (rows < 1 || rows > 65535 || (long)rows * Stride > MaxBytes)
            throw new ArgumentOutOfRangeException(nameof(rows), "Use 1–65535 rows and at most 256 MiB of weights.");
        Rows = rows;
        FromFile = fromFile;
        // One trailing half-word suffices for a final unaligned 32-bit GPU load.
        Weights = new byte[(ByteCount + 3) & ~3];
        Input = new float[columns];
        var rng = new Random(127);
        for (int i = 0; i < columns; i++)
            Input[i] = (rng.NextSingle() * 2f - 1) / MathF.Sqrt(columns);
    }

    public static Matrix Synthetic(Quant type, int rows, int columns)
    {
        var m = new Matrix(type, rows, columns, false);
        var rng = new Random(1977);
        rng.NextBytes(m.Weights);
        int block = RowBytes(type, type == Quant.Q4_K ? 256 : 32);
        for (int i = 0; i < m.ByteCount; i += block)
        {
            float scale = (.5f + rng.NextSingle()) * (type switch
            {
                Quant.Q4_0 => .0625f, Quant.Q8_0 => .00390625f, _ => .001f
            });
            if (type == Quant.Q4_0 && rng.Next(2) == 0) scale = -scale;
            PutHalf(m.Weights, i, scale);
            if (type == Quant.Q4_K) PutHalf(m.Weights, i + 2, scale * (5 + 4 * rng.NextSingle()));
        }
        return m;
    }

    internal static void PutHalf(byte[] buffer, int offset, float value) =>
        BinaryPrimitives.WriteHalfLittleEndian(buffer.AsSpan(offset), (Half)value);

    // Independent reference, indexed by element instead of by packed byte groups.
    internal double Decode(int row, int col)
    {
        int offset = row * Stride + RowBytes(Type, Type == Quant.Q4_K ? 256 : 32)
            * (col / (Type == Quant.Q4_K ? 256 : 32));
        double d = (float)BinaryPrimitives.ReadHalfLittleEndian(Weights.AsSpan(offset));
        if (Type == Quant.Q8_0)
            return d * unchecked((sbyte)Weights[offset + 2 + col % 32]);
        if (Type == Quant.Q4_0)
        {
            int b = Weights[offset + 2 + col % 16];
            return d * (((col & 16) == 0 ? b & 15 : b >> 4) - 8);
        }
        int group = (col / 32) % 8, lane = group % 4;
        int a = Weights[offset + 4 + lane], b1 = Weights[offset + 8 + lane];
        int both = Weights[offset + 12 + lane];
        int scale = group < 4 ? a & 63 : (both & 15) + 16 * (a >> 6);
        int bias = group < 4 ? b1 & 63 : (both >> 4) + 16 * (b1 >> 6);
        double min = (float)BinaryPrimitives.ReadHalfLittleEndian(Weights.AsSpan(offset + 2));
        int packed = Weights[offset + 16 + (group / 2) * 32 + col % 32];
        int q = (group & 1) == 0 ? packed & 15 : packed >> 4;
        return d * scale * q - min * bias;
    }
}

public sealed class Reference
{
    private readonly double[] expected;
    private readonly double[] norm;
    public Reference(Matrix m, CancellationToken token = default)
    {
        expected = new double[m.Rows];
        norm = new double[m.Rows];
        Parallel.For(0, m.Rows, new ParallelOptions
        {
            CancellationToken = token, MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 16)
        }, row =>
        {
            double sum = 0, l1 = 0;
            for (int i = 0; i < m.Columns; ++i)
            {
                double term = m.Decode(row, i) * m.Input[i];
                sum += term;
                l1 += Math.Abs(term);
            }
            expected[row] = sum;
            norm[row] = l1;
        });
        if (expected.Any(v => !double.IsFinite(v)))
            throw new InvalidDataException("Non-finite model scales or dot products.");
    }

    public ErrorStats Validate(float[] output)
    {
        if (output.Length != expected.Length) throw new InvalidDataException("Wrong vector length.");
        double worst = 0, error2 = 0, signal2 = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            double diff = Math.Abs(output[i] - expected[i]);
            if (!double.IsFinite(diff) || diff > 2e-6 + 2e-5 * norm[i])
                throw new InvalidDataException($"Row {i} failed the independent FP64 reference check (actual={output[i]:G7}, reference={expected[i]:G7}, l1={norm[i]:G7}). No result accepted.");
            worst = Math.Max(worst, diff);
            error2 += diff * diff;
            signal2 += expected[i] * expected[i];
        }
        return new(worst, Math.Sqrt(error2 / Math.Max(1e-30, signal2)));
    }
}

public sealed record ErrorStats(double MaxAbsolute, double RelativeL2);
