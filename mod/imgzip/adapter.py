# -*- coding: utf-8 -*-
# SPDX-License-Identifier: MIT
# Copyright (c) 2026 批量自动解压 (Batch-automatic-decompression) 作者
# 本程序按 MIT 许可发布，按“原样”提供，不附带任何担保；详见同目录 LICENSE。
"""imgzip 图片封面压缩包伪装插件（MIT 开源）。

做的事：
  1. 输入 zip / rar / 7z 压缩包（主程序给的永远是临时副本）；
  2. 解压到临时目录；
  3. 按包内条目顺序取第一张图片做封面；
  3.5 主程序设置开启「压缩图片」且找到 caesiumclt.exe 时，先预压缩封面以减小伪装文件头
     （未开启 / 找不到 / 失败 / 没变小一律沿用原封面，绝不影响伪装）；
  4. 产出「封面图片字节 + 原压缩包字节」的简单伪装文件（等价 copy /b a.jpg+b.zip）。

协议：stdin 一行 UTF-8 JSON -> stdout 一行 ASCII JSON。
动作：manifest / detect / reveal。
双击 exe（无 --serve）进入独立 GUI，见 imgzip_gui.py。
"""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile
from pathlib import Path

IMAGE_EXTS = {
    ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff",
}
ARCHIVE_SUFFIX = {
    "zip": ".zip", "rar": ".rar", "7z": ".7z",
}
MAGIC_ZIP = (b"PK\x03\x04", b"PK\x05\x06", b"PK\x07\x08")
MAGIC_RAR = (b"Rar!\x1a\x07\x00", b"Rar!\x1a\x07\x01")
MAGIC_7Z = (b"7z\xbc\xaf'\x1c")
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
# [封面预压缩] CaesiumCLT v1.5.0 支持压缩的封面格式（tif/tiff/bmp 不支持，直接用原图）
CAESIUM_COVER_EXTS = (".jpg", ".jpeg", ".png", ".webp", ".gif")
CAESIUM_CHROMA_VALUES = ("auto", "4:4:4", "4:2:2", "4:2:0", "4:1:1")
CAESIUM_RESIZE_FLAGS = {
    "width": "--width", "height": "--height",
    "long": "--long-edge", "short": "--short-edge",
}
CAESIUM_EXE_NAME = "caesiumclt.exe"


# ---------------------------------------------------------------- 协议基础
def _reply(obj: dict) -> None:
    print(json.dumps(obj, ensure_ascii=True), flush=True)


def _read_request() -> dict:
    try:
        raw = sys.stdin.buffer.read() if hasattr(sys.stdin, "buffer") else \
            sys.stdin.read().encode("utf-8")
        data = json.loads(raw.decode("utf-8"))
        return data if isinstance(data, dict) else {}
    except (ValueError, TypeError, UnicodeDecodeError):
        return {}


def _manifest() -> dict | None:
    paths = [Path(__file__).with_name("plugin.json")]
    if getattr(sys, "frozen", False):
        paths.append(Path(sys.executable).resolve().parent / "plugin.json")
    for path in paths:
        try:
            return json.loads(path.read_text(encoding="utf-8-sig"))
        except (OSError, ValueError):
            continue
    return None


# ---------------------------------------------------------------- 格式识别
def sniff_archive(path: str | Path) -> tuple[str | None, str]:
    """只读文件头，返回 (kind, 原始压缩包后缀)。"""
    try:
        with open(path, "rb") as fh:
            head = fh.read(512)
    except OSError:
        return None, ""
    if head.startswith(MAGIC_ZIP):
        return "zip", ARCHIVE_SUFFIX["zip"]
    if head.startswith(MAGIC_RAR):
        return "rar", ARCHIVE_SUFFIX["rar"]
    if head.startswith(MAGIC_7Z):
        return "7z", ARCHIVE_SUFFIX["7z"]
    return None, ""


def sniff_disguised(path: str | Path, limit_mb: int = 256) -> str:
    """在「图片+压缩包」里找出被追加的压缩包后缀，供独立窗口还原用。

    流式分块扫描，带重叠区避免签名跨块被漏掉；只读不写。
    """
    suffix_by_magic = [
        (b"PK\x05\x06", ".zip"), (b"PK\x03\x04", ".zip"),
        (MAGIC_RAR[0], ".rar"), (MAGIC_RAR[1], ".rar"),
        (MAGIC_7Z, ".7z"),
    ]
    chunk = 1024 * 1024
    tail = b""
    scanned = 0
    try:
        with open(path, "rb") as fh:
            while scanned < limit_mb * 1024 * 1024:
                block = fh.read(chunk)
                if not block:
                    break
                data = tail + block
                # ZIP 以 EOCD 为准，避免 JPEG 数据流里偶然出现 PK\x03\x04
                eocd = data.rfind(b"PK\x05\x06")
                if eocd >= 0:
                    return ".zip"
                for magic, suffix in suffix_by_magic:
                    if magic == b"PK\x05\x06":
                        continue
                    if magic in data:
                        return suffix
                tail = data[-16:]
                scanned += len(block)
    except OSError:
        return ""
    return ""


def find_bandizip(extra_dirs: tuple[str, ...] = ()) -> Path | None:
    """[v1.2.0] 按 PATH -> 常见安装位置 -> 注册表 -> 插件/主程序目录 找 Bandizip 的 bz.exe。

    本插件基于 Bandizip（bz.exe）完成 zip / rar / 7z 的列目录与解压，不再依赖 7-Zip。
    zip 在未找到 Bandizip 时仍可用 Python zipfile 兜底；rar / 7z 必须有 Bandizip。
    """
    for name in ("bz", "bz.exe"):
        found = shutil.which(name)
        if found:
            return Path(found)
    candidates = [
        Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Bandizip" / "bz.exe",
        Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")) / "Bandizip" / "bz.exe",
        Path(os.environ.get("LOCALAPPDATA", "")) / "Bandizip" / "bz.exe",
    ]
    try:
        import winreg
        for root in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE):
            for sub in (r"SOFTWARE\Bandizip", r"SOFTWARE\WOW6432Node\Bandizip"):
                try:
                    key = winreg.OpenKey(root, sub)
                except OSError:
                    continue
                try:
                    for name in ("ExePath", "Path", "InstallDir"):
                        try:
                            val, _ = winreg.QueryValueEx(key, name)
                        except OSError:
                            continue
                        if val:
                            p = Path(str(val))
                            candidates.append(p if p.name.lower() == "bz.exe" else p / "bz.exe")
                finally:
                    winreg.CloseKey(key)
    except (ImportError, OSError):
        pass
    for item in extra_dirs:
        if item:
            candidates.append(Path(item) / "bz.exe")
    if getattr(sys, "frozen", False):
        candidates.append(Path(sys.executable).resolve().parent / "bz.exe")
    candidates.append(Path(__file__).resolve().parent / "bz.exe")
    for path in candidates:
        try:
            if path.is_file():
                return path
        except OSError:
            pass
    return None


def _run_cli(cmd: list[str], timeout: int = 1800) -> subprocess.CompletedProcess:
    return subprocess.run(
        cmd, capture_output=True, text=True, encoding="utf-8", errors="replace",
        timeout=timeout, creationflags=NO_WINDOW,
    )


def _bandizip_password_arg(password: str) -> list[str]:
    # Bandizip 用 -p:<密码>，空密码也要传 "-p:" 避免交互提示
    return [f"-p:{password}"]


# ---------------------------------------------------------------- 列出/解压
def _list_members_zip(path: Path) -> list[str]:
    with zipfile.ZipFile(path) as zf:
        return [info.filename.replace("\\", "/") for info in zf.infolist()
                if not info.is_dir()]


def _list_members_bandizip(path: Path, bz: Path, password: str) -> list[str]:
    """bz l 输出形如 `2026-12-15 14:20:18 A___ 10240 1032351 目录\\文件`，A___ 为文件、D___ 为目录。"""
    proc = _run_cli([str(bz), "l", *_bandizip_password_arg(password), str(path)])
    if proc.returncode not in (0, 1):
        raise RuntimeError((proc.stderr or proc.stdout or "Bandizip 列目录失败")[-300:])
    names = []
    for line in proc.stdout.splitlines():
        m = re.match(r"^\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}\s+(\S+)\s+\d+\s+\d+\s+(.+)$",
                     line.strip())
        if not m or m.group(1).upper().startswith("D"):
            continue
        name = m.group(2).strip().replace("\\", "/")
        if name:
            names.append(name)
    if not names:
        raise RuntimeError("Bandizip 未列出任何文件（可能需要密码）")
    return names


def _extract_with_bandizip(path: Path, out_dir: Path, bz: Path,
                           password: str) -> None:
    # bz x 保留目录结构；-aoa 自动覆盖、-y 免交互
    proc = _run_cli([str(bz), "x", *_bandizip_password_arg(password),
                     "-y", "-aoa", f"-o:{out_dir}", str(path)])
    if proc.returncode not in (0, 1):
        raise RuntimeError((proc.stderr or proc.stdout or "Bandizip 解压失败")[-300:])


def _extract_with_zipfile(path: Path, out_dir: Path, password: str) -> None:
    with zipfile.ZipFile(path) as zf:
        pwd = password.encode("utf-8") if password else None
        zf.extractall(out_dir, pwd=pwd)


def _extracted_file(root: Path, member: str) -> Path | None:
    """把包内条目名映射到临时目录里的真实文件。"""
    parts = [p for p in member.replace("\\", "/").split("/")
             if p and p not in (".", "..") and ":" not in p]
    if parts:
        candidate = root.joinpath(*parts)
        if candidate.is_file():
            return candidate
    # 7z 有时会带顶层包裹目录，退而求其次按文件名找。
    needle = Path(member).name
    if not needle:
        return None
    for dirpath, _dirs, files in os.walk(root):
        if needle in files:
            return Path(dirpath) / needle
    return None


def unique_dest(out_dir: Path, name: str) -> Path:
    """同目录重名时加 (1)/(2)，返回不覆盖已有文件的落点。"""
    target = out_dir / name
    index = 1
    while target.exists():
        stem, suffix = os.path.splitext(name)
        target = out_dir / f"{stem} ({index}){suffix}"
        index += 1
    return target


def _stream_concat(cover: Path, archive: Path, dest: Path) -> int:
    """dest = 封面字节 + 原压缩包字节；流式，不在内存里放大包。"""
    total = 0
    with open(cover, "rb") as src, open(dest, "wb") as out:
        while True:
            block = src.read(1024 * 1024)
            if not block:
                break
            out.write(block)
            total += len(block)
        with open(archive, "rb") as arc:
            while True:
                block = arc.read(1024 * 1024)
                if not block:
                    break
                out.write(block)
                total += len(block)
    return total


# ---------------------------------------------------------------- 封面预压缩（CaesiumCLT）
def _truthy(value) -> bool:
    """把 JSON / options 里可能出现的 true、"true"、1 等统一当作布尔开关。"""
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return value != 0
    if isinstance(value, str):
        return value.strip().lower() in ("1", "true", "yes", "on")
    return False


def _as_int(value, default: int, lo: int, hi: int) -> int:
    """宽松转整数并截断到 [lo, hi]；非法值用默认值。"""
    try:
        num = int(float(value))
    except (TypeError, ValueError):
        return default
    return max(lo, min(hi, num))


def _cover_options(opts: dict) -> dict:
    """兼容传入 options 本身或整个请求：优先取 opts["options"]，否则用 opts。"""
    if not isinstance(opts, dict):
        return {}
    nested = opts.get("options")
    return nested if isinstance(nested, dict) else opts


def _load_main_settings(opts: dict) -> tuple[dict, Path | None]:
    """读主程序根目录 settings.json，返回 (设置字典, 实际路径)；读不到返回 ({}, None)。

    候选顺序：opts["settings_path"]（显式，指定后不再回退）→ 冻结 exe 相对
    ../../settings.json → 源码 __file__ 相对 ../../settings.json / ../settings.json
    → opts["app_dir"]/settings.json。JSON 损坏按读不到处理。
    """
    options = _cover_options(opts)
    explicit = options.get("settings_path")
    if explicit:
        candidates = [Path(str(explicit))]
    else:
        candidates = []
        if getattr(sys, "frozen", False):
            candidates.append(Path(sys.executable).resolve().parent / "../../settings.json")
        try:
            here = Path(__file__).resolve().parent
        except OSError:
            here = Path.cwd()
        candidates.append(here / "../../settings.json")
        candidates.append(here / "../settings.json")
        app_dir = options.get("app_dir")
        if app_dir:
            candidates.append(Path(str(app_dir)) / "settings.json")
    for path in candidates:
        try:
            if not path.is_file():
                continue
            data = json.loads(path.read_text(encoding="utf-8-sig"))
        except (OSError, ValueError):
            continue
        if isinstance(data, dict):
            return data, path
    return {}, None


def _cover_config(opts: dict) -> tuple[dict, Path | None]:
    """主程序设置与本次 options 合并（options 优先），返回 (配置, settings 路径)。"""
    settings, settings_path = _load_main_settings(opts)
    cfg = dict(settings)
    cfg.update(_cover_options(opts))
    return cfg, settings_path


def _find_caesiumclt(opts: dict, settings_path: Path | None) -> Path | None:
    """按 显式参数 → 环境变量 → settings → 主程序 mod/caesiumclt → 插件相邻目录 找 caesiumclt.exe。"""
    options = _cover_options(opts)
    settings, _path = _load_main_settings(opts)
    candidates: list[Path] = []
    if options.get("caesium_exe"):
        candidates.append(Path(str(options["caesium_exe"])))
    env_exe = os.environ.get("AUTOUNZIP_CAESIUM_EXE", "").strip().strip('"')
    if env_exe:
        candidates.append(Path(env_exe))
    if settings.get("caesium_exe"):
        candidates.append(Path(str(settings["caesium_exe"])))
    if settings_path is not None:
        candidates.append(settings_path.parent / "mod" / "caesiumclt" / CAESIUM_EXE_NAME)
    if getattr(sys, "frozen", False):
        exe_dir = Path(sys.executable).resolve().parent
        candidates.append(exe_dir / ".." / "caesiumclt" / CAESIUM_EXE_NAME)
        candidates.append(exe_dir / CAESIUM_EXE_NAME)
    try:
        here = Path(__file__).resolve().parent
    except OSError:
        here = Path.cwd()
    candidates.append(here / ".." / "caesiumclt" / CAESIUM_EXE_NAME)
    candidates.append(here / CAESIUM_EXE_NAME)
    # 主程序若把自身根目录（app_dir）透传进来，也作为兜底位置
    if options.get("app_dir"):
        app_dir = Path(str(options["app_dir"]))
        candidates.append(app_dir / "mod" / "caesiumclt" / CAESIUM_EXE_NAME)
        candidates.append(app_dir / CAESIUM_EXE_NAME)
    for path in candidates:
        try:
            if path.is_file():
                return path.resolve()
        except OSError:
            continue
    return None


def _run_caesium(cmd: list[str], timeout: int = 120) -> subprocess.CompletedProcess:
    """调用 caesiumclt.exe 的薄封装（单测可 monkeypatch 本函数模拟 CLI）。"""
    return _run_cli(cmd, timeout)


def _cover_compress_enabled(opts: dict, cover: Path, cfg: dict | None = None) -> bool:
    """是否该对这张封面尝试预压缩：显式关闭、未开启总开关或格式不支持都返回 False。"""
    options = _cover_options(opts)
    if options.get("compress_cover") is False:
        return False
    if cfg is None:
        cfg, _path = _cover_config(opts)
    if cfg.get("compress_cover") is False or not _truthy(cfg.get("caesium_enable")):
        return False
    return cover.suffix.lower() in CAESIUM_COVER_EXTS


def _compress_cover(cover: Path, opts: dict) -> Path | None:
    """[封面预压缩] 用 CaesiumCLT 把封面压到更小，返回压缩后的临时文件；否则返回 None。

    返回文件留在新建的 out_dir（caesium_cover_*）里，调用方拼接完伪装文件后负责清理整个目录。
    任何异常、找不到 exe、输出不存在或没变小都返回 None，绝不抛异常。
    """
    try:
        options = _cover_options(opts)
        if options.get("compress_cover") is False:
            return None
        cfg, settings_path = _cover_config(opts)
        if not _cover_compress_enabled(opts, cover, cfg):
            return None
        exe = _find_caesiumclt(opts, settings_path)
        if exe is None or not cover.is_file():
            return None
        original_size = cover.stat().st_size
        if original_size <= 0:
            return None

        # 质量按格式取：gif 只支持有损固定 80；其余各格式用 settings 里对应的键（默认 50）。
        ext = cover.suffix.lower()
        if ext == ".gif":
            quality = 80
        elif ext in (".jpg", ".jpeg"):
            quality = _as_int(cfg.get("caesium_jpeg_quality"), 50, 0, 100)
        elif ext == ".png":
            quality = _as_int(cfg.get("caesium_png_quality"), 50, 0, 100)
        else:
            quality = _as_int(cfg.get("caesium_webp_quality"), 50, 0, 100)
        cmd: list[str] = [str(exe), "--json", "-q", str(quality)]

        # 无损：gif 不支持，跳过
        if _truthy(cfg.get("caesium_lossless")) and ext != ".gif":
            cmd.append("--lossless")
        # JPEG：色度二次采样（主程序键名 caesium_jpeg_chroma，兼容旧键 caesium_jpeg_chroma_subsampling；
        # 仅合法值，默认 auto）；关闭渐进式时传 --jpeg-baseline
        if ext in (".jpg", ".jpeg"):
            chroma = cfg.get("caesium_jpeg_chroma")
            if chroma in (None, ""):
                chroma = cfg.get("caesium_jpeg_chroma_subsampling")
            chroma = str(chroma or "auto").strip().lower()
            if chroma not in CAESIUM_CHROMA_VALUES:
                chroma = "auto"
            cmd += ["--jpeg-chroma-subsampling", chroma]
            if not _truthy(cfg.get("caesium_jpeg_progressive", True)):
                cmd.append("--jpeg-baseline")
        # PNG：优化级别 0..6，默认 6
        if ext == ".png":
            cmd += ["--png-opt-level", str(_as_int(cfg.get("caesium_png_opt_level"), 6, 0, 6))]
        # 保留元数据与方向
        if _truthy(cfg.get("caesium_keep_metadata")):
            cmd += ["-e", "--keep-orientation"]
        # 缩放：mode ∈ width/height/long/short 且 value > 0 才生效，统一禁放大
        resize_mode = str(cfg.get("caesium_resize_mode") or "").strip().lower()
        resize_value = _as_int(cfg.get("caesium_resize_value"), 0, 0, 100000)
        if resize_mode in CAESIUM_RESIZE_FLAGS and resize_value > 0:
            cmd += [CAESIUM_RESIZE_FLAGS[resize_mode], str(resize_value), "--no-upscale"]
        # 防劣化：输出没小 10% 以上直接跳过（默认开）
        if _truthy(cfg.get("caesium_skip_bigger", True)):
            cmd += ["--min-savings", "10%"]
        # 线程数：0 表示自动取 min(4, max(1, 核数 // 2))
        threads = _as_int(cfg.get("caesium_threads"), 0, 0, 64)
        if threads <= 0:
            threads = min(4, max(1, (os.cpu_count() or 2) // 2))
        cmd += ["--threads", str(threads)]

        out_dir = Path(tempfile.mkdtemp(prefix="caesium_cover_", dir=str(cover.parent)))
        try:
            cmd += ["-o", str(out_dir), str(cover)]
            _run_caesium(cmd)
            produced = out_dir / cover.name
            # 只有输出真实存在且比原封面更小才采用（min-savings 跳过 / 失败时不会写出文件）
            new_size = produced.stat().st_size if produced.is_file() else 0
            if 0 < new_size < original_size:
                return produced
        except Exception:  # noqa: BLE001 - 压缩失败/超时一律回退原封面
            pass
        shutil.rmtree(out_dir, ignore_errors=True)
        return None
    except Exception:  # noqa: BLE001 - 预压缩绝不能影响伪装主流程
        return None


# ---------------------------------------------------------------- 动作
def detect(path_str: str) -> dict:
    kind, suffix = sniff_archive(path_str)
    if not kind:
        return {"ok": True, "matched": False, "confidence": 0.0,
                "reason": "not a zip/rar/7z archive"}
    return {"ok": True, "matched": True, "confidence": 0.95,
            "reason": f"{kind} archive ({suffix})"}


def reveal(req: dict) -> dict:
    src = Path(req.get("path", ""))
    out = Path(req.get("output", ""))
    opts = req.get("options") if isinstance(req.get("options"), dict) else {}
    password = str(req.get("password") or "")
    logs: list[str] = []
    try:
        kind, archive_suffix = sniff_archive(src)
        if not kind:
            return {"ok": False, "error": "输入不是 zip/rar/7z 压缩包"}
        if not src.is_file():
            return {"ok": False, "error": "输入文件不存在"}

        bz = find_bandizip(tuple(str(x) for x in (opts.get("app_dir"),) if x))
        if kind != "zip" and bz is None:
            return {"ok": False, "error": "处理 rar/7z 需要 Bandizip（未找到 bz.exe）"}

        extract = Path(str(opts.get("extract_dir") or "")) if opts.get("extract_dir") else out.parent / "_imgzip_extract"
        if extract.exists():
            shutil.rmtree(extract, ignore_errors=True)
        extract.mkdir(parents=True, exist_ok=True)

        if bz is not None:
            # Bandizip 一套通吃 zip / rar / 7z，按包内条目顺序取封面
            names = _list_members_bandizip(src, bz, password)
            logs.append(f"Bandizip 列出 {kind.upper()} 条目 {len(names)} 个（按包内顺序取封面）")
            _extract_with_bandizip(src, extract, bz, password)
        elif kind == "zip":
            names = _list_members_zip(src)
            logs.append(f"ZIP 条目 {len(names)} 个（未找到 Bandizip，回退 zipfile）")
            _extract_with_zipfile(src, extract, password)
        else:
            return {"ok": False, "error": "处理 rar/7z 需要 Bandizip（未找到 bz.exe）"}

        cover_member = next(
            (name for name in names
             if Path(name).suffix.lower() in IMAGE_EXTS), None)
        if not cover_member:
            return {"ok": False, "error": "压缩包里没有图片，无法制作封面",
                    "log": logs}
        cover = _extracted_file(extract, cover_member)
        if cover is None:
            return {"ok": False, "error": f"封面图片未解出：{cover_member}",
                    "log": logs}

        cover_ext = Path(cover_member).suffix.lower()
        if cover_ext == ".jpeg":
            cover_ext = ".jpg"
        cover_size = cover.stat().st_size
        logs.append(f"封面：{cover_member}（{cover_size} 字节）")

        # [封面预压缩] 设置开启「压缩图片」时先压封面再接压缩包，减小伪装文件头；
        # 未开启 / 找不到 caesiumclt / 失败 / 没变小都保持原封面，绝不让伪装失败。
        cover_used = cover
        caesium_dir: Path | None = None
        try:
            cfg, settings_path = _cover_config(opts)
            if _cover_compress_enabled(opts, cover, cfg):
                if _find_caesiumclt(opts, settings_path) is None:
                    logs.append("已开启图片压缩但未找到 caesiumclt.exe，使用原封面")
                else:
                    compressed = _compress_cover(cover, opts)
                    if compressed is not None:
                        caesium_dir = compressed.parent
                        cover_used = compressed
                        logs.append(f"封面已预压缩：{cover_size} -> {compressed.stat().st_size} 字节")
        except Exception:  # noqa: BLE001 - 预压缩异常时回退原封面
            cover_used = cover
            caesium_dir = None
        cover_size = cover_used.stat().st_size

        try:
            out.mkdir(parents=True, exist_ok=True)
            dest = unique_dest(out, f"{src.stem}{cover_ext}")
            written = _stream_concat(cover_used, src, dest)

            # 二次校验：体积必须等于封面+原包，且偏移处能看到原压缩包签名。
            expected = cover_size + src.stat().st_size
            if written != expected or dest.stat().st_size != expected:
                dest.unlink(missing_ok=True)
                return {"ok": False, "error": "伪装文件写入不完整", "log": logs}
            offset_head = b""
            with dest.open("rb") as fh:
                fh.seek(cover_size)
                offset_head = fh.read(8)
            if kind == "zip" and not offset_head.startswith(MAGIC_ZIP):
                dest.unlink(missing_ok=True)
                return {"ok": False, "error": "二次校验失败：偏移处没有 ZIP 签名", "log": logs}
            if kind == "rar" and not offset_head.startswith(MAGIC_RAR):
                dest.unlink(missing_ok=True)
                return {"ok": False, "error": "二次校验失败：偏移处没有 RAR 签名", "log": logs}
            if kind == "7z" and not offset_head.startswith(MAGIC_7Z):
                dest.unlink(missing_ok=True)
                return {"ok": False, "error": "二次校验失败：偏移处没有 7z 签名", "log": logs}
        finally:
            # 压缩封面在临时目录里，拼接与校验结束后才能删除
            if caesium_dir is not None:
                shutil.rmtree(caesium_dir, ignore_errors=True)

        logs.append(f"伪装完成：{dest.name} = 封面 + {archive_suffix}")
        if kind != "zip":
            logs.append("注意：rar/7z 头部在开头，前置图片后部分软件可能无法直接打开")
        return {"ok": True, "output": str(out), "changed": True,
                "files": [str(dest)],
                "reason": f"封面 {cover_ext} + 原 {archive_suffix}",
                "log": logs}
    except Exception as exc:  # noqa: BLE001 - 协议层必须兜住所有异常
        return {"ok": False, "error": f"{type(exc).__name__}: {exc}", "log": logs}


def restore_suffix(original: str | Path, current: str | Path,
                   retries: int = 8, delay: float = 0.4) -> bool:
    """把追加过后缀的文件改回原名；默认应用还占着文件时有限次重试。"""
    original, current = Path(original), Path(current)
    for _ in range(max(1, retries)):
        try:
            if current.exists():
                os.replace(current, original)
            return True
        except OSError:
            time.sleep(delay)
    return False


def recycle_file(path: str | Path) -> bool:
    """把文件移入 Windows 回收站（可撤销）；失败时返回 False，绝不永久删除。"""
    if os.name != "nt":
        return False
    try:
        import ctypes
        from ctypes import wintypes

        class SHFILEOPSTRUCTW(ctypes.Structure):
            _fields_ = [
                ("hwnd", wintypes.HWND),
                ("wFunc", wintypes.UINT),
                ("pFrom", wintypes.LPCWSTR),
                ("pTo", wintypes.LPCWSTR),
                ("fFlags", ctypes.c_ushort),
                ("fAnyOperationsAborted", wintypes.BOOL),
                ("hNameMappings", ctypes.c_void_p),
                ("lpszProgressTitle", wintypes.LPCWSTR),
            ]

        shell = ctypes.WinDLL("shell32", use_last_error=True)
        op = SHFILEOPSTRUCTW()
        op.hwnd = 0
        op.wFunc = 3  # FO_DELETE
        op.pFrom = str(Path(path).resolve()) + "\0\0"
        op.pTo = None
        # FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
        op.fFlags = 0x0040 | 0x0010 | 0x0004 | 0x0400
        result = shell.SHFileOperationW(ctypes.byref(op))
        return result == 0 and not op.fAnyOperationsAborted
    except Exception:  # noqa: BLE001
        return False


def open_with_default(path: str | Path) -> bool:
    """用系统默认应用打开（独立窗口的「追加后缀后打开」用）。"""
    try:
        path = Path(path)
        if os.name == "nt":
            os.startfile(str(path))  # noqa: S606 - 系统默认关联
        elif sys.platform == "darwin":
            subprocess.run(["open", str(path)], check=False)
        else:
            subprocess.run(["xdg-open", str(path)], check=False)
        return True
    except OSError:
        return False


def unique_workdir(prefix: str = "imgzip_") -> Path:
    return Path(tempfile.mkdtemp(prefix=prefix))


def _serve() -> None:
    req = _read_request()
    action = req.get("action", "")
    if action == "manifest":
        data = _manifest()
        _reply({"ok": True, "manifest": data} if data else
               {"ok": False, "error": "找不到 plugin.json"})
    elif action == "detect":
        _reply(detect(req.get("path", "")))
    elif action == "reveal":
        _reply(reveal(req))
    else:
        _reply({"ok": False, "error": f"unknown action: {action}"})


def main() -> None:
    if "--serve" in sys.argv[1:]:
        _serve()
    else:
        import imgzip_gui
        imgzip_gui.run()


if __name__ == "__main__":
    main()
