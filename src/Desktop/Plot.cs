using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using P = QSplit.Point;

namespace QSplit.Desktop;

public partial class MainWindow
{
    private Brush ColorOf(string name) => (Brush)FindResource(name);
    private TextBlock Label(string value, int size, string color, bool bold = false) => new()
    {
        Text = value, FontSize = size, Foreground = ColorOf(color),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
    };

    private void Metric(string title, P p, string key)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(Label(title, 13, key, true));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        row.Children.Add(Label($"{p.MedianMs:F4}", 25, "Ink", true));
        row.Children.Add(Label("  ms", 14, "Muted"));
        panel.Children.Add(row);
        panel.Children.Add(Label($"P95   {p.P95Ms:F4} ms", 12, "Muted"));
        Cards.Children.Add(new Border { Style = (Style)FindResource("Card"), Child = panel, Margin = new Thickness(5, 0, 5, 0) });
    }

    private void ShowResults(Report r)
    {
        Empty.Visibility = Visibility.Collapsed;
        Results.Visibility = Exports.Visibility = Visibility.Visible;
        string input = r.Source == "GGUF" ? "GGUF" : T("Synthetic", "内置矩阵");
        Subheading.Text = $"{input}   /   {r.Format}    ·    {r.Rows:N0} × {r.Columns:N0}    ·    {r.WeightBytes / 1048576d:F2} MiB    ·    " +
            T($"{r.Settings.HoldoutRounds} holdout rounds", $"{r.Settings.HoldoutRounds} 轮独立复测");
        var d = r.Result;
        Cards.Children.Clear();
        Metric(T("CPU only", "仅 CPU"), d.Cpu, "Cpu");
        Metric(T("GPU only", "仅 GPU"), d.Gpu, "Gpu");
        double share = d.Mixed.CpuRows / (double)r.Rows;
        Metric(T($"Mixed   ·   {share:P1} CPU", $"协同   ·   CPU {share:P1}"), d.Mixed, "Wall");
        GraphTitle.Text = T("Search medians  /  ms", "搜索阶段中位耗时  /  ms");
        Legend.Children.Clear();
        foreach (var (title, key) in new[] { (T("End to end", "端到端"), "Wall"),
            (T("CPU workers", "CPU 工作线程"), "Cpu"), (T("GPU shader", "GPU 着色器"), "Gpu") })
        {
            var item = Label("●  " + title, 12, key, true);
            item.Margin = new Thickness(14, 0, 0, 0);
            Legend.Children.Add(item);
        }
        string choice = d.Recommendation == "Mixed" ? T("CPU + GPU", "CPU 与 GPU 协同") : d.Recommendation;
        Advice.Text = T($"Recommended   {choice}", $"建议分工   {choice}");
        int n = d.RecommendedCpuRows;
        Assignment.Text = T($"CPU  {n:N0} rows      GPU  {r.Rows - n:N0} rows", $"CPU  {n:N0} 行      GPU  {r.Rows - n:N0} 行");
        CpuWidth.Width = new GridLength(n, GridUnitType.Star);
        GpuWidth.Width = new GridLength(r.Rows - n, GridUnitType.Star);
        Engine.Text = T($"{r.CpuKernel}   ·   {r.Threads} workers   ·   {r.Lanes} lanes/group",
                        $"{r.CpuKernel}   ·   {r.Threads} 线程   ·   {r.Lanes} 线程/组");
        RatioLabel.Text = T("Mixed speedup vs. faster solo device", "协同相对较快单设备的加速比");
        Ratio.Text = $"{d.Speedup:F3}×";
        Interval.Text = $"95% CI    {d.Lower:F3} – {d.Upper:F3}×";
        Accuracy.Text = T("Verified   ·   max rel. L2   ", "校验通过   ·   最大相对 L2   ") + $"{r.WorstError.RelativeL2:E2}";
        ResetCaption();
        Chart();
    }

    private void ResetCaption() => Readout.Text = T("CPU share of output rows (%)   ·   Hover for timings",
        "CPU 分担的输出行比例 (%)   ·   移动鼠标查看每个比例的实测耗时");

    private const double LeftPad = 51, RightPad = 22;
    private double Span => Plot.ActualWidth - LeftPad - RightPad;
    private Line? cursor;

    private void ResizePlot(object sender, SizeChangedEventArgs e) => Chart();

    private void Chart()
    {
        if (report == null || Span < 100 || Plot.ActualHeight < 80) return;
        Plot.Children.Clear();
        var data = report.Sweep;
        double h = Plot.ActualHeight - 37;
        double highest = data.Max(p => Math.Max(p.MedianMs, Math.Max(p.WorkerMs ?? 0, p.ShaderMs ?? 0)));
        double max = Math.Max(.001, highest * 1.08);
        double X(double fraction) => LeftPad + Span * fraction;
        double Y(double ms) => 10 + h * (1 - ms / max);
        Line LineAt(double x, double y, double x1, double y1, string key, double width)
        {
            var line = new Line { X1 = x, Y1 = y, X2 = x1, Y2 = y1, StrokeThickness = width, Stroke = ColorOf(key) };
            Plot.Children.Add(line);
            return line;
        }
        void TextAt(string value, double x, double y)
        {
            var text = Label(value, 11, "Muted");
            text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(text, x - text.DesiredSize.Width / 2);
            Canvas.SetTop(text, y - text.DesiredSize.Height / 2);
            Plot.Children.Add(text);
        }
        for (int i = 0; i <= 4; ++i)
        {
            double v = max * i / 4;
            LineAt(X(0), Y(v), X(1), Y(v), "Edge", 1);
            TextAt(v.ToString(max < 1 ? "F3" : "F2"), 21, Y(v));
        }
        for (int i = 0; i <= 10; i++) TextAt($"{i * 10}%", X(i / 10d), Y(0) + 15);
        void Series(string brush, Func<P, double?> get, bool main)
        {
            var line = new Polyline { Stroke = ColorOf(brush), StrokeThickness = main ? 2.8 : 1.8,
                StrokeLineJoin = PenLineJoin.Round, Opacity = main ? 1 : .85 };
            Plot.Children.Add(line);
            foreach (P p in data)
            {
                if (get(p) is not double v) continue;
                double x = X((double)p.CpuRows / report.Rows), y = Y(v);
                line.Points.Add(new System.Windows.Point(x, y));
                if (!main) continue;
                bool selected = p.CpuRows == report.Result.Mixed.CpuRows;
                int size = selected ? 12 : 7;
                var dot = new Ellipse { Width = size, Height = size, Fill = selected ? ColorOf(brush) : Brushes.White,
                    Stroke = selected ? Brushes.White : ColorOf(brush), StrokeThickness = 2 };
                Canvas.SetLeft(dot, x - size / 2d);
                Canvas.SetTop(dot, y - size / 2d);
                Plot.Children.Add(dot);
            }
        }
        double best = X(report.Result.Mixed.CpuRows / (double)report.Rows);
        LineAt(best, Y(0), best, Y(max), "Wall", 1).StrokeDashArray = [3d, 3d];
        Series("Cpu", p => p.WorkerMs, false);
        Series("Gpu", p => p.ShaderMs, false);
        Series("Wall", p => p.MedianMs, true);
        cursor = LineAt(X(0), Y(0), X(0), Y(max), "Muted", 1);
        cursor.Visibility = Visibility.Collapsed;
    }

    private void Hover(object sender, MouseEventArgs e)
    {
        if (report == null || cursor == null) return;
        double share = (e.GetPosition(Plot).X - LeftPad) / Span;
        var p = report.Sweep.MinBy(p => Math.Abs(p.CpuRows - share * report.Rows))!;
        cursor.X1 = cursor.X2 = LeftPad + Span * p.CpuRows / report.Rows;
        cursor.Visibility = Visibility.Visible;
        Readout.Text = $"CPU  {(double)p.CpuRows / report.Rows:P1}    ·    P50  {p.MedianMs:F4} ms    ·    P95  {p.P95Ms:F4} ms    ·    {p.CpuRows:N0} + {report.Rows - p.CpuRows:N0} " + T("rows", "行");
    }

    private void LeavePlot(object sender, MouseEventArgs e)
    {
        if (cursor != null) cursor.Visibility = Visibility.Collapsed;
        ResetCaption();
    }
}
