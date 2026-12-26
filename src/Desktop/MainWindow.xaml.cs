using Microsoft.Win32;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace QSplit.Desktop;

public partial class MainWindow : Window
{
    private bool zh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
    private readonly IReadOnlyList<Adapter> adapters;
    private string? file;
    private Report? report;
    private CancellationTokenSource? operation;
    private readonly string? snapshot;
    private string T(string en, string cn) => zh ? cn : en;

    public MainWindow(string[] args)
    {
        InitializeComponent();
        if (args.FirstOrDefault() == "--snapshot" && args.Length == 2)
        {
            snapshot = args[1];
            ShowInTaskbar = false;
            ShowActivated = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -12000;
            Top = -12000;
            zh = false;
            Loaded += async (_, _) => await Snapshot();
        }
        try { adapters = Adapter.List(); }
        catch (Exception ex) { adapters = []; Notice.Text = ex.Message; }
        DevicePicker.ItemsSource = adapters.Select(a => $"[{a.Index}] " + a.Name.Replace("(TM)", "").Replace("(R)", "").Replace(" Graphics", "")).ToArray();
        DevicePicker.SelectedIndex = adapters.Count > 0 ? 0 : -1;
        CpuName.Text = "CPU     " + Bench.CpuName();
        GpuName.Text = "GPU     " + (adapters.FirstOrDefault()?.Name ?? "—");
        DevicePicker.SelectionChanged += (_, _) =>
        {
            if (DevicePicker.SelectedIndex >= 0)
                DevicePicker.ToolTip = GpuName.Text = "GPU     " + adapters[DevicePicker.SelectedIndex].Name;
        };
        LanguageText();
        SourcePicker.SelectedIndex = 0;
        ModePicker.SelectedIndex = 1;
        WorkerPicker.SelectedIndex = 0;
        foreach (var box in new[] { SourcePicker, TensorPicker, DevicePicker, QuantPicker, WorkerPicker, ModePicker })
            box.SelectionChanged += (_, _) => ClearOldResult();
        Rows.TextChanged += (_, _) => ClearOldResult();
        Cols.TextChanged += (_, _) => ClearOldResult();
    }

    private bool translating;
    private void ClearOldResult()
    {
        if (translating || report == null) return;
        report = null;
        Results.Visibility = Exports.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible;
        Progress.Value = 0;
        Stage.Text = T("Ready", "准备就绪");
        Subheading.Text = T("Configuration changed. Run again.", "参数已改变，请重新测试。");
    }

    private void LanguageText()
    {
        translating = true;
        int source = Math.Max(0, SourcePicker.SelectedIndex);
        int workers = Math.Max(0, WorkerPicker.SelectedIndex);
        int mode = Math.Max(0, ModePicker.SelectedIndex);
        LanguageSwitch.Content = T("中文", "EN");
        SourceLabel.Text = T("Matrix source", "矩阵来源");
        SourcePicker.ItemsSource = new[] { T("Built-in matrix", "内置测试矩阵"), T("Local GGUF", "本地 GGUF 文件") };
        SourcePicker.SelectedIndex = source;
        QuantLabel.Text = T("Weight format", "权重量化格式");
        RowsLabel.Text = T("Rows", "输出行数");
        ColsLabel.Text = T("Columns", "输入列数");
        BrowseLabel.Text = T("Model file", "模型文件");
        Browse.Content = file == null ? T("Open GGUF…", "选择 GGUF…") : T("Change file…", "更换文件…");
        Browse.ToolTip = file;
        TensorLabel.Text = T("Tensor", "选择张量");
        AdapterLabel.Text = T("Graphics adapter", "图形设备");
        ThreadsLabel.Text = T("CPU threads", "CPU 线程数");
        WorkerPicker.ItemsSource = new[] { T("Automatic", "自动调优") }
            .Concat(Enumerable.Range(1, Math.Min(128, Environment.ProcessorCount)).Select(n => n.ToString())).ToArray();
        WorkerPicker.SelectedIndex = workers;
        ModeLabel.Text = T("Search / holdout rounds", "搜索轮数 / 独立复测轮数");
        ModePicker.ItemsSource = new[] { T("Quick    3 / 9", "快速    3 / 9"),
            T("Standard    7 / 21", "标准    7 / 21"), T("Extended    15 / 51", "深入    15 / 51") };
        ModePicker.SelectedIndex = mode;
        Heading.Text = T("CPU + GPU row split", "CPU 与 GPU 分工测试");
        Prompt.Text = T("Is it faster to split the work?", "一起算，真的会更快吗？");
        Description.Text = T("Compare one quantized matrix on the CPU, GPU and both together. Start with built-in weights, or select a tensor from a GGUF file. Every output row is checked against an independent FP64 reference.",
            "比较同一量化矩阵在 CPU、GPU 和两者协同时的耗时。直接用内置矩阵，或从 GGUF 文件中选一个张量。每次计算的所有输出行都要通过独立的双精度校验。");
        if (adapters.Count > 0)
            Notice.Text = T("For a steadier result, close other GPU workloads and keep the same power mode.",
                "建议先暂停其他高负载任务，并保持电源模式不变。");
        else Notice.Text = T("No Direct3D 11 hardware found.", "没有找到可用的 Direct3D 11 硬件。");
        Footnote.Text = T("Resident GEMV  ·  Includes dispatch and output readback. Excludes model loading. Not a tokens/s estimate.",
            "单矩阵常驻内存测试  ·  计入任务提交和结果回读，排除模型加载。不能据此推算整模生成速度。");
        Stage.Text = report == null ? T("Ready   ·   v1.0.0", "准备就绪   ·   v1.0.0") : T("Completed", "已完成");
        Run.Content = T("Run benchmark", "开始测试");
        Run.IsEnabled = adapters.Count > 0;
        Exports.Visibility = report == null ? Visibility.Collapsed : Visibility.Visible;
        if (report != null) ShowResults(report);
        else Subheading.Text = T("Quantized matrix–vector multiplication   /   FP32 accumulation", "量化矩阵向量乘法   /   FP32 累加");
        translating = false;
    }

    private void OnLanguage(object sender, RoutedEventArgs e)
    {
        zh = !zh;
        LanguageText();
    }

    private void ChangeSource(object sender, SelectionChangedEventArgs e)
    {
        bool fromFile = SourcePicker.SelectedIndex == 1;
        Synthetic.Visibility = fromFile ? Visibility.Collapsed : Visibility.Visible;
        FileInput.Visibility = fromFile ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Busy(bool active)
    {
        Form.IsEnabled = LanguageSwitch.IsEnabled = !active;
        Exports.IsEnabled = !active;
        Run.Content = active ? T("Cancel", "停止测试") : T("Run benchmark", "开始测试");
        if (active) { Progress.Value = 0; operation = new(); }
        else { operation?.Dispose(); operation = null; }
    }

    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "GGUF|*.gguf" };
        if (dialog.ShowDialog(this) != true) return;
        Busy(true);
        Stage.Text = T("Reading tensor directory…", "正在读取张量目录…");
        try
        {
            var tensors = await Task.Run(() => Gguf.Inspect(dialog.FileName, operation!.Token));
            if (tensors.Count == 0) throw new InvalidDataException(T("No supported 2D matrix within 256 MiB.",
                "没有找到不超过 256 MiB 的 Q4_0、Q4_K 或 Q8_0 二维矩阵。"));
            file = dialog.FileName;
            Browse.Content = T("Change file…", "更换文件…");
            Browse.ToolTip = file;
            TensorPicker.ItemsSource = tensors;
            TensorPicker.SelectedIndex = 0;
            Stage.Text = T($"{tensors.Count} eligible matrices", $"找到 {tensors.Count} 个可选矩阵");
        }
        catch (OperationCanceledException) { Stage.Text = T("Cancelled", "已取消"); }
        catch (Exception ex) { Failure(ex); }
        finally { Busy(false); }
    }

    private void Failure(Exception ex)
    {
        Stage.Text = T("Check the input or driver", "请检查输入或驱动");
        MessageBox.Show(this, ex.GetBaseException().Message, "QSplitBench", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        if (operation != null) { operation.Cancel(); return; }
        try { await Measure(); }
        catch (OperationCanceledException) { Stage.Text = T("Cancelled", "已取消"); }
        catch (Exception ex) { Failure(ex); }
    }

    private async Task Measure()
    {
        if (adapters.Count == 0) throw new InvalidOperationException("A hardware Direct3D 11 adapter is required.");
        var (rounds, holdout) = ModePicker.SelectedIndex switch { 0 => (3, 9), 2 => (15, 51), _ => (7, 21) };
        var config = new Config(adapters[DevicePicker.SelectedIndex].Index, WorkerPicker.SelectedIndex, rounds, holdout);
        var type = new[] { Quant.Q4_K, Quant.Q4_0, Quant.Q8_0 }[QuantPicker.SelectedIndex];
        bool fromFile = SourcePicker.SelectedIndex == 1;
        var tensor = TensorPicker.SelectedItem as Tensor;
        if (fromFile && (file == null || tensor == null))
            throw new ArgumentException(T("Choose a GGUF tensor first.", "请先选择 GGUF 文件中的张量。"));
        int.TryParse(Rows.Text, out int rows);
        int.TryParse(Cols.Text, out int columns);
        if (!fromFile && (rows < 32 || columns < 32))
            throw new ArgumentException(T("Specify at least 32 rows and columns.", "行数和列数至少为 32。"));
        Busy(true);
        Stage.Text = T("Preparing weights…", "准备权重…");
        report = null;
        Results.Visibility = Exports.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible;
        Subheading.Text = T("Measuring…", "正在测量…");
        var token = operation!.Token;
        var status = new Progress<Status>(p =>
        {
                if (operation == null || operation.Token != token || token.IsCancellationRequested) return;
            Progress.Value = p.Percent;
            string stage = p.Phase switch
            {
                "reference" => T("FP64 reference", "计算双精度基准"), "device" => T("Device setup", "初始化硬件"),
                "cpu" => T("CPU calibration", "CPU 线程调优"), "shader" => T("GPU calibration", "GPU 工作组调优"),
                "coarse" => T("Coarse sweep", "初步搜索"), "search" => T("Refined sweep", "细化搜索"),
                "holdout" => T("Holdout", "独立复测"), _ => T("Completed", "完成")
            };
            Stage.Text = p.Total > 0 ? $"{stage}   {p.Round}/{p.Total}" : stage;
        });
        try
        {
            var measured = await Task.Run(() =>
            {
                var matrix = fromFile ? Gguf.Load(file!, tensor!.Name, token) : Matrix.Synthetic(type, rows, columns);
                return Bench.Run(matrix, config, ((IProgress<Status>)status).Report, token);
            }, token);
            report = measured;
            Stage.Text = T("Completed   ·   all rows verified", "测试完成   ·   所有行校验通过");
            Progress.Value = 100;
            ShowResults(measured);
        }
        finally
        {
            if (report == null) Subheading.Text = T("No measurement retained", "未保留本次测量结果");
            Busy(false);
        }
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (report == null) return;
        string kind = sender == SaveImage ? "png" : sender == SaveCsv ? "csv" : "json";
        var dialog = new SaveFileDialog
        {
            Filter = $"{kind.ToUpperInvariant()}|*.{kind}", OverwritePrompt = false,
            FileName = $"QSplit-{report.Format}-{DateTime.Now:yyyyMMdd-HHmmss}.{kind}"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (kind == "png") Picture(dialog.FileName);
            else Export.Save(dialog.FileName, kind == "csv" ? Export.Csv(report) : Export.Json(report));
            Stage.Text = T("Saved", "已保存");
        }
        catch (Exception ex) { Failure(ex); }
    }

    private void Picture(string path)
    {
        Surface.UpdateLayout();
        var image = new RenderTargetBitmap((int)Surface.ActualWidth, (int)Surface.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(Surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        encoder.Save(output);
    }

    // The offline packaging test runs the real default matrix and renders both locales.
    private async Task Snapshot()
    {
        try
        {
            await Measure();
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Picture(snapshot! + ".png");
            Export.Save(snapshot! + ".json", Export.Json(report!));
            zh = true;
            LanguageText();
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Picture(snapshot! + "-zh.png");
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Application.Current.Shutdown(2);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e) => operation?.Cancel();
}
