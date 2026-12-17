using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace AutoUnzip;

/// <summary>
/// [v3.0.4+] 插件独立窗口：承载原软件内占半页的插件面板。
/// 五按钮：吸附（两态）、锁定置顶（两态）、最小化、最大化（仅非吸附态）、关闭。
/// 仅负责 UI 外壳与几何；插件页内容与后端流程仍由 MainWindow 构建/驱动。
/// </summary>
public partial class PluginWindow : Window
{
    private readonly MainWindow _main;
    private bool _attached;          // 吸附态：贴在主窗口右侧
    private bool _pinned;            // 锁定置顶态
    private bool _suppressComboEvent;
    private double _detachedW = 460, _detachedH = 600, _detachedL, _detachedT;
    private bool _hasDetachedGeom;

    /// <summary>插件下拉选择变化（名称），由 MainWindow 处理页面切换。</summary>
    public event Action<string>? PluginSelected;
    /// <summary>窗口关闭，通知 MainWindow 清理引用。</summary>
    public event Action? WindowClosed;
    /// <summary>文件拖入插件窗口，交给 MainWindow 加入当前插件队列。</summary>
    public event Action<List<string>>? FilesDropped;

    public PluginWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();

        Owner = main;                 // 任务栏/层级关联主软件，但仍可独立拆开使用
        PluginCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressComboEvent) return;
            if (PluginCombo.SelectedItem is string name)
                PluginSelected?.Invoke(name);
        };

        // 默认吸附态
        _attached = true;
        ApplyState();
        FollowMain();
        _main.LocationChanged += (_, _) => { if (_attached) FollowMain(); };
        _main.SizeChanged += (_, _) => { if (_attached) FollowMain(); };
        _main.Closed += (_, _) => Close();
    }

    // ---- MainWindow 驱动接口 ----
    /// <summary>填充插件下拉（默认项 + 各插件名），保持当前选中。</summary>
    public void SetChoices(IEnumerable<string> choices, string selected)
    {
        _suppressComboEvent = true;
        PluginCombo.Items.Clear();
        foreach (var c in choices) PluginCombo.Items.Add(c);
        if (PluginCombo.Items.Contains(selected)) PluginCombo.SelectedItem = selected;
        else if (PluginCombo.Items.Count > 0) PluginCombo.SelectedIndex = 0;
        _suppressComboEvent = false;
    }

    public string SelectedPlugin => PluginCombo.SelectedItem as string ?? "默认";

    /// <summary>把 MainWindow 构建好的插件页 UI 放进窗口。</summary>
    public void SetPage(object? content) => PageHost.Content = content;

    // ---- 五按钮 ----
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
        BtnMax.Content = WindowState == WindowState.Maximized ? "❐" : "□";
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
        BtnAttach.Content = _attached ? "拆开" : "吸附";
        BtnAttach.ToolTip = _attached ? "拆开为独立窗口" : "吸附到主窗口右侧（主软件运行时可用）";
        // 吸附按钮仅在主软件运行时出现（主窗口已加载且未隐藏，如非悬浮球模式）
        BtnAttach.Visibility = (_main.IsLoaded && _main.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
        BtnTopmost.Content = _pinned ? "置顶：开" : "置顶：关";
        Topmost = _pinned || _attached; // 吸附态跟随主窗口置顶；锁定置顶则始终置顶
        BtnMax.Visibility = _attached ? Visibility.Collapsed : Visibility.Visible;
        ResizeMode = _attached ? ResizeMode.NoResize : ResizeMode.CanResize;
    }

    private void FollowMain()
    {
        // 贴在主窗口右侧，高度与主窗口一致
        Left = _main.Left + _main.ActualWidth;
        Top = _main.Top;
        Height = _main.ActualHeight;
        Width = 420;
    }
}
