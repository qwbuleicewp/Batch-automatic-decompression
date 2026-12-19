using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AutoUnzip.Kernel;
using Microsoft.Win32;

namespace AutoUnzip;

/// <summary>队列行（DataGrid 绑定模型）。</summary>
public sealed class QueueRow : INotifyPropertyChanged
{
    public string Iid { get; init; } = "";
    private string _name = "";
    public string Name { get => _name; set { _name = value; OnChanged(); } }
    private string _status = "排队中";
    public string Status { get => _status; set { _status = value; OnChanged(); } }
    private string _detail = "";
    public string Detail { get => _detail; set { _detail = value; OnChanged(); } }
    private string _tag = "";
    public string Tag { get => _tag; set { _tag = value; OnChanged(); } }
    private string _password = "";
    public string Password { get => _password; set { _password = value; OnChanged(); } }
    public string? Src { get; set; }
    public string? Output { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class MainWindow : Window
{
    public AppController Controller { get; }

    private readonly ObservableCollection<QueueRow> _queueRows = new();
    private readonly Dictionary<string, QueueRow> _rowMap = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _uiPump;
    private readonly DispatcherTimer _pluginRefresh;
    // [v3.2.2+] 标题栏变色闪动计时器（新批次开始前先停掉旧计时器，避免颜色串扰）
    private DispatcherTimer? _flashTimer;

    private bool _settingsVisible;
    private bool _ballMode;
    private BallWindow? _ballWindow;
    // [v3.0.8+] 系统托盘图标（悬浮球保险）：悬浮球模式下主窗口 Hide()，托盘提供可操作入口
    private readonly TrayIcon _trayIcon;
    private bool _pluginSideVisible;
    // [v3.0.4+] 插件独立窗口（替代原占半页的分屏面板）
    private PluginWindow? _pluginWindow;
    // [v3.0.3+] 日志默认隐藏（新需求 6）：初值改 false，构造末尾应用隐藏态
    private bool _logVisible = false;

    // 设置面板：左侧列菜单 → 右侧内容（键 = 页面名，值 = 内容控件）
    private readonly Dictionary<string, object> _settingsPages = new();

    // 插件面板状态
    private readonly Dictionary<string, PluginPageState> _pluginPages = new();
    private string _currentPluginPage = "默认";

    private readonly List<string> _args;

    // [v3.0.8+] 队列拖出状态机（对应 Python 的 _queue_drag_state / _ext_drag）
    private QueueDragState? _queueDragState;
    private ExternalDragTip? _externalDragTip;
    private Dictionary<IntPtr, string?>? _dragDirCache;

    private sealed class QueueDragState
    {
        public double StartX;
        public double StartY;
        public bool Started;
        public List<string> Iids = new();
        public List<string> Paths = new();
    }

    /// <summary>拖影提示小窗口（对应 Python 的 _ensure_external_drag 顶置提示）。</summary>
    private sealed class ExternalDragTip
    {
        public Window Tip = new()
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            // [v3.2.2+] 旧实现没设 SizeToContent，WPF 默认给无边框 Window 约 860x475 的尺寸，
            // Label 背景被拉伸铺满整窗，拖动时一大块浅色板挡住整个视野。收缩到文字实际大小。
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            IsHitTestVisible = false,
        };
        public TextBlock Label = new()
        {
            Background = new SolidColorBrush(Color.FromRgb(0xf2, 0xf7, 0xff)),
            Foreground = new SolidColorBrush(Color.FromRgb(0x20, 0x4a, 0x87)),
            Padding = new Thickness(10, 6, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        public List<string> Paths = new();
        public string? Target;

        public ExternalDragTip()
        {
            var border = new Border
            {
                BorderBrush = System.Windows.Media.Brushes.Black,
                BorderThickness = new Thickness(1),
                Child = Label,
            };
            Tip.Content = border;
        }
    }

    public MainWindow(List<string>? args = null)
    {
        InitializeComponent();
        // [v3.2.3+] 标题里的版本号改为跟随 AppInfo，避免 XAML 写死后每次升级都显示旧版本
        Title = $"{AppInfo.WindowTitle} v{AppInfo.AppVersion}";
        _args = args ?? new List<string>();

        Controller = new AppController();
        _trayIcon = new TrayIcon(this);

        QueueGrid.ItemsSource = _queueRows;
        BuildSettingsPanel();
        BuildPluginPanel();
        // [v3.0.2+] 插件选择下拉框：填充选项 + 按插件启用状态决定显隐（仅识别，暂不切换插件页）
        RefreshQueuePluginChoices();
        RefreshTopmostButton();
        RefreshStrongButton();

        // 恢复自动刷新下拉选中（auto_refresh 值 → 下拉 index：0=每成功(1) 1=从不(0) 2=队列结束(2)）
        int refreshValue = Controller.Settings.Data.TryGetValue("auto_refresh", out var ar) && int.TryParse(ar?.ToString(), out var arv) ? arv : 1;
        CmbRefresh.SelectedIndex = refreshValue switch { 0 => 1, 2 => 2, _ => 0 };

        // 恢复设置
        var geo = Controller.Settings.Data.TryGetValue("window_geometry", out var g) ? g?.ToString() ?? "" : "";
        if (!string.IsNullOrEmpty(geo)) ApplyGeometry(geo);
        Topmost = Controller.Settings.Data.TryGetValue("always_on_top", out var top) && top is true;

        // 日志头
        Log($"批量自动解压 v{AppInfo.AppVersion}");
        Log("拖拽已就绪：把压缩包 / 文件夹直接拖进窗口即可。");
        var engineName = Controller.Engine.Name;
        Log($"引擎：{engineName}");
        if (engineName is not ("Bandizip" or "7-Zip"))
            Log("警告：未检测到 Bandizip(bz.exe)，已退回内置引擎；RAR / 加密 7z / 分卷可能无法解压。");
        Log($"运行日志：{Controller.Logger.ModeText}");

        Controller.BatchFinished += OnBatchFinished;

        _uiPump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _uiPump.Tick += (_, _) => PumpUi();
        _uiPump.Start();

        _pluginRefresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _pluginRefresh.Tick += (_, _) => PollPluginStatus();
        _pluginRefresh.Start();

        // [v3.0.3+] 应用日志默认隐藏态（新需求 6）：隐藏日志、队列显示「密码」列
        ApplyLogVisibility(_logVisible);

        Controller.Start();
    }

    // ---------------- 几何 / DPI ----------------
    private void ApplyGeometry(string geo)
    {
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(geo, @"(\d+)x(\d+)([+-]\d+[+-]\d+)?");
            if (!m.Success) return;
            Width = double.Parse(m.Groups[1].Value);
            Height = double.Parse(m.Groups[2].Value);
            if (m.Groups[3].Success)
            {
                var pos = m.Groups[3].Value;
                var pm = System.Text.RegularExpressions.Regex.Match(pos, @"([+-]\d+)([+-]\d+)");
                if (pm.Success)
                {
                    Left = double.Parse(pm.Groups[1].Value);
                    Top = double.Parse(pm.Groups[2].Value);
                }
            }
        }
        catch (Exception) { }
    }

    // ---------------- UI 泵 ----------------
    private void PumpUi()
    {
        while (Controller.UiQueue.TryDequeue(out var msg))
        {
            switch (msg)
            {
                case UiMessage.Log log:
                    Log(log.Text);
                    break;
                case UiMessage.Status st:
                    if (_rowMap.TryGetValue(st.Iid, out var row)) { row.Status = st.Text; row.Detail = st.Detail; }
                    break;
                case UiMessage.RowStatus rs:
                    if (_rowMap.TryGetValue(rs.Iid, out var r2)) { /* status 由 Done 更新 */ }
                    break;
                case UiMessage.Done done:
                    Controller.OnDone(done.Iid, done.Report);
                    if (_rowMap.TryGetValue(done.Iid, out var r3))
                    {
                        // [v3.4.0+] 分卷预检失败等场景可用 StatusLabel 直接显示「分卷不完整」
                        r3.Status = done.Report.StatusLabel ?? done.Report.StatusText;
                        r3.Detail = Truncate(done.Report.Detail, 120);
                        r3.Password = done.Report.MatchedPassword;
                        r3.Tag = done.Report.Status switch
                        {
                            "success" => "ok", "skipped" => "skip", "failed" => "bad", _ => "",
                        };
                    }
                    RefreshStats();
                    break;
                case UiMessage.Cancelled c:
                    Controller.OnCancelled(c.Iid);
                    if (_rowMap.TryGetValue(c.Iid, out var r4)) { r4.Status = "已取消"; r4.Detail = "已终止"; r4.Tag = "skip"; }
                    RefreshStats();
                    break;
                case UiMessage.Busy b:
                    Controller.OnBusy(b.Value);   // false 且队列清空时走 FinishBatch → OnBatchFinished → 球落结果态
                    Progress.Visibility = b.Value ? Visibility.Visible : Visibility.Collapsed;
                    // [v3.2.4+] 旧实现只更新进度条，从未把 busy 态传给悬浮球 —— 转圈动画因此永远不出现。
                    // 这里在 worker 开始处理（Busy(true)）时驱动球进入转圈；Busy(false) 不手动停，
                    // 交由上面的 OnBusy→OnBatchFinished→SetState(result) 落最终结果图标（StartSpin 有重入保护）。
                    if (b.Value && _ballMode && _ballWindow != null) _ballWindow.SetState("busy");
                    break;
                case UiMessage.QueueSrc qs:
                    // [v3.4.0+] 分卷预检补全后，占位行改用实际首卷路径与文件名
                    if (_rowMap.TryGetValue(qs.Iid, out var qr))
                    {
                        qr.Src = qs.Path;
                        qr.Name = System.IO.Path.GetFileName(qs.Path);
                    }
                    break;
                case UiMessage.QueueAdded qa:
                    // [v3.0.0+] 建队列行：旧版 AddPaths 只写 Controller.RowInfo，
                    // UI 的 _queueRows 没有任何新增点，队列永远空白。
                    {
                        // 拖入新文件时先清掉已完成的行（auto_clear_on_drop），保留排队中/处理中行
                        if (Controller.Settings.Data.TryGetValue("auto_clear_on_drop", out var ac) && ac is true)
                        {
                            var doneRows = _queueRows.Where(r => r.Status is "成功" or "跳过" or "失败" or "已取消").ToList();
                            foreach (var r in doneRows)
                            {
                                _queueRows.Remove(r);
                                _rowMap.Remove(r.Iid);
                                Controller.RowInfo.Remove(r.Iid);
                            }
                        }
                        var qrow = new QueueRow
                        {
                            Iid = qa.Iid,
                            Name = System.IO.Path.GetFileName(qa.Path),
                            Status = "排队中",
                            Src = qa.Path,
                        };
                        _queueRows.Add(qrow);
                        _rowMap[qa.Iid] = qrow;
                    }
                    break;
                case UiMessage.Dnd d:
                    HandleDrop(d.Paths);
                    break;
                case UiMessage.Activate a:
                    Win32.BringToFront(this);
                    if (a.Paths.Count > 0) HandleDrop(a.Paths);
                    break;
                case UiMessage.PluginLog pl:
                    PluginLog(pl.Name, pl.Text);
                    break;
                case UiMessage.AddPluginArchive apa:
                    Controller.AddPaths(new[] { apa.Path });
                    break;
                case UiMessage.PluginRowStatus prs:
                    UpdatePluginRow(prs.Name, prs.Iid, prs.Value, prs.Detail);
                    break;
                case UiMessage.PluginRowOutput pro:
                    UpdatePluginRowOutput(pro.Name, pro.Iid, pro.Path);
                    break;
                case UiMessage.PluginActiveRow par:
                    // [v3.2.0+] 当前处理行：状态列标「处理中…」，过程说明写进该行（替代插件日志区）
                    if (_pluginPages.TryGetValue(par.Name, out var ps))
                    {
                        ps.ActiveIid = par.Iid;
                        var ar = ps.Rows.FirstOrDefault(r => r.Iid == par.Iid);
                        if (ar != null) ar.Status = "处理中…";
                    }
                    break;
                case UiMessage.PluginButton pb:
                    SetPluginButton(pb.Name, pb.Text);
                    break;
                case UiMessage.DragDone dd:
                    HandleDragDone(dd.Dest, dd.Results, dd.Errors);
                    break;
            }
        }
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    // ---------------- 日志 ----------------
    public void Log(string text)
    {
        Controller.Logger.Write(text);
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        foreach (var line in (text ?? "").Split('\n'))
            LogBox.AppendText($"[{stamp}] {line}\r\n");
        LogBox.ScrollToEnd();
    }

    // ---------------- 统计 / 按钮状态 ----------------
    private void RefreshStats()
    {
        var s = Controller.Stats;
        LblStats.Text = $"成功 {s["success"]} ｜ 跳过 {s["skipped"]} ｜ 失败 {s["failed"]}";
    }

    private void RefreshTopmostButton()
    {
        bool on = Controller.Settings.Data.TryGetValue("always_on_top", out var v) && v is true;
        // [v3.1.0+] 置顶按钮与插件窗口统一（三-〇-2 第 0 节第 2 条）：
        // 开 = 绿底 + 白字 + 垂直向下图钉；关 = 灰底 + 黑字 + 斜 45° 图钉（原生 📌）
        BtnTopmost.Background = on ? Brushes.Green : Brushes.LightGray;
        BtnTopmost.Foreground = on ? Brushes.White : Brushes.Black;
        if (on)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            var pin = PluginWindow.PinGlyph(true);
            if (pin is System.Windows.Controls.Control c) c.VerticalAlignment = VerticalAlignment.Center;
            sp.Children.Add(pin as System.Windows.UIElement ?? new TextBlock { Text = "📌" });
            sp.Children.Add(new TextBlock { Text = " 置顶：已开启", VerticalAlignment = VerticalAlignment.Center });
            BtnTopmost.Content = sp;
        }
        else
        {
            BtnTopmost.Content = "📌 置顶：已关闭";
        }
    }

    private void RefreshStrongButton()
    {
        bool on = Controller.Settings.StrongMode;
        BtnStrong.Content = on ? "强转模式：已开启" : "强转模式：已关闭";
        BtnStrong.Background = on ? Brushes.Green : Brushes.LightGray;
        BtnStrong.Foreground = on ? Brushes.White : Brushes.Black;
    }

    private void RefreshPauseButton()
    {
        BtnPause.Content = Controller.Paused ? "▶ 继续" : "⏸ 暂停";
    }

    // ---------------- 顶部按钮 ----------------
    private void OnToggleSettings(object sender, RoutedEventArgs e) => ToggleSettingsPanel();

    private void OnToggleBall(object sender, RoutedEventArgs e) => ToggleBallMode();

    private void OnToggleTopmost(object sender, RoutedEventArgs e)
    {
        bool on = !(Controller.Settings.Data.TryGetValue("always_on_top", out var v) && v is true);
        Controller.Settings.Data["always_on_top"] = on;
        Controller.Settings.Save();
        Topmost = on;
        RefreshTopmostButton();
        Log($"窗口置顶已{(on ? "开启" : "关闭")}");
    }

    private void OnToggleStrong(object sender, RoutedEventArgs e)
    {
        Controller.Settings.Data["strong_mode"] = !Controller.Settings.StrongMode;
        Controller.Settings.Save();
        RefreshStrongButton();
        Log($"强转模式已{(Controller.Settings.StrongMode ? "开启" : "关闭")}");
    }

    // ---------------- 暂停 / 终止 ----------------
    private void OnTogglePause(object sender, RoutedEventArgs e)
    {
        Controller.TogglePause();
        RefreshPauseButton();
    }

    private void OnStopAll(object sender, RoutedEventArgs e) => Controller.StopAll();

    private void OnClearList(object sender, RoutedEventArgs e)
    {
        if (Controller.Busy) { MessageBox.Show("正在解压，请等当前文件处理完再清空。", "提示", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        ClearListInternal();
    }

    private void ClearListInternal()
    {
        _queueRows.Clear();
        _rowMap.Clear();
        Controller.RowInfo.Clear();
        Controller.Stats["success"] = 0;
        Controller.Stats["skipped"] = 0;
        Controller.Stats["failed"] = 0;
        Controller.Stats["cancelled"] = 0;
        RefreshStats();
    }

    private void OnPickFiles(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "选择压缩包" };
        if (dlg.ShowDialog(this) == true)
            Controller.AddPaths(dlg.FileNames);
    }

    // ---------------- 拖放 ----------------
    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            HandleDrop(files.ToList());
        }
    }

    private void HandleDrop(List<string> paths)
    {
        if (paths.Count == 0) return;
        // 若落在插件面板且已启用，则进插件队列
        if (_pluginSideVisible && IsOverPluginPanel())
        {
            AddPluginQueue(paths);
            return;
        }
        Controller.AddPaths(paths);
    }

    private bool IsOverPluginPanel()
    {
        // 用 WPF 原生方式取鼠标屏幕坐标，判断是否落在右侧插件面板
        var p = PointToScreen(Mouse.GetPosition(this));
        var topLeft = PointToScreen(new Point(0, 0));
        var pluginLeft = topLeft.X + ActualWidth - PluginPanel.ActualWidth;
        return p.X >= pluginLeft && p.X <= topLeft.X + ActualWidth && p.Y >= topLeft.Y && p.Y <= topLeft.Y + ActualHeight;
    }

    // ---------------- 队列双击 / 右键 ----------------
    private void OnQueueDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (QueueGrid.SelectedItem is not QueueRow row) return;
        var (file, folder) = RowPaths(row);
        string? target;
        if (row.Tag == "ok" && row.Output != null)
            target = File.Exists(row.Output) ? row.Output : (Directory.Exists(row.Output) ? row.Output : folder);
        else
            target = file ?? folder;
        if (target != null && ShellInterop.OpenPath(target)) return;
        MessageBox.Show($"找不到可打开的项目：\n{row.Name}", "无法打开", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private (string? file, string? folder) RowPaths(QueueRow row)
    {
        if (row.Tag == "ok" && row.Output != null)
        {
            if (File.Exists(row.Output)) return (row.Output, System.IO.Path.GetDirectoryName(row.Output));
            if (Directory.Exists(row.Output)) return (null, row.Output);
        }
        if (row.Src != null)
        {
            return (File.Exists(row.Src) ? row.Src : null,
                Directory.Exists(System.IO.Path.GetDirectoryName(row.Src) ?? "") ? System.IO.Path.GetDirectoryName(row.Src) : null);
        }
        return (null, null);
    }

    private void OnQueueRightClick(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "打开文件" };
        var openFolder = new MenuItem { Header = "打开文件夹" };
        open.Click += (_, _) => OpenSelected("file");
        openFolder.Click += (_, _) => OpenSelected("folder");
        menu.Items.Add(open);
        menu.Items.Add(openFolder);
        menu.Items.Add(new Separator());
        var copy = new MenuItem { Header = "复制" };
        copy.Click += (_, _) => CopySelected(false);
        var cut = new MenuItem { Header = "剪切" };
        cut.Click += (_, _) => CopySelected(true);
        var del = new MenuItem { Header = "删除" };
        del.Click += (_, _) => DeleteSelected();
        var props = new MenuItem { Header = "属性" };
        props.Click += (_, _) => PropertiesSelected();
        menu.Items.Add(copy);
        menu.Items.Add(cut);
        menu.Items.Add(del);
        menu.Items.Add(props);
        menu.IsOpen = true;
        e.Handled = true;
    }

    // ==================== 队列拖出到资源管理器（v3.0.8） ====================
    // 对应 Python 的 _on_queue_button1 / _on_queue_motion / _on_queue_button_release 及
    // _ensure_external_drag / _finish_external_drag / transfer_paths / drag_done 同步。
    // 规则：同盘移动、跨盘复制；落点解析按顶层 HWND 缓存；排队中/处理中行不参与拖动；
    // 移动后不删行，只把 src/output 同步到新落点。

    private void OnQueueMouseDown(object sender, MouseButtonEventArgs e)
    {
        QueueGrid.Focus();
        // 让 DataGrid 原生完成选中（单选/多选），这里只记录拖动起点
        var p = e.GetPosition(null);
        _queueDragState = new QueueDragState { StartX = p.X, StartY = p.Y, Started = false };
    }

    private void OnQueueMouseMove(object sender, MouseEventArgs e)
    {
        var state = _queueDragState;
        if (state == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { StopExternalDrag(); _queueDragState = null; return; }

        var p = e.GetPosition(null);
        if (!state.Started)
        {
            if (Math.Abs(p.X - state.StartX) + Math.Abs(p.Y - state.StartY) < 8) return;
            state.Started = true;
            // 收集选中行：跳过「排队中/处理中」行（已投递给 worker，拖动会造成行与磁盘不同步）
            state.Iids.Clear();
            state.Paths.Clear();
            foreach (QueueRow row in QueueGrid.SelectedItems)
            {
                if (row.Status is "排队中" or "处理中…") continue;
                var path = OperationPathForRow(row);
                if (path != null)
                {
                    state.Iids.Add(row.Iid);
                    state.Paths.Add(path);
                }
            }
        }

        var paths = state.Paths;
        if (paths.Count == 0) { StopExternalDrag(); return; }

        var (top, _) = Win32.DropHit((int)p.X, (int)p.Y);
        var own = new WindowInteropHelper(this).Handle;
        if (top != IntPtr.Zero && top != own)
        {
            EnsureExternalDrag(paths, (int)p.X, (int)p.Y);
        }
        else
        {
            StopExternalDrag();
        }
    }

    private void OnQueueMouseUp(object sender, MouseButtonEventArgs e)
    {
        var state = _queueDragState;
        var ext = _externalDragTip;
        if (state != null && state.Started && ext != null && state.Paths.Count > 0)
        {
            var p = e.GetPosition(null);
            FinishExternalDrag((int)p.X, (int)p.Y, ext, state.Paths);
        }
        StopExternalDrag();
        _queueDragState = null;
        _dragDirCache = null;
    }

    /// <summary>取一行当前可操作的文件/文件夹路径（优先 output，其次 src）。</summary>
    private string? OperationPathForRow(QueueRow row)
    {
        if (row.Tag == "ok" && row.Output != null && (File.Exists(row.Output) || Directory.Exists(row.Output)))
            return row.Output;
        if (row.Src != null && (File.Exists(row.Src) || Directory.Exists(row.Src)))
            return row.Src;
        return null;
    }

    /// <summary>显示/更新拖影提示（对应 _ensure_external_drag）。</summary>
    private void EnsureExternalDrag(List<string> paths, int x, int y)
    {
        if (_externalDragTip == null)
        {
            _externalDragTip = new ExternalDragTip();
            _dragDirCache = new Dictionary<IntPtr, string?>();
        }
        var ext = _externalDragTip;
        ext.Paths = new List<string>(paths);

        var (top, cls) = Win32.DropHit(x, y);
        string? folder = Win32.DropTargetDirAt(x, y, _dragDirCache!);

        string hint;
        if (cls is "Progman" or "WorkerW") hint = "桌面";
        else if (cls is "CabinetWClass" or "ExploreWClass")
            hint = folder != null ? System.IO.Path.GetFileName(folder.TrimEnd('\\', '/')) : "资源管理器窗口";
        else hint = "目标文件夹";

        string action;
        if (folder != null)
        {
            var drive = Win32.DriveOf(folder);
            bool same = paths.All(p => string.Equals(Win32.DriveOf(p), drive, StringComparison.OrdinalIgnoreCase));
            action = same ? "移动" : "复制";
        }
        else action = "移动/复制";

        ext.Target = folder;
        ext.Label.Text = $"{action} {paths.Count} 个项目 → {hint}";
        // [v3.2.2+] 夹在屏幕工作区内，避免贴边时提示条出屏或压住鼠标落点
        var wa = SystemParameters.WorkArea;
        ext.Tip.Left = Math.Max(wa.Left + 4, Math.Min(x + 16, wa.Right - 220));
        ext.Tip.Top = Math.Max(wa.Top + 4, Math.Min(y + 16, wa.Bottom - 44));
        if (!ext.Tip.IsVisible) ext.Tip.Show();
    }

    private void StopExternalDrag()
    {
        if (_externalDragTip != null)
        {
            try { _externalDragTip.Tip.Close(); } catch (Exception) { }
            _externalDragTip = null;
        }
        _dragDirCache = null;
    }

    /// <summary>松开在软件外：解析落点后按盘符规则执行，后台线程搬运不卡界面（对应 _finish_external_drag）。</summary>
    private void FinishExternalDrag(int x, int y, ExternalDragTip ext, List<string> paths)
    {
        string? target = ext.Target;
        if (target == null) target = Win32.DropTargetDirAt(x, y, new Dictionary<IntPtr, string?>());
        if (target == null)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "拖放目标：请选择文件夹" };
            if (dlg.ShowDialog(this) != true)
            {
                Log("拖放已取消：未识别到可放置的文件夹");
                return;
            }
            target = dlg.FolderName;
        }
        var dest = target;
        var list = new List<string>(paths);
        Log($"拖出中：{list.Count} 个项目 → {dest}（同盘移动 / 跨盘复制）");

        ThreadPool.QueueUserWorkItem(_ =>
        {
            var (results, errors) = Controller.TransferPaths(list, dest);
            Controller.UiQueue.Enqueue(new UiMessage.DragDone(dest, results, errors));
        });
    }

    /// <summary>拖出完成：同步队列行落点（对应 Python 的 drag_done 分支）。</summary>
    private void HandleDragDone(string dest, List<(string src, string dst, string action)> results, List<string> errors)
    {
        int moves = results.Count(r => r.action == "移动");
        int copies = results.Count - moves;
        Log($"拖出完成：移动 {moves} 项、复制 {copies} 项 → {dest}");
        foreach (var err in errors) Log($"拖放失败：{err}");

        // 移动后不删行，把行的 src/output 同步到新落点（双击仍能打开）
        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (src, dst, action) in results)
            if (action == "移动") updates[src] = dst;

        int changed = Controller.SyncRowsAfterDrag(results);

        // 同步 UI 行显示名与 Src/Output
        foreach (var row in _queueRows)
        {
            bool touched = false;
            if (!string.IsNullOrEmpty(row.Src) && updates.TryGetValue(row.Src, out var newSrc))
            {
                row.Src = newSrc;
                row.Name = System.IO.Path.GetFileName(newSrc);
                touched = true;
            }
            if (!string.IsNullOrEmpty(row.Output) && updates.TryGetValue(row.Output, out var newOut))
            {
                row.Output = newOut;
                touched = true;
            }
            if (touched) changed = Math.Max(changed, 1);
        }
        if (changed > 0) Log($"队列已同步到新落点：{changed} 行");
    }

    private void OpenSelected(string kind)
    {
        if (QueueGrid.SelectedItem is not QueueRow row) return;
        var (file, folder) = RowPaths(row);
        var target = kind == "file" ? file : folder;
        if (target != null) ShellInterop.OpenPath(target);
    }

    private void CopySelected(bool cut)
    {
        var paths = SelectedTargetPaths();
        if (paths.Count > 0 && ClipboardFiles.SetClipboardFiles(paths, cut))
            Log($"已{(cut ? "剪切" : "复制")} {paths.Count} 个项目到剪贴板");
        else Log("没有可复制的项目");
    }

    private void DeleteSelected()
    {
        var paths = SelectedTargetPaths();
        if (paths.Count == 0) { Log("没有可删除的项目"); return; }
        int ok = 0, fail = 0;
        foreach (var p in paths)
        {
            var err = ShellInterop.DeleteFile(p, Controller.Settings.RecycleBin);
            if (err.Length == 0) ok++; else fail++;
        }
        Log($"已删除 {ok} 个项目，失败 {fail} 个");
    }

    private void PropertiesSelected()
    {
        foreach (var p in SelectedTargetPaths().Take(10)) ShellInterop.ShowProperties(p);
    }

    private List<string> SelectedTargetPaths()
    {
        var result = new List<string>();
        foreach (QueueRow row in QueueGrid.SelectedItems)
        {
            if (row.Tag == "ok" && row.Output != null && (File.Exists(row.Output) || Directory.Exists(row.Output)))
                result.Add(row.Output);
            else if (row.Src != null && (File.Exists(row.Src) || Directory.Exists(row.Src)))
                result.Add(row.Src);
        }
        return result;
    }

    // ---------------- 清除日志 ----------------
    private void OnClearSuccessLogs(object sender, RoutedEventArgs e)
    {
        if (Controller.Busy) { MessageBox.Show("正在解压，请稍后再清理。", "提示", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var toRemove = _queueRows.Where(r => r.Status == "成功").ToList();
        foreach (var r in toRemove) { _queueRows.Remove(r); _rowMap.Remove(r.Iid); Controller.RowInfo.Remove(r.Iid); }
        Controller.Stats["success"] = 0;
        RefreshStats();
        Log($"已清除 {toRemove.Count} 个成功记录");
    }

    private void OnClearAllLogs(object sender, RoutedEventArgs e)
    {
        if (Controller.Busy) { MessageBox.Show("正在解压，请稍后再清理。", "提示", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        ClearListInternal();
        LogBox.Clear();
        Controller.Logger.Clear();
        Log("已清空全部日志与队列");
    }

    private void OnAutoRefreshChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbRefresh.SelectedIndex < 0) return;
        // 下拉顺序：0=每成功一个后(1)  1=从不(0)  2=队列结束后(2) → 映射回 auto_refresh 值
        int value = CmbRefresh.SelectedIndex switch { 1 => 0, 2 => 2, _ => 1 };
        Controller.Settings.Data["auto_refresh"] = value;
        Controller.Settings.Save();
        Controller.Logger.Write($"自动刷新已设为：{(value switch { 0 => "从不", 2 => "队列结束后", _ => "每成功一个后" })}");
    }

    // [v3.0.3+] 记住显示态的日志高度，隐藏→显示时还原，避免被最小化
    private GridLength _shownLogHeight = new(1, GridUnitType.Star);

    /// <summary>应用日志显示/隐藏态：隐藏时收起日志框、队列补「密码」列；显示时还原高度。</summary>
    private void ApplyLogVisibility(bool show)
    {
        _logVisible = show;
        if (show)
        {
            LogBox.Visibility = Visibility.Visible;
            LogRow.Height = _shownLogHeight;                 // 保留调节过的高度
            PasswordColumn.Visibility = Visibility.Collapsed;
            BtnToggleLog.Content = "隐藏日志";
        }
        else
        {
            // 隐藏前记下当前显示高度（GridSplitter 拖过后的实际值）
            if (LogRow.Height.GridUnitType == GridUnitType.Star && LogRow.Height.Value > 0)
                _shownLogHeight = LogRow.Height;
            LogBox.Visibility = Visibility.Collapsed;
            LogRow.Height = new GridLength(1, GridUnitType.Auto);
            PasswordColumn.Visibility = Visibility.Visible;
            BtnToggleLog.Content = "显示日志";
        }
    }

    private void OnToggleLog(object sender, RoutedEventArgs e) => ApplyLogVisibility(!_logVisible);

    // ---------------- 批次结束 ----------------
    private void OnBatchFinished(string result)
    {
        if (_ballMode && _ballWindow != null)
        {
            _ballWindow.SetState(result);
            return;
        }
        var color = result switch { "success" => "#86e39a", "failed" => "#f4a1a1", _ => "#f7dc84" };
        FlashTitlebar(color);
    }

    private void FlashTitlebar(string color)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        // [v3.2.2+] 先停掉上一批未结束的闪动，避免两个 timer 交替写标题栏颜色
        _flashTimer?.Stop();
        Win32.SetTitlebarColor(hwnd, color);   // 立即上色，保证首帧就是结果色
        Win32.FlashTaskbar(hwnd, 3);           // 只闪任务栏按钮，不再用 FLASHW_CAPTION 覆盖标题栏
        var steps = new List<string?>();
        for (int i = 0; i < 3; i++) { steps.Add(color); steps.Add(null); }
        int idx = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        timer.Tick += (_, _) =>
        {
            if (idx >= steps.Count) { Win32.SetTitlebarColor(hwnd, null); timer.Stop(); _flashTimer = null; return; }
            Win32.SetTitlebarColor(hwnd, steps[idx]);
            idx++;
        };
        _flashTimer = timer;
        timer.Start();
    }

    // ---------------- 窗口事件 ----------------
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (Controller.Busy)
        {
            var r = MessageBox.Show("正在解压，确定要中断并退出吗？", "确认退出", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
        }
        // 保存几何
        if (!_ballMode)
        {
            var geo = $"{Width:F0}x{Height:F0}+{Left:F0}+{Top:F0}";
            Controller.Settings.Data["window_geometry"] = geo;
        }
        Controller.Shutdown();
        Controller.Settings.Save();
        _trayIcon.Dispose();
    }

    // ==================== 设置面板 ====================
    public void ToggleSettingsPanel()
    {
        _settingsVisible = !_settingsVisible;
        SettingsPanel.Visibility = _settingsVisible ? Visibility.Visible : Visibility.Collapsed;
        BtnSettings.Content = _settingsVisible ? "⚙ 设置（收起）" : "⚙ 设置";
    }

    private void BuildSettingsPanel()
    {
        // 左侧列 + 右侧内容（参考 Bandizip 设置页），保留 6 页：常规/密码/过滤/规则/插件/关于
        var builders = new (string name, Func<TabItem> build)[]
        {
            ("常规", BuildGeneralTab),
            ("密码", BuildPasswordTab),
            ("过滤", BuildFilterTab),
            ("规则", BuildRulesTab),
            ("插件", BuildPluginTab),
            ("关于", BuildAboutTab),
        };
        _settingsPages.Clear();
        SettingsNav.Items.Clear();
        foreach (var (name, build) in builders)
        {
            SettingsNav.Items.Add(name);
            _settingsPages[name] = build().Content;
        }
        SettingsNav.SelectedIndex = 0;
    }

    private void OnSettingsNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsNav.SelectedItem is string name && _settingsPages.TryGetValue(name, out var content))
            SettingsContent.Content = content;
    }

    private TabItem BuildGeneralTab()
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        var logRow = new DockPanel();
        logRow.Children.Add(new TextBlock { Text = "运行日志保存：", VerticalAlignment = VerticalAlignment.Center });
        var cmbLog = new ComboBox { Width = 120, Margin = new Thickness(6, 0, 0, 0) };
        cmbLog.Items.Add("不保存");
        cmbLog.Items.Add("简易保存");
        cmbLog.Items.Add("完整保存");
        cmbLog.SelectedIndex = Controller.Settings.LogMode;
        cmbLog.SelectionChanged += (_, _) =>
        {
            Controller.Settings.Data["log_mode"] = cmbLog.SelectedIndex;
            Controller.Settings.Save();
            Controller.Logger.SetMode(cmbLog.SelectedIndex);
        };
        logRow.Children.Add(cmbLog);
        panel.Children.Add(logRow);

        void AddCheck(string text, string key, bool def = false)
        {
            var cb = new CheckBox { Content = text, Margin = new Thickness(0, 4, 0, 0), IsChecked = Controller.Settings.Data.TryGetValue(key, out var v) && v is true };
            cb.Checked += (_, _) => { Controller.Settings.Data[key] = true; Controller.Settings.Save(); };
            cb.Unchecked += (_, _) => { Controller.Settings.Data[key] = false; Controller.Settings.Save(); };
            panel.Children.Add(cb);
        }

        // [v3.0.0+] 常规项按需求 5 校正：overwrite 改名；移除 bad_report 整项；其余默认值已在 AppInfo 对齐
        AddCheck("删除压缩包时放进回收站（取消 = 彻底删除）", "recycle_bin");
        AddCheck("解压时同名文件时覆盖（取消 = 跳过同名）", "overwrite");
        AddCheck("工具报警告时保留压缩包（更安全）", "keep_on_warning");
        AddCheck("拖入新文件时清除旧队列和日志", "auto_clear_on_drop");
        AddCheck("摊平后保留被摊空的文件夹", "keep_shell");
        AddCheck("解压安装安装包：*.apk、*.xapk、*.cab、*.msi等", "extract_android");
        AddCheck("名字相似时用长名字做容器（相似度≥50% 或互相包含，忽略大小写）", "long_name_rule");
        AddCheck("从文件名/文件夹名的 () （）里提取密码优先尝试", "name_password");
        AddCheck("成功后自动加入密码组", "name_password_add");
        AddCheck("允许同时打开多个窗口", "allow_multi_instance");

        return new TabItem { Header = "常规", Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
    }

    // [v3.0.0+] 编辑区快捷键：Ctrl+S 保存、Ctrl+A 全选、Ctrl+C 复制、Ctrl+V 粘贴。
    // TextBox 原生已支持 A/C/V，这里显式补上 Ctrl+S（复制到 save 委托，按钮与快捷键共用）。
    private static void WireEditorShortcuts(TextBox text, Action save)
    {
        text.KeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S)
            {
                save();
                e.Handled = true;
            }
        };
    }

    private TabItem BuildPasswordTab()
    {
        // [v3.0.0+] 保存按钮移到右上角（提示行右侧），编辑区占满剩余空间（DockPanel 最后加入者填充）
        var panel = new DockPanel { Margin = new Thickness(8) };
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(top, Dock.Top);
        var btn = new Button { Content = "保存", Width = 80, Padding = new Thickness(8, 2, 8, 2) };
        DockPanel.SetDock(btn, Dock.Right);
        top.Children.Add(btn);
        top.Children.Add(new TextBlock
        {
            Text = "一行一个密码；# 开头为注释行。Ctrl+S 保存。",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        panel.Children.Add(top);

        // [v3.3.0+] 任务三：保存按钮行下方新增一行规则设置——优先尝试上一次解压的密码（默认关）。
        // 勾选后，上一次成功密码插在「规则命中 → 无密码」之后、「密码组」之前。
        var lastFirst = new CheckBox
        {
            Content = "优先尝试上一次解压的密码（默认关闭；勾选后排在「无密码」之后、密码组之前）",
            IsChecked = Controller.Settings.Data.TryGetValue("last_password_first", out var lpf) && lpf is true,
            Margin = new Thickness(0, 0, 0, 4),
        };
        lastFirst.Checked += (_, _) => { Controller.Settings.Data["last_password_first"] = true; Controller.Settings.Save(); };
        lastFirst.Unchecked += (_, _) => { Controller.Settings.Data["last_password_first"] = false; Controller.Settings.Save(); };
        DockPanel.SetDock(lastFirst, Dock.Top);
        panel.Children.Add(lastFirst);

        var text = new TextBox { AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        try { text.Text = File.ReadAllText(Controller.Settings.PasswordFile, System.Text.Encoding.UTF8); } catch (Exception) { }
        panel.Children.Add(text);

        void Save()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(Controller.Settings.PasswordFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                // [v3.0.7+] 保存时自动删除重复行（含重复注释），并把去重结果回显到编辑框
                var clean = TextDedup.CleanText(text.Text);
                if (clean != text.Text) text.Text = clean;
                File.WriteAllText(Controller.Settings.PasswordFile, clean, new System.Text.UTF8Encoding(false));
                Log($"密码组已保存（{PasswordRules.LoadPasswordFile(Controller.Settings.PasswordFile).Count} 个密码）");
            }
            catch (Exception ex) { MessageBox.Show($"无法写入密码文件：\n{ex.Message}", "保存失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        btn.Click += (_, _) => Save();
        WireEditorShortcuts(text, Save);
        return new TabItem { Header = "密码", Content = panel };
    }

    private TabItem BuildFilterTab()
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        var enable = new CheckBox { Content = "开启过滤删除（默认关闭；命中哈希的文件移到回收站）", IsChecked = Controller.Settings.FilterDelete };
        enable.Checked += (_, _) => { Controller.Settings.Data["filter_delete"] = true; Controller.Settings.Save(); };
        enable.Unchecked += (_, _) => { Controller.Settings.Data["filter_delete"] = false; Controller.Settings.Save(); };
        panel.Children.Add(enable);

        var entryRow = new DockPanel { Margin = new Thickness(0, 6, 0, 4) };
        var entry = new TextBox { Width = 400, VerticalContentAlignment = VerticalAlignment.Center };
        var addBtn = new Button { Content = "添加…", Width = 60 };
        entryRow.Children.Add(addBtn);
        entryRow.Children.Add(entry);
        panel.Children.Add(entryRow);

        var list = new ListBox { Height = 160 };
        RefreshHashList(list);
        addBtn.Click += (_, _) =>
        {
            var target = ArchiveSniff.CleanPathText(entry.Text);
            if (target.Length == 0) return;
            int added = RecordHashes(new[] { target });
            if (added > 0) { RefreshHashList(list); entry.Clear(); }
        };
        panel.Children.Add(list);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var delBtn = new Button { Content = "删除选中", Width = 80 };
        delBtn.Click += (_, _) =>
        {
            // [v3.4.1+] 列表项 Tag 保存完整哈希，按完整哈希删除并同步外部文件（不再用 16 位前缀截断匹配）
            var victims = new List<string>();
            foreach (var item in list.SelectedItems)
                if (item is ListBoxItem lbi && lbi.Tag is string h) victims.Add(h);
            if (Controller.Settings.RemoveFilterHashes(victims) > 0)
                RefreshHashList(list);
        };
        var clearBtn = new Button { Content = "清空记录", Width = 80, Margin = new Thickness(6, 0, 0, 0) };
        clearBtn.Click += (_, _) =>
        {
            Controller.Settings.ClearFilterHashes();
            RefreshHashList(list);
        };
        btnRow.Children.Add(delBtn);
        btnRow.Children.Add(clearBtn);
        panel.Children.Add(btnRow);
        panel.Children.Add(new TextBlock
        {
            Text = "哈希记录独立保存在程序目录的 filter_hashes.txt（一行一条，与 passwords.txt 类似），更新程序或重置 settings.json 都不会丢失。",
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        return new TabItem { Header = "过滤", Content = panel };
    }

    private void RefreshHashList(ListBox list)
    {
        list.Items.Clear();
        // [v3.4.1+] 直接读外部文件同步后的记录（含完整哈希），Tag 用于精确删除
        foreach (var (hash, name) in Controller.Settings.GetFilterEntries())
        {
            var display = $"{(hash.Length > 16 ? hash[..16] : hash)}…  {(string.IsNullOrEmpty(name) ? "(未命名)" : name)}";
            list.Items.Add(new ListBoxItem { Content = display, Tag = hash });
        }
    }

    private int RecordHashes(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (var raw in paths)
        {
            var target = ArchiveSniff.CleanPathText(raw);
            List<string> items;
            if (File.Exists(target)) items = new List<string> { target };
            else if (Directory.Exists(target)) items = ArchiveSniff.IterFiles(target, 200).ToList();
            else continue;
            foreach (var item in items)
            {
                var digest = FileOps.FileSha256(item);
                if (digest.Length == 0) continue;
                if (Controller.Settings.AddFilterHash(digest, System.IO.Path.GetFileName(item))) added++;
            }
        }
        if (added > 0) Log($"过滤删除：已记录 {added} 个文件的哈希");
        return added;
    }

    private TabItem BuildRulesTab()
    {
        // [v3.0.0+] 保存按钮移到右上角（提示行右侧），编辑区占满剩余空间
        var panel = new DockPanel { Margin = new Thickness(8) };
        var enable = new CheckBox { Content = "启用优先规则", IsChecked = Controller.Settings.Data.TryGetValue("priority_rules", out var v) && v is true };
        DockPanel.SetDock(enable, Dock.Top);
        enable.Checked += (_, _) => { Controller.Settings.Data["priority_rules"] = true; Controller.Settings.Save(); };
        enable.Unchecked += (_, _) => { Controller.Settings.Data["priority_rules"] = false; Controller.Settings.Save(); };
        panel.Children.Add(enable);

        var top = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(top, Dock.Top);
        var btn = new Button { Content = "保存", Width = 80, Padding = new Thickness(8, 2, 8, 2) };
        DockPanel.SetDock(btn, Dock.Right);
        top.Children.Add(btn);
        top.Children.Add(new TextBlock
        {
            Text = "部位:形式:密码；越靠上越优先。例：文件名结尾:~:888888｜# 注释。Ctrl+S 保存。",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(top);

        var text = new TextBox { AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        try { text.Text = File.ReadAllText(Controller.Settings.PriorityRulesFile, System.Text.Encoding.UTF8); } catch (Exception) { }
        panel.Children.Add(text);

        void Save()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(Controller.Settings.PriorityRulesFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                // [v3.0.7+] 保存时自动删除重复规则/注释行，并回显去重结果
                var clean = TextDedup.CleanText(text.Text);
                if (clean != text.Text) text.Text = clean;
                File.WriteAllText(Controller.Settings.PriorityRulesFile, clean, new System.Text.UTF8Encoding(false));
                Log("优先规则已保存");
            }
            catch (Exception ex) { MessageBox.Show($"无法写入规则文件：\n{ex.Message}", "保存失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        btn.Click += (_, _) => Save();
        WireEditorShortcuts(text, Save);
        return new TabItem { Header = "规则", Content = panel };
    }

    private TabItem BuildPluginTab()
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(8),
            AllowDrop = true,
            Background = Brushes.Transparent,
        };
        var enable = new CheckBox { Content = "启用插件", IsChecked = Controller.Settings.Data.TryGetValue("plugin_enable", out var v) && v is true };
        enable.Checked += (_, _) => { SetPluginEnable(true); };
        enable.Unchecked += (_, _) => { SetPluginEnable(false); };
        panel.Children.Add(enable);
        var info = new TextBlock { Text = "插件规则见 docs/插件接口交接文档.md；也可把带插件接口的 *.exe 拖到下方安装。", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(info);

        // [v3.4.4+] 插件安装拖放区：拖入 *.exe → 复制到 mod/<exe名>/ 并自动生成 plugin.json
        var normalBg = new SolidColorBrush(Color.FromRgb(0xF2, 0xF6, 0xF9));
        var hoverBg = new SolidColorBrush(Color.FromRgb(0xE1, 0xEF, 0xFC));
        var dropZone = new Border
        {
            AllowDrop = true,
            Background = normalBg,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC5, 0xD2, 0xDE)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 9, 10, 9),
            Margin = new Thickness(0, 6, 0, 0),
            Child = new TextBlock
            {
                Text = "安装插件：把带插件接口的 *.exe 拖到这里\n自动生成 plugin.json，并把 exe 复制一份到 mod/<插件名>/（原文件不动）",
                Foreground = (Brush)FindResource("MutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            },
        };
        panel.Children.Add(dropZone);
        var installStatus = new TextBlock
        {
            Text = "",
            Foreground = (Brush)FindResource("MutedBrush"),
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(installStatus);

        var list = new TextBox { IsReadOnly = true, Height = 160, FontFamily = new FontFamily("Consolas"), FontSize = 11, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(list);

        async Task InstallDroppedExesAsync(string[] files)
        {
            var exes = files.Where(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(p)).ToList();
            var ignored = files.Length - exes.Count;
            if (exes.Count == 0)
            {
                installStatus.Text = "未检测到 *.exe 文件（只支持带插件接口的 exe）";
                return;
            }
            installStatus.Text = $"正在识别并安装 {exes.Count} 个插件 exe…";
            var lines = new List<string>();
            foreach (var exe in exes)
            {
                var res = await Task.Run(() => PluginInstaller.InstallExe(Controller.Settings, exe));
                lines.Add(res.Message);
                Log("插件安装：" + res.Message);
            }
            if (ignored > 0) lines.Add($"已忽略 {ignored} 个非 exe 文件");
            installStatus.Text = string.Join("\n", lines);
            RefreshPluginList(list);
            RefreshQueuePluginChoices();
        }

        void OnInstallDragOver(object sender, DragEventArgs e)
        {
            var ok = e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            if (ok) dropZone.Background = hoverBg;
            e.Handled = true;
        }
        void OnInstallDragLeave(object sender, DragEventArgs e) => dropZone.Background = normalBg;
        async void OnInstallDrop(object sender, DragEventArgs e)
        {
            dropZone.Background = normalBg;
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                e.Handled = true;
                await InstallDroppedExesAsync(files);
            }
        }
        dropZone.DragEnter += OnInstallDragOver;
        dropZone.DragOver += OnInstallDragOver;
        dropZone.DragLeave += OnInstallDragLeave;
        dropZone.Drop += OnInstallDrop;
        panel.DragEnter += OnInstallDragOver;
        panel.DragOver += OnInstallDragOver;
        panel.DragLeave += OnInstallDragLeave;
        panel.Drop += OnInstallDrop;

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        var refresh = new Button { Content = "刷新插件列表", Width = 100 };
        refresh.Click += (_, _) => RefreshPluginList(list);
        btnRow.Children.Add(refresh);
        // [v3.0.4+] 打开插件独立窗口（替代原占半屏的分屏面板）
        var openWin = new Button { Content = "打开插件窗口", Width = 110, Margin = new Thickness(6, 0, 0, 0) };
        openWin.Click += (_, _) => OpenPluginWindow();
        btnRow.Children.Add(openWin);
        panel.Children.Add(btnRow);
        RefreshPluginList(list);
        return new TabItem { Header = "插件", Content = panel };
    }

    private void RefreshPluginList(TextBox list)
    {
        var infos = PluginScanner.Scan(Controller.Settings);
        var lines = infos.Select(i =>
            $"{System.IO.Path.GetFileName(i.Path)}  ->  {i.Name}  v{i.GetManifestString("version") ?? "?"}  [{i.GetManifestString("visibility") ?? "?"}]").ToList();
        list.Text = lines.Count > 0 ? string.Join("\n", lines) + "\n" : "未发现插件\n";
    }

    private void SetPluginEnable(bool enable)
    {
        Controller.Settings.Data["plugin_enable"] = enable;
        Controller.Settings.Save();
        SyncPluginPanel();
    }

    private TabItem BuildAboutTab()
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        panel.Children.Add(new TextBlock { Text = $"批量自动解压 v{AppInfo.AppVersion}", FontSize = 16, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = $"开源协议：{AppInfo.License}", Margin = new Thickness(0, 12, 0, 0) });
        panel.Children.Add(new TextBlock { Text = AppInfo.LicenseSummary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        panel.Children.Add(new TextBlock { Text = "开源地址：", Margin = new Thickness(0, 12, 0, 0) });
        var link = new TextBlock { Text = AppInfo.ProjectUrl, Foreground = new SolidColorBrush(Color.FromRgb(5, 99, 193)), Cursor = Cursors.Hand, TextDecorations = TextDecorations.Underline };
        link.MouseLeftButtonDown += (_, _) => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppInfo.ProjectUrl) { UseShellExecute = true }); } catch (Exception) { } };
        panel.Children.Add(link);
        var disc = new TextBlock { Text = AppInfo.Disclaimer, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) };
        panel.Children.Add(disc);
        return new TabItem { Header = "关于", Content = panel };
    }

    // ==================== 插件面板 ====================
    /// <summary>[v3.2.0+] imgzip 下半区「打开伪装压缩包」的临时后缀会话。</summary>
    private sealed class ImgZipOpenSession
    {
        public string Original = "";      // 拖入的原文件（图片伪装的压缩包）
        public string TempZip = "";       // 同目录临时副本 <原名>.zip
        public DateTime Started;          // UTC，用于「未检测到窗口」兜底清理
        public bool SeenWindow;           // 是否已跟踪到打开窗口
    }

    private sealed class PluginPageState
    {
        public string Kind { get; init; } = "generic";
        public string Plugin { get; init; } = "";
        public ObservableCollection<QueueRow> Rows { get; } = new();
        public Dictionary<string, string> RowInfo { get; } = new();
        public bool Processing;
        public bool Paused;
        public volatile bool Stop;
        public HashSet<string> Done { get; } = new();
        // [v3.2.0+] 插件页不再有日志区：Page = 页面根 UI，ActiveIid = 当前处理行（过程/结果写进队列行）
        public object? Page;
        public string? ActiveIid;
        public Button? ToggleBtn;
        public string Password = "";
        public string ApateMode = "复制体一键解除";
        // [v3.1.0+] 三-一：最多解除轮数（默认 5，写 settings.json 的 apate_rounds）
        public int ApateRounds = 5;
        // [v3.1.0+] 三-四：平摊整理模式（模式标签文本）
        public string FlattenMode = "模式一·正常平摊";
        // [v3.2.0+] imgzip：压缩成功后删除原文件夹（移入回收站），默认开
        public bool ImgZipDeleteSource = true;
        public TextBlock? OpenStatusText;                 // 下半区状态文字（替代日志）
        public List<ImgZipOpenSession> OpenSessions { get; } = new();
        // [v3.1.0+] 三-三：bil 选项（与 settings.json 的 bil_options 同步）
        public string BilMode = "0";            // 0=只音频 1=合成视频 3=音频+视频
        public string BilVideoExt = "m4s";
        public string BilDup = "bracket";
        public bool BilUseExcel;
        public string BilCustomOut = "";        // 空 = 源目录旁（<原名>_bil）
        // bil 状态/控制双通道（worker 线程写路径，UI 线程轮询/写控制）
        public volatile string? BilStatusFile;
        public volatile string? BilControlFile;
        public string? BilCurrentIid;           // 当前处理行（供进度刷新说明列）
        public int BilLogSeen;                   // 已消费的增量日志行数（仅计数，不再渲染日志）
        public ProgressBar? BilProgress;
        public TextBlock? BilStatusText;
        public bool PhoneBusy;                       // 手机缓存检测进行中（防重复点击）
        // [v3.1.0+] 三-二：restoreab 密码框引用（保存按钮 + Ctrl+S 回写规则文件）
        public TextBox? PasswordBox;
        // 线程安全：主线程只读控件并拍「纯值快照」传给 worker；worker 只发消息，UI 更新走 Dispatcher。
    }

    /// <summary>[v3.1.0+] 插件 worker 启动时的纯值快照（三-〇-2 第 5 节线程安全规则）。</summary>
    private sealed record PluginSnap(
        string Kind, string Password,
        string ApateMode, int ApateRounds,
        string BilMode, string BilVideoExt, string BilDup, bool BilUseExcel, string BilCustomOut,
        string FlattenMode, bool ImgZipDeleteSource);

    private void BuildPluginPanel()
    {
        // [v3.2.0+] 默认页不再有日志区；页 UI 由 OpenPluginWindow 塞进独立窗口
        _pluginPages["默认"] = new PluginPageState
        {
            Kind = "default",
            Plugin = "默认",
            Page = new TextBlock
            {
                Text = "请先在主窗口队列行的插件下拉中选择具体插件。",
                Foreground = (Brush)FindResource("MutedBrush"),
                Margin = new Thickness(4),
                TextWrapping = TextWrapping.Wrap,
            },
        };
    }

    private void SyncPluginPanel()
    {
        // [v3.0.3+] 软件内分屏面板恒隐藏；插件界面改由 PluginWindow 承载（v3.0.4）
        _pluginSideVisible = false;
        PluginPanel.Visibility = Visibility.Collapsed;
        // 插件未启用时关闭独立窗口
        bool enabled = Controller.Settings.Data.TryGetValue("plugin_enable", out var v) && v is true;
        if (!enabled) ClosePluginWindow();
        // [v3.0.2+] 队列行的插件下拉框随插件启用状态显隐并刷新识别到的插件
        RefreshQueuePluginChoices();
    }

    // ==================== [v3.0.4+] 插件独立窗口 / [v3.1.0+] 主程序控制插件页 ====================
    /// <summary>
    /// 打开（或聚焦）插件独立窗口。[v3.1.0+] 插件窗口不再自带下拉（三-〇-2 第 0 节）：
    /// 传 pluginName 直接切到该页；不传则用主窗口「清空队列」同行下拉的当前选中，
    /// 选「无」时提示先在主程序下拉里选插件。
    /// </summary>
    public void OpenPluginWindow(string? pluginName = null)
    {
        if (string.IsNullOrEmpty(pluginName))
        {
            pluginName = CmbQueuePlugin.SelectedItem as string;
            if (string.IsNullOrEmpty(pluginName) || pluginName == "无")
            {
                MessageBox.Show("请先在主窗口「清空队列」同行的插件下拉框选择一个插件，再打开插件窗口。",
                    "插件面板", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        if (_pluginWindow == null)
        {
            _pluginWindow = new PluginWindow(this);
            _pluginWindow.FilesDropped += files => AddPluginQueue(files);
            _pluginWindow.WindowClosed += () =>
            {
                _pluginWindow = null;
                // 窗口手动关闭后把主程序下拉复位为「无」，保持“窗口开着 ⟺ 下拉选中具体插件”一致
                ResetQueuePluginToNone();
            };
        }
        ActivatePluginPage(pluginName);
        if (_pluginWindow.WindowState == WindowState.Minimized) _pluginWindow.WindowState = WindowState.Normal;
        _pluginWindow.Show();
        _pluginWindow.Activate();
    }

    /// <summary>把主窗口插件下拉复位为「无」（带防递归标志，不触发开关窗口逻辑）。</summary>
    private void ResetQueuePluginToNone()
    {
        if (CmbQueuePlugin.SelectedIndex == 0 || CmbQueuePlugin.SelectedItem as string == "无") return;
        _refreshingQueuePlugin = true;
        try { CmbQueuePlugin.SelectedIndex = 0; }
        finally { _refreshingQueuePlugin = false; }
    }

    private void ClosePluginWindow()
    {
        _pluginWindow?.Close();
        _pluginWindow = null;
    }

    /// <summary>构建或取出插件页，并把其 UI 塞进独立窗口（页面状态按插件名缓存，切换不丢）。</summary>
    private void ActivatePluginPage(string name)
    {
        if (string.IsNullOrEmpty(name)) name = "默认";
        _currentPluginPage = name;
        if (!_pluginPages.TryGetValue(name, out var state))
        {
            state = BuildPluginPage(name);
            _pluginPages[name] = state;
        }
        _pluginWindow?.SetPage(state.Page);
        _pluginWindow?.SetPageTitle(name == "默认" ? null : name);
    }

    // [v3.0.2+] 「清空队列」同行右侧的插件下拉框：
    //   选项顺序：无（默认）→ 各插件名（来自 PluginScanner 识别）。仅启用插件时显示。
    //   [v3.0.4+] 选中具体插件→打开独立窗口并切页；选「无」→关闭窗口。
    private bool _refreshingQueuePlugin;
    private void RefreshQueuePluginChoices()
    {
        bool enabled = Controller.Settings.Data.TryGetValue("plugin_enable", out var v) && v is true;
        CmbQueuePlugin.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled) return;

        _refreshingQueuePlugin = true;
        string? current = CmbQueuePlugin.SelectedItem as string ?? "无";
        CmbQueuePlugin.Items.Clear();
        CmbQueuePlugin.Items.Add("无"); // 默认项：不显示插件页面
        // [v3.0.7+] 插件下拉按展示名去重，避免重复选项
        foreach (var name in PluginScanner.Scan(Controller.Settings)
                     .Select(i => i.Name)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            CmbQueuePlugin.Items.Add(name);
        int idx = CmbQueuePlugin.Items.IndexOf(current ?? "无");
        CmbQueuePlugin.SelectedIndex = idx >= 0 ? idx : 0; // 默认「无」
        _refreshingQueuePlugin = false;
    }

    private void OnQueuePluginChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingQueuePlugin) return;
        var name = CmbQueuePlugin.SelectedItem as string ?? "无";
        if (name == "无") ClosePluginWindow();
        else OpenPluginWindow(name);
    }

    // [v3.1.0+] 旧面板下拉/宿主的驱动已由独立窗口接管；插件窗口不再有下拉（三-〇-2 第 0 节），
    // 页面切换唯一入口 = 主窗口 CmbQueuePlugin。
    private void OnPluginPageChanged(object sender, SelectionChangedEventArgs e) { /* 由 CmbQueuePlugin 驱动 */ }
    private void ShowPluginPage(PluginPageState state) => _pluginWindow?.SetPage(state.Page);

    private PluginPageState BuildPluginPage(string name)
    {
        var infos = PluginScanner.Scan(Controller.Settings);
        var info = infos.FirstOrDefault(i => i.Name == name);
        var ident = info?.Id.ToLowerInvariant() ?? "";
        // [v3.1.0+] 新增 kind：flatten（批量文件夹平摊整理，三-四）与 imgzip（任务三专属页）
        var kind = ident.Contains("restoreab") ? "restoreab"
            : ident.Contains("apate") ? "apate"
            : ident.Contains("flatten") ? "flatten"
            : ident.Contains("imgzip") ? "imgzip"
            : ident.Contains("bil") ? "bil"
            : "generic";

        var state = new PluginPageState { Kind = kind, Plugin = name };

        var dp = new DockPanel();
        var top = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };

        // ---- 专属选项区（三-〇-2 第 2/3 节：每个选项独占一行，Label 在上、控件占满宽；
        //      两套 UI 共用同一页面，420 宽吸附态下不出现横向滚动条） ----
        if (kind == "restoreab")
        {
            state.Password = Controller.ReadRestoreabPassword();
            var pwdRow = NewOptionRow(top, "restoreab 密码：");
            var pwd = new TextBox { Text = state.Password };
            state.PasswordBox = pwd;
            pwd.TextChanged += (_, _) => state.Password = pwd.Text;
            pwdRow.Children.Add(pwd);
            var saveBtn = new Button { Content = "保存密码", Width = 88, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            saveBtn.Click += (_, _) => SaveRestoreabPassword(name, state);
            pwdRow.Children.Add(saveBtn);
            WireEditorShortcuts(pwd, () => SaveRestoreabPassword(name, state)); // Ctrl+S
            top.Children.Add(MutedHint("保存后写入优先规则「文件:restoreab:<密码>」；执行顺序：此密码 → 空密码 → 密码组。"));
        }
        else if (kind == "apate")
        {
            // 解除方式：持久化 apate_mode（重建页/重启恢复，三-一 待补齐 1）
            if (Controller.Settings.Data.TryGetValue("apate_mode", out var am) && am is string ams && ams.Length > 0)
                state.ApateMode = ams;
            var modeRow = NewOptionRow(top, "解除方式：");
            var cmbMode = new ComboBox();
            cmbMode.Items.Add("复制体一键解除");
            cmbMode.Items.Add("正常解除一次");
            cmbMode.SelectedIndex = state.ApateMode == "正常解除一次" ? 1 : 0;
            // 最多解除轮数：持久化 apate_rounds；仅「复制体一键解除」可编辑（三-一 待补齐 1）
            if (Controller.Settings.Data.TryGetValue("apate_rounds", out var ar) && int.TryParse(ar?.ToString(), out var arv) && arv is 1 or 3 or 5 or 10)
                state.ApateRounds = arv;
            var roundsRow = NewOptionRow(top, "最多解除轮数：");
            var cmbRounds = new ComboBox();
            foreach (var n in new[] { 1, 3, 5, 10 }) cmbRounds.Items.Add(n);
            cmbRounds.SelectedItem = state.ApateRounds;
            if (cmbRounds.SelectedIndex < 0) { cmbRounds.SelectedItem = 5; state.ApateRounds = 5; }
            cmbRounds.IsEnabled = state.ApateMode == "复制体一键解除";
            cmbMode.SelectionChanged += (_, _) =>
            {
                state.ApateMode = cmbMode.SelectedItem as string ?? "复制体一键解除";
                cmbRounds.IsEnabled = state.ApateMode == "复制体一键解除";
                Controller.Settings.Data["apate_mode"] = state.ApateMode;
                Controller.Settings.Save();
            };
            cmbRounds.SelectionChanged += (_, _) =>
            {
                if (cmbRounds.SelectedItem is int n) state.ApateRounds = n;
                Controller.Settings.Data["apate_rounds"] = state.ApateRounds;
                Controller.Settings.Save();
            };
            modeRow.Children.Add(cmbMode);
            roundsRow.Children.Add(cmbRounds);
            top.Children.Add(MutedHint("还原出压缩包会自动加入主队列解压；产物默认落在源文件旁。"));
            // [v3.4.2+] 两行项目地址提示：原软件（上游）+ 本插件仓库
            top.Children.Add(MutedHint($"原软件项目地址：{AppInfo.ApateUpstreamUrl}"));
            top.Children.Add(MutedHint($"本插件项目地址：{AppInfo.ApatePluginUrl}"));
        }
        else if (kind == "bil")
        {
            LoadBilOptionsInto(state);
            var modeRow = NewOptionRow(top, "输出模式：");
            var cmbMode = new ComboBox();
            cmbMode.Items.Add("0 - 只输出音频(.m4a)");
            cmbMode.Items.Add("1 - 只输出合成的视频(.mp4)");
            cmbMode.Items.Add("3 - 输出音频+视频");
            cmbMode.SelectedIndex = state.BilMode switch { "1" => 1, "3" => 2, _ => 0 };
            var extRow = NewOptionRow(top, "保留视频格式（模式3有效）：");
            var cmbExt = new ComboBox();
            cmbExt.Items.Add("m4s");
            cmbExt.Items.Add("mp4");
            cmbExt.SelectedIndex = state.BilVideoExt == "mp4" ? 1 : 0;
            cmbExt.IsEnabled = state.BilMode == "3";
            var dupRow = NewOptionRow(top, "重复项处理：");
            var cmbDup = new ComboBox();
            cmbDup.Items.Add("自动重命名（加括号）");
            cmbDup.Items.Add("覆盖同名");
            cmbDup.Items.Add("跳过并保留");
            cmbDup.Items.Add("跳过并删除");
            cmbDup.SelectedIndex = state.BilDup switch { "overwrite" => 1, "skip_keep" => 2, "skip_delete" => 3, _ => 0 };
            var outRow = NewOptionRow(top, "输出位置：");
            var rbSource = new RadioButton { Content = "源目录旁（<缓存目录名>_bil）", GroupName = "bil_out_" + name, IsChecked = state.BilCustomOut.Length == 0, Margin = new Thickness(0, 0, 0, 2) };
            var customLine = new WrapPanel { Margin = new Thickness(0, 0, 0, 0) };
            var rbCustom = new RadioButton { Content = "自定义：", GroupName = "bil_out_" + name, IsChecked = state.BilCustomOut.Length > 0, VerticalAlignment = VerticalAlignment.Center };
            var txtOut = new TextBox { Width = 170, Text = state.BilCustomOut, VerticalContentAlignment = VerticalAlignment.Center };
            var btnBrowse = new Button { Content = "浏览…", Margin = new Thickness(4, 0, 0, 0) };
            customLine.Children.Add(rbCustom);
            customLine.Children.Add(txtOut);
            customLine.Children.Add(btnBrowse);
            outRow.Children.Add(rbSource);
            outRow.Children.Add(customLine);
            var excelRow = NewOptionRow(top, "保留视频来源：");
            var chkExcel = new CheckBox { Content = "生成/更新 视频索引.xlsx（固定存主程序 exe 同目录，跨次累积）", IsChecked = state.BilUseExcel };
            excelRow.Children.Add(chkExcel);

            void BilOptionChanged()
            {
                state.BilMode = cmbMode.SelectedIndex switch { 1 => "1", 2 => "3", _ => "0" };
                state.BilVideoExt = cmbExt.SelectedIndex == 1 ? "mp4" : "m4s";
                state.BilDup = cmbDup.SelectedIndex switch { 1 => "overwrite", 2 => "skip_keep", 3 => "skip_delete", _ => "bracket" };
                state.BilUseExcel = chkExcel.IsChecked == true;
                state.BilCustomOut = rbCustom.IsChecked == true ? txtOut.Text.Trim() : "";
                txtOut.IsEnabled = rbCustom.IsChecked == true;
                cmbExt.IsEnabled = state.BilMode == "3";
                SaveBilOptions(state);
            }
            cmbMode.SelectionChanged += (_, _) => BilOptionChanged();
            cmbExt.SelectionChanged += (_, _) => BilOptionChanged();
            cmbDup.SelectionChanged += (_, _) => BilOptionChanged();
            chkExcel.Checked += (_, _) => BilOptionChanged();
            chkExcel.Unchecked += (_, _) => BilOptionChanged();
            rbSource.Checked += (_, _) => BilOptionChanged();
            rbCustom.Checked += (_, _) => BilOptionChanged();
            txtOut.LostFocus += (_, _) => BilOptionChanged();
            btnBrowse.Click += (_, _) =>
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择 bil 输出目录" };
                if (dlg.ShowDialog(this) == true)
                {
                    txtOut.Text = dlg.FolderName;
                    rbCustom.IsChecked = true;
                    BilOptionChanged();
                }
            };
            modeRow.Children.Add(cmbMode);
            extRow.Children.Add(cmbExt);
            dupRow.Children.Add(cmbDup);
            top.Children.Add(MutedHint("「跳过并删除」只影响临时副本整理结果，绝不移动/删除用户原缓存目录；Excel 索引固定存主程序 exe 同目录。"));
        }
        else if (kind == "flatten")
        {
            // 处理模式：持久化 flatten_mode（三-四）
            if (Controller.Settings.Data.TryGetValue("flatten_mode", out var fm) && fm is string fms && fms.Length > 0)
                state.FlattenMode = fms;
            var modeRow = NewOptionRow(top, "处理模式：");
            var cmbMode = new ComboBox();
            cmbMode.Items.Add("模式一·正常平摊");
            cmbMode.Items.Add("模式二·重命名平摊");
            cmbMode.Items.Add("模式三·检查恢复");
            cmbMode.SelectedIndex = state.FlattenMode switch { "模式二·重命名平摊" => 1, "模式三·检查恢复" => 2, _ => 0 };
            if (cmbMode.SelectedIndex == 0 && state.FlattenMode != "模式一·正常平摊") state.FlattenMode = "模式一·正常平摊";
            var hint = MutedHint(FlattenHint(state.FlattenMode));
            cmbMode.SelectionChanged += (_, _) =>
            {
                state.FlattenMode = cmbMode.SelectedItem as string ?? "模式一·正常平摊";
                Controller.Settings.Data["flatten_mode"] = state.FlattenMode;
                Controller.Settings.Save();
                hint.Text = FlattenHint(state.FlattenMode);
            };
            modeRow.Children.Add(cmbMode);
            top.Children.Add(hint);
            top.Children.Add(MutedHint("标记约定：-_x = 同名不同内容；!_-_x_ = 不同名但内容相同。空文件夹与纯重复移入回收站（可还原）。"));
        }
        else if (kind == "imgzip")
        {
            // [v3.2.0+] 压缩成功后是否删除原文件夹（移入回收站），默认开，持久化 imgzip_delete_source
            if (Controller.Settings.Data.TryGetValue("imgzip_delete_source", out var idsv))
                state.ImgZipDeleteSource = !(idsv is bool b && b == false);
            var delRow = NewOptionRow(top, "压缩成功后删除原文件夹：");
            var chkDel = new CheckBox
            {
                Content = "删除原文件夹（移入回收站，可还原）",
                IsChecked = state.ImgZipDeleteSource,
            };
            chkDel.Checked += (_, _) => { state.ImgZipDeleteSource = true; Controller.Settings.Data["imgzip_delete_source"] = true; Controller.Settings.Save(); };
            chkDel.Unchecked += (_, _) => { state.ImgZipDeleteSource = false; Controller.Settings.Data["imgzip_delete_source"] = false; Controller.Settings.Save(); };
            delRow.Children.Add(chkDel);
            top.Children.Add(MutedHint("上半队列：拖入含图片/视频的文件夹（不含压缩包、不含子文件夹）→ 复制头张图片作封面，整个文件夹打包后简单伪装成图片。下半区：拖入图片伪装的压缩包以临时打开。"));
        }

        DockPanel.SetDock(top, Dock.Top);
        dp.Children.Add(top);

        // ---- 队列（列宽收紧：文件 * / 状态 64 / 说明 *；行悬停 350ms 弹全路径 tooltip） ----
        var queueLabel = new TextBlock { Text = kind == "bil" ? "插件队列（拖入 B 站缓存文件夹 / entry.json）：" : kind == "flatten" ? "插件队列（拖入文件夹 / 文件）：" : kind == "imgzip" ? "插件队列（拖入含图片 / 视频的文件夹）：" : "插件队列（拖入文件）：" };
        DockPanel.SetDock(queueLabel, Dock.Top);
        dp.Children.Add(queueLabel);

        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column, Height = 140 };
        grid.Columns.Add(new DataGridTextColumn { Header = "文件", Binding = new System.Windows.Data.Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "状态", Binding = new System.Windows.Data.Binding("Status"), Width = 64 });
        grid.Columns.Add(new DataGridTextColumn { Header = "说明", Binding = new System.Windows.Data.Binding("Detail"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        var rowStyle = new Style(typeof(DataGridRow));
        rowStyle.Setters.Add(new Setter(DataGridRow.ToolTipProperty, new System.Windows.Data.Binding("Src")));
        rowStyle.Setters.Add(new Setter(ToolTipService.InitialShowDelayProperty, 350));
        grid.RowStyle = rowStyle;
        grid.ItemsSource = state.Rows;
        DockPanel.SetDock(grid, Dock.Top);
        dp.Children.Add(grid);

        // ---- 按钮行（WrapPanel：吸附态窄宽时自动折行，保证按钮文字完整） ----
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) };
        var toggleBtn = new Button { Content = "开始", Width = 80 };
        toggleBtn.Click += (_, _) => TogglePluginQueue(name);
        state.ToggleBtn = toggleBtn;
        buttons.Children.Add(toggleBtn);
        if (kind == "bil")
        {
            var interruptBtn = new Button { Content = "中断当前", Width = 80, Margin = new Thickness(6, 0, 0, 0) };
            interruptBtn.Click += (_, _) => BilInterruptCurrent(name);
            buttons.Children.Add(interruptBtn);
        }
        var clearBtn = new Button { Content = "清空队列", Width = 80, Margin = new Thickness(6, 0, 0, 0) };
        clearBtn.Click += (_, _) => ClearPluginQueue(name);
        buttons.Children.Add(clearBtn);
        if (kind == "bil")
        {
            var openDirBtn = new Button { Content = "打开输出目录", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
            openDirBtn.Click += (_, _) => BilOpenOutput(name);
            buttons.Children.Add(openDirBtn);
            var phoneBtn = new Button { Content = "手机缓存", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
            phoneBtn.Click += (_, _) => BilOpenPhoneCache(name);
            buttons.Children.Add(phoneBtn);
            var fullBtn = new Button { Content = "完整工具", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
            fullBtn.Click += (_, _) => BilOpenFullTool(name);
            buttons.Children.Add(fullBtn);
        }
        DockPanel.SetDock(buttons, Dock.Top);
        dp.Children.Add(buttons);

        // ---- bil 进度区（三-三：进度条 + 状态文字，由 PollPluginStatus 轮询 status_file 驱动） ----
        if (kind == "bil")
        {
            var pp = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            var bar = new ProgressBar { Height = 14, Minimum = 0 };
            var statusText = new TextBlock { Text = "", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 2, 0, 0) };
            state.BilProgress = bar;
            state.BilStatusText = statusText;
            pp.Children.Add(bar);
            pp.Children.Add(statusText);
            DockPanel.SetDock(pp, Dock.Top);
            dp.Children.Add(pp);
        }

        // ---- [v3.2.0+] 插件页不再有日志区；结果/过程直接显示在队列「状态 / 说明」列 ----
        if (kind == "imgzip")
        {
            // 下半区：拖入「图片伪装的压缩包」→ 临时加 .zip 后缀、系统默认应用打开、关闭后自动删后缀
            var openPanel = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xf2, 0xf7, 0xff)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x9a, 0xb8, 0xdc)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 4, 0, 0),
                MinHeight = 120,
                AllowDrop = true,
            };
            var op = new DockPanel();
            var doneBtn = new Button { Content = "完成 / 清理后缀", VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 2, 8, 2) };
            DockPanel.SetDock(doneBtn, Dock.Right);
            doneBtn.Click += (_, _) => ImgZipFinishAllSessions(name);
            op.Children.Add(doneBtn);
            var statusTb = new TextBlock
            {
                Text = "⬇ 拖入「图片伪装的压缩包」：临时添加 .zip 后缀并用系统默认应用打开，关闭后自动删除后缀（也可点右侧按钮手动清理）",
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            state.OpenStatusText = statusTb;
            op.Children.Add(statusTb);
            openPanel.Child = op;
            openPanel.DragOver += (_, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true; // 阻止冒泡到窗口级 AddPluginQueue
            };
            openPanel.Drop += (_, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                {
                    ImgZipStartOpen(name, files.ToList());
                    e.Handled = true; // 下半区拖入 = 打开伪装包，不加入队列
                }
            };
            dp.Children.Add(openPanel); // 最后加入 → 占满页面下半
        }

        state.Page = dp;
        return state;
    }

    // ---- [v3.1.0+] 插件页构建辅助 ----
    /// <summary>选项行：Label 独占一行在上，控件占满整行宽度（三-〇-2 紧凑排版规范）。</summary>
    private StackPanel NewOptionRow(StackPanel parent, string label)
    {
        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 2) });
        parent.Children.Add(row);
        return row;
    }

    private TextBlock MutedHint(string text) => new()
    {
        Text = text,
        Foreground = (Brush)FindResource("MutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 6),
    };

    private static string FlattenHint(string mode) => mode switch
    {
        "模式二·重命名平摊" => "拖入内含多个子文件夹的文件夹，或一堆文件夹；文件移到外层并改名为所在子文件夹的名字。",
        "模式三·检查恢复" => "拖入含多个文件的文件夹 / 一堆文件 / 单个文件；仅恢复已唯一化的 -_x、!_-_x_ 标记，不动未标记文件。",
        _ => "拖入内含多个子文件夹的文件夹，或一堆文件夹；文件保持原名平摊到外层。",
    };

    /// <summary>bil 选项持久化（settings.json 的 bil_options，三-三）。</summary>
    private void SaveBilOptions(PluginPageState state)
    {
        var dict = new Dictionary<string, object?>
        {
            ["mode"] = state.BilMode,
            ["video_ext"] = state.BilVideoExt,
            ["duplicates"] = state.BilDup,
            ["use_excel"] = state.BilUseExcel,
            ["custom_out"] = state.BilCustomOut,
        };
        Controller.Settings.Data["bil_options"] = dict;
        Controller.Settings.Save();
    }

    private void LoadBilOptionsInto(PluginPageState state)
    {
        try
        {
            // [v3.2.1+] SettingsStore.Load() 已把 JSON 归一化为原生 CLR 值，bil_options 读回是
            // Dictionary<string, object?>（旧实现要求 JsonElement，恢复设置后会整段跳过）；
            // 这里同时兼容字典与旧 JsonElement 两种形态。
            if (!Controller.Settings.Data.TryGetValue("bil_options", out var raw)) return;
            var dict = raw as Dictionary<string, object?>;
            var je = raw is System.Text.Json.JsonElement e && e.ValueKind == System.Text.Json.JsonValueKind.Object
                ? e : default;
            string GetStr(string key, string def)
            {
                if (dict != null && dict.TryGetValue(key, out var dv) && dv != null)
                    return dv.ToString() ?? def;
                if (je.ValueKind == System.Text.Json.JsonValueKind.Object && je.TryGetProperty(key, out var v)
                    && v.ValueKind == System.Text.Json.JsonValueKind.String)
                    return v.GetString() ?? def;
                return def;
            }
            state.BilMode = GetStr("mode", "0") is "1" or "3" ? GetStr("mode", "0") : "0";
            state.BilVideoExt = GetStr("video_ext", "m4s") == "mp4" ? "mp4" : "m4s";
            var dup = GetStr("duplicates", "bracket");
            state.BilDup = dup is "overwrite" or "skip_keep" or "skip_delete" ? dup : "bracket";
            object? useExcel = null;
            if (dict != null && dict.TryGetValue("use_excel", out var ueDict)) useExcel = ueDict;
            else if (je.ValueKind == System.Text.Json.JsonValueKind.Object && je.TryGetProperty("use_excel", out var ueJe)) useExcel = ueJe;
            if (useExcel is bool ub) state.BilUseExcel = ub;
            else if (useExcel is System.Text.Json.JsonElement uj) state.BilUseExcel = uj.ValueKind == System.Text.Json.JsonValueKind.True;
            state.BilCustomOut = GetStr("custom_out", "");
        }
        catch (Exception) { }
    }

    /// <summary>restoreab 密码保存：回写 priority_rules.txt 的「文件:restoreab:<密码>」行（三-二 待补齐 ①）。</summary>
    private void SaveRestoreabPassword(string name, PluginPageState state)
    {
        var pwd = state.PasswordBox?.Text ?? state.Password;
        var err = Controller.WriteRestoreabPassword(pwd);
        if (err.Length == 0)
            PluginLog(name, $"restoreab 密码已保存（当前值：{PasswordRules.DisplayPassword(pwd)}）");
        else
            PluginLog(name, $"restoreab 密码保存失败：{err}");
    }

    private void AddPluginQueue(List<string> paths)
    {
        var name = _currentPluginPage;
        if (!_pluginPages.TryGetValue(name, out var state) || state.Kind == "default")
        {
            Log("插件队列：请先在下拉框选择具体插件，再拖入文件");
            return;
        }
        int added = 0;
        foreach (var raw in paths)
        {
            var path = ArchiveSniff.CleanPathText(raw);
            if (!File.Exists(path) && !Directory.Exists(path)) { PluginLog(name, $"忽略：路径不存在 -> {path}"); continue; }
            var iid = $"p{DateTime.UtcNow.Ticks}_{added}";
            var row = new QueueRow { Iid = iid, Name = System.IO.Path.GetFileName(path), Status = "排队中", Src = path };
            state.Rows.Add(row);
            state.RowInfo[iid] = path;
            added++;
        }
        if (added > 0)
        {
            PluginLog(name, $"已加入插件队列：{added} 个文件");
            StartPluginQueue(name);
        }
    }

    private void StartPluginQueue(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state) || state.Processing) return;
        if (state.Rows.Count == 0) return;
        state.Processing = true;
        state.Paused = false;
        state.Stop = false;
        state.Done.Clear();
        SetPluginButton(name, "暂停");

        // [v3.1.0+] 纯值快照（线程安全：worker 只读快照，不碰控件）
        var snapshot = new PluginSnap(state.Kind, state.Password, state.ApateMode, state.ApateRounds,
            state.BilMode, state.BilVideoExt, state.BilDup, state.BilUseExcel, state.BilCustomOut,
            state.FlattenMode, state.ImgZipDeleteSource);

        var t = new Thread(() => PluginWorker(name, state, snapshot)) { IsBackground = true };
        t.Start();
    }

    private void PluginWorker(string name, PluginPageState state, PluginSnap snap)
    {
        try
        {
            int idx = 0;
            while (!state.Stop)
            {
                while (state.Paused && !state.Stop) Thread.Sleep(100);
                if (state.Stop) break;

                if (idx >= state.Rows.Count) break;
                var row = state.Rows[idx];
                if (state.Done.Contains(row.Iid)) { idx++; continue; }
                var source = row.Src!;
                Controller.UiQueue.Enqueue(new UiMessage.PluginActiveRow(name, row.Iid));
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"处理：{System.IO.Path.GetFileName(source)}"));

                // [v3.1.0+] 平摊整理模式三：本次拖入的全部行一起检查恢复（三-四「仅检查本次拖入文件」的批量语义）
                if (snap.Kind == "flatten" && snap.FlattenMode.StartsWith("模式三"))
                {
                    var batch = new List<string>();
                    for (int i = idx; i < state.Rows.Count; i++)
                    {
                        var r = state.Rows[i];
                if (state.Done.Contains(r.Iid)) continue;
                if (r.Src != null) batch.Add(r.Src);
                state.Done.Add(r.Iid);
            }
            foreach (var r in state.Rows)
                if (batch.Contains(r.Src ?? "", StringComparer.OrdinalIgnoreCase))
                    Controller.UiQueue.Enqueue(new UiMessage.PluginActiveRow(name, r.Iid));
            RunFlattenBatch(name, state, batch);
                    idx = state.Rows.Count;
                    continue;
                }

                PluginResult result;
                if (snap.Kind == "restoreab")
                {
                    result = RunRestoreab(name, source, row.Iid, snap.Password);
                }
                else if (snap.Kind == "apate")
                {
                    result = RunApate(name, source, row.Iid, snap.ApateMode, snap.ApateRounds);
                }
                else if (snap.Kind == "bil")
                {
                    result = RunBil(name, state, source, row.Iid, snap);
                }
                else if (snap.Kind == "imgzip")
                {
                    result = RunImgzipFolder(name, state, source, row.Iid, snap.ImgZipDeleteSource);
                }
                else if (snap.Kind == "flatten")
                {
                    result = RunFlatten(name, source, row.Iid, snap.FlattenMode);
                }
                else
                {
                    // 通用流程。[v3.1.0+] 补产物交付与 workdir 清理（旧版产物留在 tmp 泄漏）
                    result = Controller.PluginRunner.RunOnCopy(name, source, "");
                    try
                    {
                        if (result.Ok)
                        {
                            DeliverGeneric(name, source, row.Iid, result);
                            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, row.Iid, "成功", result.Reason));
                        }
                        else
                        {
                            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, row.Iid, "失败", result.Error));
                        }
                    }
                    finally { PluginRunner.CleanupPluginWork(result.Workdir); }
                }
                state.Done.Add(row.Iid);
                idx++;
            }
        }
        finally
        {
            state.Processing = false;
            state.Paused = false;
            Controller.UiQueue.Enqueue(new UiMessage.PluginButton(name, "开始"));
        }
    }

    /// <summary>[v3.1.0+] 通用插件产物交付：搬到源文件旁（唯一名避让），产物是压缩包时投递主队列。</summary>
    private void DeliverGeneric(string name, string source, string iid, PluginResult result)
    {
        try
        {
            var produced = result.Files.Where(File.Exists).ToList();
            if (produced.Count == 0) return;
            var srcDir = System.IO.Path.GetDirectoryName(source)!;
            string last = "";
            foreach (var f in produced)
            {
                var dest = FileOps.UniqueTarget(srcDir, System.IO.Path.GetFileName(f));
                if (File.Exists(f)) File.Move(f, dest);
                else if (Directory.Exists(f)) Directory.Move(f, dest);
                else continue;
                last = dest;
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"产物已交付：{System.IO.Path.GetFileName(dest)}"));
            }
            if (last.Length > 0)
            {
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, last));
                if (ArchiveSniff.IsProbablyArchive(last))
                    Controller.UiQueue.Enqueue(new UiMessage.AddPluginArchive(last));
            }
        }
        catch (Exception ex)
        {
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"产物交付异常：{ex.Message}"));
        }
    }

    private PluginResult RunRestoreab(string name, string source, string iid, string password)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>();
        void Add(string v) { if (!seen.Contains(v)) { seen.Add(v); candidates.Add(v); } }
        if (!string.IsNullOrEmpty(password)) Add(password);
        Add("");
        var groupList = PasswordRules.LoadPasswordFile(Controller.Settings.PasswordFile);
        foreach (var p in groupList) Add(p);

        PluginResult? last = null;
        int attempt = 0;
        foreach (var pwd in candidates)
        {
            attempt++;
            // [v3.1.0+] 三-二：日志显示每次密码尝试（不记明文，走 PasswordRules.DisplayPassword）
            var label = pwd.Length == 0
                ? "空密码"
                : attempt == 1 && pwd == password ? "插件页密码"
                : $"密码组第 {groupList.IndexOf(pwd) + 1} 项";
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"尝试 {label}…"));
            var result = Controller.PluginRunner.RunOnCopy(name, source, pwd);
            if (result.Ok)
            {
                DeliverRestoreab(name, source, iid, result, pwd);
                return result;
            }
            last = result;
            PluginRunner.CleanupPluginWork(result.Workdir);
        }
        var fail = last ?? new PluginResult { Ok = false, Error = "所有密码均失败" };
        // [v3.1.0+] 三-二 待补齐 ②：行状态/说明回写
        Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", fail.Error));
        return fail;
    }

    /// <summary>restoreab 产物交付：单文件放源旁唯一名，多文件建 &lt;原名&gt;_还原/ 文件夹，压缩包投递主队列。</summary>
    private void DeliverRestoreab(string name, string source, string iid, PluginResult result, string pwd)
    {
        try
        {
            var produced = result.Files.Where(File.Exists).ToList();
            if (produced.Count == 0)
            {
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"还原失败：{System.IO.Path.GetFileName(source)}（没有产物）"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", "没有产物"));
                return;
            }
            var sourceDir = System.IO.Path.GetDirectoryName(source)!;
            if (produced.Count == 1)
            {
                var item = produced[0];
                var dest = FileOps.UniqueTarget(sourceDir, System.IO.Path.GetFileName(item));
                File.Move(item, dest);
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"还原成功：1 个文件 -> {dest}{(pwd.Length > 0 ? $"（密码：{PasswordRules.DisplayPassword(pwd)}）" : "")}"));
                // [v3.1.0+] 行状态/落点回写（双击可打开）
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "成功", $"已还原：{System.IO.Path.GetFileName(dest)}"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, dest));
                if (ArchiveSniff.IsProbablyArchive(dest))
                    Controller.UiQueue.Enqueue(new UiMessage.AddPluginArchive(dest));
            }
            else
            {
                var baseDir = System.IO.Path.Combine(sourceDir, $"{System.IO.Path.GetFileNameWithoutExtension(source)}_还原");
                var target = baseDir;
                int n = 1;
                while (Directory.Exists(target)) target = $"{baseDir}({n++})";
                Directory.CreateDirectory(target);
                foreach (var item in produced)
                    File.Move(item, System.IO.Path.Combine(target, System.IO.Path.GetFileName(item)));
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"还原成功：{produced.Count} 个文件 -> {target}"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "成功", $"已还原 {produced.Count} 个文件"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, target));
            }
        }
        catch (Exception ex)
        {
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"还原交付异常：{ex.Message}"));
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", ex.Message));
        }
        finally
        {
            PluginRunner.CleanupPluginWork(result.Workdir);
        }
    }

    private PluginResult RunApate(string name, string source, string iid, string apateMode, int rounds)
    {
        bool loop = apateMode == "复制体一键解除";
        // [v3.1.0+] 三-一：最多解除轮数来自插件页下拉（1/3/5/10，默认 5），「正常解除一次」固定 1 轮
        int maxRounds = loop ? Math.Clamp(rounds, 1, 10) : 1;
        var current = source;
        var workdirs = new List<string>();
        var sourceDir = System.IO.Path.GetDirectoryName(source)!;
        try
        {
            for (int round = 0; round < maxRounds; round++)
            {
                bool last = round == maxRounds - 1;
                var opts = (loop && !last) ? new Dictionary<string, object?> { ["allow_non_archive"] = true } : null;
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"第 {round + 1}/{maxRounds} 轮解除…"));
                var result = Controller.PluginRunner.RunOnCopy(name, current, "", opts);
                if (result.Workdir.Length > 0) workdirs.Add(result.Workdir);
                if (!result.Ok)
                {
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除失败：{System.IO.Path.GetFileName(source)} - {result.Error}"));
                    // [v3.1.0+] 三-一 待补齐 ②：行状态/说明回写
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", result.Error));
                    return result;
                }
                var restored = result.Output;
                if (!File.Exists(restored)) continue;
                if (ArchiveSniff.HeaderIsArchive(restored))
                {
                    // 还原出的压缩包投递主队列
                    // [v3.4.2+] 不再拼「_还原」，并剥掉源文件名里残留的原压缩包后缀（如 xxx.7Z.mp4 → xxx）：
                    // 还原包命名为 xxx.7z，主队列解压出的文件夹/单文件自然就是 xxx（重名由 UniqueTarget 避让）。
                    var ext = FileTypes.KindExt.GetValueOrDefault(ArchiveSniff.SniffKind(restored), System.IO.Path.GetExtension(restored));
                    var stem = FileOps.RestoredArchiveStem(source);
                    var dest = FileOps.UniqueTarget(sourceDir, $"{stem}{ext}");
                    File.Move(restored, dest);
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"已还原为压缩包：{dest}"));
                    Controller.UiQueue.Enqueue(new UiMessage.AddPluginArchive(dest));
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "成功", $"已还原：{System.IO.Path.GetFileName(dest)}（{round + 1} 轮）"));
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, dest));
                    return result;
                }
                if (!last)
                {
                    var mid = System.IO.Path.Combine(result.Workdir, $"mid_{round + 1}.bin");
                    File.Copy(restored, mid, true);
                    current = mid;
                    continue;
                }
                // 非压缩包：与源一起放入文件夹（仅「正常解除一次」会出现）
                // [v3.4.2+] 文件夹与中间产物同样用清理后的主干名（不再带伪装后缀/原压缩包后缀与 _还原）
                var plainStem = FileOps.RestoredArchiveStem(source);
                var folder = FileOps.UniqueTarget(sourceDir, plainStem);
                Directory.CreateDirectory(folder);
                if (File.Exists(source) && !File.Exists(System.IO.Path.Combine(folder, System.IO.Path.GetFileName(source))))
                    File.Copy(source, System.IO.Path.Combine(folder, System.IO.Path.GetFileName(source)));
                var destRestored = FileOps.UniqueTarget(folder, $"解除_{plainStem}{System.IO.Path.GetExtension(restored)}");
                File.Move(restored, destRestored);
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除结果不是压缩包，已与源文件一起放入：{folder}"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "成功", $"解除结果不是压缩包，已放入：{System.IO.Path.GetFileName(folder)}"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, folder));
                return result;
            }
            var exhausted = new PluginResult { Ok = false, Error = "解除次数用尽" };
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除失败：{System.IO.Path.GetFileName(source)} - 达到最大轮数仍未还原出压缩包"));
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", "达到最大轮数仍未还原出压缩包"));
            return exhausted;
        }
        finally
        {
            foreach (var w in workdirs) PluginRunner.CleanupPluginWork(w);
        }
    }

    private void TogglePluginQueue(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state)) return;
        if (!state.Processing) StartPluginQueue(name);
        else if (!state.Paused)
        {
            state.Paused = true;
            // [v3.1.0+] 三-三：bil 的暂停走 control_file（协作暂停，当前 ffmpeg 步骤挂起）
            if (state.Kind == "bil") WriteBilControl(state, "pause");
            SetPluginButton(name, "继续");
            PluginLog(name, state.Kind == "bil" ? "已暂停（插件协作暂停，点「继续」恢复）" : "已暂停（当前文件处理完后停下）");
        }
        else
        {
            state.Paused = false;
            if (state.Kind == "bil") WriteBilControl(state, "resume");
            SetPluginButton(name, "暂停");
            PluginLog(name, "已继续");
        }
    }

    private void ClearPluginQueue(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state)) return;
        state.Stop = true;
        state.Paused = false;
        // [v3.1.0+] 三-三：bil 清空时同时写 control=stop，让卡在 RunOnCopy 的 worker 尽快回来
        if (state.Kind == "bil") WriteBilControl(state, "stop");
        state.Rows.Clear();
        state.RowInfo.Clear();
        state.Done.Clear();
        SetPluginButton(name, "开始");
        PluginLog(name, "队列已清空");
    }

    // ==================== [v3.1.0+] bil 专属流程（三-三） ====================
    private PluginResult RunBil(string name, PluginPageState state, string source, string iid, PluginSnap snap)
    {
        var opts = new Dictionary<string, object?>
        {
            ["mode"] = snap.BilMode,
            ["video_ext"] = snap.BilVideoExt,
            ["duplicates"] = snap.BilDup,
            ["use_excel"] = snap.BilUseExcel,
            ["status_file"] = "%WORKDIR%/status.json",
            ["control_file"] = "%WORKDIR%/control.json",
            ["app_dir"] = AppContext.BaseDirectory,
        };
        state.BilCurrentIid = iid;
        state.BilLogSeen = 0;
        PluginResult result;
        try
        {
            result = Controller.PluginRunner.RunOnCopy(name, source, "", opts, w =>
            {
                // workdir 建好即记录双通道路径，UI 轮询/写控制即可开始
                state.BilStatusFile = System.IO.Path.Combine(w, "status.json");
                state.BilControlFile = System.IO.Path.Combine(w, "control.json");
            });
        }
        finally
        {
            state.BilStatusFile = null;
            state.BilControlFile = null;
            state.BilCurrentIid = null;
        }
        PluginRunner.CleanupPluginWork(result.Workdir);
        if (result.Ok)
        {
            var target = DeliverBil(name, source, iid, result, snap.BilCustomOut);
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "成功", result.Reason));
            if (target != null) Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, target));
        }
        else
        {
            var detail = result.Error.Contains("中断") ? $"已中断（{result.Reason}）" : result.Error;
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", detail));
        }
        return result;
    }

    /// <summary>bil 产物交付：默认落源缓存目录旁 &lt;缓存目录名&gt;_bil（已存在则复用），自定义则全落自定目录；保持相对结构。</summary>
    private string? DeliverBil(string name, string source, string iid, PluginResult result, string customOut)
    {
        try
        {
            var produced = result.Files.Where(File.Exists).ToList();
            if (produced.Count == 0)
            {
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, "没有可交付的产物"));
                return null;
            }
            string targetRoot;
            if (!string.IsNullOrWhiteSpace(customOut) && Directory.Exists(customOut))
            {
                targetRoot = customOut;
            }
            else
            {
                string srcDir, baseName;
                if (Directory.Exists(source))
                {
                    srcDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(source).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar))!;
                    baseName = System.IO.Path.GetFileName(System.IO.Path.GetFullPath(source).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
                }
                else
                {
                    // 单个 entry.json：缓存目录名 = 其所在文件夹
                    var parent = System.IO.Path.GetDirectoryName(source)!;
                    srcDir = System.IO.Path.GetDirectoryName(parent)!;
                    baseName = System.IO.Path.GetFileName(parent);
                }
                targetRoot = System.IO.Path.Combine(srcDir, $"{baseName}_bil");
                if (File.Exists(targetRoot)) targetRoot = FileOps.UniqueTarget(srcDir, $"{baseName}_bil");
                Directory.CreateDirectory(targetRoot);
            }
            var outRoot = result.Output;
            foreach (var f in produced)
            {
                string rel;
                try { rel = System.IO.Path.GetRelativePath(outRoot, f); }
                catch (Exception) { rel = System.IO.Path.GetFileName(f); }
                if (rel.StartsWith("..") || System.IO.Path.IsPathRooted(rel)) rel = System.IO.Path.GetFileName(f);
                var dest = System.IO.Path.Combine(targetRoot, rel);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                if (File.Exists(dest)) dest = FileOps.UniqueTarget(System.IO.Path.GetDirectoryName(dest)!, System.IO.Path.GetFileName(dest));
                File.Move(f, dest);
            }
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"已交付 {produced.Count} 个文件 -> {targetRoot}"));
            return targetRoot;
        }
        catch (Exception ex)
        {
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"交付异常：{ex.Message}"));
            return null;
        }
    }

    /// <summary>「中断当前」：写 control=stop 终止正在跑的 ffmpeg，当前行失败收尾后继续下一行。</summary>
    private void BilInterruptCurrent(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state) || !state.Processing) return;
        if (WriteBilControl(state, "stop"))
            PluginLog(name, "已发送中断信号：正在终止当前的 ffmpeg 任务…");
        else
            PluginLog(name, "控制通道尚未建立（任务刚开始或已结束），请稍候再试");
    }

    /// <summary>写 bil control_file（run/pause/resume/stop）。路径未建立或写失败返回 false。</summary>
    private static bool WriteBilControl(PluginPageState state, string action)
    {
        var path = state.BilControlFile; // volatile 读一次
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            var payload = new Dictionary<string, object?> { ["action"] = action, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(payload));
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>打开输出目录：自定义目录优先，否则最近一次成功行的落点。</summary>
    private void BilOpenOutput(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state)) return;
        if (!string.IsNullOrWhiteSpace(state.BilCustomOut) && Directory.Exists(state.BilCustomOut))
        {
            ShellInterop.OpenPath(state.BilCustomOut);
            return;
        }
        var latest = state.Rows.LastOrDefault(r => r.Output != null && Directory.Exists(r.Output));
        if (latest?.Output != null)
        {
            ShellInterop.OpenPath(latest.Output);
            return;
        }
        PluginLog(name, "默认输出位置在源缓存文件夹旁（<缓存目录名>_bil）；处理成功后可在队列行双击打开。");
    }

    /// <summary>完整工具：启动 bil 插件目录里的 bil.exe（等价双击独立 GUI）。</summary>
    private void BilOpenFullTool(string name)
    {
        var info = PluginScanner.Scan(Controller.Settings).FirstOrDefault(i => i.Name == name);
        if (info == null) { PluginLog(name, "未找到 bil 插件目录"); return; }
        var exe = System.IO.Path.Combine(info.Path, "bil.exe");
        if (!File.Exists(exe)) { PluginLog(name, $"未找到完整工具：{exe}"); return; }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
            PluginLog(name, "已启动完整工具（bil.exe 独立窗口）");
        }
        catch (Exception ex) { PluginLog(name, $"启动完整工具失败：{ex.Message}"); }
    }

    /// <summary>手机缓存：设备预检 → 盘符形态找缓存目录 → MTP 形态递归找并打开（对应 Python 版三段式）。</summary>
    private void BilOpenPhoneCache(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state)) return;
        if (state.PhoneBusy) return;
        state.PhoneBusy = true;
        PluginLog(name, "正在检测手机 / 便携设备…（盘符或 MTP，可能需要十几秒）");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var devices = PhoneBil.DevicesPresent();
                if (devices.Count == 0)
                {
                    PluginLog(name, "未检测到手机 / 便携设备 / U 盘。请确认已用 USB 连接并选择「文件传输(MTP)」模式。");
                    return;
                }
                var drive = PhoneBil.FindDriveCachePath();
                if (drive != null)
                {
                    ShellInterop.OpenPath(drive);
                    PluginLog(name, $"已打开 B 站缓存目录（盘符形态）：{drive}");
                    return;
                }
                var mtp = PhoneBil.OpenMtpCache();
                if (mtp != null) PluginLog(name, $"已打开 B 站缓存目录（MTP）：{mtp}");
                else PluginLog(name, "检测到设备，但没有找到 B 站缓存目录（Android/data/tv.danmaku.bili/download）。");
            }
            catch (Exception ex) { PluginLog(name, $"检测失败：{ex.Message}"); }
            finally { state.PhoneBusy = false; }
        });
    }

    // ==================== [v3.2.0+] imgzip 专属流程 ====================
    // 上半队列：拖入「含图片/视频、无压缩包、无子文件夹」的文件夹 → 头张图片作封面，
    // 整个文件夹打包成 zip，再拼成「封面 + 压缩包」的伪装图片；按选项决定是否把原文件夹移入回收站。
    // 下半区：拖入「图片伪装的压缩包」→ 临时加 .zip 后缀并用系统默认应用打开，关闭后自动删后缀。
    private PluginResult RunImgzipFolder(string name, PluginPageState state, string source, string iid, bool deleteSource)
    {
        // 核心算法在 Kernel/Core/ImgZipMaker.cs（可独立端到端测试）；这里只负责把结果写进队列行
        var rep = ImgZipMaker.Make(source, deleteSource, System.IO.Path.Combine(Controller.Settings.Dir, "tmp"));
        Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, rep.Status, rep.Detail));
        if (rep.Ok && rep.Output != null)
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, rep.Output));
        return new PluginResult { Ok = rep.Ok, Output = rep.Output ?? "", Error = rep.Detail, Reason = rep.Detail };
    }

    // ---- imgzip 下半区：临时添加 .zip 后缀打开伪装包，关闭后自动清理 ----
    private const string ImgZipHintText = "⬇ 拖入「图片伪装的压缩包」：临时添加 .zip 后缀并用系统默认应用打开，关闭后自动删除后缀（也可点右侧按钮手动清理）";

    private void ImgZipStartOpen(string name, List<string> paths)
    {
        if (!_pluginPages.TryGetValue(name, out var state)) return;
        foreach (var raw in paths)
        {
            var path = ArchiveSniff.CleanPathText(raw);
            if (!File.Exists(path))
            {
                if (state.OpenStatusText != null) state.OpenStatusText.Text = $"忽略：文件不存在 -> {path}";
                continue;
            }
            if (state.OpenSessions.Any(s => string.Equals(s.Original, path, StringComparison.OrdinalIgnoreCase)))
                continue; // 已在打开中
            var dir = System.IO.Path.GetDirectoryName(path)!;
            // 添加后缀 .zip（例：sample.jpg → sample.jpg.zip）；用副本避免默认应用写入破坏原文件
            var tempZip = FileOps.UniqueTarget(dir, System.IO.Path.GetFileName(path) + ".zip");
            try { File.Copy(path, tempZip, false); }
            catch (Exception ex)
            {
                if (state.OpenStatusText != null) state.OpenStatusText.Text = $"创建临时 .zip 失败：{ex.Message}";
                continue;
            }
            var session = new ImgZipOpenSession { Original = path, TempZip = tempZip, Started = DateTime.UtcNow };
            state.OpenSessions.Add(session);
            try
            {
                ShellInterop.OpenPath(tempZip);
                if (state.OpenStatusText != null)
                    state.OpenStatusText.Text = $"已添加后缀并打开：{System.IO.Path.GetFileName(tempZip)}（关闭该压缩包窗口后自动删除后缀）";
            }
            catch (Exception ex)
            {
                ImgZipCleanupSession(state, session);
                if (state.OpenStatusText != null) state.OpenStatusText.Text = $"打开失败，已清理临时后缀：{ex.Message}";
            }
        }
    }

    /// <summary>800ms 轮询临时打开窗口：出现后关闭即清理 .zip；20 秒内始终没检测到窗口则兜底清理。</summary>
    private void ImgZipPollOpenSessions()
    {
        foreach (var (name, state) in _pluginPages)
        {
            if (state.OpenSessions.Count == 0) continue;
            var changed = false;
            foreach (var s in state.OpenSessions.ToList())
            {
                var keyword = System.IO.Path.GetFileName(s.TempZip);
                var stem = System.IO.Path.GetFileNameWithoutExtension(s.TempZip);
                var open = Win32.HasExternalWindowContaining(keyword) || Win32.HasExternalWindowContaining(stem);
                if (open) s.SeenWindow = true;
                var elapsed = (DateTime.UtcNow - s.Started).TotalSeconds;
                if (s.SeenWindow && !open)
                {
                    ImgZipCleanupSession(state, s, "已关闭本次打开的压缩包，临时 .zip 后缀已删除");
                    changed = true;
                }
                else if (!s.SeenWindow && elapsed > 20)
                {
                    ImgZipCleanupSession(state, s, "未检测到打开窗口，已清理临时 .zip 后缀（可点「完成 / 清理后缀」手动处理）");
                    changed = true;
                }
            }
            if (changed && state.OpenStatusText != null)
                state.OpenStatusText.Text = state.OpenSessions.Count == 0
                    ? ImgZipHintText
                    : $"仍有 {state.OpenSessions.Count} 个临时 .zip 等待关闭或手动清理…";
        }
    }

    private static void ImgZipCleanupSession(PluginPageState state, ImgZipOpenSession s, string? message = null)
    {
        try { if (File.Exists(s.TempZip)) File.Delete(s.TempZip); }
        catch (Exception) { }
        state.OpenSessions.Remove(s);
        if (message != null && state.OpenStatusText != null) state.OpenStatusText.Text = message;
    }

    private void ImgZipFinishAllSessions(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state)) return;
        foreach (var s in state.OpenSessions.ToList()) ImgZipCleanupSession(state, s);
        if (state.OpenStatusText != null) state.OpenStatusText.Text = "已清理全部临时 .zip 后缀";
    }

    // ==================== [v3.1.0+] 平摊整理专属流程（三-四） ====================
    // 需求明确「直接整理拖入目录、结果落回原目录」，因此不走插件临时副本模式，
    // 由主程序直接调用 Kernel 的 FlattenOrganizer 操作原目录（回收站可还原）。
    private PluginResult RunFlatten(string name, string source, string iid, string flattenMode)
    {
        if (!Directory.Exists(source))
        {
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", "模式一/二需要拖入文件夹"));
            return new PluginResult { Ok = false, Error = "模式一/二需要拖入文件夹" };
        }
        var rep = flattenMode.StartsWith("模式二") ? FlattenOrganizer.RunMode2(source) : FlattenOrganizer.RunMode1(source);
        return FinishFlatten(name, rep, new[] { iid });
    }

    private PluginResult RunFlattenBatch(string name, PluginPageState state, List<string> paths)
    {
        var rep = FlattenOrganizer.RunMode3(paths);
        var iids = state.Rows.Where(r => r.Src != null && paths.Contains(r.Src, StringComparer.OrdinalIgnoreCase)).Select(r => r.Iid).ToList();
        return FinishFlatten(name, rep, iids);
    }

    private PluginResult FinishFlatten(string name, FlattenReport rep, IReadOnlyList<string> iids)
    {
        foreach (var line in rep.Logs)
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, line));
        var touched = rep.Moved + rep.Renamed + rep.DupRecycled + rep.DirRecycled + rep.Restored + rep.Failed;
        var detail = touched > 0 ? rep.Summary : "没有需要处理的内容";
        var rowStatus = rep.Failed > 0 ? "失败" : "成功";
        foreach (var iid in iids)
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, rowStatus, detail));
        return new PluginResult { Ok = rep.Failed == 0, Error = rep.Error ?? "" };
    }

    /// <summary>
    /// [v3.2.0+] 插件页取消日志区：过程/结果文字直接写进当前处理行的「说明」列，
    /// 由 PluginRowStatus 在结束时覆盖为最终成功/失败与落点摘要。
    /// </summary>
    private void PluginLog(string name, string text)
    {
        if (!_pluginPages.TryGetValue(name, out var state)) return;
        Dispatcher.Invoke(() =>
        {
            var row = state.ActiveIid != null
                ? state.Rows.FirstOrDefault(r => r.Iid == state.ActiveIid)
                : state.Rows.LastOrDefault();
            if (row != null) row.Detail = Truncate((text ?? "").Replace("\r", " ").Replace("\n", " "), 140);
        });
    }

    private void SetPluginButton(string name, string text)
    {
        Dispatcher.Invoke(() =>
        {
            if (_pluginPages.TryGetValue(name, out var state) && state.ToggleBtn != null)
                state.ToggleBtn.Content = text;
        });
    }

    private void UpdatePluginRow(string name, string iid, string status, string detail)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_pluginPages.TryGetValue(name, out var state)) return;
            var row = state.Rows.FirstOrDefault(r => r.Iid == iid);
            if (row != null) { row.Status = status; row.Detail = detail; }
        });
    }

    private void UpdatePluginRowOutput(string name, string iid, string path)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_pluginPages.TryGetValue(name, out var state)) return;
            var row = state.Rows.FirstOrDefault(r => r.Iid == iid);
            if (row != null) row.Output = path;
        });
    }

    private void PollPluginStatus()
    {
        if (Controller.IsShutdown) return;
        // [v3.1.0+] 三-三 待补齐 ②：bil 状态文件轮询（800ms）——进度条、状态文字、增量日志、行说明列。
        // 适配器原子写 status_file（写 .tmp 再 os.replace），这里读到的永远是完整 JSON。
        foreach (var (name, state) in _pluginPages)
        {
            var statusPath = state.BilStatusFile;
            if (string.IsNullOrEmpty(statusPath) || state.BilProgress == null) continue;
            try
            {
                if (!File.Exists(statusPath)) continue;
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statusPath));
                var root = doc.RootElement;
                var pstate = root.TryGetProperty("state", out var s) ? s.GetString() ?? "" : "";
                int done = root.TryGetProperty("done", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Number ? d.GetInt32() : 0;
                int total = root.TryGetProperty("total", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Number ? t.GetInt32() : 0;

                if (total > 0)
                {
                    state.BilProgress.IsIndeterminate = false;
                    state.BilProgress.Maximum = total;
                    state.BilProgress.Value = Math.Min(done, total);
                }
                else
                {
                    state.BilProgress.IsIndeterminate = pstate == "running";
                }
                var text = pstate switch
                {
                    "paused" => "已暂停",
                    "running" => total > 0 ? $"处理中 {done}/{total}" : "处理中…",
                    "done" => "完成",
                    _ => "",
                };
                if (text.Length > 0) state.BilStatusText!.Text = text;

                // [v3.2.0+] 不再渲染增量日志，进度文字直接写进当前行说明列
                if (state.BilCurrentIid != null && text.Length > 0)
                {
                    var row = state.Rows.FirstOrDefault(r => r.Iid == state.BilCurrentIid);
                    if (row != null) row.Detail = text;
                }
            }
            catch (Exception) { /* 状态文件损坏/占用：等下一轮 */ }
        }
        // [v3.2.0+] imgzip 下半区「临时 .zip 后缀」自动跟踪与清理
        ImgZipPollOpenSessions();
    }

    private void OnCyclePluginWidth(object sender, RoutedEventArgs e)
    {
        var choices = new[] { 0, 480, 620 };
        int current = 0;
        if (Controller.Settings.Data.TryGetValue("plugin_panel_width", out var v) && int.TryParse(v?.ToString(), out var n))
            current = n;
        int idx = Array.IndexOf(choices, current);
        int next = choices[(idx + 1) % choices.Length];
        Controller.Settings.Data["plugin_panel_width"] = next;
        Controller.Settings.Save();
        PluginPanel.Width = next == 0 ? 420 : next;
        BtnPluginWidth.Content = next == 0 ? "宽度 自动" : $"宽度 {next}";
    }

    private void OnCollapsePlugin(object sender, RoutedEventArgs e)
    {
        _pluginSideVisible = false;
        PluginPanel.Visibility = Visibility.Collapsed;
    }

    // ==================== 悬浮球 ====================
    public void ToggleBallMode() => SetBallMode(!_ballMode);

    private void SetBallMode(bool on)
    {
        if (on == _ballMode) return;
        _ballMode = on;
        if (on)
        {
            try
            {
                // [v3.0.8+] 先确保托盘图标存在：悬浮球模式下主窗口 Hide()，
                // 托盘始终有可操作入口（双击恢复/右键退出），无需任务管理器强杀
                _trayIcon.Ensure();
                _ballWindow = new BallWindow(this);
                _ballWindow.Show();
                // [v3.0.8+] 悬浮球保险：Show() 后立刻校验是否真的可见。
                // 若创建/显示失败（异常或窗口未激活），自动回退到正常模式，
                // 保证桌面/任务栏始终有可操作入口，无需任务管理器强杀。
                _ballWindow.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_ballMode && _ballWindow != null && !_ballWindow.IsVisible)
                    {
                        ExitBallFromBall();
                    }
                }), System.Windows.Threading.DispatcherPriority.Loaded);
                Hide();
            }
            catch (Exception)
            {
                // 进入悬浮球失败：退回正常模式，绝不让程序"隐形"
                _ballMode = false;
                if (_ballWindow != null) { try { _ballWindow.Close(); } catch (Exception) { } _ballWindow = null; }
                Show();
                Activate();
                return;
            }
        }
        else
        {
            if (_ballWindow != null) { try { _ballWindow.Close(); } catch (Exception) { } _ballWindow = null; }
            Show();
            Activate();
            SyncPluginPanel();
        }
        Controller.Settings.Data["ball_mode"] = on;
        Controller.Settings.Save();
        BtnBall.Content = on ? "◉ 悬浮球：开" : "◉ 悬浮球模式";
    }

    public void ExitBallFromBall()
    {
        _ballMode = false;
        Controller.Settings.Data["ball_mode"] = false;
        Controller.Settings.Save();
        BtnBall.Content = "◉ 悬浮球模式";
        // [v3.0.8+] 退出时务必关闭悬浮球窗口，否则残留一个孤儿窗口
        if (_ballWindow != null) { try { _ballWindow.Close(); } catch (Exception) { } _ballWindow = null; }
        Show();
        Activate();
        SyncPluginPanel();
    }
}
