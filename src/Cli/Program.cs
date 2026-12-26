using System.Globalization;
using QSplit;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = new System.Text.UTF8Encoding(false);

const string help = """
QSplitBench 1.0.0   ·   Quantized matrix-vector inference microbenchmark

qsplit devices
qsplit list MODEL.gguf
qsplit selftest [--gpu | --warp] [--adapter 0]
qsplit run [--type Q4_K | Q4_0 | Q8_0] [--rows 8192] [--cols 4096]
qsplit run --gguf MODEL.gguf [--tensor NAME]

Run options
  --threads N   Fixed CPU worker count (default auto, up to 32 in auto mode)
  --adapter N   DXGI hardware adapter index, default 0
  --rounds N    Search rounds, default 7 (3–99)
  --holdout N   Final matched triplets, default 21 (9–201)
  --out PATH    Save PATH.json and PATH.csv (new files only)
  --json        Print a machine-readable report on stdout

Requires Windows x64 and D3D11 hardware for benchmarks. WARP is for validation only.
The GGUF reader picks the largest eligible matrix unless --tensor is set.
""";

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
try
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
    {
        Console.WriteLine(help);
        return 0;
    }
    if (args[0] == "devices" && args.Length == 1)
    {
        Console.WriteLine(Bench.CpuName());
        foreach (var a in Adapter.List()) Console.WriteLine($"[{a.Index}] {a.Name}");
        return 0;
    }
    if (args[0] == "list" && args.Length == 2)
    {
        var entries = Gguf.Inspect(args[1], cts.Token);
        foreach (var entry in entries) Console.WriteLine(entry);
        Console.Error.WriteLine($"{entries.Count} supported matrices.");
        return 0;
    }
    if (args[0] is not ("run" or "selftest")) throw new ArgumentException("Use qsplit --help for usage.");
    var options = new Dictionary<string, string>();
    for (int i = 1; i < args.Length; i++)
    {
        string key = args[i];
        bool flag = key is "--json" or "--gpu" or "--warp";
        bool known = args[0] == "selftest" ? key is "--gpu" or "--warp" or "--adapter" :
            key is "--type" or "--rows" or "--cols" or "--threads" or "--adapter" or "--gguf"
            or "--tensor" or "--rounds" or "--holdout" or "--out" or "--json";
        if (!known || options.ContainsKey(key)) throw new ArgumentException($"Unexpected option {key}.");
        if (!flag && (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
            throw new ArgumentException($"Missing value for {key}.");
        options[key] = flag ? "true" : args[++i];
    }
    int Number(string name, int fallback) => options.TryGetValue(name, out string? v) ?
        int.TryParse(v, out int n) ? n : throw new ArgumentException($"Invalid integer for {name}") : fallback;
    int index = Number("--adapter", 0);
    if (args[0] == "selftest")
    {
        if (options.ContainsKey("--gpu") && options.ContainsKey("--warp"))
            throw new ArgumentException("Select either --gpu or --warp.");
        bool warp = options.ContainsKey("--warp");
        Check.Run(warp || options.ContainsKey("--gpu"), warp, index);
        Console.WriteLine("All requested checks passed.");
        return 0;
    }

    string? prefix = options.GetValueOrDefault("--out");
    if (prefix != null && (File.Exists(prefix + ".json") || File.Exists(prefix + ".csv")))
        throw new IOException("Output exists. Choose a new --out prefix.");
    Matrix matrix;
    if (options.TryGetValue("--gguf", out string? path))
    {
        if (options.Keys.Any(k => k is "--rows" or "--cols" or "--type"))
            throw new ArgumentException("GGUF shape and type come from the tensor.");
        matrix = Gguf.Load(path, options.GetValueOrDefault("--tensor"), cts.Token);
    }
    else
    {
        if (options.ContainsKey("--tensor")) throw new ArgumentException("Use --tensor together with --gguf.");
        if (!Enum.TryParse<Quant>(options.GetValueOrDefault("--type", "Q4_K"), true, out var type) || !Enum.IsDefined(type))
            throw new ArgumentException("Use Q4_0, Q4_K or Q8_0.");
        matrix = Matrix.Synthetic(type, Number("--rows", 8192), Number("--cols", 4096));
    }

    var config = new Config(index, Number("--threads", 0), Number("--rounds", 7), Number("--holdout", 21));
    bool json = options.ContainsKey("--json");
    string stage = "";
    var report = Bench.Run(matrix, config, p =>
    {
        if (!json && stage != p.Phase) Console.Error.WriteLine($"[{p.Percent,3}%] {stage = p.Phase}");
    }, cts.Token);
    if (prefix != null)
    {
        Export.Save(prefix + ".json", Export.Json(report));
        Export.Save(prefix + ".csv", Export.Csv(report));
    }
    if (json)
    {
        Console.WriteLine(Export.Json(report));
        return 0;
    }
    var result = report.Result;
    Console.WriteLine($"{report.Source} {report.Format}   {report.Rows} x {report.Columns}   {report.WeightBytes / 1048576d:F1} MiB");
    Console.WriteLine($"{report.Cpu}   {report.CpuKernel}   {report.Threads} threads");
    Console.WriteLine($"{report.Gpu}   {report.Lanes} lanes/group");
    Console.WriteLine("CPU rows    Wall p50    Wall p95    Workers    Shader   (ms, search)");
    foreach (var p in report.Sweep)
        Console.WriteLine($"{p.CpuRows,8}  {p.MedianMs,10:F4}  {p.P95Ms,10:F4}  {p.WorkerMs,9:F4}  {p.ShaderMs,8:F4}");
    Console.WriteLine($"Holdout p50    CPU {result.Cpu.MedianMs:F4} ms    GPU {result.Gpu.MedianMs:F4} ms    Mixed {result.Mixed.MedianMs:F4} ms");
    Console.WriteLine($"Mixed CPU rows {result.Mixed.CpuRows}   Speedup {result.Speedup:F3}x   95% bootstrap [{result.Lower:F3}, {result.Upper:F3}]");
    Console.WriteLine($"Recommendation   {result.Recommendation}   CPU {result.RecommendedCpuRows} / GPU {report.Rows - result.RecommendedCpuRows} rows");
    Console.WriteLine($"Worst relative L2 {report.WorstError.RelativeL2:E3}. Single resident matrix, not tokens per second.");
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
catch (Exception ex) { Console.Error.WriteLine("qsplit: " + ex.GetBaseException().Message); return 2; }
