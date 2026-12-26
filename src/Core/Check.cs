namespace QSplit;

public static class Check
{
    private static void Ensure(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException($"Expected {typeof(T).Name}.");
    }

    private static void ExternalVectors()
    {
        // Computed independently by tests/reference.py with gguf 0.19.0.
        foreach (var (type, total, projection, norm) in new[]
        {
            (Quant.Q4_0, -2.625, -19.875, 10.078125),
            (Quant.Q8_0, -22.0, -274.375, 2972.75),
            (Quant.Q4_K, 5221.0, 887.25, 307758.25)
        })
        {
            var m = new Matrix(type, 1, type == Quant.Q4_K ? 256 : 32, false);
            for (int i = 0; i < m.Stride; i++) m.Weights[i] = (byte)((i * 37 + 11) % 256);
            Matrix.PutHalf(m.Weights, 0, .125f);
            if (type == Quant.Q4_K) Matrix.PutHalf(m.Weights, 2, .25f);
            double sum = 0, dot = 0, square = 0;
            for (int j = 0; j < m.Columns; j++)
            {
                double v = m.Decode(0, j);
                sum += v;
                dot += v * (j % 17 - 8);
                square += v * v;
            }
            Ensure(sum == total && dot == projection && square == norm, $"External fixture {type}");
        }
    }

    private static void Files()
    {
        // A hand-built, padded GGUF with a tokenizer array and two singleton trailing dimensions.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Name(string s) { writer.Write((ulong)s.Length); writer.Write(System.Text.Encoding.ASCII.GetBytes(s)); }
        writer.Write(0x46554747u);
        writer.Write(3u);
        writer.Write(1ul);
        writer.Write(2ul);
        Name("general.alignment"); writer.Write(4u); writer.Write(64u);
        Name("tokens"); writer.Write(9u); writer.Write(8u); writer.Write(2ul); Name("a"); Name("xyz");
        Name("weights"); writer.Write(4u);
        foreach (ulong n in new ulong[] { 256, 32, 1, 1 }) writer.Write(n);
        writer.Write(12u);
        long offset = stream.Position;
        writer.Write(0ul);
        long start = (stream.Length + 63) / 64 * 64;
        stream.SetLength(start + 144 * 32);
        stream.Position = 0;
        var tensor = Gguf.InspectFixture(stream).Single();
        Ensure(tensor.Offset == start && tensor.Rows == 32 && tensor.Columns == 256, "GGUF dimensions");
        stream.SetLength(stream.Length - 1);
        stream.Position = 0;
        Reject<InvalidDataException>(() => Gguf.InspectFixture(stream));
        stream.Position = offset;
        writer.Write(ulong.MaxValue);
        stream.Position = 0;
        Reject<InvalidDataException>(() => Gguf.InspectFixture(stream));
        stream.Position = 8;
        writer.Write(ulong.MaxValue);
        stream.Position = 0;
        Reject<InvalidDataException>(() => Gguf.InspectFixture(stream));
        Reject<ArgumentOutOfRangeException>(() => Matrix.Synthetic(Quant.Q4_K, 100, 257));
        Reject<ArgumentOutOfRangeException>(() => Matrix.Synthetic(Quant.Q8_0, 65535, 65536));
    }

    private static void Decisions()
    {
        Sample[] Make(double cpu, double gpu, double mixed) =>
            Enumerable.Range(0, 9).SelectMany(r => new[] {
                new Sample(r, 100, cpu, cpu, null), new Sample(r, 0, gpu, null, gpu),
                new Sample(r, 50, mixed, mixed / 2, mixed / 2)
            }).ToArray();
        Ensure(Statistics.Decide(100, Make(2, 1, .8)).Recommendation == "Mixed", "Mixed win");
        Ensure(Statistics.Decide(100, Make(1, 1.5, .99)).Recommendation == "CPU", "Conservative rule");
        Ensure(Statistics.Decide(100, Make(2, 1, 1.5)).Recommendation == "GPU", "GPU win");
        var incomplete = Make(2, 1, .9);
        Reject<ArgumentException>(() => Statistics.Decide(100, incomplete[1..]));
        var zero = new Matrix(Quant.Q4_K, 1, 256, false);
        var reference = new Reference(zero);
        Reject<InvalidDataException>(() => reference.Validate([float.NaN]));
        Reject<InvalidDataException>(() => reference.Validate([1f]));
        Reject<InvalidDataException>(() => reference.Validate([]));
    }

    internal static void Layouts()
    {
        var k = new Matrix(Quant.Q4_K, 1, 256, false);
        Matrix.PutHalf(k.Weights, 0, .5f);
        Matrix.PutHalf(k.Weights, 2, .25f);
        k.Weights[4] = 0x83;
        k.Weights[8] = 0xc4;
        k.Weights[12] = 0x76;
        k.Weights[16] = 0xb2;
        k.Weights[16 + 64] = 0x25;
        Ensure(k.Decode(0, 0) == 2 && k.Decode(0, 128) == .5 * 38 * 5 - .25 * 55, "Q4_K scale packing");
        var four = new Matrix(Quant.Q4_0, 1, 32, false);
        Matrix.PutHalf(four.Weights, 0, -2);
        four.Weights[2] = 0xf3;
        Ensure(four.Decode(0, 0) == 10 && four.Decode(0, 16) == -14, "Q4_0 half blocks");
        var eight = new Matrix(Quant.Q8_0, 1, 32, false);
        Matrix.PutHalf(eight.Weights, 0, .125f);
        eight.Weights[2] = 128;
        Ensure(eight.Decode(0, 0) == -16, "Q8_0 signed bytes");
    }

    public static void Run(bool gpu, bool warp, int index = 0)
    {
        Layouts();
        ExternalVectors();
        Files();
        Decisions();
        Console.WriteLine($"Known values OK. CPU path: {Simd.Backend}");
        if (gpu)
        {
            var k = Matrix.Synthetic(Quant.Q4_K, 1, 256);
            // Probe each sub-block, especially the odd byte lanes at 96 and 224.
            foreach (int col in new[] { 0, 1, 4, 16, 32, 64, 96, 128, 160, 192, 224, 255 })
            {
                Array.Clear(k.Input);
                k.Input[col] = 1;
                var values = new float[1];
                using var d = new Device(k, index, warp);
                d.Select(32);
                d.Submit(1);
                d.Read(values);
                Ensure(Math.Abs(k.Decode(0, col) - values[0]) < 1e-6, $"Q4_K column {col}");
            }
        }
        foreach (Quant type in Enum.GetValues<Quant>())
        foreach (int cols in type == Quant.Q4_K ? new[] { 256, 3840 } : new[] { 32, 1056, 4096 })
        {
            var m = Matrix.Synthetic(type, 77, cols);
            var reference = new Reference(m);
            var y = new float[m.Rows];
            using var team = new CpuTeam(m, y, 3);
            team.Begin(0);
            team.Wait();
            var cpuError = reference.Validate(y);
            Console.Write($"{type,-6} {cols,5}  CPU relative L2 {cpuError.RelativeL2:E2}");
            if (gpu)
            {
                using var device = new Device(m, index, warp);
                double worst = 0;
                foreach (int lanes in new[] { 32, 64, 128, 256 })
                {
                    device.Select(lanes);
                    foreach (int count in new[] { m.Rows, 1, 31, 76 })
                    {
                        Array.Fill(y, float.NaN);
                        device.Submit(count);
                        if (count < m.Rows) team.Begin(count);
                        device.Read(y);
                        if (count < m.Rows) team.Wait();
                        device.DeviceTime();
                        worst = Math.Max(worst, reference.Validate(y).RelativeL2);
                    }
                }
                Console.Write($"  {device.Name} worst relative L2 {worst:E2}");
            }
            Console.WriteLine();
        }
    }
}
