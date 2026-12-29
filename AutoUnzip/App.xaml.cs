using System.Windows;
using System.Text;                       // [v3.0.0+] 注册 GB18030 等代码页编码所需
using AutoUnzip.Kernel;
namespace AutoUnzip;
public partial class App : Application
{
    private static bool _allowMulti;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        }
        catch (Exception) { }
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch (Exception) { }
        try
        {
            var bootSettings = new SettingsStore();
            _allowMulti = bootSettings.Data.TryGetValue("allow_multi_instance", out var v) && v is true;
        }
        catch (Exception)
        {
            _allowMulti = false;
        }
        var launch = LaunchCommand.ParseArgs(e.Args);
        if (!_allowMulti)
        {
            if (!Win32.AcquireSingleInstance())
            {
                LaunchCommandQueue.Enqueue(launch);
                Shutdown();
                return;
            }
        }
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        if (window.Controller.Settings.Data.TryGetValue("ball_mode", out var bm) && bm is true)
        {
            window.Dispatcher.BeginInvoke(new Action(() => window.ToggleBallMode()), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        if (launch.Paths.Count > 0)
        {
            window.Dispatcher.BeginInvoke(new Action(() => window.ApplyLaunchCommand(launch)), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }
}
