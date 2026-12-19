# -*- coding: utf-8 -*-
# SPDX-License-Identifier: MIT
# Copyright (c) 2026 批量自动解压 (Batch-automatic-decompression) 作者
# 本程序按 MIT 许可发布，按“原样”提供，不附带任何担保；详见同目录 LICENSE。
"""imgzip 图片封面压缩包伪装插件（MIT 开源）。

做的事：
  1. 输入 zip / rar / 7z 压缩包（主程序给的永远是临时副本）；
  2. 解压到临时目录；
  3. 按包内条目顺序取第一张图片做封面；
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
        logs.append(f"封面：{cover_member}（{cover.stat().st_size} 字节）")

        out.mkdir(parents=True, exist_ok=True)
        dest = unique_dest(out, f"{src.stem}{cover_ext}")
        written = _stream_concat(cover, src, dest)

        # 二次校验：体积必须等于封面+原包，且偏移处能看到原压缩包签名。
        expected = cover.stat().st_size + src.stat().st_size
        if written != expected or dest.stat().st_size != expected:
            dest.unlink(missing_ok=True)
            return {"ok": False, "error": "伪装文件写入不完整", "log": logs}
        offset_head = b""
        with dest.open("rb") as fh:
            fh.seek(cover.stat().st_size)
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
