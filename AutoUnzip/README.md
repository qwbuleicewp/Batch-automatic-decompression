# 自动解压软件 C# 版（v3.0.0）

本目录是「批量自动解压」软件的 **C# / .NET 8 / WPF** 重写版，对应 Python 版 `auto_unzip.py` 2.1.1。

## 工程结构

```
AutoUnzip.slnx                    解决方案
├── AutoUnzip/                    WPF 主程序（界面 + 调度中枢）
│   ├── Program.cs / App.xaml     启动层（单实例、DPI、命令行参数转交）
│   ├── MainWindow.xaml(.cs)      主窗口：队列 DataGrid、日志、设置 Tab、插件面板
│   ├── BallWindow.cs             悬浮球（像素点阵 + 转圈动画）
│   ├── AppController.cs          调度中枢：双队列 + 后台 worker + 状态事件
│   ├── Interop/                  WPF 侧 Win32 互操作（Win32、剪贴板文件）
│   ├── app.manifest             PerMonitorV2 DPI 感知（修复 150% 缩放下 UI 异常）
│   └── LICENSE                  MIT 许可
└── AutoUnzip.Kernel/            核心类库（纯逻辑，插件可直接引用）
    ├── AppInfo.cs                常量 / 默认配置 / 免责声明 / MIT 许可
    ├── SettingsStore.cs          settings.json 读写
    ├── RunLogger.cs              磁盘日志（0/1/2 档）
    ├── Core/                     文件识别、分卷、密码规则、去壳、Processor 流水线
    ├── Engines/                  Bandizip / 7-Zip / 内置引擎 + 工厂
    ├── Plugins/                  插件扫描、双模协议、调用器
    └── Interop/                  Shell 回收站 / 资源管理器刷新
```

## 与 Python 版的对应关系

| Python 血肉 | C# 替代 |
| --- | --- |
| tkinter + 自绘 Canvas 表格/日志 | WPF `DataGrid`（原生列裁切 + tooltip）+ `TextBox` 日志 |
| `threading` + `queue.Queue` + `Event` | `BlockingCollection` + `ConcurrentQueue` + `volatile bool` |
| `subprocess` + `CREATE_NO_WINDOW` | `ProcessStartInfo`（`CreateNoWindow=true`） |
| `zipfile` / `tarfile` | `System.IO.Compression` / `System.Formats.Tar` |
| ctypes（Mutex / WM_COPYDATA / 回收站 / 剪贴板） | P/Invoke（`DllImport`）+ `System.Threading.Mutex` |
| PyInstaller onefile | `dotnet publish -p:PublishSingleFile=true` |

## 高 DPI 修复（1080p @150%）

WPF 原生支持 Per-Monitor V2 DPI 感知，配合 `app.manifest` 里的
`<dpiAwareness>PerMonitorV2</dpiAwareness>`，窗口、字体、控件在 125% / 150% / 200%
缩放下都会按物理像素正确布局，无需像 tkinter 那样手动 `tk scaling`。

## 插件调用接口（跨语言）

主程序与插件之间的**协议完全不变**（沿用 Python 2.1.x 的 stdin/stdout 单行 JSON）：

- 主程序 `--serve` 调用插件，`stdin` 写一行请求 `{action,path,output,password,options}`，
  `stdout` 读一行响应 `{ok,files[],output,changed,reason,log[],error}`。
- 兼容两类插件入口：
  - **`.py` 插件**：用 `py -X utf8 <entry> --serve` 外部解释器调用（整机需 Python）。
  - **`.exe` 插件（含 C# 写的）**：直接 `<entry> --serve`，静默无黑框。
- 入口定位：目录/zip 插件优先 `adapter.py` 源码，找不到退回 `entrypoint`；`mod/` 下裸 `.exe` 也可直接作为插件。
- `%WORKDIR%` 占位符、`status_file` / `control_file` 纯文件双通道等约定见 `docs/插件接口交接文档.md`。

**四个现有插件（restoreab / apate / bil / imgzip）的调用接口已预留**：
主程序已实现 `PluginRunner.RunOnCopy`（复制副本 → `--serve` 静默调用 → 返回结果）、
`DeliverRestoreab`（restoreab 产物交付）、`RunApate`（apate 多轮解除）等骨架；
专属流程细节（各插件专属选项页、bil 状态轮询、imgzip 独立 GUI 等）待后续逐个对齐。

## 构建

```bash
# 调试构建
dotnet build AutoUnzip.slnx -c Debug

# 单文件发布（自包含）
dotnet publish AutoUnzip/AutoUnzip.csproj -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true

# 单文件发布（依赖框架，体积小，需本机装 .NET 8 桌面运行时）
dotnet publish AutoUnzip/AutoUnzip.csproj -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=false
```

产物在 `AutoUnzip/bin/Release/net8.0-windows/win-x64/publish/`。

## 环境要求

- 构建：.NET 8+ SDK
- 运行（依赖框架发布）：Windows 10/11 + .NET 8 桌面运行时；或使用自包含发布免运行时。
- 解压引擎：优先本机 Bandizip（`bz.exe`），其次 7-Zip，最后内置引擎（zip/tar 系列）。
