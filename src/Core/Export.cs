using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QSplit;

public static class Export
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string Json(Report report) => JsonSerializer.Serialize(report, JsonOptions);

    public static string Csv(Report report)
    {
        var text = new StringBuilder("phase,round,cpu_rows,gpu_rows,wall_ms,worker_ms,shader_ms\n");
        foreach (var (phase, samples) in new[] { ("search", report.Search), ("holdout", report.Holdout) })
            foreach (var s in samples)
                text.Append(CultureInfo.InvariantCulture,
                    $"{phase},{s.Round},{s.CpuRows},{report.Rows - s.CpuRows},{s.WallMs:R},{s.WorkerMs:R},{s.ShaderMs:R}\n");
        return text.ToString();
    }

    public static void Save(string path, string content)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(file, new UTF8Encoding(false));
        writer.Write(content);
    }
}
