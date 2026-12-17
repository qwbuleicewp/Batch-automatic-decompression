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

        // [v3.0.0+] 注册代码页编码提供程序：.NET 8 默认不支持 GB18030/GBK，
        // 密码文件 / 优先规则文件若为 GBK 编码，未注册时读取会抛 ArgumentException，
        // 导致解压主流程整体失败。注册后 DecodeText 才能回退解码 GBK 中文密码。
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch (Exception) { }

        // 读设置判断是否允许多实例
        try
        {
            var bootSettings = new SettingsStore();
            _allowMulti = bootSettings.Data.TryGetValue("allow_multi_instance", out var v) && v is true;
        }
        catch (Exception)
        {
            _allowMulti = false;
        }

        if (!_allowMulti)
        {
            if (!Win32.AcquireSingleInstance())
            {
                // 已有实例：请求它置前并转交文件，自己退出
                var args = e.Args;
                Win32.NotifyExistingInstance(AppController.ParseCommandLinePaths(args));
                Shutdown();
                return;
            }
        }

        var paths = AppController.ParseCommandLinePaths(e.Args);
        var window = new MainWindow(paths);
        MainWindow = window;
        window.Show();

        // 恢复悬浮球
        if (window.Controller.Settings.Data.TryGetValue("ball_mode", out var bm) && bm is true)
        {
            window.Dispatcher.BeginInvoke(new Action(() => window.ToggleBallMode()), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        if (paths.Count > 0)
        {
            window.Dispatcher.BeginInvoke(new Action(() => window.Controller.AddPaths(paths)), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }
}
