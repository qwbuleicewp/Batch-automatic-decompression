using System.Windows;
using System.Text;                       // [v3.0.0+] 注册 GB18030 等代码页编码所需
using AutoUnzip.Kernel;

namespace AutoUnzip;

public partial class App : Application
{
    private static bool _allowMulti;
    private static bool _trayEnabled;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // [v3.0.8+] 引入 WinForms 托盘图标后，显式把 WinForms 的 HighDpiMode 对齐到
        // PerMonitorV2，避免 WinForms 运行时把进程 DPI 感知降级成 SystemAware，
        // 导致 WPF 在 150% 等非 100% 缩放下布局错乱（此前已修过的高 DPI 问题）。
        try
        {
            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        }
        catch (Exception) { }

        // [v3.0.0+] 注册代码页编码提供程序：.NET 8 默认不支持 GB18030/GBK，
        // 密码文件 / 优先规则文件若为 GBK 编码，未注册时读取会抛 ArgumentException，
        // 导致解压主流程整体失败。注册后 DecodeText 才能回退解码 GBK 中文密码。
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch (Exception) { }

        // 读设置判断是否允许多实例 / 是否开启系统托盘
        try
        {
            var bootSettings = new SettingsStore();
            _allowMulti = bootSettings.Data.TryGetValue("allow_multi_instance", out var v) && v is true;
            _trayEnabled = bootSettings.Data.TryGetValue("tray_enable", out var tv) && tv is true;
        }
        catch (Exception)
        {
            _allowMulti = false;
            _trayEnabled = false;
        }

        var launch = LaunchCommand.ParseArgs(e.Args);
        if (!_allowMulti)
        {
            if (!Win32.AcquireSingleInstance())
            {
                // [v4.2.0] 已有实例：右键菜单多选会为每个选中项各启动一次进程，命令写 spool 队列，
                // 由已运行主窗口轮询合并入队（避免丢路径/互相取消展开），自己退出。
                // [v4.3.0] 无路径（再次双击 exe）则写 restore 信号：让已运行实例退出系统托盘/悬浮球、
                // 恢复前台（同一进程、队列不刷新），不新开窗口。
                if (launch.Paths.Count > 0) LaunchCommandQueue.Enqueue(launch);
                else LaunchCommandQueue.EnqueueRestore();
                Shutdown();
                return;
            }
        }

        var window = new MainWindow();
        MainWindow = window;
        // [v4.3.0] 开启系统托盘时，资源管理器右键 Q/W 冷启动 → 不显示主窗口，托盘后台静默入队解压；
        // 解压完成仅在系统托盘图标闪烁。双击 exe 启动（无参数）仍正常显示主窗口。
        bool startHidden = !_allowMulti && _trayEnabled && launch.ExplicitCommand && !launch.IsPlugin && launch.Paths.Count > 0;
        if (startHidden)
        {
            window.StartHiddenInTray();
        }
        else
        {
            window.Show();
        }

        // 恢复悬浮球
        if (window.Controller.Settings.Data.TryGetValue("ball_mode", out var bm) && bm is true)
        {
            window.Dispatcher.BeginInvoke(new Action(() => window.ToggleBallMode()), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
        if (launch.Paths.Count > 0)
        {
            window.Dispatcher.BeginInvoke(new Action(() => window.ApplyLaunchCommand(launch)), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        // [v4.3.0] Windows 关机/注销：立即终止解压（杀子进程）、停止计时器、销毁托盘图标，绝不弹窗阻止关机
        e.Cancel = false;
        try { (MainWindow as MainWindow)?.PrepareForSystemShutdown(); } catch (Exception) { }
    }
}
