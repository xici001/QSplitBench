using System.Text;

namespace QSplit;

public sealed record Tensor(string Name, Quant Type, int Rows, int Columns, long Offset, int Bytes)
{
    public override string ToString() => $"{Name}   ·   {Type}   ·   {Rows:N0} × {Columns:N0}   ·   {Bytes / 1048576d:F1} MiB";
}

// Read only the directory and the one requested packed matrix. No model code or tokenizer runs.
public static class Gguf
{
    private const long MaxHeader = 256L << 20;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private sealed class Header(BinaryReader reader, CancellationToken token)
    {
        private long budget = 8_000_000;
        private Stream File => reader.BaseStream;
        private static int Limit(ulong value, int max)
        {
            if (value > (ulong)max) throw new InvalidDataException("GGUF count exceeds inspection limit.");
            return (int)value;
        }

        private void Advance(long bytes)
        {
            if (bytes < 0 || bytes > Math.Min(MaxHeader, File.Length) - File.Position)
                throw new InvalidDataException("GGUF header is truncated or exceeds 256 MiB.");
            File.Seek(bytes, SeekOrigin.Current);
        }

        private string Name()
        {
            int size = Limit(reader.ReadUInt64(), 65535);
            if (size == 0 || File.Position + size > MaxHeader)
                throw new InvalidDataException("Invalid name in GGUF directory.");
            byte[] raw = reader.ReadBytes(size);
            if (raw.Length != size) throw new EndOfStreamException();
            string name = Utf8.GetString(raw);
            if (name.Any(char.IsControl)) throw new InvalidDataException("Control characters in a GGUF name.");
            return name;
        }

        private void Skip(uint kind, int count, int depth)
        {
            budget -= count;
            if (budget < 0 || depth > 8) throw new InvalidDataException("Too much nested GGUF metadata.");
            switch (kind)
            {
                case 0 or 1 or 7: Advance(count); break;
                case 2 or 3: Advance(count * 2L); break;
                case 4 or 5 or 6: Advance(count * 4L); break;
                case 10 or 11 or 12: Advance(count * 8L); break;
                case 8 or 9:
                    for (int i = 0; i < count; i++)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        if (kind == 8) Advance(Limit(reader.ReadUInt64(), (int)MaxHeader));
                        else Skip(reader.ReadUInt32(), Limit(reader.ReadUInt64(), 8_000_000), depth + 1);
                    }
                    break;
                default: throw new InvalidDataException($"Unknown GGUF metadata type {kind}.");
            }
        }

        public List<Tensor> Parse()
        {
            if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() is not (2 or 3))
                throw new InvalidDataException("Expected a little-endian GGUF v2 or v3 file.");
            int count = Limit(reader.ReadUInt64(), 500_000);
            int pairs = Limit(reader.ReadUInt64(), 100_000);
            uint align = 32;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < pairs; i++)
            {
                token.ThrowIfCancellationRequested();
                string key = Name();
                if (!keys.Add(key)) throw new InvalidDataException("Duplicate GGUF metadata key.");
                uint type = reader.ReadUInt32();
                if (key == "general.alignment")
                {
                    if (type != 4) throw new InvalidDataException("Expected uint32 alignment.");
                    align = reader.ReadUInt32();
                    if (align == 0 || align > 1 << 20 || (align & (align - 1)) != 0)
                        throw new InvalidDataException("Invalid GGUF alignment.");
                }
                else Skip(type, 1, 0);
            }
            var result = new List<Tensor>();
            keys.Clear();
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                string name = Name();
                if (!keys.Add(name)) throw new InvalidDataException("Duplicate tensor name.");
                int rank = Limit(reader.ReadUInt32(), 16);
                if (rank == 0) throw new InvalidDataException("Missing GGUF dimensions.");
                ulong columns = reader.ReadUInt64(), rows = rank >= 2 ? reader.ReadUInt64() : 0;
                bool matrix = rank >= 2;
                for (int d = 2; d < rank; d++) matrix &= reader.ReadUInt64() == 1;
                var format = (Quant)reader.ReadUInt32();
                ulong offset = reader.ReadUInt64();
                if (!matrix || format is not (Quant.Q4_0 or Quant.Q8_0 or Quant.Q4_K) ||
                    rows is < 32 or > 65535 || columns is < 1 or > 65536)
                    continue;
                int stride = Matrix.RowBytes(format, (int)columns);
                long bytes = checked((long)rows * stride);
                if (bytes > Matrix.MaxBytes) continue;
                if (offset > (ulong)File.Length || offset % align != 0)
                    throw new InvalidDataException("Unaligned or out-of-range tensor offset.");
                result.Add(new(name, format, (int)rows, (int)columns, (long)offset, (int)bytes));
            }
            Advance(0);
            long start = (File.Position + align - 1) / align * align;
            long last = start;
            foreach (var t in result.OrderBy(t => t.Offset))
            {
                if (t.Offset > File.Length - start - t.Bytes || start + t.Offset < last)
                    throw new InvalidDataException("An eligible tensor overlaps or is truncated.");
                last = start + t.Offset + t.Bytes;
            }
            return result.Select(t => t with { Offset = start + t.Offset }).OrderByDescending(t => t.Bytes).ToList();
        }
    }

    public static IReadOnlyList<Tensor> Inspect(string path, CancellationToken token = default)
    {
        using var reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        return new Header(reader, token).Parse();
    }

    public static Matrix Load(string path, string? name = null, CancellationToken token = default)
    {
        using var reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        var entries = new Header(reader, token).Parse();
        var chosen = entries.FirstOrDefault(t => name == null || t.Name == name)
            ?? throw new InvalidDataException("No matching 2D Q4_0, Q4_K or Q8_0 matrix within 256 MiB.");
        token.ThrowIfCancellationRequested();
        var m = new Matrix(chosen.Type, chosen.Rows, chosen.Columns, true);
        var stream = reader.BaseStream;
        stream.Position = chosen.Offset;
        stream.ReadExactly(m.Weights.AsSpan(0, chosen.Bytes));
        return m;
    }

    internal static IReadOnlyList<Tensor> InspectFixture(Stream stream) =>
        new Header(new BinaryReader(stream, Utf8, true), default).Parse();
}
