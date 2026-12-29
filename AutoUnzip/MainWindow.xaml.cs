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
public sealed class QueueRow : INotifyPropertyChanged
{
    public string Iid { get; init; } = "";
    private string _name = "";
    public string Name { get => _name; set { _name = value; OnChanged(); } }
    private string _status = "排队中";
    public string Status { get => _status; set { _status = value; OnChanged(); } }
    private string _detail = "";
    public string Detail { get => _detail; set { _detail = value; OnChanged(); } }
    private string _dupCheck = "";
    public string DupCheck { get => _dupCheck; set { _dupCheck = value; OnChanged(); } }
    private string _dupTip = "";
    public string DupTip { get => _dupTip; set { _dupTip = value; OnChanged(); } }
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
public sealed class DupResultItem : INotifyPropertyChanged
{
    public string GroupKey { get; init; } = "";
    public string Path { get; init; } = "";
    public string Name => System.IO.Path.GetFileName(Path);
    public bool Confirmed { get; init; }
    public bool IsFolder { get; init; }
    private string _status = "";
    public string Status { get => _status; set { _status = value; OnChanged(); } }
    private string _note = "";
    public string Note { get => _note; set { _note = value; OnChanged(); } }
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
    private DispatcherTimer? _launchQueueTimer;
    private DispatcherTimer? _externalLaunchDebounce;
    private readonly List<string> _pendingExternalMain = new();
    private readonly Dictionary<string, List<string>> _pendingExternalPlugins = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _flashTimer;
    private bool _settingsVisible;
    private bool _ballMode;
    private BallWindow? _ballWindow;
    private readonly TrayIcon _trayIcon;
    private bool _pluginSideVisible;
    private PluginWindow? _pluginWindow;
    private bool _logVisible = false;
    private const string DefaultDropHintText = "⬇  把压缩包 / 文件夹拖到本窗口任意位置（可一次拖多个）  ⬇";
    private int _expandingCount;
    private readonly Dictionary<string, object> _settingsPages = new();
    private Action<string[]>? _filterPageDrop;
    private Action<string>? _filterPageHint;
    private sealed class SettingsDirtyEditor
    {
        public Func<bool> IsDirty { get; init; } = () => false;
        public Action Save { get; init; } = () => { };
        public Action Reload { get; init; } = () => { };
    }
    private readonly List<SettingsDirtyEditor> _dirtyEditors = new();
    private readonly Dictionary<string, PluginPageState> _pluginPages = new();
    private string _currentPluginPage = "默认";
    private const string BuiltinDupPluginName = "查重（内置）";
    private const string BuiltinDupDisplayName = "查重";
    private readonly List<string> _args;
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
    private sealed class ExternalDragTip
    {
        public Window Tip = new()
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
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
        DropHint.Text = DefaultDropHintText;
        SettingsScroller.PreviewMouseWheel += OnSettingsScrollerPreviewWheel;
        AddHandler(PreviewDragOverEvent, new DragEventHandler(OnWindowPreviewDragOver), true);
        AddHandler(PreviewDropEvent, new DragEventHandler(OnWindowPreviewDrop), true);
        Title = $"{AppInfo.WindowTitle} v{AppInfo.AppVersion}";
        _args = args ?? new List<string>();
        Controller = new AppController();
        InitOutputDirUi();
        _trayIcon = new TrayIcon(this);
        QueueGrid.ItemsSource = _queueRows;
        BuildSettingsPanel();
        BuildPluginPanel();
        RefreshQueuePluginChoices();
        RefreshTopmostButton();
        RefreshStrongButton();
        RefreshBottomButton();
        RefreshDupFeatureUi();
        int refreshValue = Controller.Settings.Data.TryGetValue("auto_refresh", out var ar) && int.TryParse(ar?.ToString(), out var arv) ? arv : 1;
        CmbRefresh.SelectedIndex = refreshValue switch { 0 => 1, 2 => 2, _ => 0 };
        var geo = Controller.Settings.Data.TryGetValue("window_geometry", out var g) ? g?.ToString() ?? "" : "";
        if (!string.IsNullOrEmpty(geo)) ApplyGeometry(geo);
        Topmost = Controller.Settings.Data.TryGetValue("always_on_top", out var top) && top is true;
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
        ApplyLogVisibility(_logVisible);
        Controller.Start();
        try
        {
            var ctxErr = ContextMenuManager.Sync(Controller.Settings);
            if (ctxErr.Length > 0) Log("右键菜单同步失败：" + ctxErr);
        }
        catch (Exception ex) { Log("右键菜单同步失败：" + ex.Message); }
        _launchQueueTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _launchQueueTimer.Tick += (_, _) => ConsumeLaunchQueue();
        _launchQueueTimer.Start();
        _externalLaunchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _externalLaunchDebounce.Tick += (_, _) => FlushExternalCommands();
    }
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
                case UiMessage.Done done:
                    Controller.OnDone(done.Iid, done.Report);
                    if (_rowMap.TryGetValue(done.Iid, out var r3))
                    {
                        r3.Status = done.Report.StatusLabel ?? done.Report.StatusText;
                        r3.Detail = Truncate(done.Report.Detail, 120);
                        r3.Password = done.Report.MatchedPassword;
                        r3.Output = done.Report.OutputPath;
                        r3.Tag = done.Report.Status switch
                        {
                            "success" => "ok", "skipped" => "skip", "failed" => "bad", _ => "",
                        };
                        if (done.Report.Status == "success" && !string.IsNullOrEmpty(done.Report.OutputPath))
                        {
                            if (r3.DupCheck is "待查重" or "未开启查重")
                                r3.DupCheck = Controller.Settings.QueueDupCheckEnabled ? "查重中…" : "未开启查重";
                        }
                        else if (r3.DupCheck is "待查重" or "查重中…" or "未开启查重")
                        {
                            r3.DupCheck = "未查重";
                        }
                    }
                    RefreshStats();
                    break;
                case UiMessage.Cancelled c:
                    Controller.OnCancelled(c.Iid);
                    if (_rowMap.TryGetValue(c.Iid, out var r4))
                    {
                        r4.Status = "已取消"; r4.Detail = "已终止"; r4.Tag = "skip";
                        if (r4.DupCheck is "待查重" or "查重中…" or "未开启查重") r4.DupCheck = "未查重";
                    }
                    RefreshStats();
                    break;
                case UiMessage.Busy b:
                    Controller.OnBusy(b.Value);   // false 且队列清空时走 FinishBatch → OnBatchFinished → 球落结果态
                    Progress.Visibility = b.Value ? Visibility.Visible : Visibility.Collapsed;
                    if (b.Value && _ballMode && _ballWindow != null) _ballWindow.SetState("busy");
                    break;
                case UiMessage.QueueSrc qs:
                    if (_rowMap.TryGetValue(qs.Iid, out var qr))
                    {
                        qr.Src = qs.Path;
                        qr.Name = System.IO.Path.GetFileName(qs.Path);
                    }
                    break;
                case UiMessage.QueuePathUpdated qu:
                    if (_rowMap.TryGetValue(qu.Iid, out var qr2))
                    {
                        if (qu.Src != null) { qr2.Src = qu.Src; qr2.Name = System.IO.Path.GetFileName(qu.Src); }
                        if (qu.Output != null) qr2.Output = qu.Output;
                    }
                    break;
                case UiMessage.QueueHint qh:
                    if (_rowMap.TryGetValue(qh.Iid, out var qhRow))
                        qhRow.Detail = Truncate(string.IsNullOrEmpty(qhRow.Detail) ? qh.Text : qhRow.Detail + "；" + qh.Text, 240);
                    break;
                case UiMessage.QueueDupResult qd:
                    if (_rowMap.TryGetValue(qd.Iid, out var qdRow))
                    {
                        qdRow.DupCheck = qd.Text;
                        qdRow.DupTip = qd.Tip;
                    }
                    break;
                case UiMessage.Expanding ex:
                    _expandingCount = Math.Max(0, _expandingCount + (ex.Value ? 1 : -1));
                    DropHint.Text = _expandingCount > 0
                        ? "正在展开拖入项…（枚举与识别在后台进行）"
                        : DefaultDropHintText;
                    break;
                case UiMessage.QueueAdded qa:
                    {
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
                            DupCheck = Controller.Settings.QueueDupCheckEnabled ? "待查重" : "未开启查重",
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
    private int _logAppendCount;
    public void Log(string text)
    {
        Controller.Logger.Write(text);
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        foreach (var line in (text ?? "").Split('\n'))
            LogBox.AppendText($"[{stamp}] {line}\r\n");
        if (_logVisible) LogBox.ScrollToEnd();
        if (++_logAppendCount >= 200)
        {
            _logAppendCount = 0;
            int excess = LogBox.LineCount - 1500;
            if (excess > 0)
                LogBox.Text = LogBox.Text[LogBox.GetCharacterIndexFromLineIndex(excess)..];
        }
    }
    private void RefreshStats()
    {
        var s = Controller.Stats;
        LblStats.Text = $"成功 {s["success"]} ｜ 跳过 {s["skipped"]} ｜ 失败 {s["failed"]}";
    }
    private void RefreshTopmostButton()
    {
        bool on = Controller.Settings.Data.TryGetValue("always_on_top", out var v) && v is true;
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
    internal void RefreshStrongButton()
    {
        bool on = Controller.Settings.StrongMode;
        BtnStrong.Content = on ? "强转模式：已开启" : "强转模式：已关闭";
        BtnStrong.Background = on ? Brushes.Green : Brushes.LightGray;
        BtnStrong.Foreground = on ? Brushes.White : Brushes.Black;
    }
    internal void RefreshBottomButton()
    {
        bool on = Controller.Settings.BottomMode;
        BtnBottom.Content = on ? "到底模式：已开启" : "到底模式：已关闭";
        BtnBottom.Background = on ? Brushes.Green : Brushes.LightGray;
        BtnBottom.Foreground = on ? Brushes.White : Brushes.Black;
    }
    private void RefreshDupCheckButton()
    {
        bool on = Controller.Settings.QueueDupCheckEnabled;
        BtnDupCheck.Content = on ? "查重：已开启" : "查重：已关闭";
        BtnDupCheck.Background = on ? Brushes.Green : Brushes.LightGray;
        BtnDupCheck.Foreground = on ? Brushes.White : Brushes.Black;
        BtnDupCheck.ToolTip = on
            ? "解压成功后在后台线程用最终解压文件的名字+哈希值匹配是否解压过：已开启（点击关闭）"
            : "解压成功后在后台线程用最终解压文件的名字+哈希值匹配是否解压过：已关闭（点击开启）";
    }
    private void RefreshDupFeatureUi()
    {
        bool on = Controller.Settings.HashRecordEnabled;
        BtnDupCheck.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        DupCheckColumn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        RefreshDupCheckButton();
    }
    private void SyncPendingRowDupCheck(bool on)
    {
        foreach (var row in _queueRows)
        {
            if (row.Status is ("排队中" or "校验中…" or "校验中" or "处理中…") && row.DupCheck is ("待查重" or "未开启查重"))
                row.DupCheck = on ? "待查重" : "未开启查重";
        }
    }
    private void OnToggleDupCheck(object sender, RoutedEventArgs e)
    {
        bool on = !Controller.Settings.QueueDupCheckEnabled;
        Controller.Settings.SetQueueDupCheckEnabled(on); // 持久化到 settings.json，更新软件不会丢
        RefreshDupCheckButton();
        SyncPendingRowDupCheck(on);
        if (on) RecheckCompletedRowsForDup();
        Log($"查重：已{(on ? "开启" : "关闭")}（解压成功后在后台线程用最终解压文件的名字+哈希值匹配是否解压过）");
    }
    private void RecheckCompletedRowsForDup()
    {
        if (!Controller.Settings.QueueDupCheckEnabled) return;
        bool recordOn = Controller.Settings.HashRecordEnabled;
        int count = 0;
        foreach (var row in _queueRows)
        {
            if (row.Tag != "ok" || string.IsNullOrEmpty(row.Output)) continue;
            if (!File.Exists(row.Output) && !Directory.Exists(row.Output)) continue;
            row.DupCheck = "查重中…";
            row.DupTip = "正在用最终解压文件的名字 + 哈希值匹配双表（blake3_records.json / sha256_records.json）…";
            Controller.EnqueueDupRecheck(row.Iid, row.Output!, recordOn);
            count++;
        }
        if (count > 0) Log($"查重：已把 {count} 个已解压文件送去匹配哈希双表");
    }
    private void RefreshPauseButton()
    {
        var paused = Controller.Paused;
        BtnPause.Content = paused ? "▶ 继续" : "⏸ 暂停";
        BtnPause.ToolTip = paused
            ? "继续：重新处理暂停时退回队列的当前项，随后继续队列"
            : "暂停：立即中断当前项并退回队列，继续时重新处理（保留队列与原包）";
    }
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
    private void OnToggleBottom(object sender, RoutedEventArgs e)
    {
        Controller.Settings.Data["bottom_mode"] = !Controller.Settings.BottomMode;
        Controller.Settings.Save();
        RefreshBottomButton();
        RefreshBallFace();
        Log($"到底模式已{(Controller.Settings.BottomMode ? "开启" : "关闭")}");
    }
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
    private bool _outputUiReady;
    private void InitOutputDirUi()
    {
        ChkOriginalOutput.IsChecked = Controller.Settings.OutputOriginalDir;
        TxtCustomOutput.Text = Controller.Settings.OutputCustomDir;
        TxtCustomOutput.TextChanged += (_, _) =>
        {
            Controller.Settings.Data["output_custom_dir"] = TxtCustomOutput.Text.Trim();
            UpdateOutputDirHint();
        };
        TxtCustomOutput.LostFocus += (_, _) => SaveOutputCustomDir();
        UpdateOutputDirUi();
        _outputUiReady = true;
    }
    private void SaveOutputCustomDir()
    {
        Controller.Settings.Data["output_custom_dir"] = TxtCustomOutput.Text.Trim();
        Controller.Settings.Save();
        UpdateOutputDirHint();
    }
    private void UpdateOutputDirUi()
    {
        bool original = ChkOriginalOutput.IsChecked == true;
        CustomOutputRow.Visibility = original ? Visibility.Collapsed : Visibility.Visible;
        UpdateOutputDirHint();
    }
    private void UpdateOutputDirHint()
    {
        if (ChkOriginalOutput.IsChecked == true)
        {
            TxtOutputHint.Visibility = Visibility.Collapsed;
            return;
        }
        var note = SettingsStore.ValidateOutputDirText(TxtCustomOutput.Text, out var hint) == null
            ? hint
            : "取消勾选后所有解压产物统一输出到上方文件夹；不同盘空间不足时会提前拦截。";
        TxtOutputHint.Text = note;
        TxtOutputHint.Visibility = string.IsNullOrEmpty(note) ? Visibility.Collapsed : Visibility.Visible;
    }
    private void OnOriginalOutputChanged(object sender, RoutedEventArgs e)
    {
        if (!_outputUiReady) return; // 恢复设置时不重复写盘/写日志
        bool original = ChkOriginalOutput.IsChecked == true;
        Controller.Settings.Data["output_original_dir"] = original;
        Controller.Settings.Save();
        UpdateOutputDirUi();
        Log(original ? "输出位置：原文件夹输出。" : "输出位置：自定义输出文件夹。");
    }
    private void OnPickCustomOutput(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择输出文件夹", InitialDirectory = AppPaths.AppRoot() };
        if (dlg.ShowDialog(this) == true)
        {
            TxtCustomOutput.Text = dlg.FolderName;
            SaveOutputCustomDir();
        }
    }
    private void OnOpenCustomOutput(object sender, RoutedEventArgs e)
    {
        var dir = TxtCustomOutput.Text.Trim();
        if (dir.Length == 0 || !Directory.Exists(dir))
        {
            MessageBox.Show("输出文件夹不存在或为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ShellInterop.OpenPath(dir);
    }
    private void OnCustomOutputDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    private void OnCustomOutputDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var dir = files[0];
            if (Directory.Exists(dir))
            {
                TxtCustomOutput.Text = dir; // 只接受文件夹
                SaveOutputCustomDir();
            }
            else
            {
                MessageBox.Show("请拖入文件夹，不要拖入文件。", "输出位置", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }
    private void OnPickFiles(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "选择压缩包" };
        if (dlg.ShowDialog(this) == true)
            Controller.AddPathsAsync(dlg.FileNames);
    }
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
    private bool IsOverFilterPage(DragEventArgs e)
    {
        if (!_settingsVisible || _filterPageDrop == null) return false;
        if (!(SettingsNav.SelectedItem is string name) || name != "过滤") return false;
        if (SettingsPanel.Visibility != Visibility.Visible) return false;
        var pos = e.GetPosition(SettingsPanel);
        return pos.X >= 0 && pos.Y >= 0 && pos.X <= SettingsPanel.ActualWidth && pos.Y <= SettingsPanel.ActualHeight;
    }
    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (!IsOverFilterPage(e)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        _filterPageHint?.Invoke("松开鼠标即可记录哈希（不会加入解压队列）");
    }
    private void OnWindowPreviewDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (!IsOverFilterPage(e)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            e.Handled = true;
            _filterPageDrop?.Invoke(files);
        }
    }
    private void HandleDrop(List<string> paths)
    {
        if (paths.Count == 0) return;
        if (_pluginSideVisible && IsOverPluginPanel())
        {
            AddPluginQueue(paths);
            return;
        }
        Controller.AddPathsAsync(paths);
    }
    private bool IsOverPluginPanel()
    {
        var p = PointToScreen(Mouse.GetPosition(this));
        var topLeft = PointToScreen(new Point(0, 0));
        var pluginLeft = topLeft.X + ActualWidth - PluginPanel.ActualWidth;
        return p.X >= pluginLeft && p.X <= topLeft.X + ActualWidth && p.Y >= topLeft.Y && p.Y <= topLeft.Y + ActualHeight;
    }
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
    private void OnQueueMouseDown(object sender, MouseButtonEventArgs e)
    {
        QueueGrid.Focus();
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
    private string? OperationPathForRow(QueueRow row)
    {
        if (row.Tag == "ok" && row.Output != null && (File.Exists(row.Output) || Directory.Exists(row.Output)))
            return row.Output;
        if (row.Src != null && (File.Exists(row.Src) || Directory.Exists(row.Src)))
            return row.Src;
        return null;
    }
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
    private void HandleDragDone(string dest, List<(string src, string dst, string action)> results, List<string> errors)
    {
        int moves = results.Count(r => r.action == "移动");
        int copies = results.Count - moves;
        Log($"拖出完成：移动 {moves} 项、复制 {copies} 项 → {dest}");
        foreach (var err in errors) Log($"拖放失败：{err}");
        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (src, dst, action) in results)
            if (action == "移动") updates[src] = dst;
        int changed = Controller.SyncRowsAfterDrag(results);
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
        int value = CmbRefresh.SelectedIndex switch { 1 => 0, 2 => 2, _ => 1 };
        Controller.Settings.Data["auto_refresh"] = value;
        Controller.Settings.Save();
        Controller.Logger.Write($"自动刷新已设为：{(value switch { 0 => "从不", 2 => "队列结束后", _ => "每成功一个后" })}");
    }
    private GridLength _shownLogHeight = new(1, GridUnitType.Star);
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
            if (LogRow.Height.GridUnitType == GridUnitType.Star && LogRow.Height.Value > 0)
                _shownLogHeight = LogRow.Height;
            LogBox.Visibility = Visibility.Collapsed;
            LogRow.Height = new GridLength(1, GridUnitType.Auto);
            PasswordColumn.Visibility = Visibility.Visible;
            BtnToggleLog.Content = "显示日志";
        }
    }
    private void OnToggleLog(object sender, RoutedEventArgs e) => ApplyLogVisibility(!_logVisible);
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
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (Controller.Busy)
        {
            var r = MessageBox.Show("正在解压，确定要中断并退出吗？", "确认退出", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
        }
        if (!_ballMode)
        {
            var geo = $"{Width:F0}x{Height:F0}+{Left:F0}+{Top:F0}";
            Controller.Settings.Data["window_geometry"] = geo;
        }
        StopDupCheckService();
        Controller.Shutdown();
        Controller.Settings.Save();
        _trayIcon.Dispose();
    }
    public void ToggleSettingsPanel()
    {
        if (!_settingsVisible)
        {
            BuildSettingsPanel();
            _settingsVisible = true;
            SettingsPanel.Visibility = Visibility.Visible;
            BtnSettings.Content = "⚙ 设置（收起）";
            return;
        }
        var dirty = _dirtyEditors.Where(e => e.IsDirty()).ToList();
        if (dirty.Count > 0)
        {
            var r = MessageBox.Show("设置有尚未保存的修改，是否保存？", "保存修改",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            if (r == MessageBoxResult.Yes)
            {
                foreach (var e in dirty) e.Save();
            }
            else
            {
                foreach (var e in dirty) e.Reload();
            }
        }
        _settingsVisible = false;
        SettingsPanel.Visibility = Visibility.Collapsed;
        BtnSettings.Content = "⚙ 设置";
        BuildSettingsPanel();
        RefreshQueuePluginChoices();
        try { ContextMenuManager.Sync(Controller.Settings); } catch (Exception) { }
    }
    private void BuildSettingsPanel()
    {
        var selectedName = SettingsNav.SelectedItem as string;
        var builders = new (string name, Func<TabItem> build)[]
        {
            ("常规", BuildGeneralTab),
            ("保存", BuildRecordsTab),
            ("压缩图片", BuildCaesiumTab),
            ("密码", BuildPasswordTab),
            ("过滤", BuildFilterTab),
            ("规则", BuildRulesTab),
            ("插件", BuildPluginTab),
            ("关于", BuildAboutTab),
        };
        _settingsPages.Clear();
        _dirtyEditors.Clear();
        _filterPageDrop = null;
        _filterPageHint = null;
        SettingsNav.Items.Clear();
        foreach (var (name, build) in builders)
        {
            SettingsNav.Items.Add(name);
            _settingsPages[name] = build().Content;
        }
        int selected = selectedName != null ? SettingsNav.Items.IndexOf(selectedName) : -1;
        SettingsNav.SelectedIndex = selected >= 0 ? selected : 0;
        RefreshDupFeatureUi();
    }
    private void OnSettingsNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsNav.SelectedItem is string name && _settingsPages.TryGetValue(name, out var content))
            SettingsContent.Content = content;
    }
    private TabItem BuildGeneralTab()
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        void AddCheck(string text, string key, bool def = false)
        {
            var cb = new CheckBox { Content = text, Margin = new Thickness(0, 4, 0, 0), IsChecked = Controller.Settings.Data.TryGetValue(key, out var v) && v is true };
            cb.Checked += (_, _) => { Controller.Settings.Data[key] = true; Controller.Settings.Save(); };
            cb.Unchecked += (_, _) => { Controller.Settings.Data[key] = false; Controller.Settings.Save(); };
            panel.Children.Add(cb);
        }
        AddCheck("删除压缩包时放进回收站（取消 = 彻底删除）", "recycle_bin");
        AddCheck("解压时同名文件时覆盖（取消 = 跳过同名）", "overwrite");
        AddCheck("工具报警告时保留压缩包（更安全）", "keep_on_warning");
        AddCheck("拖入新文件时清除旧队列和日志", "auto_clear_on_drop");
        AddCheck("摊平后保留被摊空的文件夹", "keep_shell");
        AddCheck("解压安装安装包：*.apk、*.xapk、*.cab、*.msi等", "extract_android");
        AddCheck("名字相似时用长名字做容器（相似度≥50% 或互相包含，忽略大小写）", "long_name_rule");
        AddCheck("从文件名/文件夹名的 () （）里提取密码优先尝试（含开头/结尾 6 种括号情形）", "name_password");
        AddCheck("成功后自动加入密码组", "name_password_add");
        AddCheck("允许同时打开多个窗口", "allow_multi_instance");
        AddCheck("开启运行内存加速（内置解码 + 环形缓冲，自动按可用内存判定）", "mem_accel_enable");
        AddCheck("开启多线程并行碰撞密码（自动按 CPU / 内存限流）", "password_parallel_enable");
        AddCheck("开启不同盘并发解压（同盘严格串行，下次启动生效）", "extract_parallel_enable");
        var ctxCb = new CheckBox
        {
            Content = "在资源管理器右键菜单添加「自动解压队列(Q) / 插件队列(W)」",
            Margin = new Thickness(0, 4, 0, 0),
            IsChecked = Controller.Settings.ContextMenuEnabled,
        };
        void ApplyContextMenuSetting(bool on)
        {
            Controller.Settings.Data["context_menu_enable"] = on;
            Controller.Settings.Save();
            try
            {
                var err = ContextMenuManager.Sync(Controller.Settings);
                if (err.Length > 0) Log("右键菜单同步失败：" + err);
                else Log(on ? "右键菜单：已添加 Q/W 快捷项" : "右键菜单：已移除 Q/W 快捷项");
            }
            catch (Exception ex) { Log("右键菜单同步失败：" + ex.Message); }
        }
        ctxCb.Checked += (_, _) => ApplyContextMenuSetting(true);
        ctxCb.Unchecked += (_, _) => ApplyContextMenuSetting(false);
        panel.Children.Add(ctxCb);
        return new TabItem { Header = "常规", Content = panel };
    }
    private TabItem BuildRecordsTab()
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        panel.Children.Add(new TextBlock
        {
            Text = "实验功能（未完善）：本页功能可能不稳定或有数据风险，请谨慎使用",
            Foreground = Brushes.OrangeRed,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap,
        });
        var logLine = new DockPanel();
        logLine.Children.Add(new TextBlock { Text = "运行日志保存：", VerticalAlignment = VerticalAlignment.Center });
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
        logLine.Children.Add(cmbLog);
        panel.Children.Add(logLine);
        var chkEnable = new CheckBox
        {
            Content = "解压成功后记录哈希（Blake3 + SHA256）并做查重提醒",
            IsChecked = Controller.Settings.HashRecordEnabled,
            Margin = new Thickness(0, 12, 0, 0),
            FontWeight = FontWeights.SemiBold,
        };
        panel.Children.Add(chkEnable);
        var dependent = new StackPanel();
        panel.Children.Add(dependent);
        var enabledBrush = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22));
        var disabledBrush = new SolidColorBrush(Color.FromRgb(0xa8, 0xa8, 0xa8));
        var labels = new List<TextBlock>();
        TextBlock AddLabel(string text, double top = 0)
        {
            var tb = new TextBlock { Text = text, Margin = new Thickness(0, top, 0, 2), TextWrapping = TextWrapping.Wrap };
            labels.Add(tb);
            dependent.Children.Add(tb);
            return tb;
        }
        var chkBat = new CheckBox
        {
            Content = "查明确重复时在解压文件夹生成「重复.bat」（双击跳转到重复文件夹；单文件结果跳过）",
            IsChecked = Controller.Settings.DupJumpBatEnabled,
            Margin = new Thickness(0, 8, 0, 0),
        };
        chkBat.Checked += (_, _) => { Controller.Settings.Data["dup_jump_bat_enable"] = true; Controller.Settings.Save(); };
        chkBat.Unchecked += (_, _) => { Controller.Settings.Data["dup_jump_bat_enable"] = false; Controller.Settings.Save(); };
        dependent.Children.Add(chkBat);
        var recordInfo = MutedHint("当前：" + Controller.HashRecordSummary());
        dependent.Children.Add(recordInfo);
        AddLabel("记录目录（留空 = 程序目录）：", 8);
        var dirLine = new DockPanel();
        var btnOpenDir = new Button { Content = "打开", Padding = new Thickness(8, 1, 8, 1) };
        DockPanel.SetDock(btnOpenDir, Dock.Right);
        var btnBrowseDir = new Button { Content = "浏览…", Margin = new Thickness(4, 0, 4, 0), Padding = new Thickness(8, 1, 8, 1) };
        DockPanel.SetDock(btnBrowseDir, Dock.Right);
        var dirBox = new TextBox
        {
            Text = Controller.Settings.Data.TryGetValue("hash_record_dir", out var hrd) ? hrd?.ToString() ?? "" : "",
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        void ApplyRecordDir()
        {
            Controller.Settings.Data["hash_record_dir"] = dirBox.Text.Trim();
            Controller.Settings.Save();
            Controller.ReloadHashRecords();
            recordInfo.Text = "当前：" + Controller.HashRecordSummary();
        }
        dirBox.LostFocus += (_, _) => ApplyRecordDir();
        btnBrowseDir.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "选择解压哈希记录目录" };
            if (dlg.ShowDialog(this) == true)
            {
                dirBox.Text = dlg.FolderName;
                ApplyRecordDir();
            }
        };
        btnOpenDir.Click += (_, _) =>
        {
            try
            {
                var dir = Controller.HashRecords.Dir;
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show($"无法打开记录目录：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        };
        dirLine.Children.Add(btnOpenDir);
        dirLine.Children.Add(btnBrowseDir);
        dirLine.Children.Add(dirBox);
        dependent.Children.Add(dirLine);
        AddLabel("解压完成提醒阈值（文件夹名匹配且内部文件名命中 ≥）：", 10);
        var thrLine = new DockPanel();
        var cmbThr = new ComboBox { Width = 70 };
        int curThr = Controller.Settings.DupNameThreshold;
        foreach (var p in new[] { 50, 60, 70, 75, 80, 85, 90, 95 }) cmbThr.Items.Add(p + "%");
        if (!cmbThr.Items.Contains(curThr + "%")) cmbThr.Items.Add(curThr + "%");
        cmbThr.SelectedItem = curThr + "%";
        cmbThr.SelectionChanged += (_, _) =>
        {
            if (cmbThr.SelectedItem is string s && int.TryParse(s.TrimEnd('%'), out var val))
            {
                Controller.Settings.Data["dup_name_threshold"] = val;
                Controller.Settings.Save();
            }
        };
        thrLine.Children.Add(cmbThr);
        dependent.Children.Add(thrLine);
        AddLabel("排查文件夹（内置查重页扫描其中「缓存里没有的新文件」，仅按文件名配对）：", 10);
        var folderList = new ListBox { Height = 90 };
        void RefreshFolders()
        {
            folderList.Items.Clear();
            foreach (var f in Controller.Settings.DupCheckFolders) folderList.Items.Add(f);
        }
        RefreshFolders();
        dependent.Children.Add(folderList);
        var folderBtns = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var btnAddFolder = new Button { Content = "添加文件夹…", Padding = new Thickness(8, 1, 8, 1) };
        btnAddFolder.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "选择要排查/做名字配对的文件夹" };
            if (dlg.ShowDialog(this) == true)
            {
                var list = Controller.Settings.DupCheckFolders;
                if (!list.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(dlg.FolderName);
                    Controller.Settings.SetDupCheckFolders(list);
                    RefreshFolders();
                }
            }
        };
        var btnDelFolder = new Button { Content = "移除选中", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 1, 8, 1) };
        btnDelFolder.Click += (_, _) =>
        {
            var selected = folderList.SelectedItems.Cast<string>().ToList();
            if (selected.Count == 0) return;
            var list = Controller.Settings.DupCheckFolders;
            list.RemoveAll(x => selected.Any(s => string.Equals(s, x, StringComparison.OrdinalIgnoreCase)));
            Controller.Settings.SetDupCheckFolders(list);
            RefreshFolders();
        };
        folderBtns.Children.Add(btnAddFolder);
        folderBtns.Children.Add(btnDelFolder);
        dependent.Children.Add(folderBtns);
        void ApplyDependentState()
        {
            bool on = chkEnable.IsChecked == true;
            dependent.IsEnabled = on;
            foreach (var tb in labels) tb.Foreground = on ? enabledBrush : disabledBrush;
            recordInfo.Foreground = on ? (Brush)FindResource("MutedBrush") : disabledBrush;
            folderList.Foreground = on ? Brushes.Black : disabledBrush;
        }
        void ApplyMaster(bool on)
        {
            Controller.Settings.Data["hash_record_enable"] = on;
            Controller.Settings.Save();
            ApplyDependentState();
            RefreshDupFeatureUi();
            SyncPendingRowDupCheck(Controller.Settings.QueueDupCheckEnabled);
            if (on) RecheckCompletedRowsForDup();
            if (!on && _pluginWindow != null && _currentPluginPage == BuiltinDupPluginName)
                ClosePluginWindow();
            RefreshQueuePluginChoices();
            Log($"查重记录：已{(on ? "开启" : "关闭")}");
        }
        chkEnable.Checked += (_, _) => ApplyMaster(true);
        chkEnable.Unchecked += (_, _) => ApplyMaster(false);
        ApplyDependentState();
        panel.Children.Add(MutedHint(
            "记录以两张独立表保存：blake3_records.json 与 sha256_records.json（字段 path / modified_date / size / hash），按路径一一对应；" +
            "只有 Blake3 与 SHA256 两表都一致才算「确认重复」，CRC32 不参与判重。旧版 unzip_records.json/.bin 首次启动自动迁移。\n" +
            "Krokiet 缓存读取 %LOCALAPPDATA%\\Qarmin\\Czkawka\\cache 下的 cache_duplicates_Blake3_120.bin（优先）/ .json（回退），不读 prehash 缓存；其命中只列「疑似重复」。\n" +
            "Everything 直连：本机 Everything 在后台运行即可（官方 SDK 内置，无需 es.exe），扫描一遍校准在线状态；没有 Everything 时只按记录值配对。\n" +
            "内置「查重」插件页不可删除、设置-插件不显示；仅本页开启记录时出现在主窗口插件下拉，主界面「查重」按钮与队列「查重」列也只在本页开启时显示。"));
        return new TabItem { Header = "保存", Content = panel };
    }
    private TabItem BuildCaesiumTab()
    {
        var settings = Controller.Settings;
        object? Raw(string key) => settings.Data.TryGetValue(key, out var v) ? v : null;
        bool GetBool(string key, bool def) => Raw(key) is bool b ? b : def;
        int GetInt(string key, int def, int min, int max)
        {
            var raw = Raw(key);
            int val = def;
            if (raw is int i) val = i;
            else if (raw is long l) val = l > int.MaxValue ? int.MaxValue : l < int.MinValue ? int.MinValue : (int)l;
            else if (raw != null && int.TryParse(raw.ToString(), out var parsed)) val = parsed;
            return Math.Clamp(val, min, max);
        }
        string GetStr(string key, string def)
        {
            var raw = Raw(key);
            var text = raw?.ToString();
            return string.IsNullOrEmpty(text) ? def : text!;
        }
        void SaveKey(string key, object? val)
        {
            settings.Data[key] = val;
            settings.Save();
        }
        var root = new StackPanel { Margin = new Thickness(8) };
        root.Children.Add(new TextBlock
        {
            Text = "实验功能（未完善）：本页功能可能不稳定或有数据风险，请谨慎使用",
            Foreground = Brushes.OrangeRed,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap,
        });
        var chkMaster = new CheckBox
        {
            Content = "开启图片压缩（解压时压缩图片并随解压产物写入最终输出文件夹；imgzip 伪装前也先压缩封面；自动跳过非图片与伪装图片）",
            IsChecked = settings.CaesiumEnable,
            FontWeight = FontWeights.SemiBold,
        };
        root.Children.Add(chkMaster);
        var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
        root.Children.Add(statusText);
        var body = new StackPanel();
        root.Children.Add(body);
        var tabs = new TabControl
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xd0, 0xd7, 0xde)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 8),
        };
        body.Children.Add(tabs);
        GroupBox Group(string header) => new()
        {
            Header = header,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(8, 2, 8, 6),
        };
        void AddSliderRow(StackPanel parent, string label, string key, int def, int min, int max, out Slider slider, out TextBox box)
        {
            var line = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            var lbl = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            var current = GetInt(key, def, min, max);
            var sl = new Slider
            {
                Minimum = min,
                Maximum = max,
                Value = current,
                IsSnapToTickEnabled = true,
                TickFrequency = 1,
                SmallChange = 1,
                LargeChange = Math.Max(1, (max - min) / 10.0),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            var tb = new TextBox
            {
                Text = current.ToString(),
                Width = 44,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            bool syncing = false;
            sl.ValueChanged += (_, _) =>
            {
                if (syncing) return;
                syncing = true;
                int v = Math.Clamp((int)Math.Round(sl.Value), min, max);
                tb.Text = v.ToString();
                SaveKey(key, v);
                syncing = false;
            };
            tb.TextChanged += (_, _) =>
            {
                if (syncing) return;
                if (!int.TryParse(tb.Text.Trim(), out var v)) return;
                v = Math.Clamp(v, min, max);
                if (Math.Abs(sl.Value - v) > 0.01)
                {
                    syncing = true;
                    sl.Value = v;
                    syncing = false;
                }
                SaveKey(key, v);
            };
            tb.LostFocus += (_, _) =>
            {
                int v = GetInt(key, def, min, max);
                syncing = true;
                tb.Text = v.ToString();
                sl.Value = v;
                syncing = false;
            };
            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(sl, 1);
            Grid.SetColumn(tb, 2);
            line.Children.Add(lbl);
            line.Children.Add(sl);
            line.Children.Add(tb);
            parent.Children.Add(line);
            slider = sl;
            box = tb;
        }
        ComboBox AddCombo(StackPanel parent, string label, string key, string def, (string Text, string Value)[] items)
        {
            var line = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var lbl = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            var cmb = new ComboBox();
            int sel = 0;
            var cur = GetStr(key, def);
            for (int i = 0; i < items.Length; i++)
            {
                cmb.Items.Add(items[i].Text);
                if (string.Equals(items[i].Value, cur, StringComparison.OrdinalIgnoreCase)) sel = i;
            }
            cmb.SelectedIndex = sel;
            cmb.SelectionChanged += (_, _) =>
            {
                if (cmb.SelectedIndex >= 0 && cmb.SelectedIndex < items.Length)
                    SaveKey(key, items[cmb.SelectedIndex].Value);
            };
            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(cmb, 1);
            line.Children.Add(lbl);
            line.Children.Add(cmb);
            parent.Children.Add(line);
            return cmb;
        }
        CheckBox AddCheck(StackPanel parent, string text, string key, bool def, double top = 4)
        {
            var cb = new CheckBox
            {
                Content = text,
                IsChecked = GetBool(key, def),
                Margin = new Thickness(0, top, 0, 0),
            };
            cb.Checked += (_, _) => SaveKey(key, true);
            cb.Unchecked += (_, _) => SaveKey(key, false);
            parent.Children.Add(cb);
            return cb;
        }
        var optPanel = new StackPanel();
        tabs.Items.Add(new TabItem { Header = "压缩选项", Content = optPanel });
        var modeBox = Group("模式");
        var modePanel = new StackPanel();
        var cmbMode = new ComboBox { Margin = new Thickness(0, 0, 0, 2) };
        cmbMode.Items.Add("图片质量");
        cmbMode.SelectedIndex = 0;
        cmbMode.ToolTip = "按图片质量压缩；勾选下方「无损压缩」可切换为无损压缩";
        modePanel.Children.Add(cmbMode);
        modeBox.Content = modePanel;
        optPanel.Children.Add(modeBox);
        var jpegBox = Group("JPEG");
        var jpegPanel = new StackPanel();
        AddSliderRow(jpegPanel, "图片质量", "caesium_jpeg_quality", 50, 0, 100, out _, out _);
        AddCombo(jpegPanel, "色度二次采样", "caesium_jpeg_chroma", "auto", new[]
        {
            ("自动", "auto"), ("4:4:4", "4:4:4"), ("4:2:2", "4:2:2"), ("4:2:0", "4:2:0"), ("4:1:1", "4:1:1"),
        });
        AddCheck(jpegPanel, "渐进式（取消勾选 = 基线 JPEG / --jpeg-baseline）", "caesium_jpeg_progressive", true, 2);
        jpegBox.Content = jpegPanel;
        optPanel.Children.Add(jpegBox);
        var pngBox = Group("PNG");
        var pngPanel = new StackPanel();
        AddSliderRow(pngPanel, "图片质量", "caesium_png_quality", 50, 0, 100, out var pngQualitySlider, out var pngQualityBox);
        AddSliderRow(pngPanel, "优化级别", "caesium_png_opt_level", 6, 0, 6, out var pngOptSlider, out var pngOptBox);
        var pngOptHint = new TextBlock
        {
            Text = "优化级别 0–6：越高压缩越好、越慢；无损压缩时灰显不生效。",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 2),
        };
        pngPanel.Children.Add(pngOptHint);
        pngBox.Content = pngPanel;
        optPanel.Children.Add(pngBox);
        var webpBox = Group("WebP");
        var webpPanel = new StackPanel();
        AddSliderRow(webpPanel, "图片质量", "caesium_webp_quality", 50, 0, 100, out _, out _);
        webpBox.Content = webpPanel;
        optPanel.Children.Add(webpBox);
        var tiffBox = Group("TIFF（仅界面保留，实际跳过 TIFF）");
        var tiffPanel = new StackPanel();
        AddCombo(tiffPanel, "方法", "caesium_tiff_method", "Deflate", new[]
        {
            ("Deflate", "Deflate"), ("LZW", "LZW"), ("PackBits", "PackBits"), ("无", "None"),
        });
        AddSliderRow(tiffPanel, "默认级别", "caesium_tiff_level", 2, 0, 2, out _, out _);
        tiffPanel.Children.Add(new TextBlock
        {
            Text = "0 = 最快，1 = 平衡，2 = 最佳。CaesiumCLT 不支持 TIFF/ BMP，压缩时自动跳过这类文件。",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
        });
        tiffBox.Content = tiffPanel;
        optPanel.Children.Add(tiffBox);
        var chkLossless = AddCheck(optPanel, "无损压缩（勾选后按无损模式压缩，PNG 图片质量与优化级别灰显）", "caesium_lossless", false, 2);
        AddCheck(optPanel, "保留元数据（-e --keep-orientation；默认去掉 EXIF 以减小体积）", "caesium_keep_metadata", false);
        void ApplyLossless()
        {
            bool lossless = chkLossless.IsChecked == true;
            pngQualitySlider.IsEnabled = !lossless;
            pngQualityBox.IsEnabled = !lossless;
            pngOptSlider.IsEnabled = !lossless;
            pngOptBox.IsEnabled = !lossless;
            pngOptHint.Opacity = lossless ? 0.5 : 1.0;
        }
        chkLossless.Checked += (_, _) => ApplyLossless();
        chkLossless.Unchecked += (_, _) => ApplyLossless();
        ApplyLossless();
        var sizePanel = new StackPanel();
        tabs.Items.Add(new TabItem { Header = "图片尺寸", Content = sizePanel });
        var resizeMode = GetStr("caesium_resize_mode", "keep");
        var resizeItems = new (string Text, string Value)[]
        {
            ("保持原始尺寸", "keep"), ("按宽度", "width"), ("按高度", "height"), ("按长边", "long"), ("按短边", "short"),
        };
        sizePanel.Children.Add(new TextBlock { Text = "调整方式", Margin = new Thickness(0, 0, 0, 2) });
        var cmbResize = new ComboBox();
        int resizeSel = 0;
        for (int i = 0; i < resizeItems.Length; i++)
        {
            cmbResize.Items.Add(resizeItems[i].Text);
            if (string.Equals(resizeItems[i].Value, resizeMode, StringComparison.OrdinalIgnoreCase)) resizeSel = i;
        }
        cmbResize.SelectedIndex = resizeSel;
        sizePanel.Children.Add(cmbResize);
        var sizeLine = new Grid { Margin = new Thickness(0, 8, 0, 2), IsEnabled = resizeItems[resizeSel].Value != "keep" };
        sizeLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        sizeLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var sizeLbl = new TextBlock { Text = "目标尺寸（像素）", VerticalAlignment = VerticalAlignment.Center };
        var txtResize = new TextBox
        {
            Text = GetInt("caesium_resize_value", 1920, 16, 30000).ToString(),
            Width = 90,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        void ApplyResizeValue()
        {
            if (!int.TryParse(txtResize.Text.Trim(), out var v)) v = 1920;
            v = Math.Clamp(v, 16, 30000);
            txtResize.Text = v.ToString();
            SaveKey("caesium_resize_value", v);
        }
        txtResize.LostFocus += (_, _) => ApplyResizeValue();
        txtResize.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyResizeValue();
                e.Handled = true;
            }
        };
        Grid.SetColumn(sizeLbl, 0);
        Grid.SetColumn(txtResize, 1);
        sizeLine.Children.Add(sizeLbl);
        sizeLine.Children.Add(txtResize);
        sizePanel.Children.Add(sizeLine);
        cmbResize.SelectionChanged += (_, _) =>
        {
            if (cmbResize.SelectedIndex < 0) return;
            var val = resizeItems[cmbResize.SelectedIndex].Value;
            SaveKey("caesium_resize_mode", val);
            sizeLine.IsEnabled = val != "keep";
        };
        sizePanel.Children.Add(new TextBlock
        {
            Text = "按宽度 / 高度 / 长边 / 短边缩放时统一附加 --no-upscale，避免把小图放大。",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });
        var outPanel = new StackPanel();
        tabs.Items.Add(new TabItem { Header = "输出", Content = outPanel });
        outPanel.Children.Add(new TextBlock
        {
            Text = "输出文件夹（仅手动压缩用；自动解压时按解压的输出位置：指定了输出文件夹 → 压缩结果写入「指定文件夹\\包名\\」，否则随解压产物写回原文件夹）",
            Margin = new Thickness(0, 0, 0, 2),
            TextWrapping = TextWrapping.Wrap,
        });
        var outDirLine = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        outDirLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outDirLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var txtOutDir = new TextBox
        {
            Text = Raw("caesium_out_dir")?.ToString() ?? "",
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        txtOutDir.LostFocus += (_, _) => SaveKey("caesium_out_dir", txtOutDir.Text.Trim());
        var btnOutDir = new Button { Content = "选择…", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 1, 10, 1) };
        btnOutDir.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "选择图片压缩输出文件夹" };
            if (dlg.ShowDialog(this) == true)
            {
                txtOutDir.Text = dlg.FolderName;
                SaveKey("caesium_out_dir", txtOutDir.Text.Trim());
            }
        };
        Grid.SetColumn(txtOutDir, 0);
        Grid.SetColumn(btnOutDir, 1);
        outDirLine.Children.Add(txtOutDir);
        outDirLine.Children.Add(btnOutDir);
        outPanel.Children.Add(outDirLine);
        var chkSameFolder = AddCheck(outPanel, "输出到原文件夹（勾选后输出写在每个图片所在目录）", "caesium_same_folder", true, 2);
        AddCheck(outPanel, "保留目录结构（手动压缩且未输出到原文件夹时，按原相对目录结构写出）", "caesium_keep_structure", true);
        AddCheck(outPanel, "如果输出文件大于源文件就跳过（--min-savings 10%，防止越压越大）", "caesium_skip_bigger", true);
        var moveRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        var moveItems = new[] { ("永久删除", "delete"), ("移到回收站", "recycle") };
        var curMove = GetStr("caesium_move_original", "delete");
        var cmbMove = new ComboBox { Width = 110, Margin = new Thickness(8, 0, 0, 0) };
        cmbMove.Items.Add(moveItems[0].Item1);
        cmbMove.Items.Add(moveItems[1].Item1);
        cmbMove.SelectedIndex = curMove == "recycle" ? 1 : 0;
        var chkMove = new CheckBox
        {
            Content = "移动原始文件（仅手动压缩、输出另存到其它路径时）",
            IsChecked = curMove.Length > 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        void PersistMove()
        {
            cmbMove.IsEnabled = chkMove.IsChecked == true;
            SaveKey("caesium_move_original", chkMove.IsChecked == true ? moveItems[cmbMove.SelectedIndex < 0 ? 0 : cmbMove.SelectedIndex].Item2 : "");
        }
        chkMove.Checked += (_, _) => PersistMove();
        chkMove.Unchecked += (_, _) => PersistMove();
        cmbMove.SelectionChanged += (_, _) => { if (cmbMove.IsEnabled) PersistMove(); };
        cmbMove.IsEnabled = chkMove.IsChecked == true;
        moveRow.Children.Add(chkMove);
        moveRow.Children.Add(cmbMove);
        outPanel.Children.Add(moveRow);
        outPanel.Children.Add(new TextBlock { Text = "保留文件时间：", Margin = new Thickness(0, 8, 0, 0) });
        var timeRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        CheckBox TimeCheck(string text, string key, bool def)
        {
            var cb = new CheckBox { Content = text, IsChecked = GetBool(key, def), Margin = new Thickness(0, 0, 14, 2) };
            cb.Checked += (_, _) => SaveKey(key, true);
            cb.Unchecked += (_, _) => SaveKey(key, false);
            timeRow.Children.Add(cb);
            return cb;
        }
        TimeCheck("创建时间", "caesium_keep_time_created", true);
        TimeCheck("修改时间", "caesium_keep_time_modified", true);
        TimeCheck("访问时间", "caesium_keep_time_accessed", true);
        outPanel.Children.Add(timeRow);
        AddCombo(outPanel, "格式", "caesium_format", "original", new[]
        {
            ("和输入保持一致", "original"), ("JPEG", "jpeg"), ("PNG", "png"), ("WebP", "webp"),
        });
        var suffixPanel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        suffixPanel.Children.Add(new TextBlock { Text = "后缀（加在文件名主干后、扩展名前）", Margin = new Thickness(0, 0, 0, 2) });
        var txtSuffix = new TextBox
        {
            Text = Raw("caesium_suffix")?.ToString() ?? "",
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        txtSuffix.LostFocus += (_, _) => SaveKey("caesium_suffix", txtSuffix.Text.Trim());
        suffixPanel.Children.Add(txtSuffix);
        outPanel.Children.Add(suffixPanel);
        outPanel.Children.Add(new TextBlock
        {
            Text = "说明：解压自动压缩先在临时解压目录内原位压缩，再随解压产物落点（不改变解压目录结构）；" +
                   "指定输出文件夹时，压缩好的图片最终写入该指定文件夹下的目标文件夹（如 D:\\B\\123\\）。" +
                   "只处理内容确实是 JPG/PNG/WebP/GIF 的图片：扩展名像图片但内容不是图片的文件、以及图片头后追加了 ZIP 的简单伪装图片" +
                   "（如 imgzip 封面伪装文件）会被自动识别并排除，原样保留；只有输出确实变小才替换原图，解压流程失败时自动保留原图。" +
                   "输出文件夹 / 保留目录结构 / 移动原始文件仅用于下方「手动压缩所选图片…」。",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });
        void ApplySameFolder()
        {
            bool same = chkSameFolder.IsChecked == true;
            txtOutDir.IsEnabled = !same;
            btnOutDir.IsEnabled = !same;
        }
        chkSameFolder.Checked += (_, _) => ApplySameFolder();
        chkSameFolder.Unchecked += (_, _) => ApplySameFolder();
        ApplySameFolder();
        var manualRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        var btnManual = new Button { Content = "手动压缩所选图片…", Padding = new Thickness(10, 2, 10, 2) };
        btnManual.Click += OnCaesiumManualCompress;
        manualRow.Children.Add(btnManual);
        var btnOpenDir = new Button { Content = "打开引擎目录", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2) };
        btnOpenDir.Click += (_, _) => OnCaesiumOpenEngineDir();
        manualRow.Children.Add(btnOpenDir);
        var btnCheck = new Button { Content = "重新检测引擎", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2) };
        btnCheck.Click += (_, _) => RefreshCaesiumStatus(statusText);
        manualRow.Children.Add(btnCheck);
        body.Children.Add(manualRow);
        body.Children.Add(new TextBlock
        {
            Text = "压缩引擎：CaesiumCLT v1.5.0（MIT 开源，caesiumclt.exe 放在程序目录 mod\\caesiumclt\\ 下）。" +
                   "支持 JPG / PNG / WebP / GIF（TIFF、BMP 自动跳过）；找不到引擎时自动跳过压缩，不影响解压。" +
                   "默认关闭，开启后解压出的图片会先压缩再写入最终目录，imgzip 伪装前也会先压缩封面图。",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
        });
        void ApplyMaster()
        {
            bool on = chkMaster.IsChecked == true;
            body.IsEnabled = on;
            body.Opacity = on ? 1.0 : 0.55;
        }
        chkMaster.Checked += (_, _) =>
        {
            SaveKey("caesium_enable", true);
            ApplyMaster();
            Log("图片压缩：已开启");
        };
        chkMaster.Unchecked += (_, _) =>
        {
            SaveKey("caesium_enable", false);
            ApplyMaster();
            Log("图片压缩：已关闭");
        };
        ApplyMaster();
        RefreshCaesiumStatus(statusText);
        return new TabItem { Header = "压缩图片", Content = root };
    }
    private void RefreshCaesiumStatus(TextBlock statusText)
    {
        var exe = CaesiumCompressor.LocateExe(Controller.Settings);
        if (exe != null)
        {
            statusText.Text = $"压缩引擎：已找到 caesiumclt.exe（{exe}）";
            statusText.Foreground = new SolidColorBrush(Color.FromRgb(0x1a, 0x7f, 0x37));
        }
        else
        {
            statusText.Text = "压缩引擎：未找到 caesiumclt.exe —— 请把 caesiumclt.exe 放到程序目录的 mod\\caesiumclt\\ 下（未找到时自动跳过压缩，不影响解压）。";
            statusText.Foreground = new SolidColorBrush(Color.FromRgb(0xa0, 0x50, 0x00));
        }
    }
    private void OnCaesiumOpenEngineDir()
    {
        try
        {
            var exe = CaesiumCompressor.LocateExe(Controller.Settings);
            var dir = exe != null
                ? System.IO.Path.GetDirectoryName(exe)!
                : System.IO.Path.Combine(AppPaths.AppRoot(), "mod", "caesiumclt");
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开引擎目录：{ex.Message}", "压缩图片", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    private async void OnCaesiumManualCompress(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Title = "选择要压缩的图片（JPG / PNG / WebP / GIF）",
            Filter = "图片文件|*.jpg;*.jpeg;*.png;*.webp;*.gif|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        var files = dlg.FileNames.ToList();
        if (files.Count == 0) return;
        if (CaesiumCompressor.LocateExe(Controller.Settings) == null)
        {
            MessageBox.Show(this, "未找到 caesiumclt.exe，请把它放到程序目录的 mod\\caesiumclt\\ 下后重试。", "压缩图片", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (sender is Button btn) btn.IsEnabled = false;
        var logs = new List<string>();
        try
        {
            var settings = Controller.Settings;
            var res = await Task.Run(() => CaesiumCompressor.CompressFiles(files, settings, m =>
            {
                lock (logs) logs.Add(m);
            }));
            List<string> snapshot;
            lock (logs) snapshot = logs.ToList();
            foreach (var line in snapshot) Log(line.TrimStart());
            var saved = Math.Max(0, res.BytesBefore - res.BytesAfter);
            var summary = res.Message.Length > 0 ? res.Message : $"完成：压缩 {res.Compressed} 个，跳过 {res.Skipped} 个，失败 {res.Failed} 个";
            Log($"图片压缩（手动）：{summary}");
            MessageBox.Show(this,
                $"手动压缩完成\n\n{summary}\n选择文件 {files.Count} 个，节省 {saved / 1024.0 / 1024.0:0.##} MB",
                "压缩图片", MessageBoxButton.OK, res.Failed > 0 && res.Compressed == 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"手动压缩异常：{ex.Message}", "压缩图片", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (sender is Button b2) b2.IsEnabled = true;
        }
    }
    private void OnSettingsScrollerPreviewWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0) return;
        if (e.OriginalSource is DependencyObject src)
        {
            var inner = FindInnerScrollViewer(src, SettingsScroller);
            if (inner != null && CanScrollVertically(inner, e.Delta)) return;
        }
        if (SettingsScroller.ScrollableHeight <= 0.5) return;
        int lines = SystemParameters.WheelScrollLines;
        if (lines <= 0) lines = 3;
        double target = SettingsScroller.VerticalOffset - Math.Sign(e.Delta) * lines * 36.0;
        target = Math.Max(0, Math.Min(SettingsScroller.ScrollableHeight, target));
        SettingsScroller.ScrollToVerticalOffset(target);
        e.Handled = true;
    }
    private static ScrollViewer? FindInnerScrollViewer(DependencyObject source, DependencyObject stopAt)
    {
        DependencyObject? cur = source;
        while (cur != null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is ScrollViewer sv) return sv;
            cur = cur is Visual || cur is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : (cur is FrameworkContentElement fce ? fce.Parent : null);
        }
        return null;
    }
    private static bool CanScrollVertically(ScrollViewer sv, int wheelDelta)
    {
        if (sv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) return false;
        if (sv.ScrollableHeight <= 0.5) return false;
        return wheelDelta > 0 ? sv.VerticalOffset > 0.5 : sv.VerticalOffset < sv.ScrollableHeight - 0.5;
    }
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
        var usageCb = new CheckBox
        {
            Content = "记录密码成功使用次数并优化候选顺序（规则 → 无密码 → 上次密码 → 常用密码次数多优先，同次数按密码本顺序）",
            IsChecked = Controller.Settings.PasswordUsageEnabled,
            Margin = new Thickness(0, 0, 0, 4),
        };
        usageCb.Checked += (_, _) => { Controller.Settings.Data["password_usage_count"] = true; Controller.Settings.Save(); };
        usageCb.Unchecked += (_, _) => { Controller.Settings.Data["password_usage_count"] = false; Controller.Settings.Save(); };
        DockPanel.SetDock(usageCb, Dock.Top);
        panel.Children.Add(usageCb);
        var lastFirst = new CheckBox
        {
            Content = "优先尝试上一次解压的密码（仅在上面的次数优化关闭时生效；开启优化后上次密码固定排第三）",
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
        var savedText = text.Text;
        void Save()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(Controller.Settings.PasswordFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var clean = TextDedup.CleanText(text.Text);
                if (clean != text.Text) text.Text = clean;
                File.WriteAllText(Controller.Settings.PasswordFile, clean, new System.Text.UTF8Encoding(false));
                savedText = text.Text; // [v3.5.0+] 保存后更新未保存基线
                Log($"密码组已保存（{PasswordRules.LoadPasswordFile(Controller.Settings.PasswordFile).Count} 个密码）");
            }
            catch (Exception ex) { MessageBox.Show($"无法写入密码文件：\n{ex.Message}", "保存失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        btn.Click += (_, _) => Save();
        WireEditorShortcuts(text, Save);
        _dirtyEditors.Add(new SettingsDirtyEditor
        {
            IsDirty = () => text.Text != savedText,
            Save = Save,
            Reload = () =>
            {
                try { text.Text = File.ReadAllText(Controller.Settings.PasswordFile, System.Text.Encoding.UTF8); } catch (Exception) { text.Text = ""; }
                savedText = text.Text;
            },
        });
        return new TabItem { Header = "密码", Content = panel };
    }
    private TabItem BuildFilterTab()
    {
        var panel = new StackPanel { Margin = new Thickness(8), AllowDrop = true, Background = Brushes.Transparent };
        var dropStatus = new TextBlock
        {
            Text = "",
            Foreground = (Brush)FindResource("MutedBrush"),
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        var enable = new CheckBox { Content = "开启过滤删除（默认关闭；命中哈希的文件移到回收站）", IsChecked = Controller.Settings.FilterDelete };
        enable.Checked += (_, _) => { Controller.Settings.Data["filter_delete"] = true; Controller.Settings.Save(); };
        enable.Unchecked += (_, _) => { Controller.Settings.Data["filter_delete"] = false; Controller.Settings.Save(); };
        panel.Children.Add(enable);
        var entryRow = new DockPanel { Margin = new Thickness(0, 6, 0, 4) };
        var entry = new TextBox { Width = 360, VerticalContentAlignment = VerticalAlignment.Center, AllowDrop = true };
        var addBtn = new Button { Content = "按路径添加", Width = 84 };
        var pickBtn = new Button { Content = "选择文件…", Width = 84, Margin = new Thickness(6, 0, 0, 0) };
        entryRow.Children.Add(addBtn);
        entryRow.Children.Add(pickBtn);
        entryRow.Children.Add(entry);
        panel.Children.Add(entryRow);
        var list = new ListBox { Height = 160, AllowDrop = true };
        RefreshHashList(list);
        addBtn.Click += (_, _) =>
        {
            var target = ArchiveSniff.CleanPathText(entry.Text);
            if (target.Length == 0) return;
            int added = RecordHashes(new[] { target });
            if (added > 0) { RefreshHashList(list); entry.Clear(); }
        };
        pickBtn.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Multiselect = true, Title = "选择要记录到过滤的文件" };
            if (dlg.ShowDialog(this) == true)
            {
                var added = RecordHashes(dlg.FileNames);
                RefreshHashList(list);
                dropStatus.Text = added > 0
                    ? $"已记录 {added} 个文件的哈希（已写入 filter_hashes.txt）"
                    : "所选文件未新增记录（可能已在列表中）";
            }
        };
        panel.Children.Add(list);
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var delBtn = new Button { Content = "删除选中", Width = 80 };
        delBtn.Click += (_, _) =>
        {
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
        panel.Children.Add(dropStatus);
        panel.Children.Add(new TextBlock
        {
            Text = "哈希记录独立保存在程序目录的 filter_hashes.txt（一行一条，与 passwords.txt 类似），更新程序或重置 settings.json 都不会丢失。\n可把文件或文件夹直接拖到本页任意位置记录哈希（文件夹记录其中最多 200 个文件）；拖入不会进入解压队列。",
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        void OnFilterDragOver(object sender, DragEventArgs e)
        {
            var ok = e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            if (ok) dropStatus.Text = "松开鼠标即可记录哈希（不会加入解压队列）";
            e.Handled = true;
        }
        void OnFilterDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                e.Handled = true;
                var added = RecordHashes(files);
                RefreshHashList(list);
                dropStatus.Text = added > 0
                    ? $"已记录 {added} 个文件的哈希（已写入 filter_hashes.txt）"
                    : "拖入的文件未新增记录（可能已在列表中，或没有可读取的文件）";
            }
        }
        _filterPageDrop = files =>
        {
            var added = RecordHashes(files);
            RefreshHashList(list);
            dropStatus.Text = added > 0
                ? $"已记录 {added} 个文件的哈希（已写入 filter_hashes.txt）"
                : "拖入的文件未新增记录（可能已在列表中，或没有可读取的文件）";
        };
        _filterPageHint = text => { dropStatus.Text = text; };
        panel.DragOver += OnFilterDragOver;
        panel.Drop += OnFilterDrop;
        panel.DragLeave += (_, _) =>
        {
            if (dropStatus.Text.StartsWith("松开", StringComparison.Ordinal)) dropStatus.Text = "";
        };
        list.DragOver += OnFilterDragOver;
        list.Drop += OnFilterDrop;
        entry.DragOver += OnFilterDragOver;
        entry.Drop += OnFilterDrop;
        return new TabItem { Header = "过滤", Content = panel };
    }
    private void RefreshHashList(ListBox list)
    {
        list.Items.Clear();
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
            Text = "部位:形式:密码；越靠上越优先。例：文件名结尾:~:888888｜# 注释。规则命中的密码成功后会加入密码组并计次。Ctrl+S 保存。",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(top);
        var text = new TextBox { AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        try { text.Text = File.ReadAllText(Controller.Settings.PriorityRulesFile, System.Text.Encoding.UTF8); } catch (Exception) { }
        panel.Children.Add(text);
        var savedText = text.Text;
        void Save()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(Controller.Settings.PriorityRulesFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var clean = TextDedup.CleanText(text.Text);
                if (clean != text.Text) text.Text = clean;
                File.WriteAllText(Controller.Settings.PriorityRulesFile, clean, new System.Text.UTF8Encoding(false));
                savedText = text.Text; // [v3.5.0+] 保存后更新未保存基线
                Log("优先规则已保存");
            }
            catch (Exception ex) { MessageBox.Show($"无法写入规则文件：\n{ex.Message}", "保存失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        btn.Click += (_, _) => Save();
        WireEditorShortcuts(text, Save);
        _dirtyEditors.Add(new SettingsDirtyEditor
        {
            IsDirty = () => text.Text != savedText,
            Save = Save,
            Reload = () =>
            {
                try { text.Text = File.ReadAllText(Controller.Settings.PriorityRulesFile, System.Text.Encoding.UTF8); } catch (Exception) { text.Text = ""; }
                savedText = text.Text;
            },
        });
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
        public object? Page;
        public string? ActiveIid;
        public Button? ToggleBtn;
        public string Password = "";
        public string ApateMode = "复制体一键解除";
        public int ApateRounds = 5;
        public bool ApateRecycle = true;
        public string FlattenMode = "模式一·正常平摊";
        public bool ImgZipDeleteSource = true;
        public TextBlock? OpenStatusText;                 // 下半区状态文字（替代日志）
        public List<ImgZipOpenSession> OpenSessions { get; } = new();
        public string BilMode = "0";            // 0=只音频 1=合成视频 3=音频+视频
        public string BilVideoExt = "m4s";
        public string BilDup = "bracket";
        public bool BilUseExcel;
        public string BilCustomOut = "";        // 空 = 源目录旁（<原名>_bil）
        public volatile string? BilStatusFile;
        public volatile string? BilControlFile;
        public string? BilCurrentIid;           // 当前处理行（供进度刷新说明列）
        public int BilLogSeen;                   // 已消费的增量日志行数（仅计数，不再渲染日志）
        public ProgressBar? BilProgress;
        public TextBlock? BilStatusText;
        public bool PhoneBusy;                       // 手机缓存检测进行中（防重复点击）
        public TextBox? PasswordBox;
        public bool RestoreabRecycleSource;
        public DupCheckService? DupService;
        public TextBlock? DupStatus;
        public ProgressBar? DupProgress;
        public TextBox? DupOutputBox;
        public ListBox? DupResultList;                 // 查重结果：整组路径（逐条可右键/双击/点击跳转）
        public System.Collections.ObjectModel.ObservableCollection<DupResultItem> DupResults { get; } = new();
    }
    private sealed record PluginSnap(
        string Kind, string Password,
        string ApateMode, int ApateRounds, bool ApateRecycle,
        string BilMode, string BilVideoExt, string BilDup, bool BilUseExcel, string BilCustomOut,
        string FlattenMode, bool ImgZipDeleteSource, bool RestoreabRecycleSource);
    private void BuildPluginPanel()
    {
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
        _pluginSideVisible = false;
        PluginPanel.Visibility = Visibility.Collapsed;
        bool enabled = Controller.Settings.Data.TryGetValue("plugin_enable", out var v) && v is true;
        if (!enabled) ClosePluginWindow();
        RefreshQueuePluginChoices();
    }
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
        pluginName = NormalizePluginName(pluginName);
        if (_pluginWindow == null)
        {
            _pluginWindow = new PluginWindow(this);
            _pluginWindow.FilesDropped += files => AddPluginQueue(files);
            _pluginWindow.WindowClosed += () =>
            {
                _pluginWindow = null;
                ResetQueuePluginToNone();
            };
        }
        ActivatePluginPage(pluginName);
        if (_pluginWindow.WindowState == WindowState.Minimized) _pluginWindow.WindowState = WindowState.Normal;
        _pluginWindow.Show();
        _pluginWindow.Activate();
    }
    private void ResetQueuePluginToNone()
    {
        if (CmbQueuePlugin.SelectedIndex == 0 || CmbQueuePlugin.SelectedItem as string == "无") return;
        _refreshingQueuePlugin = true;
        try { CmbQueuePlugin.SelectedIndex = 0; }
        finally { _refreshingQueuePlugin = false; }
    }
    private void ClosePluginWindow()
    {
        StopDupCheckService();
        _pluginWindow?.Close();
        _pluginWindow = null;
    }
    private void StopDupCheckService()
    {
        if (_pluginPages.TryGetValue(BuiltinDupPluginName, out var st))
        {
            if (st.DupService != null)
            {
                try { st.DupService.Stop(); } catch (Exception) { }
            }
            st.Stop = true; // 同时停哈希记录后台任务
        }
    }
    private void ActivatePluginPage(string name)
    {
        if (string.IsNullOrEmpty(name)) name = "默认";
        name = NormalizePluginName(name);
        _currentPluginPage = name;
        if (!_pluginPages.TryGetValue(name, out var state))
        {
            state = BuildPluginPage(name);
            _pluginPages[name] = state;
        }
        _pluginWindow?.SetPage(state.Page);
        _pluginWindow?.SetPageTitle(name == "默认" ? null : PluginDisplayName(name));
        _pluginWindow?.SetAbout(PluginDisplayName(name), BuildPluginAboutText(name, state.Kind));
    }
    private bool _refreshingQueuePlugin;
    private void RefreshQueuePluginChoices()
    {
        bool enabled = Controller.Settings.Data.TryGetValue("plugin_enable", out var v) && v is true;
        bool dupOn = Controller.Settings.HashRecordEnabled;
        CmbQueuePlugin.Visibility = (enabled || dupOn) ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled && !dupOn)
        {
            _refreshingQueuePlugin = true;
            try { CmbQueuePlugin.Items.Clear(); CmbQueuePlugin.SelectedIndex = -1; }
            finally { _refreshingQueuePlugin = false; }
            return;
        }
        _refreshingQueuePlugin = true;
        try
        {
            string? current = CmbQueuePlugin.SelectedItem as string ?? "无";
            CmbQueuePlugin.Items.Clear();
            CmbQueuePlugin.Items.Add("无"); // 默认项：不显示插件页面
            if (dupOn)
                CmbQueuePlugin.Items.Add(BuiltinDupDisplayName);
            if (enabled)
            {
                foreach (var name in PluginScanner.Scan(Controller.Settings)
                             .Select(i => i.Name)
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (dupOn && string.Equals(name, BuiltinDupDisplayName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!CmbQueuePlugin.Items.Contains(name)) CmbQueuePlugin.Items.Add(name);
                }
            }
            int idx = CmbQueuePlugin.Items.IndexOf(current ?? "无");
            CmbQueuePlugin.SelectedIndex = idx >= 0 ? idx : 0; // 默认「无」
        }
        finally { _refreshingQueuePlugin = false; }
    }
    private string NormalizePluginName(string? name)
    {
        if (string.Equals(name, BuiltinDupDisplayName, StringComparison.Ordinal) && Controller.Settings.HashRecordEnabled)
            return BuiltinDupPluginName;
        return name ?? "";
    }
    private static string PluginDisplayName(string internalName) =>
        string.Equals(internalName, BuiltinDupPluginName, StringComparison.Ordinal) ? BuiltinDupDisplayName : internalName;
    private void OnQueuePluginChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingQueuePlugin) return;
        var name = NormalizePluginName(CmbQueuePlugin.SelectedItem as string ?? "无");
        if (name == "无") ClosePluginWindow();
        else OpenPluginWindow(name);
    }
    private void OnPluginPageChanged(object sender, SelectionChangedEventArgs e) { /* 由 CmbQueuePlugin 驱动 */ }
    private void ShowPluginPage(PluginPageState state) => _pluginWindow?.SetPage(state.Page);
    private PluginPageState BuildPluginPage(string name)
    {
        if (string.Equals(name, BuiltinDupPluginName, StringComparison.Ordinal))
        {
            var dupState = new PluginPageState { Kind = "dupcheck", Plugin = name };
            dupState.Page = BuildDupCheckPage(dupState);
            return dupState;
        }
        var infos = PluginScanner.Scan(Controller.Settings);
        var info = infos.FirstOrDefault(i => i.Name == name);
        var ident = info?.Id.ToLowerInvariant() ?? "";
        var kind = ident.Contains("restoreab") ? "restoreab"
            : ident.Contains("apate") ? "apate"
            : ident.Contains("flatten") ? "flatten"
            : ident.Contains("imgzip") ? "imgzip"
            : ident.Contains("bil") ? "bil"
            : "generic";
        var state = new PluginPageState { Kind = kind, Plugin = name };
        var dp = new DockPanel();
        var top = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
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
            top.Children.Add(MutedHint("保存后写入优先规则「文件:restoreab:<密码>」；re 密码优先尝试 此密码 → coop（95%+）→ 空密码；仍失败再兜底尝试优先规则、文件名括号、记住的密码与密码组。"));
            if (Controller.Settings.Data.TryGetValue("restoreab_recycle_source", out var rrsv))
                state.RestoreabRecycleSource = rrsv is true;
            var recRow = NewOptionRow(top, "解除伪装后：");
            var chkRecycle = new CheckBox
            {
                Content = "解除伪装后将文件移入回收站（可还原）",
                IsChecked = state.RestoreabRecycleSource,
            };
            chkRecycle.Checked += (_, _) => { state.RestoreabRecycleSource = true; Controller.Settings.Data["restoreab_recycle_source"] = true; Controller.Settings.Save(); };
            chkRecycle.Unchecked += (_, _) => { state.RestoreabRecycleSource = false; Controller.Settings.Data["restoreab_recycle_source"] = false; Controller.Settings.Save(); };
            recRow.Children.Add(chkRecycle);
            var suffixRow = NewOptionRow(top, "RE 优先后缀（分号分隔）：");
            var suffixBox = new TextBox
            {
                Text = Controller.Settings.Data.TryGetValue("restoreab_priority_suffixes", out var spv) && spv is string sps
                    ? sps
                    : BottomExtractor.RestoreabPrioritySuffixesDefault,
                TextWrapping = TextWrapping.NoWrap,
            };
            suffixRow.Children.Add(suffixBox);
            void SaveSuffixRule()
            {
                var val = suffixBox.Text.Trim();
                Controller.Settings.Data["restoreab_priority_suffixes"] = val;
                Controller.Settings.Save();
                PluginLog(name, "RE 优先后缀已保存：" + (val.Length == 0 ? "（空 = 关闭后缀优先规则）" : val));
            }
            suffixBox.LostFocus += (_, _) => SaveSuffixRule();
            suffixBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) SaveSuffixRule(); };
            top.Children.Add(MutedHint("re 解密的合并文件目前只会是 .pdf（默认只填 .pdf 即可）；其他后缀的伪装文件交给 apate 或强转模式改后缀处理。密码优先试 coop（95%+）与空密码，失败再兜底密码组等候选。留空 = 关闭 .pdf 的 re 优先规则。"));
        }
        else if (kind == "apate")
        {
            if (Controller.Settings.Data.TryGetValue("apate_mode", out var am) && am is string ams && ams.Length > 0)
                state.ApateMode = ams;
            var modeRow = NewOptionRow(top, "解除方式：");
            var cmbMode = new ComboBox();
            cmbMode.Items.Add("复制体一键解除");
            cmbMode.Items.Add("正常解除一次");
            cmbMode.SelectedIndex = state.ApateMode == "正常解除一次" ? 1 : 0;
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
            if (Controller.Settings.Data.TryGetValue("apate_recycle", out var arsv))
                state.ApateRecycle = arsv is true;
            var recycleRow = NewOptionRow(top, "解除成功后处理原文件：");
            var chkRecycle = new CheckBox
            {
                Content = "解除伪装后将文件移入回收站（可还原）",
                IsChecked = state.ApateRecycle,
            };
            chkRecycle.Checked += (_, _) => { state.ApateRecycle = true; Controller.Settings.Data["apate_recycle"] = true; Controller.Settings.Save(); };
            chkRecycle.Unchecked += (_, _) => { state.ApateRecycle = false; Controller.Settings.Data["apate_recycle"] = false; Controller.Settings.Save(); };
            recycleRow.Children.Add(chkRecycle);
            top.Children.Add(MutedHint("还原出压缩包会自动加入主队列解压；产物默认落在源文件旁。"));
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
            if (Controller.Settings.Data.TryGetValue("imgzip_delete_source", out var idsv))
                state.ImgZipDeleteSource = !(idsv is bool b && b == false);
            var delRow = NewOptionRow(top, "压缩成功后删除原文件夹：");
            var chkDel = new CheckBox
            {
                Content = "删除原文件夹 / 压缩包（移入回收站，可还原）",
                IsChecked = state.ImgZipDeleteSource,
            };
            chkDel.Checked += (_, _) => { state.ImgZipDeleteSource = true; Controller.Settings.Data["imgzip_delete_source"] = true; Controller.Settings.Save(); };
            chkDel.Unchecked += (_, _) => { state.ImgZipDeleteSource = false; Controller.Settings.Data["imgzip_delete_source"] = false; Controller.Settings.Save(); };
            delRow.Children.Add(chkDel);
            top.Children.Add(MutedHint("上半队列：拖入含图片/视频的文件夹（不含压缩包、不含子文件夹）或图片压缩包（zip/rar/7z）→ 取首张图片作封面，简单伪装成图片（文件夹打包成 zip；压缩包则封面+原压缩包）。下半区：拖入图片伪装的压缩包以临时打开。"));
            top.Children.Add(MutedHint("封面预压缩：在「⚙ 设置 → 压缩图片」开启总开关后，伪装前会先用 CaesiumCLT 压缩封面图再拼接（更小的伪装文件头）；未开启或缺少引擎时使用原封面。"));
        }
        DockPanel.SetDock(top, Dock.Top);
        dp.Children.Add(top);
        var queueLabel = new TextBlock { Text = kind == "bil" ? "插件队列（拖入 B 站缓存文件夹 / entry.json）：" : kind == "flatten" ? "插件队列（拖入文件夹 / 文件）：" : kind == "imgzip" ? "插件队列（拖入含图片 / 视频的文件夹或压缩包）：" : "插件队列（拖入文件）：" };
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
        if (kind == "imgzip")
        {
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
        state.Page = new ScrollViewer
        {
            Content = dp,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        return state;
    }
    private static string BuildPluginAboutText(string name, string kind)
    {
        switch (kind)
        {
            case "dupcheck":
                return
                    "【内置查重页 · 详细介绍】\n\n" +
                    "一、数据来源\n" +
                    "· Krokiet 全哈希缓存：%LOCALAPPDATA%\\Qarmin\\Czkawka\\cache 下的 cache_duplicates_Blake3_120.bin（优先）/ .json（回退），不读 prehash 缓存。\n" +
                    "· 本软件解压记录双表：blake3_records.json 与 sha256_records.json，两张表按路径一一对应，字段 path / modified_date / size / hash；CRC32 只作辅助，不参与判重。\n\n" +
                    "二、判定规则\n" +
                    "· 确认重复：Blake3 与 SHA256 两表同时命中的同一组文件。\n" +
                    "· 疑似重复：仅 Blake3 单表命中（典型为 Krokiet 缓存来源没有 SHA256），单独列出，不算确认重复。\n" +
                    "· Everything 直连：本机 Everything 在后台运行即可（官方 SDK 已内置，无需 es.exe），扫描一遍校准「在线 / 冷盘 / 失效」状态；没有 Everything 时只按记录值配对、不改在线状态。\n\n" +
                    "三、查重控制\n" +
                    "· 开始：合并 Krokiet 缓存 + 双表记录，并扫描「设置 → 保存」里的排查文件夹（缓存里没有的新文件只按文件名配对）。\n" +
                    "· 暂停 / 继续、终止：随时暂停或结束本轮扫描，已写入双表的记录保留。\n\n" +
                    "四、查重结果\n" +
                    "· 整组全部路径逐条列出（确认重复在前、疑似重复在后）。\n" +
                    "· 单击：在资源管理器定位选中；双击：用系统默认应用打开；右键：复制 / 剪切 / 删除（回收站）/ 属性。\n" +
                    "· 悬停可查看该条的来源与说明。\n\n" +
                    "五、文件队列与输出\n" +
                    "· 拖入文件 / 文件夹（或点「导入」取主队列解压成功的产物）：展开文件并在后台（≤4 线程）计算 Blake3+SHA256 写入双表。\n" +
                    "· 清空：只清空本页队列，不动磁盘文件与双表记录。\n" +
                    "· 输出：先复制队列文件到下方「输出文件夹」，全部复制成功后才把原文件移入回收站，并同步双表路径；任一失败则保留原文件。\n" +
                    "· 输出文件夹：可把文件夹直接拖到下方蓝框、手填或点「选择…」；留空点「输出」会提示先确定输出地址。\n\n" +
                    "六、与主界面的关系\n" +
                    "· 主界面「设置 → 保存」开启「解压成功后记录哈希」后，插件下拉才会出现「查重」，本页不可删除。\n" +
                    "· 主界面日志栏「查重」按钮开启时：解压成功后在后台线程自动用最终解压文件的名字+哈希匹配双表，结果显示在队列「查重」列；打开开关时也会把队列里已解压成功的文件自动补匹配。";
            case "restoreab":
                return
                    "【restoreab 插件页 · 详细介绍】\n\n" +
                    "· 用途：解除 restoreab 伪装（把伪装文件还原成真实压缩包 / 文件）。\n" +
                    "· 密码：页面里填写的密码保存为优先规则「文件:restoreab:<密码>」，执行顺序：此密码 → coop → 空密码 → 优先规则/括号密码 → 记住的密码 → 密码组。\n" +
                    "· 解除伪装后：可勾选「将文件移入回收站」（默认关，可还原）。\n" +
                    "· 队列：拖入文件后点「开始」，过程与结果（成功 / 失败 / 跳过 + 落点或原因）显示在队列「状态 / 说明」列。";
            case "apate":
                return
                    "【apate 插件页 · 详细介绍】\n\n" +
                    "· 用途：解除 apate 伪装（还原出压缩包/文件后自动加入主队列继续解压）。\n" +
                    "· 解除方式：「复制体一键解除」或「正常解除一次」；最多解除轮数可选 1 / 3 / 5 / 10。\n" +
                    "· 解除成功后：可勾选「将原伪装文件移入回收站」（默认开，可还原）。\n" +
                    "· 产物默认落在源文件旁。\n" +
                    $"· 原软件项目地址：{AppInfo.ApateUpstreamUrl}\n" +
                    $"· 本插件项目地址：{AppInfo.ApatePluginUrl}";
            case "bil":
                return
                    "【bil 插件页 · 详细介绍】\n\n" +
                    "· 用途：整理 / 合成 B 站缓存（拖入缓存文件夹或 entry.json）。\n" +
                    "· 输出模式：0=只输出音频(.m4a)，1=只输出合成视频(.mp4)，3=音频+视频（可保留 m4s 或 mp4）。\n" +
                    "· 重复项处理：自动重命名（加括号）/ 覆盖同名 / 跳过并保留 / 跳过并删除（只影响临时副本整理结果，绝不动用户原缓存目录）。\n" +
                    "· 输出位置：默认源目录旁 <缓存目录名>_bil，或自定义目录。\n" +
                    "· 保留视频来源：生成 / 更新主程序 exe 同目录的 视频索引.xlsx，跨次累积。\n" +
                    "· 页面提供进度条与状态文字；另可打开输出目录、手机缓存与完整工具。";
            case "flatten":
                return
                    "【flatten 插件页 · 详细介绍】\n\n" +
                    "· 用途：批量文件夹平摊整理（直接整理原目录，空文件夹与纯重复移入回收站可还原）。\n" +
                    "· 模式一·正常平摊：拖入内含多个子文件夹的文件夹或一堆文件夹，文件保持原名平摊到外层。\n" +
                    "· 模式二·重命名平摊：文件移到外层并改名为所在子文件夹的名字。\n" +
                    "· 模式三·检查恢复：仅恢复已唯一化的标记文件，不动未标记文件。\n" +
                    "· 标记约定：-_x = 同名不同内容；!_-_x_ = 不同名但内容相同。";
            case "imgzip":
                return
                    "【imgzip 插件页 · 详细介绍】\n\n" +
                    "· 上半区队列：拖入含图片 / 视频的文件夹（不含压缩包、不含子文件夹）或图片压缩包（zip/rar/7z）→ 取首张图片作封面，简单伪装成图片：文件夹打包成 zip（封面+zip）；压缩包取包内第一张可用图片作封面（封面+原压缩包，原包内容不变）。\n" +
                    "· 封面预压缩：在「设置 → 压缩图片」开启后，伪装前会先用 CaesiumCLT 压缩封面图（更小的封面 + zip）；未开启或引擎缺失时用原封面。\n" +
                    "· 压缩成功后删除原文件夹 / 原压缩包：默认开，移入回收站可还原。\n" +
                    "· 下半区：拖入「图片伪装的压缩包」→ 同目录临时副本加 .zip 后缀并用系统默认应用打开，窗口关闭后自动清理后缀（也可点「完成 / 清理后缀」手动清理）。";
            default:
                return
                    "【插件面板 · 说明】\n\n" +
                    "· 请先在主窗口队列行右侧的插件下拉中选择具体插件（「无」= 关闭插件窗口）。\n" +
                    "· 插件窗口默认吸附在主窗口右侧，标题栏可切换 吸附 / 拆开、置顶、最小化、最大化、关闭。\n" +
                    "· 插件页面的选项与队列过程 / 结果都会显示在页面里；窗口较矮时可用右侧滚动条上下查看。";
        }
    }
    private object BuildDupCheckPage(PluginPageState state)
    {
        var dp = new DockPanel();
        var upper = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };
        var top = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        var dupBtns = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var btnStart = new Button { Content = "开始", Width = 78 };
        var btnPause = new Button { Content = "暂停", Width = 78, Margin = new Thickness(6, 0, 0, 0), IsEnabled = false };
        var btnStop = new Button { Content = "终止", Width = 78, Margin = new Thickness(6, 0, 0, 0), IsEnabled = false };
        dupBtns.Children.Add(btnStart);
        dupBtns.Children.Add(btnPause);
        dupBtns.Children.Add(btnStop);
        top.Children.Add(dupBtns);
        var status = new TextBlock
        {
            Text = "就绪。点「开始」扫描查重；或直接拖入文件记录双哈希。",
            Foreground = (Brush)FindResource("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4),
        };
        state.DupStatus = status;
        var bar = new ProgressBar { Height = 10, IsIndeterminate = false, Margin = new Thickness(0, 0, 0, 6) };
        state.DupProgress = bar;
        void SetRunningUi(bool running, bool paused = false)
        {
            btnStart.IsEnabled = !running;
            btnPause.IsEnabled = running;
            btnStop.IsEnabled = running;
            btnPause.Content = paused ? "继续" : "暂停";
            bar.IsIndeterminate = running;
        }
        btnStart.Click += (_, _) =>
        {
            if (state.DupService != null && state.DupService.IsRunning) return;
            state.DupResults.Clear();
            var svc = new DupCheckService();
            state.DupService = svc;
            var folders = Controller.Settings.DupCheckFolders;
            status.Text = $"开始扫描…（排查文件夹 {folders.Count} 个；记录：{Controller.HashRecordSummary()}）";
            SetRunningUi(true);
            svc.Progress += text => Dispatcher.BeginInvoke(new Action(() => status.Text = text));
            svc.Finished += result => Dispatcher.BeginInvoke(new Action(() =>
            {
                SetRunningUi(false);
                bar.IsIndeterminate = false;
                bar.Value = bar.Maximum;
                status.Text = result.Summary +
                    " ｜ Krokiet 缓存：" + (result.CacheFile.Length > 0 ? result.CacheFile : "(未找到 cache_duplicates_Blake3_120.bin/.json)") +
                    " ｜ Everything：" + result.EverythingMode;
                state.DupResults.Clear();
                foreach (var g in result.Groups)
                    foreach (var e in g.Entries)
                        state.DupResults.Add(new DupResultItem { GroupKey = g.Key, Path = e.Path, Confirmed = true, IsFolder = Directory.Exists(e.Path), Status = e.DisplayStatus, Note = e.Note });
                foreach (var g in result.SuspiciousGroups)
                    foreach (var e in g.Entries)
                        state.DupResults.Add(new DupResultItem { GroupKey = g.Key, Path = e.Path, Confirmed = false, IsFolder = Directory.Exists(e.Path), Status = e.DisplayStatus, Note = e.Note });
                Log("查重完成：" + result.Summary);
            }));
            svc.Failed += err => Dispatcher.BeginInvoke(new Action(() => { SetRunningUi(false); status.Text = "扫描失败：" + err; }));
            svc.Cancelled += () => Dispatcher.BeginInvoke(new Action(() => { SetRunningUi(false); status.Text = "已终止。"; }));
            svc.Start(new DupCheckService.Options
            {
                DataDir = Controller.Settings.RecordDirectory,
                CacheDir = KrokietCacheReader.DefaultCacheDir(),
                Records = Controller.HashRecords.Snapshot(),
                ScanFolders = folders,
                Threshold = Controller.Settings.DupNameThreshold,
                EsExe = Controller.Settings.EverythingEsPath,
            });
        };
        btnPause.Click += (_, _) =>
        {
            var svc = state.DupService;
            if (svc != null && svc.IsRunning) svc.TogglePause();
            state.Paused = !state.Paused;
            btnPause.Content = state.Paused ? "继续" : "暂停";
        };
        btnStop.Click += (_, _) =>
        {
            var svc = state.DupService;
            if (svc != null && svc.IsRunning) svc.Stop();
            state.Stop = true;   // 终止本轮哈希记录（已写入双表的值保留）
            state.Paused = false;
            btnPause.Content = "暂停";
            status.Text = "已终止本轮；已记录的值保留。";
        };
        top.Children.Add(bar);
        top.Children.Add(status);
        upper.Children.Add(top);
        var resultLabel = new TextBlock { Text = "查重结果（整组路径：单击=定位选中，双击=默认应用打开，右键=复制/剪切/删除/属性）：", Margin = new Thickness(0, 0, 0, 2), TextWrapping = TextWrapping.Wrap };
        upper.Children.Add(resultLabel);
        var resultList = new ListBox { Height = 150, Margin = new Thickness(0, 0, 0, 6) };
        state.DupResultList = resultList;
        resultList.ItemsSource = state.DupResults;
        resultList.DisplayMemberPath = "Path";
        var resultStyle = new Style(typeof(ListBoxItem));
        resultStyle.Setters.Add(new Setter(ListBoxItem.PaddingProperty, new Thickness(4, 1, 4, 1)));
        resultStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding("Note")));
        resultStyle.Setters.Add(new Setter(ToolTipService.InitialShowDelayProperty, 350));
        resultList.ItemContainerStyle = resultStyle;
        var clickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        string? pendingJump = null;
        clickTimer.Tick += (_, _) =>
        {
            clickTimer.Stop();
            if (pendingJump != null) { ShellInterop.SelectInFolder(pendingJump); pendingJump = null; }
        };
        resultList.MouseDoubleClick += (_, e) =>
        {
            clickTimer.Stop();
            pendingJump = null; // 取消单击跳转
            if (resultList.SelectedItem is DupResultItem it)
            {
                if (!ShellInterop.OpenPath(it.Path)) MessageBox.Show("无法打开：" + it.Path, "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            e.Handled = true;
        };
        resultList.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (resultList.SelectedItem is DupResultItem it && e.OriginalSource is DependencyObject d &&
                ItemsControl.ContainerFromElement(resultList, d) is ListBoxItem)
            {
                pendingJump = it.Path;
                clickTimer.Stop();
                clickTimer.Start();
            }
        };
        resultList.ContextMenuOpening += (_, e) =>
        {
            if (resultList.SelectedItem is DupResultItem it)
            {
                e.Handled = false; // 用下方自绘菜单
                BuildDupResultContextMenu(resultList.ContextMenu ??= new ContextMenu(), it);
            }
            else e.Handled = true;
        };
        resultList.ContextMenu = new ContextMenu();
        upper.Children.Add(resultList);
        var queueLabel = new TextBlock { Text = "文件队列（拖入文件/文件夹 → 展开文件并记录 Blake3+SHA256 双哈希；导入 = 主队列解压成功文件）：", Margin = new Thickness(0, 0, 0, 2), TextWrapping = TextWrapping.Wrap };
        upper.Children.Add(queueLabel);
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column, Height = 140 };
        grid.Columns.Add(new DataGridTextColumn { Header = "文件", Binding = new System.Windows.Data.Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "状态", Binding = new System.Windows.Data.Binding("Status"), Width = 64 });
        grid.Columns.Add(new DataGridTextColumn { Header = "哈希 / 说明", Binding = new System.Windows.Data.Binding("Detail"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        var rowStyle = new Style(typeof(DataGridRow));
        rowStyle.Setters.Add(new Setter(DataGridRow.ToolTipProperty, new System.Windows.Data.Binding("Src")));
        rowStyle.Setters.Add(new Setter(ToolTipService.InitialShowDelayProperty, 350));
        grid.RowStyle = rowStyle;
        grid.ItemsSource = state.Rows;
        upper.Children.Add(grid);
        var queueBtns = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var btnImport = new Button { Content = "导入", Width = 66, Padding = new Thickness(6, 2, 6, 2) };
        btnImport.Click += (_, _) => DupImportFromMainQueue(state);
        var btnClear = new Button { Content = "清空", Width = 66, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(6, 2, 6, 2) };
        btnClear.Click += (_, _) => { state.Rows.Clear(); state.RowInfo.Clear(); status.Text = "已清空插件页队列（磁盘文件与双表记录未改动）。"; };
        var btnOutput = new Button { Content = "输出", Width = 66, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(6, 2, 6, 2) };
        btnOutput.Click += (_, _) => DupOutputQueue(state, status);
        queueBtns.Children.Add(btnImport);
        queueBtns.Children.Add(btnClear);
        queueBtns.Children.Add(btnOutput);
        var outPanel = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xf2, 0xf7, 0xff)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x9a, 0xb8, 0xdc)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 2, 0, 0),
            AllowDrop = true,
        };
        var outDock = new DockPanel();
        var btnOpenOut = new Button { Content = "打开", Padding = new Thickness(10, 2, 10, 2) };
        DockPanel.SetDock(btnOpenOut, Dock.Right);
        btnOpenOut.Click += (_, _) =>
        {
            var dir = state.DupOutputBox?.Text.Trim() ?? "";
            if (dir.Length == 0 || !Directory.Exists(dir)) { MessageBox.Show("输出文件夹不存在或为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            ShellInterop.OpenPath(dir);
        };
        var btnPickOut = new Button { Content = "选择…", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2) };
        DockPanel.SetDock(btnPickOut, Dock.Right);
        btnPickOut.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "选择输出文件夹", InitialDirectory = AppPaths.AppRoot() };
            if (dlg.ShowDialog(this) == true && state.DupOutputBox != null) state.DupOutputBox.Text = dlg.FolderName;
        };
        outDock.Children.Add(btnOpenOut);
        outDock.Children.Add(btnPickOut);
        var outBox = new TextBox
        {
            Text = Controller.Settings.Data.TryGetValue("dup_output_dir", out var dod) ? dod?.ToString() ?? "" : "",
            VerticalContentAlignment = VerticalAlignment.Center,
            IsReadOnly = false,
        };
        state.DupOutputBox = outBox;
        outBox.LostFocus += (_, _) =>
        {
            Controller.Settings.Data["dup_output_dir"] = outBox.Text.Trim();
            Controller.Settings.Save();
        };
        outDock.Children.Add(outBox);
        outPanel.Child = outDock;
        outPanel.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        outPanel.Drop += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                var dir = files[0];
                if (Directory.Exists(dir)) outBox.Text = dir; // 只接受文件夹
                e.Handled = true;
            }
        };
        var bottom = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        bottom.Children.Add(queueBtns);
        bottom.Children.Add(outPanel);
        DockPanel.SetDock(bottom, Dock.Bottom);
        dp.Children.Add(bottom);
        var scroll = new ScrollViewer
        {
            Content = upper,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        dp.Children.Add(scroll);
        dp.AllowDrop = true;
        state.Page = dp;
        return dp;
    }
    private void BuildDupResultContextMenu(ContextMenu menu, DupResultItem item)
    {
        menu.Items.Clear();
        var path = item.Path;
        bool exists = File.Exists(path) || Directory.Exists(path);
        var copy = new MenuItem { Header = "复制" };
        copy.Click += (_, _) =>
        {
            var dobj = new DataObject();
            dobj.SetData(DataFormats.FileDrop, new[] { path });
            try { Clipboard.SetDataObject(dobj, true); } catch (Exception ex) { MessageBox.Show("复制到剪贴板失败：" + ex.Message, "失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        var cut = new MenuItem { Header = "剪切" };
        cut.Click += (_, _) =>
        {
            var dobj = new DataObject();
            dobj.SetData(DataFormats.FileDrop, new[] { path });
            dobj.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(2))); // DROPEFFECT_MOVE
            try { Clipboard.SetDataObject(dobj, true); } catch (Exception ex) { MessageBox.Show("剪切到剪贴板失败：" + ex.Message, "失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        var del = new MenuItem { Header = "删除（回收站）" };
        del.Click += (_, _) =>
        {
            if (!exists) { MessageBox.Show("文件已不存在。", "提示", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            var r = MessageBox.Show("确定移入回收站？\n" + path, "删除", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            var err = ShellInterop.RecyclePaths(new[] { path });
            if (err == null)
            {
                item.Status = "已删除（回收站）";
                Log("查重结果：已移入回收站 " + path);
            }
            else MessageBox.Show("删除失败：" + err, "失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        var props = new MenuItem { Header = "属性" };
        props.Click += (_, _) =>
        {
            if (!ShellInterop.ShowProperties(path)) MessageBox.Show("无法打开属性：" + path, "失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        copy.IsEnabled = cut.IsEnabled = exists;
        del.IsEnabled = props.IsEnabled = exists;
        menu.Items.Add(copy);
        menu.Items.Add(cut);
        menu.Items.Add(new Separator());
        menu.Items.Add(del);
        menu.Items.Add(props);
    }
    private void DupImportFromMainQueue(PluginPageState state)
    {
        var paths = _queueRows.Where(r => r.Tag == "ok" && r.Output != null &&
                        (File.Exists(r.Output) || Directory.Exists(r.Output)))
                    .Select(r => r.Output!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.Count == 0)
        {
            MessageBox.Show("主队列当前没有解压成功的产物可导入。", "导入", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DupEnqueuePaths(state, paths);
        if (state.DupStatus != null) state.DupStatus.Text = $"已从主队列导入 {paths.Count} 个成功产物，正在后台记录双哈希…";
    }
    private void DupEnqueuePaths(PluginPageState state, IEnumerable<string> paths)
    {
        var files = new List<string>();
        foreach (var raw in paths)
        {
            var p = ArchiveSniff.CleanPathText(raw);
            if (Directory.Exists(p))
            {
                try { files.AddRange(ArchiveSniff.IterFiles(p, 20000)); } catch (Exception) { }
            }
            else if (File.Exists(p)) files.Add(p);
        }
        files = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) return;
        state.Stop = false;
        state.Paused = false;
        var added = 0;
        foreach (var f in files)
        {
            var iid = $"d{DateTime.UtcNow.Ticks}_{added}";
            var row = new QueueRow { Iid = iid, Name = System.IO.Path.GetFileName(f), Status = "待记录", Src = f, Detail = "" };
            state.Rows.Add(row);
            state.RowInfo[iid] = f;
            added++;
        }
        var snapshot = files.ToList();
        var pathToIid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in state.RowInfo) pathToIid[kv.Value] = kv.Key;
        var store = Controller.HashRecords;
        Task.Run(() =>
        {
            try
            {
                Parallel.ForEach(snapshot, new ParallelOptions { MaxDegreeOfParallelism = 4 }, f =>
                {
                    if (state.Stop) return;
                    while (state.Paused && !state.Stop) Thread.Sleep(100);
                    var h = Hashing.ComputeFile(f);
                    long mdate = 0, size = 0;
                    try { var fi = new FileInfo(f); size = fi.Length; mdate = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds(); } catch (Exception) { }
                    if (h.Blake3.Length > 0 && h.Sha256.Length > 0)
                        store.Upsert(new HashRecord { Path = f, Blake3 = h.Blake3, Sha256 = h.Sha256, Crc32 = h.Crc32, Size = size, ModifiedDate = mdate });
                    var status = h.Blake3.Length > 0 ? "已记录" : "失败";
                    var detail = h.Blake3.Length > 0 ? $"B3:{h.Blake3[..16]}…  S256:{h.Sha256[..16]}…" : "无法读取文件";
                    var iid = pathToIid.TryGetValue(f, out var found) ? found : "";
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        var row = state.Rows.FirstOrDefault(r => string.Equals(r.Iid, iid, StringComparison.Ordinal));
                        if (row != null) { row.Status = status; row.Detail = detail; }
                    }));
                });
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (state.DupStatus != null) state.DupStatus.Text = $"双哈希记录完成：{snapshot.Count} 个文件（已写入双表）。";
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() => { if (state.DupStatus != null) state.DupStatus.Text = "哈希记录失败：" + ex.Message; }));
            }
        });
    }
    private void DupOutputQueue(PluginPageState state, TextBlock status)
    {
        var outDir = state.DupOutputBox?.Text.Trim() ?? "";
        if (outDir.Length == 0)
        {
            MessageBox.Show("请确定输出地址！！！", "输出", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var sources = state.RowInfo.Values.Where(p => File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (sources.Count == 0)
        {
            MessageBox.Show("插件页队列里没有可输出的文件。", "输出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try { Directory.CreateDirectory(outDir); }
        catch (Exception ex) { MessageBox.Show("无法创建输出文件夹：" + ex.Message, "输出失败", MessageBoxButton.OK, MessageBoxImage.Error); return; }
        status.Text = $"正在输出 {sources.Count} 个文件…";
        var moveMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int copied = 0;
        foreach (var src in sources)
        {
            var name = System.IO.Path.GetFileName(src);
            var dst = System.IO.Path.Combine(outDir, name);
            try
            {
                string target = dst;
                int i = 1;
                while (File.Exists(target)) target = System.IO.Path.Combine(outDir, $"{System.IO.Path.GetFileNameWithoutExtension(name)}_{i++}{System.IO.Path.GetExtension(name)}");
                File.Copy(src, target, overwrite: false);
                moveMap[src] = target;
                copied++;
            }
            catch (Exception ex)
            {
                status.Text = $"输出中断：复制 {name} 失败（{ex.Message}）；原文件未删除。";
                MessageBox.Show($"复制 {name} 失败：{ex.Message}\n已保留原文件。", "输出失败", MessageBoxButton.OK, MessageBoxImage.Error);
                return; // 任一失败则整体保留原文件
            }
        }
        var err = ShellInterop.RecyclePaths(moveMap.Keys);
        if (err != null)
        {
            status.Text = $"已复制 {copied} 个文件到输出目录，但删除原文件失败：{err}（请手动清理原文件）。";
            MessageBox.Show("复制成功，但删除原文件失败：" + err, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            Controller.HashRecords.MovePaths(moveMap); // 双表路径同步到新落点
            status.Text = $"输出完成：{copied} 个文件已复制到 {outDir}，原文件已移入回收站，双表路径已更新。";
        }
        ShellInterop.RefreshExplorer(outDir);
        foreach (var kv in moveMap)
        {
            foreach (var row in state.Rows)
            {
                if (string.Equals(row.Src, kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    row.Src = kv.Value;
                    row.Name = System.IO.Path.GetFileName(kv.Value);
                    row.Status = "已输出";
                }
            }
            foreach (var ik in state.RowInfo.ToList())
                if (string.Equals(ik.Value, kv.Key, StringComparison.OrdinalIgnoreCase)) state.RowInfo[ik.Key] = kv.Value;
        }
        Log($"查重页输出：{copied} 个文件 → {outDir}");
    }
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
    private void SaveRestoreabPassword(string name, PluginPageState state)
    {
        var pwd = state.PasswordBox?.Text ?? state.Password;
        var err = Controller.WriteRestoreabPassword(pwd);
        if (err.Length == 0)
            PluginLog(name, $"restoreab 密码已保存（当前值：{PasswordRules.DisplayPassword(pwd)}）");
        else
            PluginLog(name, $"restoreab 密码保存失败：{err}");
    }
    public void ApplyLaunchCommand(LaunchCommand cmd)
    {
        if (cmd == null || cmd.Paths.Count == 0) return;
        QueueExternalCommand(cmd);
    }
    private void ConsumeLaunchQueue()
    {
        try
        {
            var cmds = LaunchCommandQueue.Drain();
            foreach (var cmd in cmds) QueueExternalCommand(cmd);
        }
        catch (Exception) { }
    }
    private void QueueExternalCommand(LaunchCommand cmd)
    {
        if (cmd.Paths.Count == 0) return;
        if (cmd.IsPlugin)
        {
            var key = cmd.Plugin ?? "";
            if (!_pendingExternalPlugins.TryGetValue(key, out var list))
                _pendingExternalPlugins[key] = list = new List<string>();
            foreach (var p in cmd.Paths)
                if (!list.Contains(p, StringComparer.OrdinalIgnoreCase)) list.Add(p);
        }
        else
        {
            foreach (var p in cmd.Paths)
                if (!_pendingExternalMain.Contains(p, StringComparer.OrdinalIgnoreCase)) _pendingExternalMain.Add(p);
        }
        _externalLaunchDebounce?.Stop();
        _externalLaunchDebounce?.Start();
    }
    private void FlushExternalCommands()
    {
        _externalLaunchDebounce?.Stop();
        if (_pendingExternalMain.Count > 0)
        {
            var paths = new List<string>(_pendingExternalMain);
            _pendingExternalMain.Clear();
            Controller.AddPathsAsync(paths);
        }
        if (_pendingExternalPlugins.Count > 0)
        {
            var groups = _pendingExternalPlugins.ToList();
            _pendingExternalPlugins.Clear();
            foreach (var kv in groups) EnqueuePluginPaths(kv.Key, kv.Value);
        }
    }
    private void EnqueuePluginPaths(string pluginKey, List<string> paths)
    {
        if (paths.Count == 0) return;
        var infos = PluginScanner.Scan(Controller.Settings);
        var info = infos.FirstOrDefault(i =>
            string.Equals(i.Id, pluginKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(i.Name, pluginKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(System.IO.Path.GetFileName(i.Path), pluginKey, StringComparison.OrdinalIgnoreCase));
        if (info == null)
        {
            Log($"插件队列：未找到插件 {pluginKey}");
            return;
        }
        var display = info.Name;
        OpenPluginWindow(display);
        if (CmbQueuePlugin.Items.Contains(display))
        {
            _refreshingQueuePlugin = true;
            try { CmbQueuePlugin.SelectedItem = display; }
            finally { _refreshingQueuePlugin = false; }
        }
        AddPluginQueue(paths);
        Log($"插件队列：已从右键菜单添加到「{display}」：{paths.Count} 项");
    }
    private void AddPluginQueue(List<string> paths)
    {
        var name = _currentPluginPage;
        if (!_pluginPages.TryGetValue(name, out var state) || state.Kind == "default")
        {
            Log("插件队列：请先在下拉框选择具体插件，再拖入文件");
            return;
        }
        if (state.Kind == "dupcheck")
        {
            DupEnqueuePaths(state, paths);
            if (state.DupStatus != null) state.DupStatus.Text = $"已拖入 {paths.Count} 项，正在后台展开并记录双哈希…";
            return;
        }
        int added = 0;
        var bounce = new List<string>();
        foreach (var raw in paths)
        {
            var path = ArchiveSniff.CleanPathText(raw);
            if (!File.Exists(path) && !Directory.Exists(path)) { PluginLog(name, $"忽略：路径不存在 -> {path}"); continue; }
            if (state.Kind == "apate" && !(File.Exists(path) && ApateSniff.IsApateFile(path)))
            {
                bounce.Add(path);
                Log($"apate 插件：不是 apate 伪装文件，已转回主队列：{System.IO.Path.GetFileName(path)}");
                continue;
            }
            var iid = $"p{DateTime.UtcNow.Ticks}_{added}";
            var row = new QueueRow { Iid = iid, Name = System.IO.Path.GetFileName(path), Status = "排队中", Src = path };
            state.Rows.Add(row);
            state.RowInfo[iid] = path;
            added++;
        }
        if (bounce.Count > 0) Controller.AddPaths(bounce);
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
        var snapshot = new PluginSnap(state.Kind, state.Password, state.ApateMode, state.ApateRounds, state.ApateRecycle,
            state.BilMode, state.BilVideoExt, state.BilDup, state.BilUseExcel, state.BilCustomOut,
            state.FlattenMode, state.ImgZipDeleteSource, state.RestoreabRecycleSource);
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
                    result = RunRestoreab(name, source, row.Iid, snap.Password, snap.RestoreabRecycleSource);
                }
                else if (snap.Kind == "apate")
                {
                    result = RunApate(name, source, row.Iid, snap.ApateMode, snap.ApateRounds, snap.ApateRecycle);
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
    private PluginResult RunRestoreab(string name, string source, string iid, string password, bool recycleSource)
    {
        var groupList = PasswordRules.LoadPasswordFile(Controller.Settings.PasswordFile);
        var priority = new List<string>();
        if (string.IsNullOrEmpty(password)) password = BottomExtractor.RestoreabDefaultPassword;
        if (!string.IsNullOrEmpty(password)) priority.Add(password);
        if (Controller.Settings.Data.TryGetValue("priority_rules", out var pr) && pr is true)
        {
            var rules = PasswordRules.LoadPriorityRules(Controller.Settings.PriorityRulesFile);
            foreach (var p in PasswordRules.MatchPriorityPasswords(rules, source))
                if (!priority.Contains(p)) priority.Add(p);
        }
        var usageEnabled = Controller.Settings.PasswordUsageEnabled;
        var lastFirst = Controller.Settings.Data.TryGetValue("last_password_first", out var lpf) && lpf is true;
        var candidates = PasswordRules.BuildCandidates(groupList, Controller.Settings.KnownPasswords,
            priority, lastFirst, usageEnabled ? Controller.Settings.GetPasswordUsage() : null);
        var lastPwd = Controller.Settings.KnownPasswords.FirstOrDefault(k => !string.IsNullOrEmpty(k)) ?? "";
        var restoreabOpts = new Dictionary<string, object?> { ["app_dir"] = AppContext.BaseDirectory };
        try
        {
            var bzConfigured = Controller.Settings.Data.TryGetValue("engine_bandizip", out var bzRaw) ? bzRaw?.ToString() ?? "" : "";
            var bzPath = EngineFactory.FindBandizip(bzConfigured);
            if (!string.IsNullOrEmpty(bzPath)) restoreabOpts["bz_path"] = bzPath;
        }
        catch (Exception) { }
        PluginResult? last = null;
        int attempt = 0;
        foreach (var pwd in candidates)
        {
            attempt++;
            var groupIndex = groupList.IndexOf(pwd);
            var label = pwd.Length == 0
                ? "空密码"
                : attempt == 1 && !string.IsNullOrEmpty(password) && pwd == password ? "插件页密码"
                : usageEnabled && pwd == lastPwd ? "上次密码"
                : groupIndex >= 0 ? $"密码组第 {groupIndex + 1} 项"
                : "优先规则密码";
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"尝试 {label}…"));
            var result = Controller.PluginRunner.RunOnCopy(name, source, pwd, restoreabOpts);
            if (result.Ok)
            {
                DeliverRestoreab(name, source, iid, result, pwd, recycleSource);
                return result;
            }
            last = result;
            PluginRunner.CleanupPluginWork(result.Workdir);
        }
        var fail = last ?? new PluginResult { Ok = false, Error = "所有密码均失败" };
        Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", fail.Error));
        return fail;
    }
    private void DeliverRestoreab(string name, string source, string iid, PluginResult result, string pwd, bool recycleSource)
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
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "成功", $"已还原：{System.IO.Path.GetFileName(dest)}"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, dest));
                if (ArchiveSniff.IsProbablyArchive(dest))
                    Controller.UiQueue.Enqueue(new UiMessage.AddPluginArchive(dest));
                if (recycleSource) RecycleApateSource(name, source);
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
                if (recycleSource) RecycleApateSource(name, source);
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
    private void RecycleApateSource(string name, string source)
    {
        try
        {
            if (!File.Exists(source)) return;
            var err = ShellInterop.RecyclePaths(new[] { source });
            if (err != null)
            {
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"原伪装文件移入回收站失败：{err}"));
                return;
            }
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"已将原伪装文件移入回收站：{System.IO.Path.GetFileName(source)}"));
        }
        catch (Exception ex)
        {
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"原伪装文件移入回收站异常：{ex.Message}"));
        }
    }
    private PluginResult RunApate(string name, string source, string iid, string apateMode, int rounds, bool recycleSource)
    {
        bool loop = apateMode == "复制体一键解除";
        int maxRounds = loop ? Math.Clamp(rounds, 1, 10) : 1;
        var current = source;
        var workdirs = new List<string>();
        var sourceDir = System.IO.Path.GetDirectoryName(source)!;
        var revealOptions = new Dictionary<string, object?> { ["allow_non_archive"] = true };
        bool sourceStructural = ApateSniff.IsApateFile(source);
        try
        {
            for (int round = 0; round < maxRounds; round++)
            {
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"第 {round + 1}/{maxRounds} 轮解除…"));
                var result = Controller.PluginRunner.RunOnCopy(name, current, "", revealOptions);
                if (result.Workdir.Length > 0) workdirs.Add(result.Workdir);
                if (!result.Ok)
                {
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除失败：{System.IO.Path.GetFileName(source)} - {result.Error}"));
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", result.Error));
                    return result;
                }
                var restored = result.Output;
                if (restored.Length == 0 || !File.Exists(restored))
                {
                    var missing = new PluginResult { Ok = false, Error = "插件未返回还原结果" };
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除失败：{System.IO.Path.GetFileName(source)} - {missing.Error}"));
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", missing.Error));
                    return missing;
                }
                if (ArchiveSniff.HeaderIsArchive(restored))
                {
                    var ext = FileTypes.KindExt.GetValueOrDefault(ArchiveSniff.SniffKind(restored), System.IO.Path.GetExtension(restored));
                    var stem = FileOps.RestoredArchiveStem(source);
                    var dest = FileOps.UniqueTarget(sourceDir, $"{stem}{ext}");
                    File.Move(restored, dest);
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"已还原为压缩包：{dest}"));
                    Controller.UiQueue.Enqueue(new UiMessage.AddPluginArchive(dest));
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "成功", $"已还原：{System.IO.Path.GetFileName(dest)}（{round + 1} 轮）"));
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, dest));
                    if (recycleSource) RecycleApateSource(name, source);
                    return result;
                }
                if (ApateSniff.IsApateFile(restored))
                {
                    if (round < maxRounds - 1)
                    {
                        var mid = System.IO.Path.Combine(result.Workdir, $"mid_{round + 1}.bin");
                        File.Copy(restored, mid, true);
                        current = mid;
                        continue;
                    }
                    var noMore = new PluginResult { Ok = false, Error = "达到最大轮数仍未解除完伪装" };
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除失败：{System.IO.Path.GetFileName(source)} - {noMore.Error}"));
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", noMore.Error));
                    return noMore;
                }
                if (!sourceStructural)
                {
                    var bad = new PluginResult { Ok = false, Error = "还原结果不是压缩格式，已放弃" };
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除失败：{System.IO.Path.GetFileName(source)} - {bad.Error}"));
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", bad.Error));
                    return bad;
                }
                var plainStem = FileOps.RestoredArchiveStem(source);
                if (System.IO.Path.GetExtension(plainStem).Length == 0)
                    plainStem += ApateSniff.GuessExtension(restored);
                var destPlain = FileOps.UniqueTarget(sourceDir, plainStem);
                File.Move(restored, destPlain);
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"已解除伪装（非压缩包）：{destPlain}"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "成功", $"已解除伪装：{System.IO.Path.GetFileName(destPlain)}（非压缩包）"));
                Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, destPlain));
                if (recycleSource) RecycleApateSource(name, source);
                return result;
            }
            var exhausted = new PluginResult { Ok = false, Error = "解除次数用尽" };
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除失败：{System.IO.Path.GetFileName(source)} - {exhausted.Error}"));
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, "失败", exhausted.Error));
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
        if (state.Kind == "bil") WriteBilControl(state, "stop");
        state.Rows.Clear();
        state.RowInfo.Clear();
        state.Done.Clear();
        SetPluginButton(name, "开始");
        PluginLog(name, "队列已清空");
    }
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
    private void BilInterruptCurrent(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state) || !state.Processing) return;
        if (WriteBilControl(state, "stop"))
            PluginLog(name, "已发送中断信号：正在终止当前的 ffmpeg 任务…");
        else
            PluginLog(name, "控制通道尚未建立（任务刚开始或已结束），请稍候再试");
    }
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
    private PluginResult RunImgzipFolder(string name, PluginPageState state, string source, string iid, bool deleteSource)
    {
        var rep = ImgZipMaker.Make(source, deleteSource, System.IO.Path.Combine(Controller.Settings.Dir, "tmp"), Controller.Settings);
        Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, iid, rep.Status, rep.Detail));
        if (rep.Ok && rep.Output != null)
            Controller.UiQueue.Enqueue(new UiMessage.PluginRowOutput(name, iid, rep.Output));
        return new PluginResult { Ok = rep.Ok, Output = rep.Output ?? "", Error = rep.Detail, Reason = rep.Detail };
    }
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
                if (state.BilCurrentIid != null && text.Length > 0)
                {
                    var row = state.Rows.FirstOrDefault(r => r.Iid == state.BilCurrentIid);
                    if (row != null) row.Detail = text;
                }
            }
            catch (Exception) { /* 状态文件损坏/占用：等下一轮 */ }
        }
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
    public void ToggleBallMode() => SetBallMode(!_ballMode);
    public void RefreshBallFace() => _ballWindow?.RefreshFace();
    private void SetBallMode(bool on)
    {
        if (on == _ballMode) return;
        _ballMode = on;
        if (on)
        {
            try
            {
                _trayIcon.Ensure();
                _ballWindow = new BallWindow(this);
                _ballWindow.Show();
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
            CollapseSettingsPanel(); // [v3.6.7+] 退出悬浮球回到正常队列页
            Show();
            Activate();
            SyncPluginPanel();
        }
        Controller.Settings.Data["ball_mode"] = on;
        Controller.Settings.Save();
        BtnBall.Content = on ? "◉ 悬浮球：开" : "◉ 悬浮球模式";
    }
    public void CollapseSettingsPanel()
    {
        if (!_settingsVisible && SettingsPanel.Visibility != Visibility.Visible) return;
        _settingsVisible = false;
        SettingsPanel.Visibility = Visibility.Collapsed;
        BtnSettings.Content = "⚙ 设置";
    }
    public void ExitBallFromBall()
    {
        _ballMode = false;
        Controller.Settings.Data["ball_mode"] = false;
        Controller.Settings.Save();
        BtnBall.Content = "◉ 悬浮球模式";
        if (_ballWindow != null) { try { _ballWindow.Close(); } catch (Exception) { } _ballWindow = null; }
        CollapseSettingsPanel(); // [v3.6.7+] 固定回到正常队列页面，不自动进入设置页
        Show();
        Activate();
        SyncPluginPanel();
    }
}
