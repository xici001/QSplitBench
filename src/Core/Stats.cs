namespace QSplit;

public sealed record Sample(int Round, int CpuRows, double WallMs, double? WorkerMs, double? ShaderMs);

public sealed record Point(int CpuRows, double MedianMs, double P95Ms, double? WorkerMs, double? ShaderMs)
{
    internal static Point Combine(IEnumerable<Sample> values)
    {
        Sample[] all = values.ToArray();
        double[] wall = all.Select(v => v.WallMs).Order().ToArray();
        static double? Maybe(IEnumerable<double?> raw)
        {
            var x = raw.Where(v => v.HasValue).Select(v => v!.Value).Order().ToArray();
            return x.Length == 0 ? null : Statistics.Middle(x);
        }
        return new(all[0].CpuRows, Statistics.Middle(wall), wall[(int)Math.Ceiling(.95 * wall.Length) - 1],
            Maybe(all.Select(s => s.WorkerMs)), Maybe(all.Select(s => s.ShaderMs)));
    }
}

public sealed record Decision(Point Cpu, Point Gpu, Point Mixed, double Speedup, double Lower,
    double Upper, int RecommendedCpuRows, string Recommendation, double MedianMs);

internal static class Statistics
{
    internal static double Middle(double[] sorted)
    {
        int n = sorted.Length;
        return (sorted[n / 2] + sorted[(n - 1) / 2]) / 2;
    }

    internal static Point[] Summarize(IEnumerable<Sample> data) => data.GroupBy(s => s.CpuRows)
        .OrderBy(g => g.Key).Select(Point.Combine).ToArray();

    // Resample matched rounds, retaining each round's GPU / mixed / CPU triplet.
    // The faster single-device median is re-selected within each resample.
    internal static Decision Decide(int rows, IReadOnlyList<Sample> data)
    {
        Point[] points = Summarize(data);
        if (points.Length != 3 || points[0].CpuRows != 0 || points[2].CpuRows != rows)
            throw new ArgumentException("Expected two endpoints and one mixed candidate.");
        var gpu = points[0];
        var mix = points[1];
        var cpu = points[2];
        var rounds = data.GroupBy(s => s.Round)
            .Select(g => g.OrderBy(s => s.CpuRows).ToArray()).ToArray();
        if (rounds.Length < 3 || rounds.Any(r => r.Length != 3 ||
            r[0].CpuRows != 0 || r[1].CpuRows != mix.CpuRows || r[2].CpuRows != rows ||
            r.Any(s => !double.IsFinite(s.WallMs) || s.WallMs <= 0)))
            throw new ArgumentException("Incomplete or invalid holdout samples.");
        var ratios = new double[2500];
        var rng = new Random(93175);
        int n = rounds.Length;
        var a = new double[n];
        var b = new double[n];
        var c = new double[n];
        for (int i = 0; i < ratios.Length; i++)
        {
            for (int j = 0; j < n; j++)
            {
                var triple = rounds[rng.Next(n)];
                a[j] = triple[0].WallMs;
                b[j] = triple[1].WallMs;
                c[j] = triple[2].WallMs;
            }
            Array.Sort(a);
            Array.Sort(b);
            Array.Sort(c);
            ratios[i] = Math.Min(Middle(a), Middle(c)) / Middle(b);
        }
        Array.Sort(ratios);
        double lower = ratios[(int)(ratios.Length * .025)];
        double upper = ratios[(int)(ratios.Length * .975)];
        var baseline = gpu.MedianMs <= cpu.MedianMs ? gpu : cpu;
        double speedup = baseline.MedianMs / mix.MedianMs;
        var winner = speedup >= 1.03 && lower > 1.02 ? mix : baseline;
        string name = winner == mix ? "Mixed" : winner == cpu ? "CPU" : "GPU";
        return new(cpu, gpu, mix, speedup, lower, upper, winner.CpuRows, name, winner.MedianMs);
    }
}
