using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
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

    private bool _settingsVisible;
    private bool _ballMode;
    private BallWindow? _ballWindow;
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

    public MainWindow(List<string>? args = null)
    {
        InitializeComponent();
        _args = args ?? new List<string>();

        Controller = new AppController();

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
                        r3.Status = done.Report.StatusText;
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
                    Controller.OnBusy(b.Value);
                    Progress.Visibility = b.Value ? Visibility.Visible : Visibility.Collapsed;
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
                case UiMessage.PluginButton pb:
                    SetPluginButton(pb.Name, pb.Text);
                    break;
                case UiMessage.BilStatusData bsd:
                    break;
                case UiMessage.BilStatus bs:
                    break;
                case UiMessage.DragDone dd:
                    Log($"拖出完成：{dd.Results.Count} 项 → {dd.Dest}");
                    foreach (var err in dd.Errors) Log($"拖放失败：{err}");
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
        BtnTopmost.Content = on ? "📌 置顶：已开启" : "📌 置顶：已关闭";
        BtnTopmost.Background = on ? Brushes.Green : Brushes.LightGray;
        BtnTopmost.Foreground = on ? Brushes.White : Brushes.Black;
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
        Win32.FlashTaskbar(hwnd, 3);
        var steps = new List<string?>();
        for (int i = 0; i < 3; i++) { steps.Add(color); steps.Add(null); }
        int idx = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        timer.Tick += (_, _) =>
        {
            if (idx >= steps.Count) { Win32.SetTitlebarColor(hwnd, null); timer.Stop(); return; }
            Win32.SetTitlebarColor(hwnd, steps[idx]);
            idx++;
        };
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

        var text = new TextBox { AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        try { text.Text = File.ReadAllText(Controller.Settings.PasswordFile, System.Text.Encoding.UTF8); } catch (Exception) { }
        panel.Children.Add(text);

        void Save()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(Controller.Settings.PasswordFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(Controller.Settings.PasswordFile, text.Text, new System.Text.UTF8Encoding(false));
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
            var values = (Controller.Settings.Data["filter_hashes"] as List<object>) ?? new List<object>();
            var kept = new List<object>();
            var victims = list.SelectedItems.Cast<string>().ToList();
            foreach (var item in values)
            {
                string? h = null;
                if (item is JsonElement je && je.TryGetProperty("h", out var hp)) h = hp.GetString();
                else if (item is Dictionary<string, object?> d && d.TryGetValue("h", out var hv)) h = hv?.ToString();
                if (victims.Any(v => v.StartsWith((h ?? "").Substring(0, Math.Min(16, (h ?? "").Length)))) ) continue;
                kept.Add(item);
            }
            Controller.Settings.Data["filter_hashes"] = kept;
            Controller.Settings.Save();
            RefreshHashList(list);
        };
        var clearBtn = new Button { Content = "清空记录", Width = 80, Margin = new Thickness(6, 0, 0, 0) };
        clearBtn.Click += (_, _) =>
        {
            Controller.Settings.Data["filter_hashes"] = new List<object>();
            Controller.Settings.Save();
            RefreshHashList(list);
        };
        btnRow.Children.Add(delBtn);
        btnRow.Children.Add(clearBtn);
        panel.Children.Add(btnRow);
        return new TabItem { Header = "过滤", Content = panel };
    }

    private void RefreshHashList(ListBox list)
    {
        list.Items.Clear();
        var values = (Controller.Settings.Data["filter_hashes"] as List<object>) ?? new List<object>();
        foreach (var item in values)
        {
            string? h = null, n = "";
            if (item is JsonElement je)
            {
                if (je.TryGetProperty("h", out var hp)) h = hp.GetString();
                if (je.TryGetProperty("n", out var np)) n = np.GetString() ?? "";
            }
            else if (item is Dictionary<string, object?> d)
            {
                if (d.TryGetValue("h", out var hv)) h = hv?.ToString();
                if (d.TryGetValue("n", out var nv)) n = nv?.ToString() ?? "";
            }
            list.Items.Add($"{(h ?? "").Substring(0, Math.Min(16, (h ?? "").Length))}…  {(string.IsNullOrEmpty(n) ? "(未命名)" : n)}");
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
                File.WriteAllText(Controller.Settings.PriorityRulesFile, text.Text, new System.Text.UTF8Encoding(false));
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
        var panel = new StackPanel { Margin = new Thickness(8) };
        var enable = new CheckBox { Content = "启用插件", IsChecked = Controller.Settings.Data.TryGetValue("plugin_enable", out var v) && v is true };
        enable.Checked += (_, _) => { SetPluginEnable(true); };
        enable.Unchecked += (_, _) => { SetPluginEnable(false); };
        panel.Children.Add(enable);
        var info = new TextBlock { Text = "插件规则见 docs/插件接口交接文档.md", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 4, 0, 0) };
        panel.Children.Add(info);
        var list = new TextBox { IsReadOnly = true, Height = 160, FontFamily = new FontFamily("Consolas"), FontSize = 11, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(list);
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        var refresh = new Button { Content = "刷新插件列表", Width = 100 };
        refresh.Click += (_, _) => RefreshPluginList(list);
        btnRow.Children.Add(refresh);
        // [v3.0.4+] 打开插件独立窗口（替代原占半页的分屏面板）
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
        public TextBox? Log;
        public Button? ToggleBtn;
        public string Password = "";
        public string ApateMode = "复制体一键解除";
    }

    private void BuildPluginPanel()
    {
        // [v3.0.4+] 默认页数据仍建好（页 UI 由 OpenPluginWindow 塞进独立窗口）
        var defaultLog = new TextBox { IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 11, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = "失败 / 跳过：\n" };
        _pluginPages["默认"] = new PluginPageState { Kind = "default", Plugin = "默认", Log = defaultLog };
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

    // ==================== [v3.0.4+] 插件独立窗口 ====================
    /// <summary>打开（或聚焦）插件独立窗口，并切到指定插件页（默认/空=保持当前）。</summary>
    public void OpenPluginWindow(string? pluginName = null)
    {
        if (_pluginWindow == null)
        {
            _pluginWindow = new PluginWindow(this);
            _pluginWindow.PluginSelected += name => ActivatePluginPage(name);
            _pluginWindow.FilesDropped += files => AddPluginQueue(files);
            _pluginWindow.WindowClosed += () => _pluginWindow = null;
        }
        _pluginWindow.SetChoices(PluginChoices(), pluginName ?? _pluginWindow.SelectedPlugin);
        if (!string.IsNullOrEmpty(pluginName)) ActivatePluginPage(pluginName);
        else ActivatePluginPage(_pluginWindow.SelectedPlugin);
        if (_pluginWindow.WindowState == WindowState.Minimized) _pluginWindow.WindowState = WindowState.Normal;
        _pluginWindow.Show();
        _pluginWindow.Activate();
    }

    private void ClosePluginWindow()
    {
        _pluginWindow?.Close();
        _pluginWindow = null;
    }

    /// <summary>窗口下拉用：默认 + 识别到的插件名。</summary>
    private List<string> PluginChoices()
    {
        var list = new List<string> { "默认" };
        list.AddRange(PluginScanner.Scan(Controller.Settings).Select(i => i.Name));
        return list;
    }

    /// <summary>构建或取出插件页，并把其 UI 塞进独立窗口。</summary>
    private void ActivatePluginPage(string name)
    {
        if (string.IsNullOrEmpty(name)) name = "默认";
        _currentPluginPage = name;
        if (!_pluginPages.TryGetValue(name, out var state))
        {
            state = BuildPluginPage(name);
            _pluginPages[name] = state;
        }
        _pluginWindow?.SetPage(state.Log?.Parent ?? null);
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
        foreach (var info in PluginScanner.Scan(Controller.Settings))
            CmbQueuePlugin.Items.Add(info.Name);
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

    // [v3.0.4+] 旧面板下拉/宿主的驱动已由独立窗口接管，保留空壳避免遗留 XAML 事件绑定编译错误
    private void RefreshPluginChoices() { _pluginWindow?.SetChoices(PluginChoices(), _pluginWindow.SelectedPlugin); }
    private void OnPluginPageChanged(object sender, SelectionChangedEventArgs e) { /* 由 PluginWindow.PluginSelected 事件接管 */ }
    private void ShowPluginPage(PluginPageState state) => _pluginWindow?.SetPage(state.Log?.Parent ?? null);

    private PluginPageState BuildPluginPage(string name)
    {
        var infos = PluginScanner.Scan(Controller.Settings);
        var info = infos.FirstOrDefault(i => i.Name == name);
        var ident = info?.Id.ToLowerInvariant() ?? "";
        var kind = ident.Contains("restoreab") ? "restoreab" : ident.Contains("apate") ? "apate" : ident.Contains("bil") ? "bil" : "generic";

        var state = new PluginPageState { Kind = kind, Plugin = name };

        var dp = new DockPanel();
        var top = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };

        if (kind == "restoreab")
        {
            top.Children.Add(new TextBlock { Text = "restoreab 密码：" });
            var pwd = new TextBox { Text = Controller.ReadRestoreabPassword() };
            pwd.TextChanged += (_, _) => state.Password = pwd.Text;
            state.Password = pwd.Text;
            top.Children.Add(pwd);
        }
        else if (kind == "apate")
        {
            top.Children.Add(new TextBlock { Text = "解除方式：" });
            var cmb = new ComboBox();
            cmb.Items.Add("复制体一键解除");
            cmb.Items.Add("正常解除一次");
            cmb.SelectedIndex = 0;
            cmb.SelectionChanged += (_, _) => state.ApateMode = cmb.SelectedItem as string ?? "复制体一键解除";
            state.ApateMode = "复制体一键解除";
            top.Children.Add(cmb);
        }
        else if (kind == "bil")
        {
            top.Children.Add(new TextBlock { Text = "bil 插件：输出模式 / 后缀等选项由插件 adapter 处理" });
        }

        DockPanel.SetDock(top, Dock.Top);
        dp.Children.Add(top);

        // 队列
        var queueLabel = new TextBlock { Text = "插件队列（拖入文件）：" };
        DockPanel.SetDock(queueLabel, Dock.Top);
        dp.Children.Add(queueLabel);

        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column, Height = 150 };
        grid.Columns.Add(new DataGridTextColumn { Header = "文件", Binding = new System.Windows.Data.Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "状态", Binding = new System.Windows.Data.Binding("Status"), Width = 70 });
        grid.Columns.Add(new DataGridTextColumn { Header = "说明", Binding = new System.Windows.Data.Binding("Detail"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.ItemsSource = state.Rows;
        DockPanel.SetDock(grid, Dock.Top);
        dp.Children.Add(grid);

        // 按钮
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
        var toggleBtn = new Button { Content = "开始", Width = 80 };
        toggleBtn.Click += (_, _) => TogglePluginQueue(name);
        state.ToggleBtn = toggleBtn;
        buttons.Children.Add(toggleBtn);
        var clearBtn = new Button { Content = "清空队列", Width = 80, Margin = new Thickness(6, 0, 0, 0) };
        clearBtn.Click += (_, _) => ClearPluginQueue(name);
        buttons.Children.Add(clearBtn);
        DockPanel.SetDock(buttons, Dock.Top);
        dp.Children.Add(buttons);

        // 日志
        var logLabel = new TextBlock { Text = "插件日志：" };
        DockPanel.SetDock(logLabel, Dock.Top);
        dp.Children.Add(logLabel);
        var log = new TextBox { IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 11, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        state.Log = log;
        dp.Children.Add(log);

        return state;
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

        var snapshot = (state.Kind, state.Password, state.ApateMode);

        var t = new Thread(() => PluginWorker(name, state, snapshot)) { IsBackground = true };
        t.Start();
    }

    private void PluginWorker(string name, PluginPageState state, (string kind, string password, string apate) snap)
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
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"处理：{System.IO.Path.GetFileName(source)}"));

                PluginResult result;
                if (snap.kind == "restoreab")
                {
                    result = RunRestoreab(name, state, source, snap.password);
                }
                else if (snap.kind == "apate")
                {
                    result = RunApate(name, state, source, snap.apate);
                }
                else
                {
                    result = Controller.PluginRunner.RunOnCopy(name, source, "");
                    var status = result.Ok ? "成功" : "失败";
                    Controller.UiQueue.Enqueue(new UiMessage.PluginRowStatus(name, row.Iid, status, result.Error));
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

    private PluginResult RunRestoreab(string name, PluginPageState state, string source, string password)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>();
        void Add(string v) { if (!seen.Contains(v)) { seen.Add(v); candidates.Add(v); } }
        if (!string.IsNullOrEmpty(password)) Add(password);
        Add("");
        foreach (var p in PasswordRules.LoadPasswordFile(Controller.Settings.PasswordFile)) Add(p);

        PluginResult? last = null;
        foreach (var pwd in candidates)
        {
            var result = Controller.PluginRunner.RunOnCopy(name, source, pwd);
            if (result.Ok)
            {
                DeliverRestoreab(name, source, result, pwd);
                return result;
            }
            last = result;
            PluginRunner.CleanupPluginWork(result.Workdir);
        }
        return last ?? new PluginResult { Ok = false, Error = "所有密码均失败" };
    }

    /// <summary>restoreab 产物交付（预留接口：单文件放源旁，多文件建文件夹，压缩包投递主队列）。</summary>
    private void DeliverRestoreab(string name, string source, PluginResult result, string pwd)
    {
        try
        {
            var produced = result.Files.Where(File.Exists).ToList();
            if (produced.Count == 0)
            {
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"还原失败：{System.IO.Path.GetFileName(source)}（没有产物）"));
                return;
            }
            var sourceDir = System.IO.Path.GetDirectoryName(source)!;
            if (produced.Count == 1)
            {
                var item = produced[0];
                var dest = FileOps.UniqueTarget(sourceDir, System.IO.Path.GetFileName(item));
                File.Move(item, dest);
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"还原成功：1 个文件 -> {dest}{(pwd.Length > 0 ? $"（密码：{PasswordRules.DisplayPassword(pwd)}）" : "")}"));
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
            }
        }
        catch (Exception ex)
        {
            Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"还原交付异常：{ex.Message}"));
        }
        finally
        {
            PluginRunner.CleanupPluginWork(result.Workdir);
        }
    }

    private PluginResult RunApate(string name, PluginPageState state, string source, string apateMode)
    {
        bool loop = apateMode == "复制体一键解除";
        int maxRounds = loop ? 5 : 1;
        var current = source;
        var workdirs = new List<string>();
        var sourceDir = System.IO.Path.GetDirectoryName(source)!;
        try
        {
            for (int round = 0; round < maxRounds; round++)
            {
                bool last = round == maxRounds - 1;
                var opts = (loop && !last) ? new Dictionary<string, object?> { ["allow_non_archive"] = true } : null;
                var result = Controller.PluginRunner.RunOnCopy(name, current, "", opts);
                if (result.Workdir.Length > 0) workdirs.Add(result.Workdir);
                if (!result.Ok)
                {
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除失败：{System.IO.Path.GetFileName(source)} - {result.Error}"));
                    return result;
                }
                var restored = result.Output;
                if (!File.Exists(restored)) continue;
                if (ArchiveSniff.HeaderIsArchive(restored))
                {
                    // 还原出的压缩包投递主队列
                    var ext = FileTypes.KindExt.GetValueOrDefault(ArchiveSniff.SniffKind(restored), System.IO.Path.GetExtension(restored));
                    var dest = FileOps.UniqueTarget(sourceDir, $"{System.IO.Path.GetFileNameWithoutExtension(source)}_还原{ext}");
                    File.Move(restored, dest);
                    Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"已还原为压缩包：{dest}"));
                    Controller.UiQueue.Enqueue(new UiMessage.AddPluginArchive(dest));
                    return result;
                }
                if (!last)
                {
                    var mid = System.IO.Path.Combine(result.Workdir, $"mid_{round + 1}.bin");
                    File.Copy(restored, mid, true);
                    current = mid;
                    continue;
                }
                // 非压缩包：与源一起放入文件夹
                var folder = System.IO.Path.Combine(sourceDir, System.IO.Path.GetFileNameWithoutExtension(source));
                Directory.CreateDirectory(folder);
                if (File.Exists(source) && !File.Exists(System.IO.Path.Combine(folder, System.IO.Path.GetFileName(source))))
                    File.Copy(source, System.IO.Path.Combine(folder, System.IO.Path.GetFileName(source)));
                var destRestored = System.IO.Path.Combine(folder, $"解除_{System.IO.Path.GetFileNameWithoutExtension(source)}{System.IO.Path.GetExtension(restored)}");
                File.Move(restored, destRestored);
                Controller.UiQueue.Enqueue(new UiMessage.PluginLog(name, $"解除结果不是压缩包，已与源文件一起放入：{folder}"));
                return result;
            }
            return new PluginResult { Ok = false, Error = "解除次数用尽" };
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
        else if (!state.Paused) { state.Paused = true; SetPluginButton(name, "继续"); PluginLog(name, "已暂停（当前文件处理完后停下）"); }
        else { state.Paused = false; SetPluginButton(name, "暂停"); PluginLog(name, "已继续"); }
    }

    private void ClearPluginQueue(string name)
    {
        if (!_pluginPages.TryGetValue(name, out var state)) return;
        state.Stop = true;
        state.Paused = false;
        state.Rows.Clear();
        state.RowInfo.Clear();
        state.Done.Clear();
        SetPluginButton(name, "开始");
        PluginLog(name, "队列已清空");
    }

    private void PluginLog(string name, string text)
    {
        if (!_pluginPages.TryGetValue(name, out var state) || state.Log == null) return;
        Dispatcher.Invoke(() =>
        {
            var stamp = DateTime.Now.ToString("HH:mm:ss");
            foreach (var line in (text ?? "").Split('\n'))
                state.Log.AppendText($"[{stamp}] {line}\r\n");
            state.Log.ScrollToEnd();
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
        // bil 等插件的状态文件轮询预留：这里保持接口，后续插件实现时填充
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
            _ballWindow = new BallWindow(this);
            _ballWindow.Show();
            Hide();
        }
        else
        {
            if (_ballWindow != null) { _ballWindow.Close(); _ballWindow = null; }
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
        Show();
        Activate();
        SyncPluginPanel();
    }
}
