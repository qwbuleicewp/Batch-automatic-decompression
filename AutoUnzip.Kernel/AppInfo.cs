namespace AutoUnzip.Kernel;

/// <summary>全局常量与默认配置（对应 auto_unzip.py 顶部的常量区）。</summary>
public static class AppInfo
{
    public const string AppName = "自动解压软件";
    public const string WindowTitle = "批量自动解压";
    public const string AppVersion = "3.5.0";   // [v3.5.0+] 设置面板收起时先提示保存未保存的密码组/规则编辑，再刷新一次设置页与主界面插件下拉（外部新增插件关闭设置后即识别，无需开关「启用插件」）；[v3.4.5+] apate 插件按上游 apate 伪装结构准确识别（尾部长度标记 + 面具头 + 原始文件头），支持还原普通文件（如 新建文本文档.txt.mp4 → 新建文本文档.txt）与多层伪装；apate 插件页拖入非 apate 文件（如仅改名的 新建3.zip.jpg）自动转回主队列；插件页另含回收站选项；[v3.4.4+] 插件页新增拖放安装：拖入带插件接口的 *.exe 自动在 mod/<exe名>/ 生成 plugin.json 并复制 exe；[v3.4.3+] 修复无密码压缩包被显示成规则命中密码（规则/文件名密码排在无密码前时先空密码预试，未加密按无密码处理，不误记密码/不误加密码组）；[v3.4.2+] apate 插件转 GPL-3.0 开源（重建 apate.exe、plugin.json visibility=public）；apate 还原产物直接命名为主干名（剥掉伪装后缀与残留压缩包后缀，不再拼 _还原）；含 3.4.1 全部功能（apate / restoreab 插件页另含回收站选项，随插件界面单独调整，不计入主程序版本号）

    // [v3.4.2+] apate 插件页两行地址提示：原软件（上游）与插件自身仓库
    // 独立 GUI 的同一地址在 mod/apate_reveal/plugin_host.py 的 PLUGIN_PROJECT_URL
    public const string ApateUpstreamUrl = "https://github.com/rippod/apate";
    public const string ApatePluginUrl = "https://github.com/qwbuleicewp/apate_reveal";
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
        // [v3.4.1+] 过滤哈希外部记录文件（与 passwords.txt 同风格：一行一个，独立于 settings.json）
        ["filter_file"] = "filter_hashes.txt",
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
        // [v3.4.5+] apate：解除伪装成功后把原伪装文件移入回收站（默认开启，可撤销）
        ["apate_recycle"] = true,
        ["flatten_mode"] = "模式一·正常平摊",
        // [v3.2.0+] imgzip 文件夹打包伪装：压缩成功后删除原文件夹（移入回收站），默认开
        ["imgzip_delete_source"] = true,
        // [v3.4.5+] restoreab：解除伪装成功后把原伪装文件移入回收站，默认关
        ["restoreab_recycle_source"] = false,
        ["engine_bandizip"] = "",
        ["engine_7z"] = "",
    };
}
