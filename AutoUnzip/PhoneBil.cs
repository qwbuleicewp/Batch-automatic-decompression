using System.Diagnostics;
using System.IO;

namespace AutoUnzip;

/// <summary>
/// [v3.1.0+] bil 插件页「手机缓存」按钮支撑（三-三 待补齐 ⑤）。
/// 移植 Python 版三段式：设备管理器预检 → 盘符形态按层找缓存目录 → MTP 形态递归找并打开。
/// PowerShell 脚本与 Python 版逐字一致（已实测过的方案），仅在 C# 侧换壳执行。
/// </summary>
internal static class PhoneBil
{
    // B 站缓存目录（国内 / 国际 bilibili），rel 用于盘符形态，packages 用于 MTP 形态
    private static readonly (string rel, string[] packages)[] Variants =
    {
        (@"Android/data/tv.danmaku.bili/download", new[] { "tv.danmaku.bili" }),
        (@"Android/data/com.bilbil.app.in/download", new[] { "com.bilbil.app.in", "com.bilibili.app.in" }),
    };

    // 手机被电脑识别时常套一层存储名（xx手机/内部存储/Android/data/...）
    private static readonly string[] StorageLayers =
    {
        "", "内部存储", "内部存储空间", "手机存储", "Internal storage",
        "Internal shared storage", "Phone storage", "sdcard",
    };

    // 设备管理器预检：确实有手机 / 便携设备 / 可移动盘才继续（系统自带 PowerShell，无第三方依赖）
    private const string ListDevicesScript = @"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'SilentlyContinue'
try {
    Get-CimInstance Win32_PnPEntity | Where-Object {
        ($_.PNPClass -eq 'WPD' -or $_.Name -match 'Android|MTP|Portable|便携|手机')
        -and $_.Name -notmatch 'Control device|Enumerator|Converted Portable|枚举|控制设备'
    } | ForEach-Object { if ($_.Name) { Write-Output ('DEVICE|' + $_.Name) } }
} catch {}
try {
    Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=2' | ForEach-Object {
        Write-Output ('REMOVABLE|' + $_.DeviceID)
    }
} catch {}
";

    // MTP 形态：Shell COM 递归找选定包名下的 download 目录并打开资源管理器窗口
    private const string FindMtpCacheScript = @"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'SilentlyContinue'
$packages = @('tv.danmaku.bili','com.bilbil.app.in','com.bilibili.app.in')
function Find-Cache($folder, $depth) {
    if ($null -eq $folder -or $depth -gt 9) { return $null }
    foreach ($item in $folder.Items()) {
        if (-not $item.IsFolder) { continue }
        if ($packages -icontains $item.Name) {
            $inner = $item.GetFolder
            foreach ($child in $inner.Items()) {
                if ($child.IsFolder -and $child.Name -ieq 'download') {
                    return $child.GetFolder
                }
            }
        }
        $found = Find-Cache ($item.GetFolder) ($depth + 1)
        if ($null -ne $found) { return $found }
    }
    return $null
}
$shell = New-Object -ComObject Shell.Application
$thisPc = $shell.NameSpace(17)
if ($null -ne $thisPc) {
    foreach ($device in $thisPc.Items()) {
        $target = Find-Cache ($device.GetFolder) 0
        if ($null -ne $target) {
            $shell.Open($target.Self)
            Write-Output ('FOUND|' + $target.Title)
            exit 0
        }
    }
}
Write-Output 'NOTFOUND'
";

    private static string RunPs(string script, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                Arguments = "-NoProfile -NonInteractive -Command \"" + script.Replace("\"", "`\"") + "\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var proc = Process.Start(psi);
            if (proc == null) return "";
            var outTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(true); } catch (Exception) { }
                return "";
            }
            return outTask.Result;
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>设备预检：返回检测到的手机 / 便携设备 / 可移动盘描述（空列表 = 没插设备）。</summary>
    public static List<string> DevicesPresent()
    {
        var lines = RunPs(ListDevicesScript, 15_000).Split('\n');
        var skip = new[] { "control device", "enumerator", "converted portable", "枚举", "控制设备" };
        var result = new List<string>();
        foreach (var raw in lines)
        {
            var x = raw.Trim();
            if (!(x.StartsWith("DEVICE|") || x.StartsWith("REMOVABLE|"))) continue;
            if (skip.Any(w => x.ToLowerInvariant().Contains(w))) continue;
            result.Add(x);
        }
        return result;
    }

    /// <summary>盘符形态：每个盘符 × 存储层 × B 站版本找缓存目录，找到返回路径。</summary>
    public static string? FindDriveCachePath()
    {
        foreach (var letter in "ABCDEFGHIJKLMNOPQRSTUVWXYZ")
        {
            var drive = $"{letter}:\\";
            if (!Directory.Exists(drive)) continue;
            foreach (var layer in StorageLayers)
            {
                foreach (var (rel, _) in Variants)
                {
                    var candidate = System.IO.Path.Combine(drive, layer, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
                    try
                    {
                        if (Directory.Exists(candidate)) return candidate;
                    }
                    catch (Exception) { }
                }
            }
        }
        return null;
    }

    /// <summary>MTP 形态：递归找缓存目录并打开资源管理器窗口，返回显示名；失败返回 null。</summary>
    public static string? OpenMtpCache()
    {
        var output = RunPs(FindMtpCacheScript, 45_000);
        foreach (var line in output.Split('\n'))
        {
            var x = line.Trim();
            if (x.StartsWith("FOUND|")) return x["FOUND|".Length..];
        }
        return null;
    }
}
