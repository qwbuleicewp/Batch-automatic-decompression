using System.Drawing;
using System.Windows.Forms;

namespace AutoUnzip;

/// <summary>
/// 系统托盘图标（悬浮球保险）。悬浮球模式下主窗口 Hide()，托盘提供可操作入口：
/// 双击恢复主窗口、右键菜单退出悬浮球 / 打开设置 / 退出程序，无需任务管理器强杀。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly MainWindow _main;
    private NotifyIcon? _icon;
    private bool _disposed;

    public TrayIcon(MainWindow main)
    {
        _main = main;
    }

    public void Ensure()
    {
        if (_disposed || _icon != null) return;
        try
        {
            var icon = GetAppIcon();
            _icon = new NotifyIcon
            {
                Icon = icon,
                Text = "批量自动解压",
                Visible = true,
            };
            _icon.DoubleClick += OnDoubleClick;
            _icon.ContextMenuStrip = BuildMenu();
        }
        catch (Exception)
        {
            // 托盘创建失败不致命：仍有悬浮球窗口 + 任务栏入口兜底
            try { _icon?.Dispose(); } catch (Exception) { }
            _icon = null;
        }
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();

        var showItem = new ToolStripMenuItem("显示主窗口");
        showItem.Click += (_, _) => RestoreMain();
        menu.Items.Add(showItem);

        var ballItem = new ToolStripMenuItem("悬浮球模式") { Checked = true, CheckOnClick = false };
        ballItem.Click += (_, _) => _main.ExitBallFromBall();
        menu.Items.Add(ballItem);

        var settingsItem = new ToolStripMenuItem("设置界面");
        settingsItem.Click += (_, _) => { _main.ExitBallFromBall(); _main.ToggleSettingsPanel(); };
        menu.Items.Add(settingsItem);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => _main.Close();
        menu.Items.Add(exitItem);

        return menu;
    }

    private void OnDoubleClick(object? sender, EventArgs e) => RestoreMain();

    private void RestoreMain()
    {
        _main.ExitBallFromBall();
        _main.Show();
        _main.WindowState = System.Windows.WindowState.Normal;
        _main.Activate();
    }

    /// <summary>取应用图标：优先 exe 内置图标，退回 app_icon.ico，再退回系统默认图标。</summary>
    private static Icon GetAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var fromExe = Icon.ExtractAssociatedIcon(exe);
                if (fromExe != null) return fromExe;
            }
        }
        catch (Exception) { }

        var candidates = new[]
        {
            System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app_icon.ico"),
            System.IO.Path.Combine(Environment.CurrentDirectory, "app_icon.ico"),
        };
        foreach (var path in candidates)
        {
            try { if (System.IO.File.Exists(path)) return new Icon(path); }
            catch (Exception) { }
        }

        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _icon?.Dispose(); } catch (Exception) { }
        _icon = null;
    }
}
