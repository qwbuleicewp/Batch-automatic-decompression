namespace AutoUnzip.Kernel;
public static class AppInfo
{
    public const string AppName = "自动解压软件";
    public const string WindowTitle = "批量自动解压";
    public const string AppVersion = "4.2.6";
    public const string ApateUpstreamUrl = "https://github.com/rippod/apate";
    public const string ApatePluginUrl = "https://github.com/qwbuleicewp/apate_reveal";
    public const string ProjectUrl = "https://github.com/qwbuleicewp/Batch-automatic-decompression";
    public const string Watermark = "开源免费，仅供学习交流；商用侵权后果自负。";
    public const string GmFlagFile = "gm.mode";
    public const string Disclaimer =
        "本项目开源免费，采用 MIT 许可证，仅供学习与交流使用。\n" +
        "任何商业使用或二次分发导致的侵权、纠纷及损失，\n" +
        "均由使用者自行承担，与项目作者无关。";
    public const string License = "MIT License";
    public const string LicenseSummary =
        "MIT 开源许可：任何人可免费使用、复制、修改、合并、发布、分发、再许可及出售本软件副本，" +
        "只需保留上述版权声明与本许可声明。软件按\"现状\"提供，作者不承担任何担保责任。";
    public const string LogFileName = "运行日志.txt";
    public const string SimpleLogName = "简易日志.txt";
    public static readonly string[] LogModeLabels = { "不保存", "简易保存", "完整保存" };
}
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
    public static readonly string[] StrongSuffixes = { ".zip", ".rar", ".7z" };
    public static readonly Dictionary<string, string> KindSuffix = new()
    {
        ["zip"] = ".zip", ["rar"] = ".rar", ["7z"] = ".7z",
    };
    public static readonly Dictionary<string, string> KindExt = new()
    {
        ["zip"] = ".zip", ["rar"] = ".rar", ["7z"] = ".7z", ["gzip"] = ".gz",
        ["bzip2"] = ".bz2", ["xz"] = ".xz", ["cab"] = ".cab", ["zstd"] = ".zst", ["tar"] = ".tar",
    };
}
public static class DefaultSettings
{
    public static Dictionary<string, object?> Create() => new()
    {
        ["strong_mode"] = false,
        ["bottom_mode"] = true,
        ["always_on_top"] = true,
        ["auto_refresh"] = 1,
        ["auto_clear_on_drop"] = true,
        ["recycle_bin"] = true,
        ["overwrite"] = true,
        ["keep_on_warning"] = true,
        ["long_name_rule"] = true,
        ["keep_shell"] = false,
        ["extract_android"] = false,
        ["log_mode"] = 0,
        ["filter_delete"] = false,
        ["filter_hashes"] = new List<object>(),
        ["filter_file"] = "filter_hashes.txt",
        ["ball_mode"] = false,
        ["ball_size"] = 64,
        ["window_geometry"] = "854x685+384+244",
        ["known_passwords"] = new List<object> { "123" },
        ["password_usage_count"] = true,
        ["password_usage"] = new Dictionary<string, object?>(),
        ["password_file"] = "passwords.txt",
        ["priority_rules"] = false,
        ["priority_rules_file"] = "priority_rules.txt",
        ["name_password"] = true,
        ["name_password_add"] = true,
        ["last_password_first"] = false,
        ["allow_multi_instance"] = false,
        ["plugin_enable"] = true,
        ["gm_mode"] = false,
        ["plugin_panel_width"] = 0,
        ["bil_options"] = new Dictionary<string, object?>(),
        ["apate_mode"] = "复制体一键解除",
        ["apate_rounds"] = 5,
        ["apate_recycle"] = true,
        ["flatten_mode"] = "模式一·正常平摊",
        ["imgzip_delete_source"] = true,
        ["restoreab_recycle_source"] = false,
        ["restoreab_priority_suffixes"] = ".pdf",
        ["engine_bandizip"] = "",
        ["engine_7z"] = "",
        ["hash_record_enable"] = false,
        ["hash_record_dual_format"] = true,
        ["hash_record_dir"] = "",
        ["dup_name_threshold"] = 75,
        ["dup_check_folders"] = new List<object>(),
        ["dup_builtin_deleted"] = false,
        ["everything_es_path"] = "",
        ["dup_jump_bat_enable"] = false,
        ["queue_dup_check_enable"] = false,
        ["extract_parallel"] = 4,
        ["extract_parallel_enable"] = true,
        ["password_parallel"] = 2,
        ["password_parallel_enable"] = true,
        ["mem_accel_enable"] = true,
        ["context_menu_enable"] = true,
        ["output_original_dir"] = true,
        ["output_custom_dir"] = "",
        ["caesium_enable"] = false,
        ["caesium_lossless"] = false,
        ["caesium_jpeg_quality"] = 50,
        ["caesium_jpeg_chroma"] = "auto",
        ["caesium_jpeg_progressive"] = true,
        ["caesium_png_quality"] = 50,
        ["caesium_png_opt_level"] = 6,
        ["caesium_webp_quality"] = 50,
        ["caesium_keep_metadata"] = false,
        ["caesium_resize_mode"] = "keep",
        ["caesium_resize_value"] = 1920,
        ["caesium_keep_time_created"] = true,
        ["caesium_keep_time_modified"] = true,
        ["caesium_keep_time_accessed"] = true,
        ["caesium_format"] = "original",
        ["caesium_suffix"] = "",
        ["caesium_skip_bigger"] = true,
        ["caesium_keep_structure"] = true,
        ["caesium_same_folder"] = true,
        ["caesium_out_dir"] = "",
        ["caesium_move_original"] = "delete",
        ["caesium_threads"] = 0,
        ["caesium_exe"] = "",
        ["caesium_tiff_method"] = "Deflate",
        ["caesium_tiff_level"] = 2,
    };
}
