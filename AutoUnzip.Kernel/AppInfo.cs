namespace AutoUnzip.Kernel;

/// <summary>全局常量与默认配置（对应 auto_unzip.py 顶部的常量区）。</summary>
public static class AppInfo
{
    public const string AppName = "自动解压软件";
    public const string WindowTitle = "批量自动解压";
    public const string AppVersion = "3.4.0";   // [v3.4.0+] 功能新增：拖入分卷后台校验完整性 + 同批/同目录补找分卷 + 缺卷显示「分卷不完整」；含 3.3.0 全部功能
    public const string ProjectUrl = "https://github.com/qwbuleicewp/Batch-automatic-decompression";
    public const string Watermark = "开源免费，仅供学习交流；商用侵权后果自负。";
    public const string GmFlagFile = "gm.mode";

    public const string Disclaimer =
        "本项目开源免费，采用 MIT 许可证，仅供学习与交流使用。\n" +
        "任何商业使用或二次分发导致的侵权、纠纷及损失，\n" +
        "均由使用者自行承担，与项目作者无关。";

    /// <summary>MIT 开源许可（完整文本见项目 LICENSE 文件）。</summary>
    public const string License = "MIT License";

    public const string LicenseSummary =
        "MIT 开源许可：任何人可免费使用、复制、修改、合并、发布、分发、再许可及出售本软件副本，" +
        "只需保留上述版权声明与本许可声明。软件按\"现状\"提供，作者不承担任何担保责任。";

    public const string LogFileName = "运行日志.txt";
    public const string SimpleLogName = "简易日志.txt";

    public static readonly string[] LogModeLabels = { "不保存", "简易保存", "完整保存" };
}

/// <summary>默认不解压的安装包/驱动类后缀（强转模式关闭时跳过）。</summary>
public static class FileTypes
{
    public static readonly HashSet<string> SkipByDefaultExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".apk", ".xapk", ".apks", ".aab", ".apkm", ".apkx",
        ".cab", ".msi", ".msix", ".appx", ".msixbundle", ".appxbundle",
    };

    public static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".001", ".002", ".003", ".004", ".005",
        ".tar", ".gz", ".tgz", ".bz2", ".tbz", ".tbz2", ".xz", ".txz",
        ".cab", ".iso", ".wim", ".zst", ".lz", ".lzma", ".arj", ".lzh", ".ace",
    };

    /// <summary>强转模式依次追加的后缀（顺序即尝试顺序）。</summary>
    public static readonly string[] StrongSuffixes = { ".zip", ".rar", ".7z" };

    /// <summary>文件头识别出的真实格式 → 强转时优先试的后缀。</summary>
    public static readonly Dictionary<string, string> KindSuffix = new()
    {
        ["zip"] = ".zip", ["rar"] = ".rar", ["7z"] = ".7z",
    };

    /// <summary>真实格式 → 还原成文件时该补的后缀。</summary>
    public static readonly Dictionary<string, string> KindExt = new()
    {
        ["zip"] = ".zip", ["rar"] = ".rar", ["7z"] = ".7z", ["gzip"] = ".gz",
        ["bzip2"] = ".bz2", ["xz"] = ".xz", ["cab"] = ".cab", ["zstd"] = ".zst", ["tar"] = ".tar",
    };
}

/// <summary>默认设置（对应 DEFAULT_SETTINGS）。</summary>
public static class DefaultSettings
{
    public static Dictionary<string, object?> Create() => new()
    {
        ["strong_mode"] = false,
        ["always_on_top"] = true,
        ["auto_refresh"] = 1,
        ["auto_clear_on_drop"] = true,
        ["external_tool_enable"] = false,
        ["external_tool_path"] = "",
        ["external_tool_args"] = "",
        ["recycle_bin"] = true,
        ["overwrite"] = true,
        ["keep_on_warning"] = true,
        // [v3.0.0+] 移除 bad_report：坏包不再生成「包名结果.txt」，失败信息只在队列与日志显示
        ["long_name_rule"] = true,
        ["keep_shell"] = false,
        ["extract_android"] = false,
        ["log_mode"] = 0,
        ["filter_delete"] = false,
        ["filter_hashes"] = new List<object>(),
        ["ball_mode"] = false,
        ["ball_size"] = 64,
        ["window_geometry"] = "",
        ["known_passwords"] = new List<object>(),
        ["password_file"] = "passwords.txt",
        ["priority_rules"] = false,
        ["priority_rules_file"] = "priority_rules.txt",
        ["name_password"] = true,
        ["name_password_add"] = true,
        // [v3.3.0+] 任务三：优先尝试上一次解压成功的密码（默认关）；候选顺序见 PasswordRules.BuildCandidates
        ["last_password_first"] = false,
        ["allow_multi_instance"] = false,
        ["plugin_enable"] = false,
        ["gm_mode"] = false,
        ["plugin_panel_width"] = 0,
        ["bil_options"] = new Dictionary<string, object?>(),
        ["apate_mode"] = "复制体一键解除",
        // [v3.1.0+] 插件页选项持久化（三-一/三-四）：apate 轮数、平摊整理模式
        ["apate_rounds"] = 5,
        ["flatten_mode"] = "模式一·正常平摊",
        // [v3.2.0+] imgzip 文件夹打包伪装：压缩成功后删除原文件夹（移入回收站），默认开
        ["imgzip_delete_source"] = true,
        ["engine_bandizip"] = "",
        ["engine_7z"] = "",
    };
}
