using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AutoUnzip;

/// <summary>悬浮球窗口（像素点阵表情 + 转圈动画）。</summary>
public class BallWindow : Window
{
    private readonly MainWindow _main;
    private string _state = "face";
    private double _spinAngle;
    private System.Windows.Threading.DispatcherTimer? _spinTimer;
    private bool _resizing;
    private bool _moved;
    private Point _press;
    private Point _origin;
    private double _size0;
    // [v3.2.3+] 文件拖入悬停中：避免把「放下文件」误判成小球左键单击（红叉态会退出悬浮球）
    private bool _dropHover;
    private ContextMenu? _menu;

    // [v3.2.3+] 取屏幕绝对光标位置（物理像素），再按当前 DPI 换算成 WPF 单位。
    // Python 版用的是 event.x_root/y_root；旧 C# 移植误用 e.GetPosition(null)——
    // 那是相对窗口根视觉的坐标，窗口一动基准跟着动，形成正反馈 → 大幅移动时抖动。
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    private Point ScreenCursorDip()
    {
        if (!GetCursorPos(out var p)) return PointToScreen(Mouse.GetPosition(this));
        var device = new Point(p.X, p.Y);
        // [v3.2.4+] 构造阶段本窗口尚未 Show，PresentationSource 可能为 null；
        // 回退到主窗口的 DPI 变换（主窗口已显示），保证「开球时定位到鼠标」换算准确。
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
                     ?? PresentationSource.FromVisual(_main)?.CompositionTarget?.TransformFromDevice;
        return transform?.Transform(device) ?? device;
    }

    private static readonly Brush FaceBg = new SolidColorBrush(Color.FromRgb(0xee, 0xf3, 0xf8));
    private static readonly Brush FaceFg = new SolidColorBrush(Color.FromRgb(0x2b, 0x3a, 0x48));
    private static readonly Brush OkBg = new SolidColorBrush(Color.FromRgb(0xd6, 0xf5, 0xdc));
    private static readonly Brush OkFg = new SolidColorBrush(Color.FromRgb(0x12, 0xb3, 0x4a));
    private static readonly Brush BadBg = new SolidColorBrush(Color.FromRgb(0xfb, 0xdc, 0xdc));
    private static readonly Brush BadFg = new SolidColorBrush(Color.FromRgb(0xe1, 0x1d, 0x1d));
    private static readonly Brush WarnBg = new SolidColorBrush(Color.FromRgb(0xfd, 0xf1, 0xc7));
    private static readonly Brush WarnFg = new SolidColorBrush(Color.FromRgb(0xf0, 0x8a, 0x00));
    private static readonly Brush Spin = new SolidColorBrush(Color.FromRgb(0x2f, 0x6f, 0xd0));

    public BallWindow(MainWindow main)
    {
        _main = main;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Topmost = true;
        Width = 64;
        Height = 64;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Transparent;
        // [v3.0.8+] 悬浮球窗口在任务栏留入口：主窗口 Hide() 后若无任务栏项，
        // 桌面/托盘都找不到，只能任务管理器强杀（悬浮球保险需求）。
        ShowInTaskbar = true;
        Title = "批量自动解压";
        // [v3.0.8+] 初始位置：屏幕工作区右下角（留边距），避免 Left/Top 为 NaN 时
        // 悬浮球出现在屏幕外或 0,0 被其它窗口盖住。
        var wa = System.Windows.SystemParameters.WorkArea;
        int size = main.Controller.Settings.Data.TryGetValue("ball_size", out var bs)
            && int.TryParse(bs?.ToString(), out var bsv) ? Math.Clamp(bsv, 25, 100) : 64;
        Width = size; Height = size;
        // [v3.2.4+] 旧实现固定生成在屏幕右下角。改为生成在鼠标当前位置、且鼠标指向球的中心：
        // 构造函数由 SetBallMode 在点击「悬浮球模式」时同步 new，此刻光标仍在按钮上即用户鼠标位置。
        // 用屏幕绝对光标 + 主窗口 DPI 换算，夹进工作区保证整球可见（贴边时鼠标可能略偏离正中心）。
        var cursor = ScreenCursorDip();
        Left = Math.Clamp(cursor.X - size / 2.0, wa.Left, Math.Max(wa.Left, wa.Right - size));
        Top = Math.Clamp(cursor.Y - size / 2.0, wa.Top, Math.Max(wa.Top, wa.Bottom - size));
        MouseLeftButtonDown += OnPress;
        MouseMove += OnMove;
        MouseLeftButtonUp += OnRelease;
        MouseRightButtonUp += OnMenu;
        // [v3.2.3+] 悬浮球本身作为文件拖放目标：走主程序正常批量解压流程
        AllowDrop = true;
        DragEnter += OnBallDragOver;
        DragOver += OnBallDragOver;
        DragLeave += (_, _) => _dropHover = false;
        Drop += OnBallDrop;
    }

    public void SetState(string state)
    {
        _state = state;
        if (state == "busy") StartSpin(); else StopSpin();
        InvalidateVisual();
    }

    // [v3.6.7+] 到底模式开关变化时只重绘待机表情，不改动当前状态
    // （busy 转圈、绿√/黄！/红× 结果图标都不受影响）。
    public void RefreshFace()
    {
        if (Dispatcher.CheckAccess()) InvalidateVisual();
        else Dispatcher.BeginInvoke(new Action(InvalidateVisual));
    }

    private void StartSpin()
    {
        if (_spinTimer != null) return;
        _spinAngle = 0;
        _spinTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _spinTimer.Tick += (_, _) => { _spinAngle = (_spinAngle + 24) % 360; InvalidateVisual(); };
        _spinTimer.Start();
    }

    private void StopSpin()
    {
        if (_spinTimer != null) { _spinTimer.Stop(); _spinTimer = null; }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 5) return;

        (Brush bg, Brush fg) = _state switch
        {
            "success" => (OkBg, OkFg),
            "failed" => (BadBg, BadFg),
            "mixed" => (WarnBg, WarnFg),
            _ => (FaceBg, FaceFg),
        };

        dc.DrawRoundedRectangle(bg, new Pen(Mix(fg, bg, 0.55), 1), new Rect(0, 0, size, size), size * 0.18, size * 0.18);

        if (_state == "busy")
        {
            DrawSpinner(dc, size);
            return;
        }

        var pattern = _state switch
        {
            "success" => Check,
            "failed" => Cross,
            "mixed" => Bang,
            // [v3.6.7+] 旧实现待机固定画 Face = (∧_∧)；开启到底模式改画有干劲的笑脸 FaceBottom = (>‿<)。
            _ => _main.Controller.Settings.BottomMode ? FaceBottom : Face,
        };
        DrawPixels(dc, pattern, fg, size, Math.Max(3, size / 12));
    }

    private static Brush Mix(Brush a, Brush b, double ratio)
    {
        if (a is SolidColorBrush sa && b is SolidColorBrush sb)
        {
            var ca = sa.Color; var cb = sb.Color;
            var c = Color.FromRgb(
                (byte)(ca.R + (cb.R - ca.R) * ratio),
                (byte)(ca.G + (cb.G - ca.G) * ratio),
                (byte)(ca.B + (cb.B - ca.B) * ratio));
            return new SolidColorBrush(c);
        }
        return a;
    }

    private void DrawPixels(DrawingContext dc, string[] pattern, Brush color, double size, double margin)
    {
        int rows = pattern.Length;
        int cols = pattern.Max(r => r.Length);
        double usable = Math.Max(size - margin * 2, 1);
        double cell = Math.Max(1, Math.Min(usable / cols, usable / rows));
        double width = cell * cols;
        double height = cell * rows;
        double x0 = Math.Max((size - width) / 2, 0);
        double y0 = Math.Max((size - height) / 2, 0);
        for (int ry = 0; ry < rows; ry++)
        {
            var row = pattern[ry];
            for (int cx = 0; cx < row.Length; cx++)
            {
                if (row[cx] != '#') continue;
                dc.DrawRectangle(color, null, new Rect(x0 + cx * cell, y0 + ry * cell, cell, cell));
            }
        }
    }

    private void DrawSpinner(DrawingContext dc, double size)
    {
        double center = size / 2;
        double radius = size * 0.33;
        int blocks = 12;
        double side = Math.Max(2, size * 0.11);
        for (int i = 0; i < blocks; i++)
        {
            double theta = (_spinAngle + i * (360.0 / blocks)) * Math.PI / 180.0;
            double x = center + radius * Math.Cos(theta);
            double y = center - radius * Math.Sin(theta);
            var color = Mix(Spin, FaceBg, i / (double)blocks);
            dc.DrawRectangle(color, null, new Rect(x - side / 2, y - side / 2, side, side));
        }
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        // [v3.2.3+] 用屏幕绝对坐标作为拖动基准，窗口移动不会改变基准（消除抖动）
        _press = ScreenCursorDip();
        _origin = new Point(Left, Top);
        _size0 = Math.Max(ActualWidth, 1);
        double edge = _size0 >= 40 ? 7 : 4;
        var pos = e.GetPosition(this);
        _resizing = pos.X <= edge || pos.Y <= edge || pos.X >= _size0 - edge || pos.Y >= _size0 - edge;
        _moved = false;
        // [v3.2.3+] 捕获鼠标：光标移出小球后仍持续收到 MouseMove，否则大幅拖动会中断/跳动
        if (!IsMouseCaptured) CaptureMouse();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var pos = ScreenCursorDip();
        double dx = pos.X - _press.X;
        double dy = pos.Y - _press.Y;
        if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3) _moved = true;
        if (_resizing)
        {
            double size = Math.Clamp(_size0 + Math.Max(dx, dy), 25, 100);
            Width = size; Height = size;
        }
        else
        {
            // [v3.2.3+] 限制在工作区内，避免拖到屏幕外找不到球
            var wa = SystemParameters.WorkArea;
            Left = Math.Clamp(_origin.X + dx, wa.Left, Math.Max(wa.Left, wa.Right - ActualWidth));
            Top = Math.Clamp(_origin.Y + dy, wa.Top, Math.Max(wa.Top, wa.Bottom - ActualHeight));
        }
    }

    private void OnRelease(object sender, MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        // [v3.2.3+] 从资源管理器拖入文件时，松开鼠标可能被当成小球点击（失败态会退出悬浮球）
        if (_dropHover) { _dropHover = false; return; }
        if (_resizing && _moved)
        {
            _main.Controller.Settings.Data["ball_size"] = (int)Math.Clamp(ActualWidth, 25, 100);
            _main.Controller.Settings.Save();
        }
        if (!_moved)
        {
            // 左键：绿勾回到头像；红叉/黄感叹号退出悬浮球
            if (_state == "success") SetState("face");
            else if (_state is "failed" or "mixed") _main.ExitBallFromBall();
        }
    }

    // ---- [v3.2.3+] 文件拖放：落到悬浮球 = 落到主窗口，走同一条批量解压流水线 ----
    private void OnBallDragOver(object sender, DragEventArgs e)
    {
        _dropHover = true;
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnBallDrop(object sender, DragEventArgs e)
    {
        _dropHover = true;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            // 主窗口在悬浮球模式下是 Hide()，但其 UI 泵与 worker 仍在运行：
            // AddPaths 会把队列行与日志消息送进 UiQueue，由主窗口 PumpUi 正常消费。
            // [v3.2.4+] 旧实现只 AddPaths 不改球态：上一次的 success/failed 图标会一直挂着不变。
            // 新文件真正入队（added>0）后立即切回 busy 转圈，worker 的 Busy(true/false) 会继续驱动，
            // 批次结束由 OnBatchFinished 落新结果图标。无文件真正入队（重复/过滤）则保持原状。
            // [v3.7.7+] 走与 HandleDrop 相同的后台展开入口；回调在 BallWindow UI 线程执行
            _main.Controller.AddPathsAsync(files.ToList(),
                onAdded: added => { if (added > 0) SetState("busy"); });
        }
        e.Handled = true;
        // 给随后的 MouseUp 留个标记窗口，之后自动清除，避免影响下次单击
        Dispatcher.BeginInvoke(new Action(() => _dropHover = false),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnMenu(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        var ballItem = new MenuItem { Header = "悬浮球模式", IsCheckable = true, IsChecked = true };
        ballItem.Click += (_, _) => _main.ExitBallFromBall();
        var settingsItem = new MenuItem { Header = "设置界面" };
        settingsItem.Click += (_, _) => { _main.ExitBallFromBall(); _main.ToggleSettingsPanel(); };
        var strongItem = new MenuItem { Header = "强转模式", IsCheckable = true, IsChecked = _main.Controller.Settings.StrongMode };
        strongItem.Click += (_, _) =>
        {
            // [v4.0.0+] WPF MenuItem.OnClick 先触发 Click 再翻转 IsChecked：
            // 旧实现直接读 IsChecked 拿到旧值，导致右键切换根本没生效。改为按当前设置取反。
            var next = !_main.Controller.Settings.StrongMode;
            _main.Controller.Settings.Data["strong_mode"] = next;
            _main.Controller.Settings.Save();
            _main.RefreshStrongButton();
            Dispatcher.BeginInvoke(new Action(() => strongItem.IsChecked = _main.Controller.Settings.StrongMode));
        };
        // [v3.6.0+] 直接解压到底模式
        var bottomItem = new MenuItem { Header = "到底模式", IsCheckable = true, IsChecked = _main.Controller.Settings.BottomMode };
        bottomItem.Click += (_, _) =>
        {
            var next = !_main.Controller.Settings.BottomMode;
            _main.Controller.Settings.Data["bottom_mode"] = next;
            _main.Controller.Settings.Save();
            _main.RefreshBottomButton();
            // 延后同步勾选态，避免 OnClick 随后的自动翻转把它改回去
            Dispatcher.BeginInvoke(new Action(() => bottomItem.IsChecked = _main.Controller.Settings.BottomMode));
            // [v3.6.7+] 切换后立即更新待机像素脸
            RefreshFace();
        };
        var minItem = new MenuItem { Header = "最小化" };
        minItem.Click += (_, _) => { _main.ExitBallFromBall(); _main.WindowState = WindowState.Minimized; };
        var closeItem = new MenuItem { Header = "关闭" };
        closeItem.Click += (_, _) => { _main.Close(); };
        menu.Items.Add(ballItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(strongItem);
        menu.Items.Add(bottomItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(minItem);
        menu.Items.Add(closeItem);
        _menu = menu;
        menu.IsOpen = true;
        e.Handled = true;
    }

    // ---- 像素图案 ----
    // 注意：Glyphs 必须声明在 Face 之前——Face 通过 Compose() 引用 Glyphs，
    // C# 静态字段按声明顺序初始化，顺序颠倒会让 Compose 拿到 null 的 Glyphs 抛 NullReferenceException。
    private static readonly Dictionary<string, string[]> Glyphs = new()
    {
        ["("] = new[] { ".##", "#..", "#..", "#..", "#..", "#..", ".##" },
        [")"] = new[] { "##.", "..#", "..#", "..#", "..#", "..#", "##." },
        ["∧"] = new[] { "...", "...", ".#.", "#.#", "...", "...", "..." },
        ["_"] = new[] { "...", "...", "...", "...", "...", "###", "..." },
        // [v3.6.7+] 到底模式「有干劲的笑脸」(>‿<) 的像素字形；sp 为 1 列间隔，避免眼睛与括号粘连
        ["sp"] = new[] { ".", ".", ".", ".", ".", ".", "." },
        ["gt"] = new[] { "#..", ".#.", "..#", ".#.", "#..", "...", "..." },
        ["lt"] = new[] { "..#", ".#.", "#..", ".#.", "..#", "...", "..." },
        ["smile"] = new[] { "...", "...", "...", "...", "...", ".#.", "#.#" },
    };
    private static readonly string[] Face = Compose("(", "∧", "_", "∧", ")");
    // [v3.6.7+] 正常模式 = (∧_∧) 保持不变；到底模式开启 = (>‿<) 有干劲的笑脸
    private static readonly string[] FaceBottom = Compose("(", "sp", "gt", "sp", "smile", "sp", "lt", "sp", ")");
    private static readonly string[] Check =
    {
        "........",
        "......##",
        ".....##.",
        "....##..",
        "##..##..",
        ".####...",
        "..###...",
    };
    private static readonly string[] Cross =
    {
        "##...##",
        "###.###",
        ".#####.",
        "..###..",
        ".#####.",
        "###.###",
        "##...##",
    };
    private static readonly string[] Bang =
    {
        ".###.",
        ".###.",
        ".###.",
        ".###.",
        ".###.",
        ".....",
        ".###.",
        ".###.",
    };

    private static string[] Compose(params string[] keys)
    {
        int h = keys.Max(k => Glyphs[k].Length);
        var rows = new string[h];
        for (int y = 0; y < h; y++)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var k in keys) sb.Append(Glyphs[k][y]);
            rows[y] = sb.ToString();
        }
        return rows;
    }
}
