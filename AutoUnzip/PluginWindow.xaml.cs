using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
namespace AutoUnzip;
public partial class PluginWindow : Window
{
    private readonly MainWindow _main;
    private bool _attached;          // 吸附态：贴在主窗口右侧
    private bool _pinned;            // 锁定置顶态
    private double _detachedW = 460, _detachedH = 600, _detachedL, _detachedT;
    private bool _hasDetachedGeom;
    private string _aboutTitle = "";
    private string _aboutText = "";
    public event Action? WindowClosed;
    public event Action<List<string>>? FilesDropped;
    public PluginWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Owner = main;                 // 任务栏/层级关联主软件，但仍可独立拆开使用
        _attached = true;
        ApplyState();
        FollowMain();
        _main.LocationChanged += (_, _) => { if (_attached) FollowMain(); };
        _main.SizeChanged += (_, _) => { if (_attached) FollowMain(); };
        _main.IsVisibleChanged += (_, _) => ApplyState();
        _main.Closed += (_, _) => Close();
        StateChanged += (_, _) => OnStateChanged();
    }
    public void SetPage(object? content) => PageHost.Content = content;
    public void SetPageTitle(string? title) => PageTitle.Text = string.IsNullOrEmpty(title) ? "" : "· " + title;
    public void SetAbout(string? title, string? text)
    {
        _aboutTitle = title ?? "";
        _aboutText = text ?? "";
    }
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
    private void ApplyState()
    {
        BtnAttach.Background = _attached ? Brushes.Green : Brushes.LightGray;
        BtnAttach.Foreground = _attached ? Brushes.White : Brushes.Black;
        BtnAttach.Content = _attached ? "\u25EB" : "\u29C9";
        BtnAttach.ToolTip = _attached ? "拆开为独立窗口" : "合并到主窗口右侧（主软件运行时可用）";
        BtnAttach.Visibility = (_main.IsLoaded && _main.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
        BtnTopmost.Background = _pinned ? Brushes.Green : Brushes.LightGray;
        BtnTopmost.Foreground = _pinned ? Brushes.White : Brushes.Black;
        BtnTopmost.Content = PinGlyph(_pinned);
        Topmost = _pinned || _attached; // 吸附态跟随主窗口置顶；锁定置顶则始终置顶
        BtnMax.Visibility = _attached ? Visibility.Collapsed : Visibility.Visible;
        ResizeMode = _attached ? ResizeMode.NoResize : ResizeMode.CanResize;
    }
    private void OnStateChanged()
    {
        RootPad.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        if (WindowState == WindowState.Maximized) BtnMax.Content = "❐";
        else BtnMax.Content = "□";
        if (_attached && WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
    }
    private void FollowMain()
    {
        Left = _main.Left + _main.ActualWidth;
        Top = _main.Top;
        Height = _main.ActualHeight;
        Width = 420;
    }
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
