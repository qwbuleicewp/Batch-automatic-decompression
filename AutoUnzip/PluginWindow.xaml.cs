using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AutoUnzip;

/// <summary>
/// 插件独立窗口：只负责显示当前插件页与窗口控制，[v3.1.0+] 页面切换由主程序唯一下拉驱动。
/// 三-〇-2 第 0 节规范：无插件下拉、无独立工具行；「拆开/合并（图标+绿/灰底色，无缝相邻）、
/// 置顶（开=绿底+垂直向下图钉 / 关=灰底+斜45°图钉）、最小化、最大化（仅非吸附态）、关闭」
/// 全部集成进 WindowChrome 自定义标题栏那一行。
/// [v3.7.4] 标题栏吸附按钮左边新增「关于」：显示当前插件页的详细介绍（原页面顶部简介移到这里）。
/// </summary>
public partial class PluginWindow : Window
{
    private readonly MainWindow _main;
    private bool _attached;          // 吸附态：贴在主窗口右侧
    private bool _pinned;            // 锁定置顶态
    private double _detachedW = 460, _detachedH = 600, _detachedL, _detachedT;
    private bool _hasDetachedGeom;
    private string _aboutTitle = "";
    private string _aboutText = "";

    /// <summary>窗口关闭，通知 MainWindow 清理引用并把主窗口插件下拉复位为「无」。</summary>
    public event Action? WindowClosed;
    /// <summary>文件拖入插件窗口，交给 MainWindow 加入当前插件队列。</summary>
    public event Action<List<string>>? FilesDropped;

    public PluginWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();

        Owner = main;                 // 任务栏/层级关联主软件，但仍可独立拆开使用
        // 默认吸附态（三-〇-2 第 5 节：新开插件窗口默认进入吸附态）
        _attached = true;
        ApplyState();
        FollowMain();
        _main.LocationChanged += (_, _) => { if (_attached) FollowMain(); };
        _main.SizeChanged += (_, _) => { if (_attached) FollowMain(); };
        // 主窗口显隐切换（悬浮球模式 Hide/Show）→ 吸附按钮跟着显隐
        _main.IsVisibleChanged += (_, _) => ApplyState();
        _main.Closed += (_, _) => Close();
        StateChanged += (_, _) => OnStateChanged();
    }

    // ---- MainWindow 驱动接口 ----
    /// <summary>把 MainWindow 构建好的插件页 UI 放进窗口（页面由主程序单向驱动）。</summary>
    public void SetPage(object? content) => PageHost.Content = content;

    /// <summary>标题栏显示当前插件页名（无插件下拉后的页面指示）。</summary>
    public void SetPageTitle(string? title) => PageTitle.Text = string.IsNullOrEmpty(title) ? "" : "· " + title;

    /// <summary>[v3.7.4] 设置当前插件页「关于」详细介绍（切换页面时由 MainWindow 同步）。</summary>
    public void SetAbout(string? title, string? text)
    {
        _aboutTitle = title ?? "";
        _aboutText = text ?? "";
    }

    // ---- 标题栏控制按钮 ----
    private void OnAbout(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_aboutText)) return;
        var dlg = new Window
        {
            Title = "关于 · " + (_aboutTitle.Length > 0 ? _aboutTitle : "插件"),
            Width = 520,
            Height = 440,
            MinWidth = 360,
            MinHeight = 260,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.FromRgb(0xfa, 0xfb, 0xfc)),
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13,
        };
        var root = new DockPanel { Margin = new Thickness(12) };
        var close = new Button
        {
            Content = "关闭",
            Width = 80,
            Padding = new Thickness(8, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
            IsDefault = true,
            IsCancel = true,
        };
        close.Click += (_, _) => dlg.Close();
        DockPanel.SetDock(close, Dock.Bottom);
        root.Children.Add(close);
        var body = new TextBox
        {
            Text = _aboutText,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 6, 0),
        };
        root.Children.Add(body);
        dlg.Content = root;
        dlg.PreviewKeyDown += (_, ke) => { if (ke.Key == Key.Escape) dlg.Close(); };
        dlg.ShowDialog();
    }
    private void OnAttach(object sender, RoutedEventArgs e)
    {
        if (_attached)
        {
            // 拆开：先记住当前几何，再脱离主窗口
            _detachedW = Width; _detachedH = Height; _detachedL = Left; _detachedT = Top;
            _hasDetachedGeom = true;
            _attached = false;
        }
        else
        {
            _attached = true;
        }
        ApplyState();
        if (_attached) FollowMain();
        else if (_hasDetachedGeom)
        {
            Width = _detachedW; Height = _detachedH; Left = _detachedL; Top = _detachedT;
        }
    }

    private void OnTopmost(object sender, RoutedEventArgs e)
    {
        _pinned = !_pinned;
        ApplyState();
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e)
    {
        if (_attached) return; // 吸附态无最大化按钮
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        WindowClosed?.Invoke();
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            FilesDropped?.Invoke(files.ToList());
    }

    // ---- 状态与几何 ----
    private void ApplyState()
    {
        // 拆开/合并（三-〇-2 第 0 节第 3 条）：合并(吸附)态=绿底+合并图标 ◫；拆开(独立)态=灰底+拆开图标 ⧉
        BtnAttach.Background = _attached ? Brushes.Green : Brushes.LightGray;
        BtnAttach.Foreground = _attached ? Brushes.White : Brushes.Black;
        BtnAttach.Content = _attached ? "\u25EB" : "\u29C9";
        BtnAttach.ToolTip = _attached ? "拆开为独立窗口" : "合并到主窗口右侧（主软件运行时可用）";
        // 吸附按钮仅在主软件运行时出现（主窗口已加载且可见，如非悬浮球模式）
        BtnAttach.Visibility = (_main.IsLoaded && _main.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;

        // 置顶（第 2 条）：开 = 绿底 + 白字 + 垂直向下图钉；关 = 灰底 + 黑字 + 斜 45° 图钉 📌
        BtnTopmost.Background = _pinned ? Brushes.Green : Brushes.LightGray;
        BtnTopmost.Foreground = _pinned ? Brushes.White : Brushes.Black;
        BtnTopmost.Content = PinGlyph(_pinned);

        Topmost = _pinned || _attached; // 吸附态跟随主窗口置顶；锁定置顶则始终置顶
        BtnMax.Visibility = _attached ? Visibility.Collapsed : Visibility.Visible;
        ResizeMode = _attached ? ResizeMode.NoResize : ResizeMode.CanResize;
    }

    private void OnStateChanged()
    {
        // WindowChrome 最大化时窗口会超出屏幕工作区边缘，补边距还原可视边界
        RootPad.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        if (WindowState == WindowState.Maximized) BtnMax.Content = "❐";
        else BtnMax.Content = "□";
        // 吸附态不允许最大化（固定 420 宽跟随主窗口）
        if (_attached && WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
    }

    private void FollowMain()
    {
        // 贴在主窗口右侧，高度与主窗口一致
        Left = _main.Left + _main.ActualWidth;
        Top = _main.Top;
        Height = _main.ActualHeight;
        Width = 420;
    }

    /// <summary>图钉字形：vertical=true 返回针尖垂直向下的 📌（旋转 45°），false 返回原生斜 45° 📌。</summary>
    public static object PinGlyph(bool vertical)
    {
        if (!vertical) return "\U0001F4CC"; // 📌（原生斜 45°）
        var tb = new TextBlock
        {
            Text = "\U0001F4CC",
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        tb.RenderTransform = new RotateTransform(45); // 原生朝左下，顺时针 45° 后针尖垂直向下
        return tb;
    }
}
