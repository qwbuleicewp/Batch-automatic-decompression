# -*- coding: utf-8 -*-
"""
自动解压软件 (Auto Unzip Tool)
================================

功能概览
--------
1. 双击运行，弹出可切换置顶的窗口；把一个或多个压缩包拖进窗口即可批量处理。
2. 解压模式固定为"解压到压缩包所在文件夹"（保留压缩包内部目录结构）。
   例：E:\\1\\5\\2.RAR  ->  E:\\1\\5\\ 下面。
3. 密码组保存在本地 txt（一行一个密码）。解压时先试空密码，
   再试"上一次成功的密码"，最后按 txt 里的顺序逐个尝试。
   这样无密码压缩包不会被误记成"用了上次成功的密码"。
4. 遇到解压失败自动跳过该文件，继续处理队列里的下一个。
5. 解压成功后删除压缩包（默认删除到回收站，可改为彻底删除）。
6. 窗口顶部三个按钮（三等分占满一行）：
   - 密码组设置：展开/收起内嵌面板，编辑密码 txt 与删除/覆盖等开关
   - 置顶开关：默认开启，可点击关闭/开启
   - 强转模式 开/关
     开启时，非压缩后缀的文件会被依次追加 .zip / .rar / .7z 再尝试；
     三次都失败则还原文件名并跳过。关闭时非压缩文件直接跳过。
7. 日志区右上角两个按钮：清除成功日志和队列 / 清除全部日志和队列。

依赖
----
- 运行时：仅 Python 标准库（tkinter 等），无需第三方库。
- 拖拽：Windows 原生 WM_DROPFILES，不依赖 tkinterdnd2。
- 推荐：Bandizip（使用其命令行 bz.exe）。RAR / 加密 7z / 分卷
  由它处理最稳；未检测到 Bandizip 时会退 7-Zip，再退内置 Python 引擎
  （内置只可靠支持 zip / tar / gz / bz2 / xz）。
- 打包：PyInstaller（仅制作 exe 时需要，exe 本身不依赖它）。

作者声明：本文件为单文件实现，便于用 PyInstaller 打包成单个 exe。
"""

from __future__ import annotations

import itertools
import json
import os
import queue
import re
import shutil
import subprocess
import sys
import tarfile
import threading
import time
import traceback
import zipfile
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Iterable, List, Optional, Sequence, Tuple
import tkinter as tk
from tkinter import messagebox, ttk
from tkinter.scrolledtext import ScrolledText

APP_NAME = "自动解压软件"
WINDOW_TITLE = "批量自动解压"   # 窗口显示名称（APP_NAME 仍用于配置目录等内部逻辑）
APP_VERSION = "1.0.0"

# ---------------------------------------------------------------- 常量

#: 视为"压缩包"的后缀（强转模式关闭时，只有这些后缀才会走解压流程）
ARCHIVE_EXTS = {
    ".zip", ".rar", ".7z", ".001", ".002", ".003", ".004", ".005",
    ".tar", ".gz", ".tgz", ".bz2", ".tbz", ".tbz2", ".xz", ".txz",
    ".cab", ".iso", ".wim", ".zst", ".lz", ".lzma", ".arj", ".lzh", ".ace",
}

#: 强转模式依次追加的后缀（顺序即尝试顺序，按需求固定为这 3 个）
#: 不试 .001：Bandizip 会把任意文件当 Split 裸流"成功"解出垃圾文件
STRONG_SUFFIXES = (".zip", ".rar", ".7z")

#: 带编号的文件名：stem.NNN+任意尾巴（NNN 为 2~4 位数字）
#: 覆盖 xxxx.001 / xxxx.001删 / asd.001.jpg / asd.002.MP3
#: 注意：单独一个这样的文件不一定是分卷，必须由 find_volume_group 找"组证据"
NUMBERED_RE = re.compile(r"^(?P<stem>.+?)\.(?P<num>\d{2,4})(?P<tail>.*)$")

#: 保留旧名给可能外部引用的地方；语义已扩展为"带编号文件名"
PART_RE = NUMBERED_RE

#: 默认配置
DEFAULT_SETTINGS = {
    "strong_mode": False,          # 强转模式
    "always_on_top": True,         # 窗口置顶（默认开启）
    "auto_refresh": 1,             # 资源管理器刷新：0=从不 1=每成功一个 2=队列结束
    "auto_clear_on_drop": True,    # 拖入新文件时自动清除已完成的队列和日志
    "external_tool_enable": False, # 预留：外部工具辅助解包（默认关闭）
    "external_tool_path": "",      # 预留：外部工具可执行文件路径
    "external_tool_args": "",      # 预留：外部工具命令行参数模板
    "recycle_bin": True,           # 删除压缩包时放进回收站（False = 彻底删除）
    "overwrite": True,             # 目标文件夹已有同名文件时覆盖
    "keep_on_warning": True,       # 解压工具返回"警告"时保留压缩包不删除
    "known_passwords": [],         # 记住的成功密码（最近成功在前）
    "password_file": "passwords.txt",
    "engine_bandizip": "",         # 自定义 bz.exe 路径（留空自动查找）
    "engine_7z": "",               # 自定义 7z.exe 路径
}

LOG_FILE_NAME = "运行日志.txt"


# ---------------------------------------------------------------- 路径 / 配置

def _is_frozen() -> bool:
    return bool(getattr(sys, "frozen", False))


def _app_root() -> Path:
    """程序自身所在目录（冻结后为 exe 所在目录）。"""
    if _is_frozen():
        return Path(sys.executable).resolve().parent
    return Path(__file__).resolve().parent


def _res_root() -> Path:
    """打包后的临时资源目录（PyInstaller onefile 为 _MEIPASS）。"""
    return Path(getattr(sys, "_MEIPASS", _app_root()))


def _pick_data_dir() -> Path:
    """配置文件优先放在程序目录（绿色便携）；不可写时退回 %APPDATA%。"""
    root = _app_root()
    try:
        probe = root / ".write_probe"
        probe.write_bytes(b"0")
        probe.unlink()
        return root
    except OSError:
        pass
    base = Path(os.environ.get("APPDATA") or Path.home()) / APP_NAME
    try:
        base.mkdir(parents=True, exist_ok=True)
    except OSError:
        base = Path.home()
    return base


class SettingsStore:
    """settings.json 读写（原子写入）。"""

    def __init__(self, directory: Optional[Path] = None):
        self.dir = directory or _pick_data_dir()
        self.path = self.dir / "settings.json"
        self.data = dict(DEFAULT_SETTINGS)
        self.load()

    # -- 读 --
    def load(self) -> None:
        try:
            if self.path.is_file():
                raw = self.path.read_text(encoding="utf-8")
                loaded = json.loads(raw)
                if isinstance(loaded, dict):
                    for key in DEFAULT_SETTINGS:
                        if key in loaded:
                            self.data[key] = loaded[key]
        except (OSError, ValueError):
            pass
        if not isinstance(self.data.get("known_passwords"), list):
            self.data["known_passwords"] = []

    # -- 写 --
    def save(self) -> None:
        try:
            self.dir.mkdir(parents=True, exist_ok=True)
            tmp = self.path.with_name(self.path.name + ".tmp")
            tmp.write_text(
                json.dumps(self.data, ensure_ascii=False, indent=2),
                encoding="utf-8",
            )
            os.replace(tmp, self.path)
        except OSError:
            pass

    # -- 便捷属性 --
    @property
    def strong_mode(self) -> bool:
        return bool(self.data.get("strong_mode"))

    @property
    def recycle_bin(self) -> bool:
        return bool(self.data.get("recycle_bin", True))

    @property
    def overwrite(self) -> bool:
        return bool(self.data.get("overwrite", True))

    @property
    def keep_on_warning(self) -> bool:
        return bool(self.data.get("keep_on_warning", True))

    @property
    def known_passwords(self) -> List[str]:
        value = self.data.get("known_passwords") or []
        return [str(x) for x in value if isinstance(x, str) and x]

    @property
    def password_file(self) -> Path:
        raw = str(self.data.get("password_file") or "passwords.txt")
        path = Path(raw)
        return path if path.is_absolute() else self.dir / raw

    def remember_password(self, password: str) -> None:
        if not password:
            return
        known = [p for p in self.known_passwords if p != password]
        known.insert(0, password)
        self.data["known_passwords"] = known[:30]
        self.save()


# ---------------------------------------------------------------- 日志

class RunLogger:
    """简单文本日志，写不了就静默忽略。"""

    MAX_BYTES = 5 * 1024 * 1024

    def __init__(self, directory: Path):
        self.path = directory / LOG_FILE_NAME
        self._lock = threading.Lock()
        try:
            if self.path.is_file() and self.path.stat().st_size > self.MAX_BYTES:
                self.path.write_text("", encoding="utf-8")
        except OSError:
            pass

    def write(self, text: str) -> None:
        line = f"[{time.strftime('%Y-%m-%d %H:%M:%S')}] {text}\n"
        with self._lock:
            try:
                with open(self.path, "a", encoding="utf-8", errors="replace") as fp:
                    fp.write(line)
            except OSError:
                pass

    def clear(self) -> None:
        """清空磁盘日志文件。"""
        with self._lock:
            try:
                self.path.write_text("", encoding="utf-8")
            except OSError:
                pass


# ---------------------------------------------------------------- 文件类型判断

def sniff_kind(path: Path) -> str:
    """按文件头识别真实格式，返回 zip/rar/7z/gzip/bzip2/xz/cab/zstd/tar/''。"""
    try:
        with open(path, "rb") as fp:
            head = fp.read(560)
    except OSError:
        return ""
    if head.startswith(b"PK\x03\x04") or head.startswith(b"PK\x05\x06") or head.startswith(b"PK\x07\x08"):
        return "zip"
    if head.startswith(b"Rar!\x1a\x07\x01\x00") or head.startswith(b"Rar!\x1a\x07\x00"):
        return "rar"
    if head.startswith(b"7z\xbc\xaf\x27\x1c"):
        return "7z"
    if head.startswith(b"\x1f\x8b"):
        return "gzip"
    if head.startswith(b"BZh"):
        return "bzip2"
    if head.startswith(b"\xfd7zXZ\x00"):
        return "xz"
    if head.startswith(b"MSCF"):
        return "cab"
    if head.startswith(b"\x28\xb5\x2f\xfd"):
        return "zstd"
    if len(head) >= 262 and head[257:262] == b"ustar":
        return "tar"
    return ""


def kind_from_ext(path: Path) -> str:
    ext = path.suffix.lower()
    return {
        ".zip": "zip", ".rar": "rar", ".7z": "7z", ".tar": "tar",
        ".gz": "gzip", ".tgz": "gzip", ".bz2": "bzip2", ".tbz": "bzip2",
        ".tbz2": "bzip2", ".xz": "xz", ".txz": "xz", ".cab": "cab",
        ".zst": "zstd",
    }.get(ext, "")


def split_volume_info(path: Path):
    """拆分带编号文件名，返回 (stem, number, tail)；无编号返回 None。

    支持 xxxx.001 / xxxx.001删 / asd.001.jpg / asd.002.MP3。
    注意：这里只解析"文件名长得像编号文件"，**不判断它是否真是分卷**；
    真分卷由 find_volume_group 用同目录/同批的组证据确认。
    """
    match = NUMBERED_RE.match(path.name)
    if not match:
        return None
    return match.group("stem"), match.group("num"), match.group("tail") or ""


def _folder_key(path: Path) -> str:
    try:
        return str(path.parent.resolve()).lower()
    except OSError:
        return str(path.parent).lower()


def volume_group_key(path: Path):
    """同一组分卷的稳定标识（同目录 + 同名干 + 同号码宽度）。

    不含 tail：asd.001.jpg 与 asd.002.MP3 尾巴不同但属于同一组。
    """
    info = split_volume_info(path)
    if info is None:
        return None
    stem, number, _tail = info
    return _folder_key(path), stem.lower(), len(number)


def find_volume_group(path: Path, batch_paths=()) -> List[Path]:
    """找出 path 所在的分卷组（至少 2 个不同编号），按编号排序返回。

    组证据来源：path 的同目录文件 + 本次拖拽的同批文件。两者取并集，
    只保留与 path 同目录、同 stem、同号码宽度的其它编号文件。
    单个 asd.001.jpg（没有 asd.002.* 同伴）不会构成组。
    """
    info = split_volume_info(path)
    if info is None:
        return []
    stem, number, _tail = info
    width = len(number)
    folder = _folder_key(path)

    members: dict = {number: path}
    pool: List[Path] = []
    try:
        pool.extend(p for p in path.parent.iterdir() if p.is_file())
    except OSError:
        pass
    for item in batch_paths:
        p = Path(str(item).strip().strip('"'))
        if p.is_file() and _folder_key(p) == folder:
            pool.append(p)

    for candidate in pool:
        if _folder_key(candidate) != folder:
            continue
        other = split_volume_info(candidate)
        if other is None:
            continue
        other_stem, other_num, _ = other
        if other_stem.lower() != stem.lower() or len(other_num) != width:
            continue
        if other_num == number:
            continue
        members.setdefault(other_num, candidate)

    if len(members) < 2:
        return []
    return [members[key] for key in sorted(members)]


def resolve_archive_path(path: Path) -> Path:
    """把分卷的任意一卷，解析成"应当交给解压工具的那一卷"。

    · xxxx.001/.002/... 这种按 001 起始的系统（7-Zip 系）：统一用 .001；
    · xxxx.z01 / xxxx.part1.rar 这种（Bandizip/WinRAR 系）：用主卷
      xxxx.zip / xxxx.rar，用子卷是解不开的（实测 bz.exe 用 vol.z01 会失败）。
    """
    name = path.name
    low = name.lower()

    # xxxx.z01 / xxxx.z02 ... -> xxxx.zip / xxxx.7z
    match = re.match(r"^(?P<stem>.+)\.z\d{2,3}$", low)
    if match:
        stem = name[: len(match.group("stem"))]
        for ext in (".zip", ".7z"):
            main = path.with_name(stem + ext)
            if main.is_file():
                return main
        return path

    # xxxx.part1.rar / xxxx.part01.rar -> 就是这一卷
    if re.match(r"^.+(\.part\d+)?\.rar$", low):
        part = re.match(r"^(?P<base>.+)\.part\d+\.rar$", name, re.IGNORECASE)
        if part:
            # WinRAR 用 part1 开始，Bandizip 生成的 .rar 分卷也是 part1 起始
            total = re.match(r"^(?P<stem>.+)\.part(?P<num>\d+)\.rar$", name, re.IGNORECASE)
            if total and total.group("num") not in ("1", "01", "001"):
                first_num = total.group("num")
                width = len(first_num)
                first = path.with_name(f"{total.group('stem')}.part{1:0{width}d}.rar")
                if first.is_file():
                    return first
        return path

    # 带编号文件：先找同组，用组里编号最小的那一卷作为首卷交给解压工具。
    # 尾巴可以不同（asd.001.jpg / asd.002.MP3），所以按组证据而非拼文件名。
    group = find_volume_group(path)
    if group:
        return group[0]
    return path


def is_probably_archive(path: Path) -> bool:
    """按后缀判断是否压缩包（需求约定的判定口径）。

    注意：这里刻意只看后缀。像 1.txt 这种"真实是 zip 但后缀不对"的文件，
    按需求应由"强转模式"去追加后缀后尝试，而不是在普通模式下被解压。
    """
    # 分卷号后带额外字符时后缀不是标准扩展名（如 1.001删），需靠分卷识别
    return path.suffix.lower() in ARCHIVE_EXTS or split_volume_info(path) is not None


def is_split_volume(path: Path) -> bool:
    """是否确属分卷组（至少两个同 stem 不同编号的文件，且文件头是压缩格式）。

    单个 asd.001.jpg 若无同伴、或文件头不是压缩包，都不算分卷。
    """
    if not find_volume_group(path):
        return False
    return header_is_archive(path)


def header_is_archive(path: Path) -> bool:
    """文件头是否是已知压缩格式。

    Bandizip 会把任意 xxxx.001 当作 "Split" 裸流"成功"解出一个同名文件，
    这不等于它真的是压缩包。纯数字分卷必须靠文件头确认格式。
    """
    return bool(sniff_kind(path))


def _human_size(num: int) -> str:
    value = float(num)
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if value < 1024 or unit == "TB":
            return f"{value:.1f} {unit}" if unit != "B" else f"{int(value)} B"
        value /= 1024
    return f"{num} B"


# ---------------------------------------------------------------- 密码

def load_password_file(path: Path) -> List[str]:
    """读取密码 txt（一行一个；空行与 # 开头的行忽略），自动兼容 UTF-8/GBK。"""
    if not path.is_file():
        return []
    try:
        raw = path.read_bytes()
    except OSError:
        return []
    text = None
    for encoding in ("utf-8-sig", "gb18030", "utf-16"):
        try:
            text = raw.decode(encoding)
            break
        except UnicodeDecodeError:
            continue
    if text is None:
        text = raw.decode("utf-8", "replace")

    passwords: List[str] = []
    for line in text.splitlines():
        item = line.strip().lstrip("\ufeff")
        if not item or item.startswith("#"):
            continue
        passwords.append(item)
    return passwords


def build_candidates(passwords: Sequence[str], known: Sequence[str]) -> List[str]:
    """候选密码顺序：空密码 > 上次成功 > 已记住的成功密码 > 密码组。

    空密码必须排第一：Bandizip 对无密码压缩包传任何密码都会返回成功，
    若先试上次成功的密码，无密码文件会被误记成"用了那个密码"。
    """
    seen = {""}
    ordered = [""]
    for item in list(known) + list(passwords):
        if not item or item in seen:
            continue
        seen.add(item)
        ordered.append(item)
    return ordered


def display_password(password: str) -> str:
    """日志里显示完整密码（按要求不做脱敏）。"""
    return password if password else "空密码"


# ---------------------------------------------------------------- 命令行引擎

def _tail(text: str, limit: int = 600) -> str:
    text = (text or "").strip()
    if len(text) <= limit:
        return text
    return "…" + text[-limit:]


class CliEngine:
    """命令行解压引擎的公共部分（进程管理 / 取消 / 隐藏窗口）。"""

    name = "命令行引擎"
    exe: Path

    def __init__(self, exe: Path):
        self.exe = Path(exe)
        self._proc: Optional[subprocess.Popen] = None
        self._lock = threading.Lock()

    def cancel(self) -> None:
        with self._lock:
            proc = self._proc
        if proc is not None and proc.poll() is None:
            try:
                proc.kill()
            except OSError:
                pass

    def _run(self, args: Sequence[str]) -> Tuple[int, str]:
        flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
        proc = subprocess.Popen(
            [str(self.exe), *args],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            creationflags=flags,
        )
        with self._lock:
            self._proc = proc
        try:
            output, _ = proc.communicate()
        finally:
            with self._lock:
                self._proc = None
        return proc.returncode, output.decode("utf-8", "replace")

    def extract(self, archive: Path, out_dir: Path, password: str) -> Tuple[bool, bool, str]:
        raise NotImplementedError


class BandizipEngine(CliEngine):
    """调用 Bandizip 的命令行工具 bz.exe。

    实测（Bandizip 7.37 / bz.exe）：
      · 按文件内容识别格式，压缩包改名成 .rar/.txt 也能解；
      · 密码错误或缺失时立即返回错误码，不会停下来等输入；
      · 密码错误不会留下半成品文件（目录保持为空）；
      · -p:  传空密码是合法用法；
      · 会把任意 xxxx.001 当成 "Split" 裸流"成功"解出一个同名文件，
        所以纯数字分卷必须由调用方先做文件头校验。
    退出码：0 成功；2 解压出错（密码错误/数据损坏）；14 7z 密码错误；17 不是压缩包。
    """

    name = "Bandizip"

    #: 密码类错误码：出现这些绝不判成功
    PASSWORD_CODES = frozenset({2, 14})

    def extract(self, archive: Path, out_dir: Path, password: str) -> Tuple[bool, bool, str]:
        if '"' in password:
            return False, False, "密码包含英文双引号，Bandizip 无法接收，已跳过该密码"

        args = [
            "x",
            f"-p:{password}",
            "-y",
            "-aoa",                     # 覆盖同名文件，绝不弹窗
            f"-o:{out_dir}",
            str(archive),
        ]
        rc, output = self._run(args)
        message = _tail(output)
        if rc == 0:
            return True, False, message

        low = message.lower()
        # 明确的密码问题：直接判失败，不因为目录里有残留就放行
        if rc in self.PASSWORD_CODES or "invalid password" in low or "password is needed" in low:
            return False, False, message or f"Bandizip 退出码 {rc}"

        # 其它错误码：只有当确实解出了内容才降级为"带警告的成功"
        if has_extracted_content(out_dir):
            return True, True, message
        return False, False, message or f"Bandizip 退出码 {rc}"


class SevenZipEngine(CliEngine):
    """调用 7z.exe 解压（可选，仅在装了 7-Zip 时使用）。"""

    name = "7-Zip"

    def extract(self, archive: Path, out_dir: Path, password: str) -> Tuple[bool, bool, str]:
        args = ["x", str(archive), "-o" + str(out_dir), "-y", "-aoa", "-bd", "-sccUTF-8"]
        # 空密码时不传 -p，避免 7-Zip 进入交互式询问（stdin 已指向空设备）
        if password:
            args.append("-p" + password)
        rc, output = self._run(args)
        message = _tail(output)
        if rc == 0:
            return True, False, message
        if rc == 1:
            # 1 = 警告：部分条目被跳过/属性不支持，但仍解出了文件
            return True, True, message
        return False, False, message or f"7-Zip 退出码 {rc}"


def has_extracted_content(directory: Path) -> bool:
    try:
        return any(directory.iterdir())
    except OSError:
        return False


def find_bandizip(custom: str = "") -> Optional[Path]:
    """查找 Bandizip 的 bz.exe（控制台版）。

    查找顺序：自定义路径 -> 程序目录 -> 注册表 -> 卸载信息 -> 常见安装目录。
    注意 Bandizip 的安装目录存在 HKLM\\SOFTWARE\\Bandizip 的 ProgramFolder 值里。
    """
    candidates: List[Path] = []
    if custom:
        candidates.append(Path(custom))
    for base in (_res_root() / "bandizip", _res_root(), _app_root() / "bandizip", _app_root()):
        candidates.append(base / "bz.exe")

    if os.name == "nt":
        try:
            import winreg

            def _add_from_registry(hive, sub, value_names):
                try:
                    with winreg.OpenKey(hive, sub) as key:
                        for name in value_names:
                            try:
                                value, _ = winreg.QueryValueEx(key, name)
                            except OSError:
                                continue
                            if not value:
                                continue
                            path = Path(str(value))
                            candidates.append(path if path.suffix.lower() == ".exe"
                                              else path / "bz.exe")
                except OSError:
                    pass

            for sub in (r"SOFTWARE\Bandizip", r"SOFTWARE\WOW6432Node\Bandizip"):
                _add_from_registry(winreg.HKEY_LOCAL_MACHINE, sub,
                                   ("ProgramFolder", "InstallPath", "ProgramPath", ""))
            _add_from_registry(winreg.HKEY_CURRENT_USER, r"SOFTWARE\Bandizip",
                               ("ProgramFolder", "InstallPath", "ProgramPath"))

            # 卸载信息里的 InstallLocation
            for sub in (
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            ):
                try:
                    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, sub) as root:
                        for index in range(winreg.QueryInfoKey(root)[0]):
                            try:
                                with winreg.OpenKey(root, winreg.EnumKey(root, index)) as item:
                                    try:
                                        display = str(winreg.QueryValueEx(item, "DisplayName")[0])
                                    except OSError:
                                        continue
                                    if "bandizip" not in display.lower():
                                        continue
                                    try:
                                        location = str(winreg.QueryValueEx(item, "InstallLocation")[0])
                                    except OSError:
                                        continue
                                    if location:
                                        candidates.append(Path(location) / "bz.exe")
                            except OSError:
                                continue
                except OSError:
                    pass
        except ImportError:
            pass

    for env in ("ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "LOCALAPPDATA"):
        base = os.environ.get(env)
        if base:
            candidates.append(Path(base) / "Bandizip" / "bz.exe")
    candidates.append(Path.home() / "AppData" / "Local" / "Bandizip" / "bz.exe")

    for item in candidates:
        try:
            if item.is_file():
                return item
        except OSError:
            continue
    return None


def find_7z(custom: str = "") -> Optional[Path]:
    """按优先级查找 7z.exe。"""
    candidates: List[Path] = []
    if custom:
        candidates.append(Path(custom))
    for base in (_res_root() / "7zip", _res_root(), _app_root() / "7zip", _app_root()):
        candidates.extend([base / "7z.exe", base / "7za.exe"])
    for env in ("ProgramFiles", "ProgramFiles(x86)", "ProgramW6432"):
        base = os.environ.get(env)
        if base:
            candidates.append(Path(base) / "7-Zip" / "7z.exe")
            candidates.append(Path(base) / "NanaZip" / "7z.exe")
    for item in candidates:
        try:
            if item.is_file():
                if item.name.lower() in ("7za.exe", "7zr.exe"):
                    return item
                if item.with_name("7z.dll").is_file():
                    return item
        except OSError:
            continue
    return None


def classify_failure(text: str) -> str:
    """把解压工具的报错归类成一句人话。"""
    low = (text or "").lower()
    if "invalid password" in low or "wrong password" in low or "密码错误" in text:
        return "密码错误"
    if "password is needed" in low:
        return "需要密码（当前试的是空密码）"
    if "unknown archive" in low or "cannot open the file as archive" in low \
            or "can not open the file as archive" in low:
        return "不是有效的压缩包（或文件已损坏）"
    if "cannot read archive data" in low:
        return "无法读取压缩包数据（可能缺少分卷）"
    if "crc" in low and "error" in low:
        return "CRC 校验失败（密码错误或文件损坏）"
    if "data error" in low:
        return "数据错误（密码错误或文件损坏）"
    if "unsupported method" in low or "unsupported" in low:
        return "不支持的压缩/加密算法"
    if "headers error" in low:
        return "文件头错误（可能密码错误或已损坏）"
    return "解压失败"


def is_structural_error(reason: str) -> bool:
    """这类错误换密码也没用，应立即停止密码循环。"""
    return reason in (
        "不是有效的压缩包（或文件已损坏）",
        "无法读取压缩包数据（可能缺少分卷）",
        "不支持的压缩/加密算法",
    )


def build_engine(settings: "SettingsStore") -> CliEngine | "PythonEngine":
    """选引擎：Bandizip 优先，其次 7-Zip，最后内置 Python 引擎。"""
    bz = find_bandizip(str(settings.data.get("engine_bandizip") or ""))
    if bz is not None:
        return BandizipEngine(bz)
    seven = find_7z(str(settings.data.get("engine_7z") or ""))
    if seven is not None:
        return SevenZipEngine(seven)
    return PythonEngine()


# ---------------------------------------------------------------- 内置 Python 引擎

class PythonEngine:
    """无 7-Zip 时的备用引擎（zip / tar / gz / bz2 / xz，可选 7z、rar）。"""

    name = "内置 Python 引擎"

    def cancel(self) -> None:
        return None

    def extract(self, archive: Path, out_dir: Path, password: str) -> Tuple[bool, bool, str]:
        kind = sniff_kind(archive) or kind_from_ext(archive)
        try:
            if kind == "zip":
                return self._extract_zip(archive, out_dir, password)
            if kind in ("tar", "gzip", "bzip2", "xz"):
                return self._extract_tar(archive, out_dir, password, kind)
            if kind == "7z":
                return self._extract_7z(archive, out_dir, password)
            if kind == "rar":
                return self._extract_rar(archive, out_dir, password)
            return False, False, f"内置引擎不支持该格式（{kind or '未知'}），请安装 7-Zip"
        except Exception as exc:  # noqa: BLE001 - 兜底，避免中断队列
            return False, False, f"{type(exc).__name__}: {exc}"

    # -- zip --
    def _extract_zip(self, archive: Path, out_dir: Path, password: str):
        if not password:
            try:
                with zipfile.ZipFile(archive) as zf:
                    zf.extractall(out_dir)
                return True, False, ""
            except RuntimeError as exc:
                return False, False, f"需要密码：{exc}"
            except (zipfile.BadZipFile, NotImplementedError) as exc:
                return False, False, f"ZIP 解压失败：{exc}"
        last = ""
        for encoding in ("utf-8", "gb18030"):
            try:
                payload = password.encode(encoding, "ignore")
            except LookupError:
                payload = password.encode("utf-8", "ignore")
            try:
                with zipfile.ZipFile(archive) as zf:
                    zf.extractall(out_dir, pwd=payload)
                return True, False, ""
            except RuntimeError as exc:
                last = str(exc)
            except (zipfile.BadZipFile, NotImplementedError) as exc:
                return False, False, f"ZIP 解压失败：{exc}"
        return False, False, f"密码错误：{last}"

    # -- tar 家族 --
    def _extract_tar(self, archive: Path, out_dir: Path, password: str, kind: str):
        if password:
            return False, False, "内置引擎不支持加密压缩包，请安装 7-Zip"
        try:
            with tarfile.open(archive, "r:*") as tf:
                try:
                    tf.extractall(out_dir, filter="data")
                except TypeError:
                    tf.extractall(out_dir)
            return True, False, ""
        except (tarfile.TarError, OSError, EOFError) as exc:
            last_error = exc
        # 单文件 gzip/bzip2/xz（非 tar 包裹）
        if kind in ("gzip", "bzip2", "xz"):
            try:
                import bz2
                import gzip
                import lzma

                opener = {"gzip": gzip.open, "bzip2": bz2.open, "xz": lzma.open}[kind]
                name = archive.name
                for suffix in (".gz", ".bz2", ".xz", ".tgz", ".tbz", ".txz"):
                    if name.lower().endswith(suffix):
                        name = name[: -len(suffix)]
                        break
                target = out_dir / (name or (archive.stem + ".out"))
                with opener(archive, "rb") as src, open(target, "wb") as dst:
                    shutil.copyfileobj(src, dst, 1024 * 1024)
                return True, False, ""
            except Exception as exc:  # noqa: BLE001
                return False, False, f"{kind} 解压失败：{exc}"
        return False, False, f"解压失败：{last_error}"

    # -- 7z（可选依赖） --
    def _extract_7z(self, archive: Path, out_dir: Path, password: str):
        try:
            import py7zr  # type: ignore
        except ImportError:
            return False, False, "缺少 py7zr，且未找到 7-Zip"
        try:
            with py7zr.SevenZipFile(archive, mode="r", password=password or None) as zf:
                zf.extractall(path=str(out_dir))
            return True, False, ""
        except Exception as exc:  # noqa: BLE001
            return False, False, f"7z 解压失败：{exc}"

    # -- rar（可选依赖） --
    def _extract_rar(self, archive: Path, out_dir: Path, password: str):
        try:
            import rarfile  # type: ignore
        except ImportError:
            return False, False, "缺少 rarfile 且未找到 7-Zip，无法解压 RAR"
        try:
            with rarfile.RarFile(archive) as rf:
                rf.extractall(path=str(out_dir), pwd=password or None)
            return True, False, ""
        except Exception as exc:  # noqa: BLE001
            return False, False, f"RAR 解压失败：{exc}"


# ---------------------------------------------------------------- 文件系统操作

STAGE_PREFIX = ".auto_unzip_"
MOVE_FAILED_DIR_NAME = "移动失败"   # 移动失败时暂存目录的可读名称
_STAGE_COUNTER = itertools.count()


def rename_failed_stage(stage: Path, parent: Path) -> Path:
    """把"解压成功但移动失败"的暂存目录改成易识别的名字。

    默认叫"移动失败"，已存在则依次用"移动失败(2)"、"移动失败(3)"…，
    避免覆盖之前失败留下的数据。
    """
    target = parent / MOVE_FAILED_DIR_NAME
    number = 2
    while target.exists():
        target = parent / f"{MOVE_FAILED_DIR_NAME}({number})"
        number += 1
    try:
        stage.rename(target)
        return target
    except OSError:
        return stage


def make_stage_dir(parent: Path) -> Optional[Path]:
    """在 parent 下建一个临时解压目录。

    刻意不用 tempfile.mkdtemp：在部分 Windows 环境下它会给目录带上受限 DACL，
    导致后续写入被拒绝。这里用普通 mkdir 并自带重试避让。
    """
    stamp = f"{os.getpid()}_{int(time.time() * 1000)}"
    for _ in range(50):
        candidate = parent / f"{STAGE_PREFIX}{stamp}_{next(_STAGE_COUNTER)}"
        try:
            candidate.mkdir()
            return candidate
        except FileExistsError:
            continue
        except OSError:
            return None
    return None


def clear_dir(directory: Path) -> None:
    """清空目录内容（保留目录本身）。"""
    try:
        children = list(directory.iterdir())
    except OSError:
        return
    for child in children:
        try:
            if child.is_dir():
                shutil.rmtree(child, ignore_errors=True)
            else:
                child.unlink()
        except OSError:
            pass


def merge_tree(src: Path, dst: Path, overwrite: bool) -> Optional[str]:
    """把 src 下的内容合并进 dst（同一分卷内是重命名，不做真实拷贝）。"""
    try:
        for entry in list(src.iterdir()):
            target = dst / entry.name
            if entry.is_dir():
                if target.exists() and not target.is_dir():
                    if not overwrite:
                        continue
                    target.unlink()
                target.mkdir(parents=True, exist_ok=True)
                error = merge_tree(entry, target, overwrite)
                if error:
                    return error
                try:
                    entry.rmdir()
                except OSError:
                    pass
            else:
                if target.exists():
                    if not overwrite:
                        continue
                    if target.is_dir():
                        shutil.rmtree(target, ignore_errors=True)
                    else:
                        target.unlink()
                shutil.move(str(entry), str(target))
    except OSError as exc:
        return str(exc)
    return None


# -- 回收站（不额外依赖 winshell）--
FO_DELETE = 3
FOF_SILENT = 0x0004
FOF_NOCONFIRMATION = 0x0010
FOF_ALLOWUNDO = 0x0040
FOF_NOERRORUI = 0x0400


class _SHFILEOPSTRUCTW:
    """延迟构造，避免非 Windows 环境 import ctypes.wintypes 失败。"""

    struct = None


def _shfileopstruct():
    if _SHFILEOPSTRUCTW.struct is not None:
        return _SHFILEOPSTRUCTW.struct
    import ctypes

    class SHFILEOPSTRUCTW(ctypes.Structure):
        _fields_ = (
            ("hwnd", ctypes.c_void_p),
            ("wFunc", ctypes.c_uint),
            ("pFrom", ctypes.c_wchar_p),
            ("pTo", ctypes.c_wchar_p),
            ("fFlags", ctypes.c_ushort),
            ("fAnyOperationsAborted", ctypes.c_int),
            ("hNameMappings", ctypes.c_void_p),
            ("lpszProgressTitle", ctypes.c_wchar_p),
        )

    _SHFILEOPSTRUCTW.struct = SHFILEOPSTRUCTW
    return SHFILEOPSTRUCTW


def recycle_paths(paths: Sequence[str]) -> Optional[str]:
    """删除到回收站。成功返回 None，失败返回错误描述。"""
    if os.name != "nt":
        return "仅 Windows 支持回收站"
    import ctypes

    payload = "\0".join(str(p) for p in paths) + "\0\0"
    op = _shfileopstruct()()
    op.hwnd = None
    op.wFunc = FO_DELETE
    op.pFrom = payload
    op.pTo = None
    op.fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
    try:
        shell32 = ctypes.windll.shell32
        shell32.SHFileOperationW.argtypes = [ctypes.POINTER(_shfileopstruct())]
        shell32.SHFileOperationW.restype = ctypes.c_int
        result = shell32.SHFileOperationW(ctypes.byref(op))
    except Exception as exc:  # noqa: BLE001
        return f"{type(exc).__name__}: {exc}"
    if result != 0:
        return f"SHFileOperation 返回 {result}"
    if op.fAnyOperationsAborted:
        return "删除被中止"
    return None


def delete_file(path: Path, recycle: bool) -> str:
    """删除单个文件，返回错误描述（成功为空字符串）。"""
    try:
        if not path.exists():
            return ""
    except OSError:
        return ""
    if recycle:
        error = recycle_paths([str(path)])
        if error is None:
            return ""
    try:
        path.unlink()
        return ""
    except OSError as exc:
        return str(exc)


# ---------------------------------------------------------------- 处理核心

@dataclass
class FileReport:
    path: Path
    status: str      # success / skipped / failed / cancelled
    detail: str = ""

    @property
    def status_text(self) -> str:
        return {
            "success": "成功",
            "skipped": "跳过",
            "failed": "失败",
            "cancelled": "已取消",
        }.get(self.status, self.status)


class Processor:
    """单个文件从"判断 -> 试密码 -> 解压 -> 合并 -> 删源"的完整流程。"""

    def __init__(
        self,
        *,
        engine,
        settings: SettingsStore,
        log: Callable[[str], None],
        abort: Callable[[], bool],
        password_provider: Callable[[], List[str]],
        on_password_success: Optional[Callable[[str], None]] = None,
    ):
        self.engine = engine
        self.settings = settings
        self.log = log
        self._abort = abort
        self._passwords = password_provider
        self._on_password_success = on_password_success
        self.last_extraction_failed = False

    # ---- 对外入口 ----
    def process_one(self, path: Path, batch_paths=()) -> FileReport:
        path = Path(path)
        try:
            if not path.is_file():
                self.log(f"  · 跳过：文件不存在 -> {path}")
                return FileReport(path, "skipped", "文件不存在")

            size = _human_size(path.stat().st_size)
            self.log(f"■ {path.name}  ({size})")

            # 1) 先找分卷组证据（同目录 + 本批拖拽文件）
            group = find_volume_group(path, batch_paths)
            if group:
                first = group[0]
                self.log(f"  · 识别为分卷组：{len(group)} 卷，首卷 {first.name}")
                # 首卷文件头必须真是压缩格式：Bandizip 会把任意 .001 当裸流"成功"
                if not header_is_archive(first):
                    self.log("  · 首卷文件头不是压缩格式，不是有效分卷")
                else:
                    # 后缀被改的分卷（如 my.001.mp4/my.002.png）Bandizip 按错格式
                    # 解析会失败。临时改成标准 .001/.002 后缀再解压，结束后还原。
                    report = self._process_volume_group(group, display=path)
                    if report.status == "success":
                        return report
                    self.log("  · 按分卷解压未成功，改按单个文件尝试")

            # 2) 按单个文件尝试：先把 .z01 / .part1.rar 这类解析到主卷，
            #    再按后缀/内容识别；不是无脑试压
            target = resolve_archive_path(path)
            if target != path:
                self.log(f"  · 解析到主卷：{target.name}")
            if is_probably_archive(target):
                report = self._process_archive(target, display=path)
                if report.status == "success":
                    return report
                if not self.settings.strong_mode:
                    return report

            # 3) 单文件也失败：才轮到强转 / 跳过
            if not self.settings.strong_mode:
                self.log("  · 跳过：不是可解压文件（强转模式未开启）")
                return FileReport(path, "skipped", "非压缩文件，强转模式未开启")

            return self._process_strong(path)
        except Exception as exc:  # noqa: BLE001
            self.log("  ! 处理异常：\n" + traceback.format_exc(limit=4))
            return FileReport(path, "failed", f"{type(exc).__name__}: {exc}")

    # ---- 普通压缩包 / 强转模式 ----
    def _process_volume_group(self, group: List[Path], display: Path) -> FileReport:
        """解压分卷组：临时改成标准 .001/.002 后缀，骗过 Bandizip 的格式识别。

        后缀被改的分卷（如 my.001.mp4 / my.002.png）文件头是真的 7z/zip/rar，
        但 Bandizip 按 .mp4/.png 解析会报"未知格式"。改成标准数字后缀后它就能
        正确识别为分卷流。解压结束（成功会删掉分卷）后还原未删除的文件名。
        """
        if not group:
            return FileReport(display, "failed", "空分卷组")

        first_info = split_volume_info(group[0])
        stem_text = first_info[0] if first_info else group[0].stem
        folder = group[0].parent
        # 统一保存 (改名后的路径, 原路径)，便于 finally 还原
        renamed: List[Tuple[Path, Path]] = []
        try:
            # 先都改成临时名，避免改名过程中与同目录其它文件冲突
            prepared: List[Tuple[Path, Path, str]] = []  # (临时路径, 原路径, 标准名)
            for index, member in enumerate(group, start=1):
                info = split_volume_info(member)
                number = info[1] if info else f"{index:03d}"
                width = len(number)
                std_name = f"{stem_text}.{int(number):0{width}d}"
                tmp_name = f"{std_name}.__tmp{next(_STAGE_COUNTER)}"
                tmp_path = member.with_name(tmp_name)
                os.rename(member, tmp_path)
                renamed.append((tmp_path, member))
                prepared.append((tmp_path, member, std_name))

            # 再把临时名改成标准名（此时标准名已空出）
            final_paths: List[Path] = []
            for tmp_path, _original, std_name in prepared:
                final = tmp_path.with_name(std_name)
                os.rename(tmp_path, final)
                final_paths.append(final)
                # 更新映射：现在 final 才是需要还原的
                renamed.remove((tmp_path, _original))
                renamed.append((final, _original))

            report = self._process_archive(final_paths[0], display=display)
            return report
        except OSError as exc:
            return FileReport(display, "failed", f"分卷改名失败：{exc}")
        finally:
            # 还原仍存在的改名文件（成功解压后压缩包已被删除，自然不存在）
            for renamed_path, original in reversed(renamed):
                if renamed_path.exists() and not original.exists():
                    try:
                        os.rename(renamed_path, original)
                    except OSError:
                        pass

    def _process_archive(self, archive: Path, display: Path) -> FileReport:
        ok, _warning, detail = self._extract_and_finish(archive)
        if ok:
            return FileReport(display, "success", detail)
        self.log(f"  · 跳过该文件：{detail}")
        return FileReport(display, "failed", detail)

    def _process_strong(self, path: Path) -> FileReport:
        """强转模式：依次追加 .zip / .rar / .7z 后尝试解压。"""
        for suffix in STRONG_SUFFIXES:
            if self._abort():
                return FileReport(path, "cancelled", "已取消")
            candidate = path.with_name(path.name + suffix)
            if candidate.exists():
                self.log(f"  · 尝试 {suffix}：同名文件已存在，跳过该后缀")
                continue
            try:
                os.rename(path, candidate)
            except OSError as exc:
                self.log(f"  · 尝试 {suffix}：改名失败（{exc}）")
                continue

            self.log(f"  · 按 {suffix} 解析（{candidate.name}）")

            try:
                ok, _warning, detail = self._extract_and_finish(candidate)
            except Exception as exc:  # noqa: BLE001
                ok, detail = False, f"{type(exc).__name__}: {exc}"

            # 解压本身成功、只是移动失败时，不要再试其它后缀：
            # 否则同一个包会被解四次，生成多个"移动失败"目录
            move_failed = detail.startswith("移动失败：")

            # 没被删除（失败 / 仅警告）就还原原文件名
            if candidate.exists():
                try:
                    os.rename(candidate, path)
                except OSError as exc:
                    self.log(f"  ! 无法还原文件名：{exc}")
                    return FileReport(path, "failed", f"无法还原文件名：{exc}")

            if ok:
                return FileReport(path, "success", detail)
            if move_failed:
                self.log("  · 解压成功但移动失败，停止尝试其它后缀")
                return FileReport(path, "failed", detail)

        self.log("  · 三种后缀均尝试失败，已跳过（文件名已还原）")
        return FileReport(path, "skipped", "三种后缀尝试均失败")

    # ---- 核心：试密码 + 解压 + 合并 + 删除 ----
    def _extract_and_finish(self, archive: Path) -> Tuple[bool, bool, str]:
        parent = archive.parent
        stage = make_stage_dir(parent)
        if stage is None:
            return False, False, f"无法在 {parent} 创建临时目录（可能无写权限）"

        candidates = build_candidates(self._passwords(), self.settings.known_passwords)
        self.log(f"  · 候选密码 {len(candidates)} 个（首个为空密码）")

        found = False
        warning = False
        success_password = ""
        message = ""
        reasons: List[str] = []

        for index, password in enumerate(candidates, start=1):
            if self._abort():
                shutil.rmtree(stage, ignore_errors=True)
                return False, False, "已取消"
            ok, warn, msg = self.engine.extract(archive, stage, password)
            if ok:
                found = True
                warning = warn
                success_password = password
                message = msg
                break
            message = msg
            reason_i = classify_failure(msg)
            reasons.append(reason_i)
            self.log(f"    - 第 {index} 个密码（{display_password(password)}）失败：{reason_i}")
            clear_dir(stage)

            # 结构性错误（未知格式/文件损坏/数据损坏）：换密码也没用，
            # 立即停止后续密码尝试，避免 Bandizip 反复弹"未知文件格式"对话框
            if is_structural_error(reason_i):
                self.log("    - 结构性错误，停止尝试其余密码")
                break

        if not found:
            shutil.rmtree(stage, ignore_errors=True)
            # 优先报"有信息量"的原因：能说明是密码问题就别只说格式问题
            for key in ("密码错误", "需要密码", "不是有效的压缩包",
                        "无法读取压缩包数据", "不支持的压缩/加密算法", "CRC 校验失败"):
                if any(key in item for item in reasons):
                    reason = key
                    break
            else:
                reason = reasons[-1] if reasons else "所有候选密码均失败"
            tried_count = index if reasons else 0
            return False, False, f"{reason}（已尝试 {tried_count} 个密码）"
        if success_password:
            self.log(f"  · 解压成功（密码：{display_password(success_password)}）")
        else:
            self.log("  · 解压成功（无密码）")
        if success_password and self._on_password_success:
            self._on_password_success(success_password)

        error = merge_tree(stage, parent, self.settings.overwrite)
        if error:
            failed_dir = rename_failed_stage(stage, parent)
            self.log(f"  ! 移动到目标文件夹失败：{error}")
            self.log(f"  · 解压出的内容已保留在：{failed_dir.name}")
            return False, False, f"移动失败：{error}（内容保留在 {failed_dir.name}）"
        shutil.rmtree(stage, ignore_errors=True)

        if warning and self.settings.keep_on_warning:
            self.log("  · 解压工具报告警告，压缩包已保留")
            return True, True, "解压完成（有警告，压缩包保留）"

        error_text = self._delete_archive(archive)
        if error_text:
            self.log(f"  ! 删除压缩包失败：{error_text}")
            return True, False, f"解压完成，但删除压缩包失败：{error_text}"

        self.log("  · 已删除压缩包")
        return True, False, "解压完成，已删除压缩包"

    # ---- 删除压缩包（含分卷）----
    def _delete_archive(self, archive: Path) -> str:
        targets = [archive, *self._volume_siblings(archive)]
        # 去重并保序
        seen = set()
        unique: List[Path] = []
        for item in targets:
            key = str(item).lower()
            if key in seen:
                continue
            seen.add(key)
            unique.append(item)

        errors: List[str] = []
        for item in unique:
            error = delete_file(item, self.settings.recycle_bin)
            if error:
                errors.append(f"{item.name}: {error}")
        return "; ".join(errors)

    @staticmethod
    def _volume_siblings(archive: Path) -> List[Path]:
        """找出与 archive 属于同一组的分卷文件。"""
        name = archive.name
        folder = archive.parent
        found: List[Path] = []

        # 形式一：xxxx.001 / xxxx.002（含 xxxx.001删、asd.001.jpg/asd.002.MP3 变体）
        group = find_volume_group(archive)
        if group:
            found.extend(item for item in group if item != archive)
            return found

        # 形式二：xxxx.zip + xxxx.z01 / xxxx.z02 ...（zip 分卷）
        if archive.suffix.lower() in (".zip", ".7z"):
            stem = archive.stem
            number = 1
            while number < 10000:
                sibling = folder / f"{stem}.z{number:02d}"
                if sibling.is_file():
                    found.append(sibling)
                    number += 1
                    continue
                break
            return found

        # 形式三：xxxx.part1.rar / xxxx.part2.rar ...
        match = re.match(r"^(?P<stem>.+)\.part(?P<num>\d+)\.rar$", name, re.IGNORECASE)
        if match:
            stem = match.group("stem")
            width = len(match.group("num"))
            number = 1
            while number < 10000:
                sibling = folder / f"{stem}.part{number:0{width}d}.rar"
                if sibling.is_file():
                    if sibling != archive:
                        found.append(sibling)
                    number += 1
                    continue
                break
            return found

        return found


# ---------------------------------------------------------------- 图形界面

FONT_UI = ("Microsoft YaHei UI", 9)
FONT_TITLE = ("Microsoft YaHei UI", 10, "bold")
FONT_DROP = ("Microsoft YaHei UI", 10)
DROP_BG = "#f2f6f9"


class SettingsPanel(ttk.Frame):
    """密码组设置面板（可内嵌到主窗口，内容与原先的弹窗完全一致）。"""

    def __init__(self, master, app: "App", on_close=None):  # noqa: ANN001
        super().__init__(master, padding=12)
        self.app = app
        self.on_close = on_close

        self.var_recycle = tk.BooleanVar(value=app.settings.recycle_bin)
        self.var_overwrite = tk.BooleanVar(value=app.settings.overwrite)
        self.var_keep_warn = tk.BooleanVar(value=app.settings.keep_on_warning)
        self.var_clear_on_drop = tk.BooleanVar(
            value=bool(app.settings.data.get("auto_clear_on_drop", True))
        )
        self.var_external_tool = tk.BooleanVar(
            value=bool(app.settings.data.get("external_tool_enable", False))
        )

        path_text = str(app.settings.password_file)
        ttk.Label(
            self,
            text=f"密码文件：{path_text}",
            font=FONT_UI,
            wraplength=820,
            justify="left",
        ).pack(anchor="w")
        ttk.Label(
            self,
            text="一行一个密码；空行与 # 开头的行会被忽略；文件自动兼容 UTF-8 / GBK。",
            foreground="#666666",
            font=FONT_UI,
        ).pack(anchor="w", pady=(2, 6))

        editor_frame = ttk.Frame(self)
        editor_frame.pack(fill="both", expand=True)
        self.text = ScrolledText(editor_frame, height=5, font=("Consolas", 10), wrap="none")
        self.text.pack(fill="both", expand=True)
        self._reload_text()

        options = ttk.LabelFrame(self, text=" 其它选项 ", padding=6)
        options.pack(fill="x", pady=(8, 0))
        ttk.Checkbutton(options, text="删除压缩包时放进回收站（取消勾选 = 彻底删除）",
                        variable=self.var_recycle).pack(anchor="w")
        ttk.Checkbutton(options, text="目标文件夹已有同名文件时覆盖（取消勾选 = 跳过同名）",
                        variable=self.var_overwrite).pack(anchor="w")
        ttk.Checkbutton(options, text="解压工具报告警告时保留压缩包（更安全，建议勾选）",
                        variable=self.var_keep_warn).pack(anchor="w")
        ttk.Checkbutton(options, text="拖入新文件时自动清除之前已完成的队列和日志（默认勾选）",
                        variable=self.var_clear_on_drop).pack(anchor="w")

        # ---- 预留：外部工具辅助解包（解除伪装 / 特定加密压缩）----
        ext_row = ttk.Frame(options)
        ext_row.pack(fill="x", pady=(4, 0))
        ttk.Checkbutton(ext_row, text="启用外部工具辅助解包（预留功能，默认关闭）",
                        variable=self.var_external_tool).pack(side="left")
        ttk.Button(ext_row, text="外部工具设置…",
                   command=self._open_external_tool_config).pack(side="right")

        known = app.settings.known_passwords
        known_row = ttk.Frame(options)
        known_row.pack(fill="x", pady=(6, 0))
        ttk.Label(
            known_row,
            text=f"已记住的成功密码：{len(known)} 个",
            foreground="#666666",
            font=FONT_UI,
        ).pack(side="left")
        ttk.Button(known_row, text="清除已记住的密码", command=self._clear_known).pack(side="right")

        buttons = ttk.Frame(self)
        buttons.pack(fill="x", pady=(10, 0))
        if self.on_close:
            ttk.Button(buttons, text="收起", command=self.on_close).pack(side="right")
        ttk.Button(buttons, text="保存", command=self._save).pack(side="right", padx=(0, 8))

    def _reload_text(self) -> None:
        self.text.delete("1.0", "end")
        try:
            self.text.insert("1.0", self.app.settings.password_file.read_text(encoding="utf-8-sig"))
        except OSError:
            pass

    def _clear_known(self) -> None:
        self.app.settings.data["known_passwords"] = []
        self.app.settings.save()
        messagebox.showinfo("提示", "已清除记住的成功密码。", parent=self)

    def _open_external_tool_config(self) -> None:
        """预留：外部工具（解除伪装 / 特定软件加密压缩）的配置入口。

        当前版本只提供设置项与提示，不执行任何外部程序；即使勾选启用也不会
        改变现有解压流程。后续可在此填入具体工具路径与参数模板。
        """
        messagebox.showinfo(
            "外部工具辅助解包（预留）",
            "此功能为预留入口，当前版本暂不执行任何外部程序。\n\n"
            "设计用途：当常规解压与强转都失败时，先把文件复制到独立文件夹，\n"
            "再调用其它工具逐步解除伪装或处理特定软件生成的加密压缩包。\n\n"
            "现在即使勾选「启用」也不会有任何实际操作，不影响现有功能。",
            parent=self,
        )

    def _save(self) -> None:
        content = self.text.get("1.0", "end-1c")
        lines = [line.rstrip() for line in content.splitlines()]
        payload = "\n".join(lines).strip("\n")
        if payload:
            payload += "\n"
        try:
            self.app.settings.password_file.parent.mkdir(parents=True, exist_ok=True)
            self.app.settings.password_file.write_text(payload, encoding="utf-8")
        except OSError as exc:
            messagebox.showerror("保存失败", f"无法写入密码文件：\n{exc}", parent=self)
            return

        self.app.settings.data["recycle_bin"] = bool(self.var_recycle.get())
        self.app.settings.data["overwrite"] = bool(self.var_overwrite.get())
        self.app.settings.data["keep_on_warning"] = bool(self.var_keep_warn.get())
        self.app.settings.data["auto_clear_on_drop"] = bool(self.var_clear_on_drop.get())
        self.app.settings.data["external_tool_enable"] = bool(self.var_external_tool.get())
        self.app.settings.save()
        self.app.log(f"密码组已保存（{len(load_password_file(self.app.settings.password_file))} 个密码）")


class App:
    def __init__(self, root: tk.Tk, dnd_ready: bool, settings: Optional[SettingsStore] = None):
        self.root = root
        self.dnd_ready = dnd_ready

        self.settings = settings if settings is not None else SettingsStore()
        self.logger = RunLogger(self.settings.dir)
        self.engine = build_engine(self.settings)

        self.queue_q: "queue.Queue[Tuple[str, Path, List[Path]]]" = queue.Queue()
        self.ui_q: "queue.Queue[tuple]" = queue.Queue()
        self.stop_event = threading.Event()
        self.busy = False
        self.counter = 0
        self.stats = {"success": 0, "skipped": 0, "failed": 0, "cancelled": 0}
        # 只记录"仍在队列中/正在处理"的文件，处理完成后即释放，
        # 这样用户改了强转模式或密码后重新拖入同一文件可以重试。
        self._active_paths: set = set()
        self._volume_groups: dict = {}       # 同组分卷只入队一次：group key -> 已入队的文件名

        self._refresh_folders: set = set()   # 状态2：本批次待刷新的文件夹
        self._batch_had_success = False
        self.processor = Processor(
            engine=self.engine,
            settings=self.settings,
            log=self._thread_log,
            abort=self.stop_event.is_set,
            password_provider=self._password_candidates,
            on_password_success=self._remember_password,
        )

        self._build_ui()
        self.filedrop = WindowsFileDrop(self._on_files_dropped)
        self.dnd_ok = self.filedrop.install(self.root)
        self._bind_dnd()

        self.worker = threading.Thread(target=self._worker_loop, name="unzip-worker", daemon=True)
        self.worker.start()
        self.root.after(80, self._pump_ui)
        self.root.protocol("WM_DELETE_WINDOW", self._on_close)

        if self.dnd_ok:
            self.log("拖拽已就绪：把压缩包直接拖进窗口即可。")
        else:
            self.log("提示：系统拖拽注册失败，请用下方「添加文件…」按钮。")
        self.log(f"引擎：{getattr(self.engine, 'name', '未知')}"
                 + (f"（{getattr(self.engine, 'exe', '')}）" if hasattr(self.engine, "exe") else ""))
        if getattr(self.engine, "name", "") not in ("Bandizip", "7-Zip"):
            self.log("警告：未检测到 Bandizip(bz.exe)，已退回内置引擎；"
                     "RAR / 加密 7z / 分卷可能无法解压。")

    # ---------------- UI ----------------
    def _build_ui(self) -> None:
        root = self.root
        root.title(f"{WINDOW_TITLE} v{APP_VERSION}")
        root.geometry("860x600")
        root.minsize(680, 480)
        root.attributes("-topmost", bool(self.settings.data.get("always_on_top", True)))
        try:
            style = ttk.Style()
            if "vista" in style.theme_names():
                style.theme_use("vista")
        except tk.TclError:
            pass

        # ---- 顶部按钮行：三个按钮自适应三等分占满一行 ----
        top = ttk.Frame(root, padding=(10, 10, 10, 4))
        top.pack(fill="x")
        for col in range(3):
            top.columnconfigure(col, weight=1, uniform="topbtns")
        # 三个按钮统一用 tk.Button + 相同字体/边框，保证宽高一致
        btn_kw = dict(font=FONT_TITLE, relief="groove", borderwidth=2)
        self.btn_settings = tk.Button(top, text="⚙ 密码组设置", command=self.toggle_settings_panel, **btn_kw)
        self.btn_settings.grid(row=0, column=0, sticky="ew", padx=3, ipady=4)
        self.btn_topmost = tk.Button(top, command=self.toggle_topmost, **btn_kw)
        self.btn_topmost.grid(row=0, column=1, sticky="ew", padx=3, ipady=4)
        self.btn_strong = tk.Button(top, command=self.toggle_strong, **btn_kw)
        self.btn_strong.grid(row=0, column=2, sticky="ew", padx=3, ipady=4)
        self._refresh_strong_button()
        self._refresh_topmost_button()
        self.btn_settings.configure(
            bg="#dfe7ee", fg="#1f3a5f", activebackground="#cddbe8",
            activeforeground="#1f3a5f",
        )

        # ---- 密码组设置面板（默认收起，点击按钮展开） ----
        self.settings_panel_holder = ttk.Frame(root)
        self.settings_panel = None  # 懒加载
        self._settings_panel_visible = False

        # ---- 中间：拖拽区 + 队列 ----
        mid = ttk.LabelFrame(root, text=" 拖拽 / 队列 ", padding=6)
        mid.pack(fill="both", expand=True, padx=10, pady=(4, 6))
        self.mid_frame = mid  # 供密码面板定位（插在它前面）

        # 专门的拖拽提示条（tkdnd 注册在这里，而不是 Treeview 上）
        self.drop_area = tk.Label(
            mid,
            text="⬇  把压缩包拖到本窗口任意位置（可一次拖多个）  ⬇",
            font=FONT_DROP,
            bg=DROP_BG,
            fg="#555555",
            pady=10,
            relief="groove",
            borderwidth=2,
        )
        self.drop_area.pack(fill="x", pady=(0, 6))
        self.drop_area.bind("<Enter>", self._on_drop_hint)
        self.drop_area.bind("<Leave>", self._on_drop_leave)
        self.drop_hint = self.drop_area

        columns = ("name", "status", "detail")
        self.tree = ttk.Treeview(mid, columns=columns, show="headings", height=8)
        self.tree.heading("name", text="文件")
        self.tree.heading("status", text="状态")
        self.tree.heading("detail", text="说明")
        self.tree.column("name", width=330, anchor="w")
        self.tree.column("status", width=70, anchor="center")
        self.tree.column("detail", width=330, anchor="w")
        scroll = ttk.Scrollbar(mid, orient="vertical", command=self.tree.yview)
        self.tree.configure(yscrollcommand=scroll.set)
        self.tree.pack(side="left", fill="both", expand=True)
        scroll.pack(side="right", fill="y")
        self.tree.tag_configure("ok", foreground="#1a7f37")
        self.tree.tag_configure("skip", foreground="#8a6d00")
        self.tree.tag_configure("bad", foreground="#c62828")

        # ---- 日志 ----
        log_frame = ttk.LabelFrame(root, text=" 运行日志 ", padding=4)
        log_frame.pack(fill="both", expand=True, padx=10, pady=(0, 6))
        log_tools = ttk.Frame(log_frame)
        log_tools.pack(fill="x", pady=(0, 3))
        ttk.Label(log_tools, text="自动刷新：", font=FONT_UI).pack(side="left")
        self.cmb_refresh = ttk.Combobox(
            log_tools,
            values=(
                "0 - 从不自动刷新",
                "1 - 每成功一个后刷新",
                "2 - 队列结束后刷新",
            ),
            state="readonly", width=22,
        )
        self.cmb_refresh.current(int(self.settings.data.get("auto_refresh", 1)))
        self.cmb_refresh.pack(side="left")
        self.cmb_refresh.bind("<<ComboboxSelected>>", self._on_auto_refresh_changed)
        ttk.Button(log_tools, text="清除成功日志和队列",
                   command=self.clear_success_logs).pack(side="right")
        ttk.Button(log_tools, text="清除全部日志和队列",
                   command=self.clear_all_logs).pack(side="right", padx=(0, 8))
        self.log_view = ScrolledText(log_frame, height=10, state="disabled",
                                     font=("Consolas", 9), wrap="word")
        self.log_view.pack(fill="both", expand=True)

        # ---- 底部 ----
        bottom = ttk.Frame(root, padding=(10, 0, 10, 10))
        bottom.pack(fill="x")
        self.progress = ttk.Progressbar(bottom, mode="indeterminate", length=180)
        self.progress.pack(side="left")
        self.lbl_stats = ttk.Label(bottom, text="", font=FONT_UI)
        self.lbl_stats.pack(side="left", padx=12)
        ttk.Button(bottom, text="清空列表", command=self.clear_list).pack(side="right")
        ttk.Button(bottom, text="添加文件…", command=self.pick_files).pack(side="right", padx=(0, 8))
        self._refresh_stats()

    def _bind_dnd(self) -> None:
        """tkinterdnd2 的注册逻辑已不再使用。

        本机实测 Python 3.14 + Tk 9.0 + tkdnd 2.10.3 下，
        任何 drop_target_register 调用都会触发访问冲突(0xC0000005)闪退，
        因此拖拽改由 WindowsFileDrop（WM_DROPFILES）实现。
        这里保留空实现，只为兼容旧调用点。
        """
        return

    def _on_drop_hint(self, event=None) -> None:  # noqa: ANN001
        """鼠标进入拖拽区时高亮提示。"""
        try:
            self.drop_hint.configure(foreground="#1a7f37")
        except tk.TclError:
            pass

    def _on_drop_leave(self, event=None) -> None:  # noqa: ANN001
        try:
            self.drop_hint.configure(foreground="#555555")
        except tk.TclError:
            pass

    # ---------------- 状态刷新 ----------------
    def _refresh_strong_button(self) -> None:
        if self.settings.strong_mode:
            self.btn_strong.configure(
                text="强转模式：已开启",
                bg="#1a7f37", fg="white", activebackground="#166b2e",
                activeforeground="white",
            )
        else:
            self.btn_strong.configure(
                text="强转模式：已关闭",
                bg="#e6e6e6", fg="#333333", activebackground="#d9d9d9",
                activeforeground="#333333",
            )

    def _refresh_stats(self) -> None:
        self.lbl_stats.configure(
            text="成功 {success} ｜ 跳过 {skipped} ｜ 失败 {failed}".format(**self.stats)
        )

    def _set_busy(self, busy: bool) -> None:
        self.busy = busy
        if busy:
            self.progress.start(12)
        else:
            self.progress.stop()
            # 队列真正结束（无待处理项）时，状态2统一刷新
            if self.queue_q.empty() and self._batch_had_success:
                if self._auto_refresh_mode() == 2:
                    for folder in list(self._refresh_folders):
                        self._do_refresh(folder)
                self._refresh_folders.clear()
                self._batch_had_success = False

    def _do_refresh(self, folder: Optional[Path]) -> None:
        """执行一次资源管理器刷新并写日志。"""
        ok = refresh_explorer(folder)
        where = str(folder) if folder is not None else "全部窗口"
        self.log(f"已刷新文件夹窗口：{where}" if ok else "刷新文件夹窗口失败")

    # ---------------- 日志 ----------------
    def _thread_log(self, text: str) -> None:
        """工作线程调用，投递到 UI 线程。"""
        self.ui_q.put(("log", text))

    def log(self, text: str) -> None:
        """UI 线程调用，直接写控件。"""
        self.logger.write(text)
        stamp = time.strftime("%H:%M:%S")
        self.log_view.configure(state="normal")
        for line in str(text).splitlines() or [""]:
            self.log_view.insert("end", f"[{stamp}] {line}\n")
        self.log_view.see("end")
        self.log_view.configure(state="disabled")

    # ---------------- 事件 ----------------
    def _on_auto_refresh_changed(self, event=None) -> None:  # noqa: ANN001
        mode = self.cmb_refresh.current()
        if mode < 0:
            mode = 0
        self.settings.data["auto_refresh"] = mode
        self.settings.save()
        self.log(f"自动刷新已设为：{('从不', '每成功一个后', '队列结束后')[mode]}")

    def _auto_refresh_mode(self) -> int:
        try:
            return int(self.settings.data.get("auto_refresh", 1))
        except (TypeError, ValueError):
            return 1

    def toggle_strong(self) -> None:
        self.settings.data["strong_mode"] = not self.settings.strong_mode
        self.settings.save()
        self._refresh_strong_button()
        state = "开启" if self.settings.strong_mode else "关闭"
        self.log(f"强转模式已{state}")

    def _refresh_topmost_button(self) -> None:
        on = bool(self.settings.data.get("always_on_top", True))
        self.btn_topmost.configure(
            text="📌 置顶：已开启" if on else "📌 置顶：已关闭",
            bg="#1a7f37" if on else "#e6e6e6",
            fg="white" if on else "#333333",
            activebackground="#166b2e" if on else "#d9d9d9",
            activeforeground="white" if on else "#333333",
        )

    def toggle_topmost(self) -> None:
        on = not bool(self.settings.data.get("always_on_top", True))
        self.settings.data["always_on_top"] = on
        self.settings.save()
        self.root.attributes("-topmost", on)
        self._refresh_topmost_button()
        self.log(f"窗口置顶已{'开启' if on else '关闭'}")

    def toggle_settings_panel(self) -> None:
        """展开/收起内嵌的密码组设置面板。"""
        if self._settings_panel_visible:
            self.settings_panel_holder.pack_forget()
            self._settings_panel_visible = False
            self.btn_settings.configure(text="⚙ 密码组设置")
            return
        if self.settings_panel is None:
            self.settings_panel = SettingsPanel(
                self.settings_panel_holder, self, on_close=self.toggle_settings_panel
            )
            self.settings_panel.pack(fill="both", expand=True)
        else:
            self.settings_panel._reload_text()
        self.settings_panel_holder.pack(
            fill="x", padx=10, pady=(0, 6),
            before=self.mid_frame,  # 插在按钮行下方、队列区上方
        )
        self._settings_panel_visible = True
        self.btn_settings.configure(text="⚙ 密码组设置（收起）")

    def clear_list(self) -> None:
        if self.busy:
            messagebox.showinfo("提示", "正在解压，请等当前文件处理完再清空。", parent=self.root)
            return
        for iid in self.tree.get_children():
            self.tree.delete(iid)
        self._active_paths.clear()
        self._volume_groups.clear()
        self.stats = {"success": 0, "skipped": 0, "failed": 0, "cancelled": 0}
        self._refresh_stats()

    def _clear_done_rows(self) -> int:
        """清除队列中所有已完成的行（成功/跳过/失败/已取消）及对应日志块。

        返回清除的行数；忙时不清理，返回 0。供"拖入新文件自动清理"调用。
        """
        if self.busy:
            return 0
        done_statuses = ("成功", "跳过", "失败", "已取消")
        done_names: set = set()
        for iid in self.tree.get_children():
            values = self.tree.item(iid, "values")
            if len(values) >= 2 and values[1] in done_statuses:
                done_names.add(str(values[0]))
                self.tree.delete(iid)
        if not done_names:
            return 0

        # 日志：删除这些文件的主行（■ 文件名）及其后缩进的详情行（· ...）
        keep: List[str] = []
        skip_block = False
        for line in self.log_view.get("1.0", "end-1c").splitlines():
            stripped = line.strip()
            is_main = "■" in stripped
            is_detail = "·" in stripped
            if is_main:
                matched = any(name in stripped for name in done_names)
                skip_block = matched
                if matched:
                    continue
            elif is_detail and skip_block:
                continue
            elif not is_detail:
                skip_block = False
            keep.append(line)
        self.log_view.configure(state="normal")
        self.log_view.delete("1.0", "end")
        if keep:
            self.log_view.insert("1.0", "\n".join(keep) + "\n")
        self.log_view.configure(state="disabled")

        # 统计归零（已完成项都被清掉了）
        self.stats = {"success": 0, "skipped": 0, "failed": 0, "cancelled": 0}
        self._refresh_stats()
        return len(done_names)

    def clear_success_logs(self) -> None:
        """清除状态为"成功"的队列行，以及日志里对应的记录块。"""
        if self.busy:
            messagebox.showinfo("提示", "正在解压，请等当前文件处理完再清理。", parent=self.root)
            return
        success_names: set = set()
        for iid in self.tree.get_children():
            values = self.tree.item(iid, "values")
            if len(values) >= 2 and values[1] == "成功":
                success_names.add(str(values[0]))
                self.tree.delete(iid)
        if not success_names:
            self.log("没有可清除的成功记录")
            return

        # 日志：跳过成功文件的主行（■ 文件名 ...）及其后缩进的详情行（· ...）
        keep: List[str] = []
        skip_block = False
        for line in self.log_view.get("1.0", "end-1c").splitlines():
            stripped = line.strip()
            is_main = "■" in stripped
            is_detail = "·" in stripped
            if is_main:
                matched = any(name in stripped for name in success_names)
                skip_block = matched
                if matched:
                    continue
            elif is_detail and skip_block:
                continue
            else:
                if not is_detail:
                    skip_block = False
            keep.append(line)
        self.log_view.configure(state="normal")
        self.log_view.delete("1.0", "end")
        if keep:
            self.log_view.insert("1.0", "\n".join(keep) + "\n")
        self.log_view.configure(state="disabled")

        self.stats["success"] = 0
        self._refresh_stats()
        self.log(f"已清除 {len(success_names)} 个成功记录（日志与队列）")

    def clear_all_logs(self) -> None:
        """清空全部队列行与日志（含磁盘日志文件）。"""
        if self.busy:
            messagebox.showinfo("提示", "正在解压，请等当前文件处理完再清空。", parent=self.root)
            return
        self.clear_list()
        self.log_view.configure(state="normal")
        self.log_view.delete("1.0", "end")
        self.log_view.configure(state="disabled")
        self.logger.clear()
        self.log("已清空全部日志与队列")

    def pick_files(self) -> None:
        from tkinter import filedialog
        paths = filedialog.askopenfilenames(parent=self.root, title="选择压缩包")
        if paths:
            self.add_paths(paths)

    def _on_drop(self, event) -> None:
        """tkinterdnd2 事件回调（当前不再启用，保留以备后用）。"""
        try:
            raw = self.root.tk.splitlist(event.data)
        except tk.TclError:
            raw = str(event.data).split()
        self.add_paths(raw)

    def _on_files_dropped(self, paths: List[str]) -> None:
        """WindowsFileDrop 的回调，运行在窗口过程里，转到 UI 线程处理。"""
        self.ui_q.put(("dnd", list(paths)))

    # ---------------- 队列 ----------------
    def add_paths(self, paths: Iterable[str]) -> None:
        added = 0
        cleared = False
        # 本批有效文件路径：作为分卷组判定的第二证据来源（同目录之外的队列文件）
        batch: List[Path] = []
        for item in paths:
            path = Path(str(item).strip().strip('"'))
            if not path.exists():
                self.log(f"忽略：路径不存在 -> {path}")
                continue
            if path.is_dir():
                self.log(f"忽略：暂不支持文件夹 -> {path}")
                continue
            batch.append(path)
            try:
                key = str(path.resolve()).lower()
            except OSError:
                key = str(path).lower()
            if key in self._active_paths:
                self.log(f"忽略：重复文件（正在队列中）-> {path.name}")
                continue
            # 同一组分卷只入队一次（交给首卷解压），避免 1.001 / 1.002 被拆成两个任务
            group = volume_group_key(path)
            if group is not None and group in self._volume_groups:
                self.log(f"忽略：同组分卷（已用 {self._volume_groups[group]}）-> {path.name}")
                continue
            # 拖入新文件时，先清除之前已完成的队列行和日志（默认开启）
            if not cleared and bool(self.settings.data.get("auto_clear_on_drop", True)):
                n = self._clear_done_rows()
                if n:
                    self.log(f"已自动清除之前完成的 {n} 条队列与日志")
                cleared = True
            self._active_paths.add(key)
            if group is not None:
                self._volume_groups[group] = path.name

            self.counter += 1
            iid = f"row{self.counter}"
            self.tree.insert("", "end", iid=iid, values=(path.name, "排队中", ""))
            self.queue_q.put((iid, path, list(batch)))
            added += 1

        if added:
            self.log(f"已加入队列：{added} 个文件")

    # ---------------- 工作线程 ----------------
    def _password_candidates(self) -> List[str]:
        return build_candidates(
            load_password_file(self.settings.password_file),
            self.settings.known_passwords,
        )

    def _remember_password(self, password: str) -> None:
        self.settings.remember_password(password)

    def _worker_loop(self) -> None:
        while not self.stop_event.is_set():
            try:
                iid, path, batch_paths = self.queue_q.get(timeout=0.2)
            except queue.Empty:
                continue
            if self.stop_event.is_set():
                return
            self.ui_q.put(("status", iid, "处理中…", ""))
            self.ui_q.put(("busy", True))
            try:
                report = self.processor.process_one(path, batch_paths)
            except Exception:  # noqa: BLE001
                report = FileReport(path, "failed", "内部错误：" + traceback.format_exc(limit=3))
            self.ui_q.put(("done", iid, report))
            self.ui_q.put(("busy", False))

    # ---------------- UI 泵 ----------------
    def _pump_ui(self) -> None:
        try:
            while True:
                message = self.ui_q.get_nowait()
                kind = message[0]
                if kind == "log":
                    self.log(message[1])
                elif kind == "status":
                    _, iid, text, detail = message
                    if self.tree.exists(iid):
                        self.tree.item(iid, values=(self.tree.item(iid, "values")[0], text, detail))
                elif kind == "done":
                    _, iid, report = message
                    # 处理结束即释放去重标记，允许改设置后重新拖入重试
                    try:
                        self._active_paths.discard(str(report.path.resolve()).lower())
                    except OSError:
                        self._active_paths.discard(str(report.path).lower())
                    group = volume_group_key(report.path)
                    if group is not None:
                        self._volume_groups.pop(group, None)
                    self.stats[report.status] = self.stats.get(report.status, 0) + 1
                    self._refresh_stats()
                    mode = self._auto_refresh_mode()
                    if report.status == "success":
                        self._batch_had_success = True
                        # 记录文件夹供状态2（队列结束）统一刷新
                        self._refresh_folders.add(report.path.parent)
                        # 状态1：每成功一个就刷新其所在文件夹
                        if mode == 1:
                            self._do_refresh(report.path.parent)
                    if self.tree.exists(iid):
                        tag = {"success": "ok", "skipped": "skip", "failed": "bad"}.get(report.status, "")
                        name = self.tree.item(iid, "values")[0]
                        self.tree.item(iid, values=(name, report.status_text,
                                                    report.detail[:120]), tags=(tag,) if tag else ())
                elif kind == "busy":
                    self._set_busy(bool(message[1]))
                elif kind == "dnd":
                    self.add_paths(message[1] or [])
        except queue.Empty:
            pass
        except Exception:  # noqa: BLE001
            self.log("界面刷新异常：\n" + traceback.format_exc(limit=3))
        finally:
            self.root.after(80, self._pump_ui)

    # ---------------- 关闭 ----------------
    def _on_close(self) -> None:
        if self.busy:
            if not messagebox.askyesno("确认退出", "正在解压，确定要中断并退出吗？", parent=self.root):
                return
        self.stop_event.set()
        try:
            self.engine.cancel()
        except Exception:  # noqa: BLE001
            pass
        self.settings.save()
        self.root.destroy()


# ---------------------------------------------------------------- Windows 原生拖放

class WindowsFileDrop:
    """用 Win32 的 DragAcceptFiles / WM_DROPFILES 实现文件拖拽。

    为什么不直接用 tkinterdnd2：
      实测在 Python 3.14 + Tk 9.0 + tkdnd 2.10.3 环境下，
      只要调用 drop_target_register 就会触发访问冲突(0xC0000005)直接闪退。
      系统自带的 WM_DROPFILES 更稳，且不需要任何额外依赖。

    原理：给 Tk 窗口挂一个子类化的窗口过程；当收到 WM_DROPFILES 时
    取出文件列表，通过回调交给 Python 侧处理，其余消息交还原窗口过程。
    """

    WM_DROPFILES = 0x0233
    GWLP_WNDPROC = -4
    GWL_STYLE = -16
    WS_EX_ACCEPTFILES = 0x00000010

    def __init__(self, on_drop: Callable[[List[str]], None]):
        self._on_drop = on_drop
        self._hwnd = 0
        self._old_proc = 0
        self._callback = None
        self._active = False

    def install(self, tk_widget: tk.Misc) -> bool:
        if os.name != "nt":
            return False
        try:
            import ctypes
            from ctypes import wintypes

            user32 = ctypes.WinDLL("user32", use_last_error=True)
            shell32 = ctypes.WinDLL("shell32", use_last_error=True)

            user32.GetParent.restype = wintypes.HWND
            user32.GetParent.argtypes = [wintypes.HWND]
            user32.GetWindowLongPtrW.restype = ctypes.c_void_p
            user32.GetWindowLongPtrW.argtypes = [wintypes.HWND, ctypes.c_int]
            user32.SetWindowLongPtrW.restype = ctypes.c_void_p
            user32.SetWindowLongPtrW.argtypes = [wintypes.HWND, ctypes.c_int, ctypes.c_void_p]
            user32.CallWindowProcW.restype = ctypes.c_void_p
            user32.CallWindowProcW.argtypes = [
                ctypes.c_void_p, wintypes.HWND, wintypes.UINT,
                wintypes.WPARAM, wintypes.LPARAM,
            ]
            shell32.DragAcceptFiles.argtypes = [wintypes.HWND, wintypes.BOOL]
            shell32.DragQueryFileW.argtypes = [
                ctypes.c_void_p, wintypes.UINT, ctypes.c_wchar_p, wintypes.UINT,
            ]
            shell32.DragQueryFileW.restype = wintypes.UINT
            shell32.DragFinish.argtypes = [ctypes.c_void_p]

            tk_widget.update_idletasks()
            hwnd = user32.GetParent(tk_widget.winfo_id()) or tk_widget.winfo_id()
            if not hwnd:
                return False
            self._hwnd = int(hwnd)

            # Tk 窗口默认不接受文件拖放，必须补上 WS_EX_ACCEPTFILES
            style = user32.GetWindowLongPtrW(hwnd, self.GWL_STYLE) or 0
            user32.SetWindowLongPtrW(hwnd, self.GWL_STYLE, style | self.WS_EX_ACCEPTFILES)
            shell32.DragAcceptFiles(hwnd, True)

            WNDPROC = ctypes.WINFUNCTYPE(
                ctypes.c_void_p, wintypes.HWND, wintypes.UINT,
                wintypes.WPARAM, wintypes.LPARAM,
            )

            def _proc(hwnd_, msg, wparam, lparam):
                if msg == self.WM_DROPFILES:
                    paths: List[str] = []
                    try:
                        handle = ctypes.c_void_p(wparam)
                        count = shell32.DragQueryFileW(handle, 0xFFFFFFFF, None, 0)
                        for index in range(count):
                            length = shell32.DragQueryFileW(handle, index, None, 0)
                            buf = ctypes.create_unicode_buffer(length + 1)
                            shell32.DragQueryFileW(handle, index, buf, length + 1)
                            if buf.value:
                                paths.append(buf.value)
                        shell32.DragFinish(handle)
                    except Exception:  # noqa: BLE001
                        pass
                    if paths:
                        try:
                            self._on_drop(paths)
                        except Exception:  # noqa: BLE001
                            pass
                    return 0
                return user32.CallWindowProcW(
                    self._old_proc, hwnd_, msg, wparam, lparam
                )

            self._callback = WNDPROC(_proc)
            self._old_proc = user32.SetWindowLongPtrW(
                hwnd, self.GWLP_WNDPROC, self._callback
            )
            self._active = True
            return True
        except Exception:  # noqa: BLE001
            return False

    @property
    def active(self) -> bool:
        return self._active


# ---------------------------------------------------------------- 入口

def refresh_explorer(folder: Optional[Path] = None) -> bool:
    """通知 Windows Shell 刷新资源管理器窗口。

    folder 指定时只刷新该目录（SHCNE_UPDATEDIR），否则刷新全部窗口
    （SHCNE_ASSOCCHANGED）。纯标准库实现，失败静默返回 False。
    """
    if os.name != "nt":
        return False
    try:
        import ctypes
        from ctypes import wintypes

        shell32 = ctypes.WinDLL("shell32", use_last_error=True)
        shell32.SHChangeNotify.argtypes = [
            wintypes.LONG, wintypes.UINT, wintypes.LPVOID, wintypes.LPVOID
        ]
        shell32.SHChangeNotify.restype = None
        SHCNE_ASSOCCHANGED = 0x08000000
        SHCNE_UPDATEDIR = 0x00001000
        SHCNF_IDLIST = 0x0000
        SHCNF_PATHW = 0x0005
        if folder is not None:
            try:
                path = str(Path(folder).resolve())
            except OSError:
                path = str(folder)
            shell32.SHChangeNotify(
                SHCNE_UPDATEDIR, SHCNF_PATHW, ctypes.c_wchar_p(path), None
            )
        else:
            shell32.SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, None, None)
        return True
    except Exception:  # noqa: BLE001
        return False


def _enable_dpi_awareness() -> None:
    if os.name != "nt":
        return
    import ctypes
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(1)
    except Exception:  # noqa: BLE001
        try:
            ctypes.windll.user32.SetProcessDPIAware()
        except Exception:  # noqa: BLE001
            pass


def _enable_local_libs() -> None:
    """把程序目录下的 _libs 加入模块搜索路径（备选依赖目录）。"""
    libs = _app_root() / "_libs"
    if libs.is_dir():
        path = str(libs)
        if path not in sys.path:
            sys.path.insert(0, path)


def _create_root() -> Tuple[tk.Tk, bool]:
    """创建主窗口。

    注意：这里刻意 **不使用** tkinterdnd2.TkinterDnD。
    本机实测 Python 3.14 + Tk 9.0 + tkdnd 2.10.3：一旦调用
    drop_target_register 就会访问冲突闪退，属于该组合下的兼容性问题。
    拖拽改由 WindowsFileDrop（Windows 原生 WM_DROPFILES）实现，
    第二个返回值仅用于兼容旧接口，固定为 False。
    """
    return tk.Tk(), False


def _ensure_default_password_file(settings: SettingsStore) -> None:
    path = settings.password_file
    if path.is_file():
        return
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(
            "# 一行一个密码；# 开头为注释行；空行会被忽略\n"
            "# 请在下方逐行填写你自己的密码，保存后立即生效。\n",
            encoding="utf-8",
        )
    except OSError:
        pass


def _force_show_window(root: tk.Tk) -> None:
    """确保窗口真正显示在前台。

    如果在被隐藏启动的父进程下运行（STARTUPINFO 带 SW_HIDE），
    Tk 窗口会继承隐藏/最小化状态，表现为"启动了但看不到"。
    这里先用 Win32 的 ShowWindow 强制还原，再走 Tk 的置前逻辑。
    """
    try:
        root.update_idletasks()
        if os.name == "nt":
            try:
                import ctypes

                user32 = ctypes.WinDLL("user32", use_last_error=True)
                user32.GetParent.restype = ctypes.c_void_p
                user32.GetParent.argtypes = [ctypes.c_void_p]
                user32.ShowWindow.argtypes = [ctypes.c_void_p, ctypes.c_int]
                handle = user32.GetParent(
                    ctypes.c_void_p(root.winfo_id())
                ) or root.winfo_id()
                # SW_SHOWNORMAL = 1, SW_RESTORE = 9
                user32.ShowWindow(ctypes.c_void_p(handle), 1)
                user32.ShowWindow(ctypes.c_void_p(handle), 9)
                user32.SetForegroundWindow(ctypes.c_void_p(handle))
            except Exception:  # noqa: BLE001
                pass
        root.deiconify()
        root.state("normal")
        root.lift()
        # 保持用户设置的置顶状态，不要强制改回 True
        try:
            topmost_now = bool(root.attributes("-topmost"))
        except tk.TclError:
            topmost_now = False
        root.attributes("-topmost", topmost_now)
        root.update_idletasks()
        root.after(150, lambda: _bring_to_front(root))
        root.after(600, lambda: _bring_to_front(root))
    except tk.TclError:
        pass


def _bring_to_front(root: tk.Tk) -> None:
    try:
        if os.name == "nt":
            try:
                import ctypes

                user32 = ctypes.WinDLL("user32", use_last_error=True)
                user32.GetParent.restype = ctypes.c_void_p
                user32.GetParent.argtypes = [ctypes.c_void_p]
                user32.ShowWindow.argtypes = [ctypes.c_void_p, ctypes.c_int]
                handle = user32.GetParent(
                    ctypes.c_void_p(root.winfo_id())
                ) or root.winfo_id()
                user32.ShowWindow(ctypes.c_void_p(handle), 9)   # SW_RESTORE
                user32.SetForegroundWindow(ctypes.c_void_p(handle))
            except Exception:  # noqa: BLE001
                pass
        root.deiconify()
        root.state("normal")
        root.lift()
        try:
            topmost_now = bool(root.attributes("-topmost"))
        except tk.TclError:
            topmost_now = False
        root.attributes("-topmost", topmost_now)
    except tk.TclError:
        pass


def main() -> int:
    _enable_local_libs()
    _enable_dpi_awareness()
    root, dnd_ready = _create_root()
    app = App(root, dnd_ready)
    _ensure_default_password_file(app.settings)
    _force_show_window(root)
    root.mainloop()
    return 0


if __name__ == "__main__":
    sys.exit(main())
