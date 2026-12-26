using System.Windows;
using System.Windows.Media;

namespace QSplit.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == "--snapshot")
            RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        MainWindow = new MainWindow(e.Args);
        MainWindow.Show();
    }
}
