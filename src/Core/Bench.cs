using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace QSplit;

public sealed record Config(int AdapterIndex = 0, int Threads = 0, int SearchRounds = 7, int HoldoutRounds = 21);
public sealed record Status(string Phase, int Percent, int Round = 0, int Total = 0);
public sealed record Tuning(string Kind, int Value, double MedianMs);
public sealed record Report(string Version, string Source, int Rows, int Columns, string Format, int WeightBytes,
    string Cpu, string Gpu, string CpuKernel, int Threads, int Lanes, Config Settings,
    ErrorStats WorstError, Tuning[] Tuning, Point[] Sweep, Decision Result, Sample[] Search, Sample[] Holdout);

public static class Bench
{
    public static string CpuName()
    {
        if (!X86Base.IsSupported) return RuntimeInformation.ProcessArchitecture.ToString();
        Span<int> name = stackalloc int[12];
        for (int i = 0; i < 3; i++)
        {
            var (a, b, c, d) = X86Base.CpuId(unchecked((int)0x80000002) + i, 0);
            name[4 * i] = a;
            name[4 * i + 1] = b;
            name[4 * i + 2] = c;
            name[4 * i + 3] = d;
        }
        return Encoding.ASCII.GetString(MemoryMarshal.AsBytes(name)).Trim(' ', '\0');
    }

    private static int[] ThreadChoices(int requested)
    {
        int n = Math.Min(32, Environment.ProcessorCount);
        if (requested > 0) return [requested];
        return new[] { 1, n / 4, n / 2, n * 3 / 4, n }.Where(v => v > 0).Distinct().ToArray();
    }

    public static Report Run(Matrix m, Config options, Action<Status>? progress = null,
        CancellationToken token = default)
    {
        if (m.Rows < 32) throw new ArgumentException("Choose a matrix with at least 32 rows.");
        if (options.SearchRounds is < 3 or > 99 || options.HoldoutRounds is < 9 or > 201 ||
            options.Threads is < 0 or > 128)
            throw new ArgumentException("Use 3–99 search rounds, 9–201 holdout rounds and 0–128 threads.");
        void Update(string phase, int percent, int i = 0, int n = 0)
        {
            token.ThrowIfCancellationRequested();
            progress?.Invoke(new Status(phase, percent, i, n));
        }
        Update("reference", 4);
        var check = new Reference(m, token);
        float[] output = new float[m.Rows];
        double maxAbs = 0, maxL2 = 0;
        Update("device", 12);
        using var gpu = new Device(m, options.AdapterIndex);

        Sample Measure(CpuTeam? team, int count, int round)
        {
            token.ThrowIfCancellationRequested();
            int deviceRows = m.Rows - count;
            Array.Fill(output, float.NaN);
            long start = Stopwatch.GetTimestamp();
            if (deviceRows != 0) gpu.Submit(deviceRows);
            if (count != 0) team!.Begin(deviceRows);
            if (deviceRows != 0) gpu.Read(output);
            double? workers = count == 0 ? null : team!.Wait();
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            double? shader = deviceRows == 0 ? null : gpu.DeviceTime();
            var errors = check.Validate(output);
            maxAbs = Math.Max(maxAbs, errors.MaxAbsolute);
            maxL2 = Math.Max(maxL2, errors.RelativeL2);
            return new Sample(round, count, elapsed, workers, shader);
        }

        // Tune each device independently, before choosing any row partition.
        var trials = new List<Tuning>();
        void Profile(string kind, int value, CpuTeam? pool)
        {
            int host = pool == null ? 0 : m.Rows;
            for (int i = 0; i < 4; ++i) Measure(pool, host, -1);
            var times = new double[7];
            for (int i = 0; i < times.Length; i++) times[i] = Measure(pool, host, i).WallMs;
            Array.Sort(times);
            trials.Add(new(kind, value, Statistics.Middle(times)));
        }
        int[] choices = ThreadChoices(options.Threads);
        for (int i = 0; i < choices.Length; ++i)
        {
            Update("cpu", 15 + i * 14 / choices.Length, i + 1, choices.Length);
            using var cohort = new CpuTeam(m, output, choices[i]);
            Profile("threads", choices[i], cohort);
        }
        int[] widths = [32, 64, 128, 256];
        for (int i = 0; i < widths.Length; i++)
        {
            Update("shader", 30 + i * 12 / widths.Length, i + 1, widths.Length);
            gpu.Select(widths[i]);
            Profile("lanes", widths[i], null);
        }
        var threads = trials.Where(t => t.Kind == "threads").MinBy(x => x.MedianMs)!;
        var lanes = trials.Where(t => t.Kind == "lanes").MinBy(x => x.MedianMs)!;
        gpu.Select(lanes.Value);
        using var cpu = new CpuTeam(m, output, threads.Value);
        var random = new Random(51879);

        Sample[] Sweep(int[] candidates, int rounds, string phase, int from, int to)
        {
            var samples = new Sample[rounds * candidates.Length];
            foreach (int count in candidates) Measure(cpu, count, -1);
            int next = 0;
            for (int k = 0; k < rounds; k++)
            {
                Update(phase, from + k * (to - from) / rounds, k + 1, rounds);
                random.Shuffle(candidates);
                foreach (int count in candidates) samples[next++] = Measure(cpu, count, k + 1);
            }
            return samples;
        }

        // Coarse scan plus the ideal no-contention balance. Refine around the
        // best measured interior point, keeping both endpoints in the final grid.
        int predicted = (int)Math.Round(m.Rows * lanes.MedianMs / (threads.MedianMs + lanes.MedianMs));
        int[] coarse = Enumerable.Range(0, 11).Select(i => (int)Math.Round(i * m.Rows / 10d))
            .Append(Math.Clamp(predicted, 1, m.Rows - 1)).Distinct().Order().ToArray();
        var initial = Sweep(coarse, 3, "coarse", 43, 52);
        Point BestMixed(Point[] results) => results.Where(p => p.CpuRows > 0 && p.CpuRows < m.Rows)
            .MinBy(p => p.MedianMs)!;
        int best = BestMixed(Statistics.Summarize(initial)).CpuRows;
        int[] grid = coarse.Concat(Enumerable.Range(-3, 7)
            .Select(k => best + (int)Math.Round(k * m.Rows * .025)))
            .Where(n => n >= 0 && n <= m.Rows).Distinct().Order().ToArray();
        var search = Sweep(grid, options.SearchRounds, "search", 53, 81);
        Point[] summary = Statistics.Summarize(search);
        int locked = BestMixed(summary).CpuRows;
        var holdout = Sweep([0, locked, m.Rows], options.HoldoutRounds, "holdout", 82, 98);
        var decision = Statistics.Decide(m.Rows, holdout);
        Update("complete", 100);
        return new("1.0.0", m.FromFile ? "GGUF" : "Synthetic", m.Rows, m.Columns, m.Type.ToString(),
            m.ByteCount, CpuName(), gpu.Name, Simd.Backend, threads.Value, lanes.Value, options,
            new(maxAbs, maxL2), trials.ToArray(), summary, decision, search, holdout);
    }
}
