using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AutoUnzip;

/// <summary>
/// 系统托盘图标：
///   - 悬浮球保险（v3.0.9）：悬浮球模式下主窗口 Hide()，托盘提供可操作入口；
///   - 系统托盘后台模式（v4.3.0）：设置-常规「开启系统托盘」后，关闭主窗口仅隐藏前台，
///     进程低功耗驻留；后台解压完成时托盘图标闪烁提示；再次双击 exe 或托盘图标恢复前台。
///   - [v4.3.1] 闪烁效果改为「图标隐藏 / 显示」交替（显示时带结果色徽标），不再只是换徽标图标。
/// 右键菜单动态生成：显示主窗口 /（悬浮球模式时）退出悬浮球模式 / 设置 / 退出程序。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly MainWindow _main;
    private NotifyIcon? _icon;
    private ContextMenuStrip? _menu;
    private Icon? _baseIcon;
    private Icon? _badgeIcon;
    private System.Windows.Threading.DispatcherTimer? _flashTimer;
    private int _flashRemaining;
    private bool _flashOn;
    private bool _background;
    private Color _badgeColor;

    public TrayIcon(MainWindow main)
    {
        _main = main;
    }

    /// <summary>确保托盘图标存在（可重复调用；Dispose 后再次调用会重新创建）。返回是否可用。</summary>
    public bool Ensure()
    {
        if (_icon != null) return true;
        try
        {
            _baseIcon = GetAppIcon();
            _menu = BuildMenu();
            _icon = new NotifyIcon
            {
                Icon = _baseIcon!,
                Text = BuildTip(),
                Visible = true,
                ContextMenuStrip = _menu,
            };
            _icon.DoubleClick += OnDoubleClick;
            return true;
        }
        catch (Exception)
        {
            try { _icon?.Dispose(); } catch (Exception) { }
            _icon = null;
            try { _menu?.Dispose(); } catch (Exception) { }
            _menu = null;
            try { _baseIcon?.Dispose(); } catch (Exception) { }
            _baseIcon = null;
            return false;
        }
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) =>
        {
            // [v4.3.1] 用户打开托盘菜单即结束闪烁，保证图标恢复显示可操作
            if (_flashTimer != null) StopFlash();
            RebuildMenu(menu);
        };
        RebuildMenu(menu);
        return menu;
    }

    private void RebuildMenu(ContextMenuStrip menu)
    {
        menu.Items.Clear();

        var showItem = new ToolStripMenuItem("显示主窗口");
        showItem.Click += (_, _) => _main.RestoreFromTrayOrBall();
        menu.Items.Add(showItem);

        if (_main.IsBallMode)
        {
            var ballItem = new ToolStripMenuItem("退出悬浮球模式");
            ballItem.Click += (_, _) => _main.ExitBallFromBall();
            menu.Items.Add(ballItem);
        }

        var settingsItem = new ToolStripMenuItem("设置界面");
        settingsItem.Click += (_, _) => _main.OpenSettingsFromTray();
        menu.Items.Add(settingsItem);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("退出程序");
        exitItem.Click += (_, _) => _main.ExitFromTrayMenu();
        menu.Items.Add(exitItem);
    }

    private void OnDoubleClick(object? sender, EventArgs e) => _main.RestoreFromTrayOrBall();

    /// <summary>更新托盘悬停提示（后台运行中 / 上次批次结果）。</summary>
    public void SetTrayTip(bool background, string? lastResult = null)
    {
        _background = background;
        if (!background) _lastResult = null;
        else if (!string.IsNullOrEmpty(lastResult)) _lastResult = lastResult;
        if (_icon == null) return;
        try { _icon.Text = BuildTip(); } catch (Exception) { }
    }

    private string? _lastResult;

    private string BuildTip()
    {
        var tip = "批量自动解压";
        if (_background) tip += "｜后台运行中";
        if (!string.IsNullOrEmpty(_lastResult)) tip += "｜上次：" + _lastResult;
        return tip.Length > 60 ? tip[..60] : tip;
    }

    /// <summary>[v4.3.1] 后台解压完成且前台未打开：仅在系统托盘闪烁图标（图标隐藏 / 显示交替，显示时带结果色徽标）。</summary>
    public void Flash(string result)
    {
        if (_icon == null && !Ensure()) return;
        var label = result switch { "success" => "成功", "failed" => "失败", "mixed" => "部分成功", _ => "完成" };
        var color = result switch
        {
            "success" => Color.FromArgb(0x22, 0xc5, 0x5e),
            "failed" => Color.FromArgb(0xef, 0x44, 0x44),
            "mixed" => Color.FromArgb(0xf5, 0x9e, 0x0b),
            _ => Color.FromArgb(0x3b, 0x82, 0xf6),
        };
        _lastResult = label;
        if (_icon != null)
        {
            try { _icon.Text = BuildTip(); } catch (Exception) { }
        }
        try
        {
            if (_badgeIcon == null || _badgeColor != color)
            {
                try { _badgeIcon?.Dispose(); } catch (Exception) { }
                _badgeIcon = CreateBadgeIcon(_baseIcon, color);
                _badgeColor = color;
            }
        }
        catch (Exception) { _badgeIcon = null; }
        if (_icon == null) return;
        if (_flashTimer == null)
        {
            _flashTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _flashTimer.Tick += (_, _) => OnFlashTick();
        }
        _flashRemaining = 12;   // 约 4.8 秒：显示→隐藏→显示交替
        _flashOn = true;
        ApplyFlashVisual();
        _flashTimer.Stop();
        _flashTimer.Start();
    }

    private void OnFlashTick()
    {
        if (_flashRemaining <= 0) { StopFlash(); return; }
        _flashRemaining--;
        if (_flashRemaining == 0) { StopFlash(); return; }
        _flashOn = !_flashOn;
        ApplyFlashVisual();
    }

    /// <summary>[v4.3.1] 闪烁可视化：显示阶段显示带结果色徽标的图标并置 Visible=true，隐藏阶段 Visible=false（托盘图标消失）。</summary>
    private void ApplyFlashVisual()
    {
        if (_icon == null) return;
        try
        {
            if (_flashOn)
            {
                _icon.Icon = _badgeIcon ?? _baseIcon;
                _icon.Visible = true;
            }
            else
            {
                _icon.Visible = false;
            }
        }
        catch (Exception) { }
    }

    /// <summary>停止闪烁并恢复基础图标（确保图标重新可见）。</summary>
    public void StopFlash()
    {
        try { _flashTimer?.Stop(); } catch (Exception) { }
        _flashRemaining = 0;
        _flashOn = false;
        if (_icon == null) return;
        try
        {
            _icon.Icon = _baseIcon;
            _icon.Visible = true;
        }
        catch (Exception) { }
    }

    private static Icon? CreateBadgeIcon(Icon? baseIcon, Color color)
    {
        try
        {
            using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (baseIcon != null)
                {
                    try { g.DrawIcon(baseIcon, new Rectangle(0, 0, 32, 32)); }
                    catch (Exception)
                    {
                        using var baseBmp = baseIcon.ToBitmap();
                        g.DrawImage(baseBmp, new Rectangle(0, 0, 30, 30));
                    }
                }
                using var fill = new SolidBrush(color);
                using var ring = new Pen(Color.White, 2f);
                g.FillEllipse(fill, 17, 17, 14, 14);
                g.DrawEllipse(ring, 17, 17, 14, 14);
            }
            IntPtr h = bmp.GetHicon();
            try
            {
                using var tmp = Icon.FromHandle(h);
                return (Icon)tmp.Clone();
            }
            finally { DestroyIcon(h); }
        }
        catch (Exception) { return null; }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>取应用图标（始终返回可释放的独立 Icon）：exe 内置图标 → app_icon.ico → 系统默认图标。</summary>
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

        return (Icon)SystemIcons.Application.Clone();
    }

    public void Dispose()
    {
        try { _flashTimer?.Stop(); } catch (Exception) { }
        _flashTimer = null;
        _flashRemaining = 0;
        _flashOn = false;
        if (_icon != null)
        {
            try { _icon.Visible = false; } catch (Exception) { }
            try { _icon.Dispose(); } catch (Exception) { }
            _icon = null;
        }
        try { _menu?.Dispose(); } catch (Exception) { }
        _menu = null;
        try { _baseIcon?.Dispose(); } catch (Exception) { }
        _baseIcon = null;
        try { _badgeIcon?.Dispose(); } catch (Exception) { }
        _badgeIcon = null;
        _lastResult = null;
    }
}
