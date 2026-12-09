# -*- coding: utf-8 -*-
r"""
自动解压软件 (Auto Unzip Tool)
================================

功能概览
--------
1. 双击运行，弹出可切换置顶的窗口；把一个/多个压缩包、或者一个/多个文件夹
   拖进窗口即可批量处理（拖文件夹时会自动找出里面所有压缩包，含子文件夹）。
2. 解压结果落到哪一层，取决于你是怎么拖进来的（另有"去壳"整理）：
   · 直接拖压缩包文件 → 生成一个与包同名的文件夹，内容放进去；
   · 拖文件夹，里面只有 1 个包（或 1 组同组分卷）→ 内容直接摊进这个文件夹，
     不再多包一层（示例：kb 里只有 kb1.001/kb1.002 → kb\1.txt、kb\2.txt）；
   · 拖文件夹，里面有多个包 → 每个包的结果各占一个同名子文件夹
     （示例：ka 里有 ka1.001/ka1.002 与 ka2.mp4 → ka\ka1\…、ka\ka2\…）；
   · 强转模式开启时，拖文件夹里的非压缩文件也一并走强转（追加 .zip/.rar/.7z）。
   去壳规则：**包里只有一个文件 → 不建文件夹，直接改名成"包名 + 原后缀"放回包旁边**；
   顶层只有一个同名文件夹就直接搬它（避免 名字\名字）；一堆"每层只放一个文件"的文件夹则把
   文件提到上一层，生成最简结构。
   收尾顺序：**先删压缩包（按设置进回收站/彻底删），再把临时目录里的内容搬出去**。
3. 密码组保存在本地 txt（一行一个密码）。解压时先试空密码，
   再试"上一次成功的密码"，最后按 txt 里的顺序逐个尝试。
   这样无密码压缩包不会被误记成"用了上次成功的密码"。
4. 遇到解压失败自动跳过该文件，继续处理队列里的下一个。
5. 解压成功后删除压缩包（默认删除到回收站，可改为彻底删除）。
6. 窗口顶部四个按钮（四等分占满一行）：
   - 密码组设置：展开/收起内嵌面板，编辑密码 txt 与删除/覆盖等开关
   - 悬浮球模式：把窗口缩成一个像素悬浮球（可拖动、锁比例缩放、右键菜单）
   - 置顶开关：默认开启，可点击关闭/开启
   - 强转模式 开/关
     开启时，非压缩后缀的文件会被依次追加 .zip / .rar / .7z 再尝试；
     三次都失败则还原文件名并跳过。关闭时非压缩文件直接跳过。
7. 日志区右上角两个按钮：清除成功日志和队列 / 清除全部日志和队列。
8. 运行日志保存档位（设置面板里选，默认 0 档）：
   0 = 不保存；1 = 只写"简易日志.txt"（时间 + 成功解压的文件）；2 = 完整日志。
9. 过滤删除：开启后先记录文件哈希，解压出的文件若哈希命中就移到回收站。
10. 坏包报告：解压失败的包**不会被删除**，并在其旁边生成「包名结果.txt」，
    记录压缩包名、失败原因、尝试过的密码与最终匹配上的密码（默认开启，可在设置里关）。
11. 长名字规则：包名（或"只含一个包的文件夹名"）与解压出的套娃文件夹名相似时
    （相似度 >= 0.5 或互相包含，忽略大小写），默认改用**较长的那个名字**做容器。
    例：ASDFG.zip 解出 80-ASDFGHJKL/ → 结果是 80-ASDFGHJKL/{...}。
    设置里可关闭（关闭后回到"按包名建夹"的旧规则）。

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
import difflib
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
APP_VERSION = "1.4.2"

# ---------------------------------------------------------------- 常量

#: 视为"压缩包"的后缀（强转模式关闭时，只有这些后缀才会走解压流程）
#: 默认不解压的"安装包 / 驱动"类后缀：强转模式会把 .apk 这种其实是 zip 的文件也当压缩包，
#: 这里单列一份默认跳过名单，设置里可放开。
SKIP_BY_DEFAULT_EXTS = {
    ".apk", ".xapk", ".apks", ".aab", ".apkm", ".apkx",
    ".cab", ".msi", ".msix", ".appx", ".msixbundle", ".appxbundle",
}

ARCHIVE_EXTS = {
    ".zip", ".rar", ".7z", ".001", ".002", ".003", ".004", ".005",
    ".tar", ".gz", ".tgz", ".bz2", ".tbz", ".tbz2", ".xz", ".txz",
    ".cab", ".iso", ".wim", ".zst", ".lz", ".lzma", ".arj", ".lzh", ".ace",
}

#: 强转模式依次追加的后缀（顺序即尝试顺序，按需求固定为这 3 个）
#: 不试 .001：Bandizip 会把任意文件当 Split 裸流"成功"解出垃圾文件
STRONG_SUFFIXES = (".zip", ".rar", ".7z")

#: 文件头识别出的真实格式 → 强转时优先试的后缀
KIND_SUFFIX = {"zip": ".zip", "rar": ".rar", "7z": ".7z"}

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
    "bad_report": True,            # 坏包（解压失败）时在包旁边生成「包名结果.txt」
    "long_name_rule": True,        # 包名/文件夹名与解压出的套娃文件夹名相似时，用长名字做容器
    "keep_shell": False,           # 摊平后保留被摊空的文件夹（默认不保留）
    "extract_android": False,    # 也解压安卓安装包/驱动（默认跳过）
    "log_mode": 0,                 # 运行日志：0=不保存 1=简易保存 2=完整保存
    "filter_delete": False,        # 过滤删除：哈希命中则移到回收站
    "filter_hashes": [],           # 已记录的哈希 [{"h": 哈希, "n": 文件名}]
    "ball_mode": False,            # 悬浮球模式
    "ball_size": 64,               # 悬浮球边长（25~100）
    "window_geometry": "",         # 正常模式窗口位置尺寸
    "known_passwords": [],         # 记住的成功密码（最近成功在前）
    "password_file": "passwords.txt",
    "engine_bandizip": "",         # 自定义 bz.exe 路径（留空自动查找）
    "engine_7z": "",               # 自定义 7z.exe 路径
}

LOG_FILE_NAME = "运行日志.txt"      # 2 档：完整日志
SIMPLE_LOG_NAME = "简易日志.txt"    # 1 档：只记时间 + 成功解压的文件

#: 日志档位显示文字（下拉框与设置项共用，索引即档位）
LOG_MODE_LABELS = ("0 档 - 不保存", "1 档 - 简易保存", "2 档 - 完整保存")


def clamp_log_mode(value) -> int:
    try:
        mode = int(value)
    except (TypeError, ValueError):
        return 0
    return mode if mode in (0, 1, 2) else 0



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
        if not isinstance(self.data.get("filter_hashes"), list):
            self.data["filter_hashes"] = []
        # 按哈希值去重（老版本可能存过重复项，重复时"删一条"看起来像没生效）
        seen: set = set()
        cleaned: list = []
        for item in self.data["filter_hashes"]:
            digest = (str(item.get("h") or "") if isinstance(item, dict) else str(item or ""))
            digest = digest.strip().lower()
            if not digest or digest in seen:
                continue
            seen.add(digest)
            cleaned.append(item if isinstance(item, dict) else {"h": digest, "n": ""})
        self.data["filter_hashes"] = cleaned
        self.data["log_mode"] = clamp_log_mode(self.data.get("log_mode", 0))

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
    def extract_android(self) -> bool:
        """是否也解压 .apk/.xapk/.cab/.msi 这类安装包（默认跳过）。"""
        return bool(self.data.get("extract_android", False))

    @property
    def keep_shell(self) -> bool:
        """解压结果摊平后，是否保留被摊空的那个文件夹（默认不保留）。"""
        return bool(self.data.get("keep_shell", False))

    @property
    def bad_report(self) -> bool:
        """坏包（解压失败）时是否在压缩包旁边生成「包名结果.txt」。"""
        return bool(self.data.get("bad_report", True))

    @property
    def long_name_rule(self) -> bool:
        """包名/文件夹名与解压出的套娃文件夹名相似时，是否改用长名字做容器。"""
        return bool(self.data.get("long_name_rule", True))

    @property
    def log_mode(self) -> int:
        return clamp_log_mode(self.data.get("log_mode", 0))

    @property
    def filter_delete(self) -> bool:
        return bool(self.data.get("filter_delete", False))

    @property
    def filter_hashes(self) -> List[str]:
        """只取哈希值（小写），供解压后快速比对。"""
        values = self.data.get("filter_hashes") or []
        result: List[str] = []
        for item in values:
            if isinstance(item, dict):
                text = str(item.get("h") or "").strip().lower()
            else:
                text = str(item or "").strip().lower()
            if text:
                result.append(text)
        return result

    def add_filter_hash(self, digest: str, name: str = "") -> bool:
        """记录一个哈希，已存在则返回 False。"""
        digest = (digest or "").strip().lower()
        if not digest:
            return False
        values = self.data.get("filter_hashes")
        if not isinstance(values, list):
            values = []
        for item in values:
            if isinstance(item, dict) and str(item.get("h") or "").lower() == digest:
                return False
        values.insert(0, {"h": digest, "n": str(name or "")})
        self.data["filter_hashes"] = values[:1000]
        self.save()
        return True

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
    """磁盘日志，按档位决定写什么（写不了就静默忽略）。

    0 档：什么都不写（界面日志照常显示）；
    1 档：只写"简易日志.txt"，一行 = 时间 + 成功解压出来的文件；
    2 档：写完整"运行日志.txt"，内容与旧版一致。
    """

    MAX_BYTES = 5 * 1024 * 1024

    def __init__(self, directory: Path, mode: int = 0):
        self.dir = Path(directory)
        self.full_path = self.dir / LOG_FILE_NAME
        self.simple_path = self.dir / SIMPLE_LOG_NAME
        self.mode = clamp_log_mode(mode)
        self._lock = threading.Lock()
        self._trim(self.full_path)
        self._trim(self.simple_path)

    # -- 内部 --
    @staticmethod
    def _trim(path: Path) -> None:
        try:
            if path.is_file() and path.stat().st_size > RunLogger.MAX_BYTES:
                path.write_text("", encoding="utf-8")
        except OSError:
            pass

    @staticmethod
    def _append(path: Path, line: str) -> None:
        try:
            with open(path, "a", encoding="utf-8", errors="replace") as fp:
                fp.write(line)
        except OSError:
            pass

    # -- 对外 --
    @property
    def mode_text(self) -> str:
        return ("不保存", "简易保存", "完整保存")[self.mode]

    def set_mode(self, mode: int) -> None:
        with self._lock:
            self.mode = clamp_log_mode(mode)

    def write(self, text: str) -> None:
        """完整日志（仅 2 档）。"""
        if self.mode != 2:
            return
        line = f"[{time.strftime('%Y-%m-%d %H:%M:%S')}] {text}\n"
        with self._lock:
            self._append(self.full_path, line)

    def write_success(self, name: str) -> None:
        """简易日志（仅 1 档）：一行 = 时间 + 成功解压的文件。"""
        if self.mode != 1:
            return
        line = f"[{time.strftime('%Y-%m-%d %H:%M:%S')}] {name}\n"
        with self._lock:
            self._append(self.simple_path, line)

    def clear(self) -> None:
        """清空磁盘日志文件（两个都清）。"""
        with self._lock:
            for path in (self.full_path, self.simple_path):
                try:
                    if path.is_file():
                        path.write_text("", encoding="utf-8")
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


def sniff_kind_deep(path: Path) -> str:
    """识别"双格式"文件：文件头是视频/图片，尾部还挂着 zip 目录。

    典型是 1.mp4 既能播放、又能被解压工具打开。只看头部会漏，所以再扫一遍尾部：
    正常 zip 的中央目录结束标记（PK\x05\x06）一定在文件末尾 64KB 内。
    """
    kind = sniff_kind(path)
    if kind:
        return kind
    try:
        size = path.stat().st_size
        with open(path, "rb") as fp:
            fp.seek(max(0, size - 262144))
            tail = fp.read()
    except OSError:
        return ""
    if b"PK\x05\x06" in tail or b"PK\x03\x04" in tail or b"PK\x07\x08" in tail:
        return "zip"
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


# ---------------------------------------------------------------- 解压结果整理（去壳）

def list_entries(directory: Path) -> List[Path]:
    """列出目录下的直接子项（失败返回空列表）。"""
    try:
        return list(directory.iterdir())
    except OSError:
        return []


def is_single_file_dir(path: Path) -> bool:
    """目录里"只有一个文件"（没有子目录、没有第二个文件）。"""
    if not path.is_dir():
        return False
    entries = list_entries(path)
    return len(entries) == 1 and entries[0].is_file()


def single_file_payload(stage: Path, max_depth: int = 8) -> Optional[Path]:
    """解压结果里"只有一个文件"时返回这个文件，否则返回 None。

    允许文件被套在若干层"只有一个文件夹"的目录里：
    stage/a/b/唯一文件.txt 也算只有一个文件。
    """
    current = stage
    for _ in range(max_depth):
        entries = list_entries(current)
        if len(entries) != 1:
            return None
        only = entries[0]
        if only.is_file():
            return only
        if not only.is_dir():
            return None
        current = only
    return None


def unique_target(folder: Path, name: str) -> Path:
    """在 folder 下得到一个不冲突的名字：a.txt → a(2).txt → a(3).txt …"""
    target = folder / name
    if not target.exists():
        return target
    stem, suffix = os.path.splitext(name)
    index = 2
    while index < 10000:
        candidate = folder / f"{stem}({index}){suffix}"
        if not candidate.exists():
            return candidate
        index += 1
    return folder / f"{stem}_{time.time_ns()}{suffix}"


def move_into(entry: Path, folder: Path, overwrite: bool) -> Optional[str]:
    """把 entry 移到 folder 下（同名时按 overwrite 决定覆盖 / 改名）。

    返回错误描述，成功为 None。
    """
    target = folder / entry.name
    try:
        if target.exists():
            if not overwrite:
                target = unique_target(folder, entry.name)
            elif target.is_dir() and entry.is_dir():
                error = merge_tree(entry, target, overwrite)
                if error:
                    return error
                try:
                    entry.rmdir()
                except OSError:
                    pass
                return None
            else:
                if target.is_dir():
                    shutil.rmtree(target, ignore_errors=True)
                else:
                    target.unlink()
        shutil.move(str(entry), str(target))
    except OSError as exc:
        return str(exc)
    return None


def move_dir_as(src: Path, dst: Path, overwrite: bool) -> Optional[str]:
    """把目录 src 整个搬到 dst（dst 可指定新名字）；dst 已存在则合并进去。"""
    try:
        if dst.exists() and not dst.is_dir():
            # 目标同名但是个文件：按覆盖策略决定删掉还是改名
            if overwrite:
                dst.unlink()
            else:
                dst = unique_target(dst.parent, dst.name)
        if not dst.exists():
            try:
                os.replace(src, dst)          # 同盘是纯改名，瞬间完成
            except OSError:
                shutil.move(str(src), str(dst))
            return None
    except OSError as exc:
        return str(exc)

    error = merge_tree(src, dst, overwrite)
    if error:
        return error
    try:
        src.rmdir()
    except OSError as exc:
        return str(exc)
    return None


def hoist_single_file_children(container: Path) -> int:
    """把"每个子文件夹里都只有一个文件"的文件提到 container 里。

    例：xxx/{a/1.txt, b/2.txt} -> xxx/{1.txt, 2.txt}。
    只有所有子项都是文件夹、且每个文件夹里恰好一个文件时才动手。
    名字有重复时"都改成所在文件夹的名字"，再冲突才加 (2)。
    """
    entries = list_entries(container)
    if not entries:
        return 0
    if any(not item.is_dir() for item in entries):
        return 0
    if any(not is_single_file_dir(item) for item in entries):
        return 0

    # 先统计重名：重名的"全部"改用文件夹名，避免谁先谁后导致结果不一致
    counts: dict = {}
    for folder in entries:
        inner = list_entries(folder)
        if inner:
            counts[inner[0].name.lower()] = counts.get(inner[0].name.lower(), 0) + 1

    moved = 0
    for folder in entries:
        inner = list_entries(folder)
        if not inner:
            continue
        source = inner[0]
        duplicated = counts.get(source.name.lower(), 0) > 1
        if duplicated or (container / source.name).exists():
            # 改成"所在文件夹名字"，保留原扩展名
            suffix = source.suffix
            base = folder.name or source.stem
            target = unique_target(container, base + suffix if suffix else base)
        else:
            target = container / source.name
        try:
            shutil.move(str(source), str(target))
            moved += 1
        except OSError:
            continue
        try:
            folder.rmdir()
        except OSError:
            pass
    return moved


def collapse_single_chain(container: Path) -> int:
    """省略套娃：只要 container 里"只有一个文件夹"，就把它的内容提到 container。

    判定依据是"子文件夹是否直接有文件"，一层层提到最简形态为止。
    返回提升的层数。
    """
    layers = 0
    while True:
        entries = list_entries(container)
        if len(entries) != 1 or not entries[0].is_dir():
            return layers
        inner = entries[0]
        children = list_entries(inner)
        if not children:
            # 空文件夹留着没有意义，删掉再继续判断
            try:
                inner.rmdir()
            except OSError:
                return layers
            layers += 1
            continue
        error = merge_tree(inner, container, True)
        if error:
            return layers
        try:
            inner.rmdir()
        except OSError:
            return layers
        layers += 1


def merge_up_safe(inner: Path, parent: Path) -> int:
    """把 inner 里的内容合并进 parent，同名不覆盖（冲突时改名成 xx(2)）。

    返回成功搬动的条目数。这里刻意不复用 merge_tree：套娃里的同名文件
    可能是"不同内容"，宁可留两份也不要悄悄覆盖掉。
    """
    moved = 0
    for entry in list_entries(inner):
        target = parent / entry.name
        if target.exists():
            if entry.is_dir() and target.is_dir():
                # 同名文件夹 → 递归合并进去
                merge_up_safe(entry, target)
                try:
                    entry.rmdir()
                except OSError:
                    pass
                continue
            target = unique_target(parent, entry.name)
        try:
            shutil.move(str(entry), str(target))
            moved += 1
        except OSError:
            continue
    return moved


def flatten_same_name_nesting(root: Path, max_depth: int = 16) -> int:
    """省略"同名套娃"：任何目录里若还有一个跟自己同名的子目录，就把子目录内容合并上来。

    例：k1/{ka1.mp4, ka2.mp4, k1/{kb1.mp4}} -> k1/{ka1.mp4, ka2.mp4, kb1.mp4}
    层级不限（k1/k1/k1/… 会一层层合并），深度上限 max_depth 防病态目录。
    返回合并掉的层数。
    """
    layers = 0

    def walk(folder: Path, depth: int) -> None:
        nonlocal layers
        if depth > max_depth:
            return
        # 先处理更深层，保证从小到大合并
        for child in list_entries(folder):
            if child.is_dir():
                walk(child, depth + 1)

        for _ in range(max_depth):
            same = [
                item for item in list_entries(folder)
                if item.is_dir() and item.name.casefold() == folder.name.casefold()
            ]
            if not same:
                return
            progressed = False
            for inner in same:
                walk(inner, depth + 1)
                merge_up_safe(inner, folder)
                try:
                    inner.rmdir()
                except OSError:
                    continue
                layers += 1
                progressed = True
            if not progressed:
                return

    walk(root, 0)
    return layers


def flatten_files_into(source: Path, target: Path) -> Tuple[int, Optional[str]]:
    """把 source 下**所有**文件（不管多深）摊到 target 根，目录只留空骨架。

    同名一律改名成 xx(2)，不覆盖任何已有文件——摊平的场景里两份同名文件
    很可能内容不同，宁可留两份。
    返回 (移动的文件数, 错误描述)。
    """
    moved = 0
    for item in list(iter_files(source)):
        destination = target / item.name
        if destination.exists() or destination.is_dir():
            destination = unique_target(target, item.name)
        try:
            shutil.move(str(item), str(destination))
            moved += 1
        except OSError as exc:
            return moved, str(exc)
    return moved, None


def prune_empty_dirs(root: Path) -> None:
    """删掉 root 内部所有空目录（root 自己保留）。"""
    for base, dirs, _files in os.walk(root, topdown=False):
        for name in dirs:
            path = Path(base) / name
            try:
                path.rmdir()
            except OSError:
                pass


def archive_stem(path: Path) -> str:
    """压缩包名去掉分卷号与压缩后缀，用作解压出来的文件夹名。"""
    name = path.name
    info = split_volume_info(path)
    if info is not None:
        name = info[0]
    exts = sorted(ARCHIVE_EXTS, key=len, reverse=True)
    for _ in range(3):
        low = name.lower()
        for ext in exts:
            if low.endswith(ext) and len(name) > len(ext):
                name = name[: -len(ext)]
                break
        else:
            break
    return name.strip() or path.stem


# ---------------------------------------------------------------- 名字相似度（长名字规则）

#: 判定"两个名字说的是同一个东西"的相似度阈值（0~1）
#: 0.5 是刻意放低的：ASDFG ↔ 80-ASDFGHJKL 实测只有 0.588，
#: 阈值再高就触发不了。包含关系只是"充分条件"，不是必要条件。
NAME_SIMILAR_THRESHOLD = 0.50


def _norm_name(text: str) -> str:
    """比较用：去首尾空白 + 忽略大小写。"""
    return str(text or "").strip().casefold()


def names_are_similar(a: str, b: str,
                      threshold: float = NAME_SIMILAR_THRESHOLD) -> bool:
    """两个名字是否"说的是同一个东西"（忽略大小写）。

    满足任一条件即算相似：
    · 完全相同；
    · 序列相似度 >= threshold（difflib.SequenceMatcher，默认 0.50）；
    · 存在包含关系（一个是另一个的子串）—— 这是**充分条件，不是必要条件**，
      即"相似度不够但明显是包含关系"时也判相似。

    注意：包含关系不必要，但一旦成立仍会判相似。所以 `ke` ↔ `ke1` 这类
    短名字的包含关系同样会命中——需要旧命名规则时把设置 long_name_rule 关掉。
    """
    left, right = _norm_name(a), _norm_name(b)
    if not left or not right:
        return False
    if left == right:
        return True
    if left in right or right in left:
        return True
    try:
        return difflib.SequenceMatcher(None, left, right).ratio() >= threshold
    except Exception:  # noqa: BLE001 - 兜底，别因名字怪异而中断队列
        return False


def pick_longer_name(a: str, b: str) -> str:
    """返回较长的那个名字（保留原始大小写）；等长时返回 a。"""
    return a if len(str(a)) >= len(str(b)) else b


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


# ---------------------------------------------------------------- 哈希过滤

def file_sha256(path: Path, chunk: int = 1024 * 1024) -> str:
    """计算文件 SHA-256（失败返回空字符串）。"""
    import hashlib

    digest = hashlib.sha256()
    try:
        with open(path, "rb") as fp:
            while True:
                block = fp.read(chunk)
                if not block:
                    break
                digest.update(block)
    except OSError:
        return ""
    return digest.hexdigest()


def clean_path_text(text: str) -> str:
    """把用户给的路径洗干净：去空白、去首尾引号（Win10 复制地址带引号）。

    中英文引号都处理，例如 "D:\\a.txt" / “D:\\a.txt” / 'D:\\a.txt'。
    """
    pairs = {'"': '"', "'": "'", "“": "”", "‘": "’", "「": "」", "『": "』"}
    value = str(text or "").strip()
    changed = True
    while changed and len(value) >= 2:
        changed = False
        if value[0] in pairs and value[-1] == pairs[value[0]]:
            value = value[1:-1].strip()
            changed = True
    return value


def iter_files(root: Path, limit: int = 20000) -> Iterable[Path]:
    """递归列出文件（跟随不了的目录静默跳过）。"""
    count = 0
    for base, dirs, files in os.walk(root):
        dirs[:] = [d for d in dirs if not d.startswith(STAGE_PREFIX)]
        for name in files:
            if count >= limit:
                return
            count += 1
            yield Path(base) / name


def collect_archives(folder: Path, limit: int = 20000) -> List[Path]:
    """在一个文件夹里（含子文件夹）找出所有压缩包。

    判定比拖单个文件时更严一点：标准后缀直接收；"名字带编号"的文件
    必须是同目录里存在同组伙伴、且文件头像压缩包，才当作分卷收进来，
    避免把 photo.2024.jpg 这类误当成分卷。
    """
    found: List[Path] = []
    for base, dirs, files in os.walk(folder):
        dirs[:] = sorted(d for d in dirs if not d.startswith(STAGE_PREFIX))
        # 同目录里的"编号同名"统计，用于判断是否真是分卷
        stem_counts: dict = {}
        for name in files:
            info = split_volume_info(Path(name))
            if info is not None:
                stem_counts[info[0].lower()] = stem_counts.get(info[0].lower(), 0) + 1

        for name in sorted(files):
            path = Path(base) / name
            if path.suffix.lower() in ARCHIVE_EXTS:
                found.append(path)
            else:
                info = split_volume_info(path)
                if info is not None and stem_counts.get(info[0].lower(), 0) >= 2:
                    if header_is_archive(path):
                        found.append(path)
            if len(found) >= limit:
                return found
    return found


def collect_folder_jobs(folder: Path, include_others: bool = False,
                        limit: int = 20000,
                        skip_exts: Sequence[str] = ()) -> List[Path]:
    """列出拖入文件夹里"要处理"的文件（含子文件夹）。

    · 标准压缩后缀：直接收；
    · 名字带编号：同目录有同组伙伴且文件头是压缩格式才算分卷；
    · include_others=True（强转模式开启）：除压缩包外的其它文件也一并收进来，
      交给强转逻辑依次尝试 .zip / .rar / .7z（伪装后缀的包靠这一步才能解）。
    """
    found: List[Path] = []
    for base, dirs, files in os.walk(folder):
        dirs[:] = sorted(d for d in dirs if not d.startswith(STAGE_PREFIX))
        # 同目录里的"编号同名"统计，用于判断是否真是分卷
        stem_counts: dict = {}
        for name in files:
            info = split_volume_info(Path(name))
            if info is not None:
                stem_counts[info[0].lower()] = stem_counts.get(info[0].lower(), 0) + 1

        for name in sorted(files):
            path = Path(base) / name
            if skip_exts and path.suffix.lower() in skip_exts:
                continue
            if path.suffix.lower() in ARCHIVE_EXTS:
                found.append(path)
            else:
                info = split_volume_info(path)
                is_volume = (
                    info is not None
                    and stem_counts.get(info[0].lower(), 0) >= 2
                    and header_is_archive(path)
                )
                if is_volume:
                    found.append(path)
                elif include_others:
                    found.append(path)
            if len(found) >= limit:
                return found
    return found


def pick_first_volumes(paths: Sequence[Path]) -> List[Path]:
    """同一组分卷只保留编号最小的那一卷（其余卷解压时会自动连带）。

    只有"同目录同干编号 ≥2 个且其中至少一个是真压缩格式"才判定为分卷，
    避免把 photo.2024.jpg / photo.2025.jpg 这类普通文件当成一组拆掉。
    """
    buckets: dict = {}
    for path in paths:
        key = volume_group_key(path)
        if key is not None:
            buckets.setdefault(key, []).append(path)

    drop: set = set()
    for members in buckets.values():
        if len(members) < 2:
            continue
        if not any(header_is_archive(member) for member in members):
            continue
        members.sort(key=lambda p: (split_volume_info(p)[1], p.name.lower()))
        drop.update(members[1:])
    return [path for path in paths if path not in drop]


# ---------------------------------------------------------------- 处理核心

@dataclass
class FileReport:
    path: Path
    status: str      # success / skipped / failed / cancelled
    detail: str = ""
    # 解压成功的最终落点（单文件 → 文件；多文件 → 文件夹），供队列双击/右键打开。
    # 未解压成功时为 None。
    output_path: Optional[Path] = None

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
        # 最近一次解压尝试的记录，供「坏包结果.txt」使用
        self._last_tried: List[str] = []
        self._last_matched: str = ""
        self._last_reason: str = ""

    # ---- 对外入口 ----
    def process_one(self, path: Path, batch_paths=(), place_mode: str = "archive") -> FileReport:
        """处理一个文件（对外入口）。

        place_mode 决定解压结果落在哪一层（见 _place_extracted）：
        · archive     直接拖的压缩包 → 生成与包同名的文件夹
        · into_parent 拖的文件夹里只有这一个包 → 内容直接摊进该文件夹
        · wrap        拖的文件夹里有多个包 → 每个包各占一个同名字文件夹

        解压失败（坏包）时，按设置在压缩包旁边生成「包名结果.txt」，
        记录失败原因与尝试/匹配上的密码；坏包本身不会被删除。
        """
        path = Path(path)
        # 每次都重置，避免上一个文件的密码记录串到这一个
        self._last_tried = []
        self._last_matched = ""
        self._last_reason = ""
        report = self._process_one_impl(path, batch_paths, place_mode)
        if self._is_bad_package(report):
            self._write_bad_report(path, report.detail)
        return report

    @staticmethod
    def _is_bad_package(report: FileReport) -> bool:
        """是否算"坏包"（需要写结果文件）。

        · failed          —— 解压确实失败了（密码全错 / 结构损坏 / 移动失败…）
        · skipped 但 detail 是「各后缀尝试均失败」—— 强转模式下文件头像压缩包、
          但三个后缀都没解出来，同样属于坏包。
        其余 skipped（不是压缩包 / 安装包默认跳过 / 文件不存在）与成功、已取消都不写。
        """
        if report.status == "failed":
            return True
        return report.status == "skipped" and "各后缀尝试均失败" in (report.detail or "")

    def _process_one_impl(self, path: Path, batch_paths=(), place_mode: str = "archive") -> FileReport:
        path = Path(path)
        try:
            if not path.is_file():
                self.log(f"  · 跳过：文件不存在 -> {path}")
                return FileReport(path, "skipped", "文件不存在")

            suffix = path.suffix.lower()
            if suffix in SKIP_BY_DEFAULT_EXTS and not self.settings.extract_android:
                # .apk/.xapk/.cab/.msi 这些"其实也是 zip"的安装包，默认不当压缩包解
                self.log(f"■ {path.name}")
                self.log(f"  · 安卓安装包 / 驱动（{suffix}），默认跳过"
                         "（设置里勾选「也解压安装包」可放开）")
                return FileReport(path, "skipped", "安卓安装包/驱动（默认跳过）")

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
                    report = self._process_volume_group(group, display=path,
                                                        place_mode=place_mode)
                    if report.status == "success":
                        return report
                    self.log("  · 按分卷解压未成功，改按单个文件尝试")

            # 2) 按单个文件尝试：先把 .z01 / .part1.rar 这类解析到主卷，
            #    再按后缀/内容识别；不是无脑试压
            target = resolve_archive_path(path)
            if target != path:
                self.log(f"  · 解析到主卷：{target.name}")
            if is_probably_archive(target):
                report = self._process_archive(target, display=path, place_mode=place_mode)
                if report.status == "success":
                    return report
                if not self.settings.strong_mode:
                    return report

            # 3) 单文件也失败：才轮到强转 / 跳过
            if not self.settings.strong_mode:
                self.log("  · 跳过：不是可解压文件（强转模式未开启）")
                return FileReport(path, "skipped", "非压缩文件，强转模式未开启")

            return self._process_strong(path, place_mode=place_mode)
        except Exception as exc:  # noqa: BLE001
            self.log("  ! 处理异常：\n" + traceback.format_exc(limit=4))
            return FileReport(path, "failed", f"{type(exc).__name__}: {exc}")

    # ---- 普通压缩包 / 强转模式 ----
    def _process_volume_group(self, group: List[Path], display: Path,
                              place_mode: str = "archive") -> FileReport:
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

            report = self._process_archive(final_paths[0], display=display,
                                           place_mode=place_mode)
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

    def _process_archive(self, archive: Path, display: Path,
                         place_mode: str = "archive") -> FileReport:
        ok, _warning, detail = self._extract_and_finish(
            archive, place_mode=place_mode, avoid_name=display.name
        )
        if ok:
            return FileReport(display, "success", detail,
                              output_path=getattr(self, "last_output", None))
        self.log(f"  · 跳过该文件：{detail}")
        return FileReport(display, "failed", detail)

    def _process_strong(self, path: Path, place_mode: str = "archive") -> FileReport:
        """强转模式：先按文件头确认真的是压缩包，再追加后缀尝试。

        关键：文件头不是任何压缩格式时直接跳过——既不改名、也不逐个试后缀、
        更不会把密码组整个试一遍（这是之前"普通文件也磨半天"的原因）。
        """
        kind = sniff_kind_deep(path)
        if not kind:
            self.log("  · 文件头和尾部都没有压缩格式特征，强转模式跳过（不试后缀和密码）")
            return FileReport(path, "skipped", "不是压缩包（文件头不匹配）")
        self.log(f"  · 识别为 {kind}（按文件头 / 尾部特征）")

        order = [KIND_SUFFIX.get(kind, ""), *STRONG_SUFFIXES]
        order = [item for index, item in enumerate(order)
                 if item and item not in order[:index]]

        for suffix in order:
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
                ok, _warning, detail = self._extract_and_finish(
                    candidate, stem_hint=path.stem, place_mode=place_mode,
                    avoid_name=path.name,
                )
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
                return FileReport(path, "success", detail,
                                  output_path=getattr(self, "last_output", None))
            if "密码" in detail:
                self.log("  · 密码不对，换后缀同样打不开，停止尝试其它后缀")
                return FileReport(path, "failed", detail)
            if move_failed:
                self.log("  · 解压成功但移动失败，停止尝试其它后缀")
                return FileReport(path, "failed", detail)

        self.log("  · 各后缀均尝试失败，已跳过（文件名已还原）")
        return FileReport(path, "skipped", "各后缀尝试均失败")

    # ---- 核心：试密码 + 解压 + 合并 + 删除 ----
    def _extract_and_finish(self, archive: Path,
                            stem_hint: str = "",
                            place_mode: str = "archive",
                            avoid_name: str = "") -> Tuple[bool, bool, str]:
        parent = archive.parent
        self.last_output: Optional[Path] = None
        stage = make_stage_dir(parent)
        if stage is None:
            return False, False, f"无法在 {parent} 创建临时目录（可能无写权限）"

        candidates = build_candidates(self._passwords(), self.settings.known_passwords)
        self.log(f"  · 候选密码 {len(candidates)} 个（首个为空密码）")
        self._last_tried = list(candidates)
        self._last_matched = ""
        self._last_reason = ""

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
            self._last_reason = reason
            return False, False, f"{reason}（已尝试 {tried_count} 个密码）"
        if success_password:
            self.log(f"  · 解压成功（密码：{display_password(success_password)}）")
        else:
            self.log("  · 解压成功（无密码）")
        self._last_matched = success_password
        if success_password and self._on_password_success:
            self._on_password_success(success_password)

        # 过滤删除：先把哈希命中的文件挪走（只进回收站），再做"去壳"整理
        if self.settings.filter_delete:
            self._filter_by_hash(stage)

        # 先删压缩包（按设置：回收站 / 彻底删除），再把临时目录里的内容搬出去。
        # 顺序是需求要求的：先删包、后移动。移动若失败，内容仍会保留在「移动失败」目录里。
        delete_error = ""
        keep_archive = bool(warning and self.settings.keep_on_warning)
        if keep_archive:
            self.log("  · 解压工具报告警告，压缩包已保留")
        else:
            delete_error = self._delete_archive(archive)
            if delete_error:
                self.log(f"  ! 删除压缩包失败：{delete_error}")
            else:
                self.log("  · 已删除压缩包")

        placed, detail = self._place_extracted(stage, archive, stem_hint, place_mode, avoid_name)
        if not placed:
            failed_dir = rename_failed_stage(stage, parent)
            self.log(f"  ! 整理/移动到目标文件夹失败：{detail}")
            self.log(f"  · 解压出的内容已保留在：{failed_dir.name}")
            return False, False, f"移动失败：{detail}（内容保留在 {failed_dir.name}）"

        if delete_error:
            return True, False, f"解压完成，但删除压缩包失败：{delete_error}"
        if keep_archive:
            return True, True, "解压完成（有警告，压缩包保留）"
        return True, False, "解压完成，已删除压缩包"

    # ---- 去壳整理：决定解压出来的东西最终放在哪 ----
    def _resolve_container_name(self, reference: str, top_name: str) -> str:
        """决定用哪个名字做容器（长名字规则）。

        long_name_rule 开启、且两个名字"说的是同一个东西"时（忽略大小写：
        完全相同 / 相似度 >= 0.50 / 互相包含），返回**较长的那个名字**；
        否则返回 reference（保持原有行为）。

        例：包名 ASDFG、解压出 80-ASDFGHJKL/ → 相似度 0.588 → 用 80-ASDFGHJKL。
        """
        if not self.settings.long_name_rule:
            return reference
        if not names_are_similar(reference, top_name):
            return reference
        longer = pick_longer_name(reference, top_name)
        if longer.casefold() != reference.casefold():
            self.log(f"  · 名字相似（{reference} ↔ {top_name}），改用长名字：{longer}")
        return longer

    def _place_extracted(self, stage: Path, archive: Path,
                         stem_hint: str = "",
                         place_mode: str = "archive",
                         avoid_name: str = "") -> Tuple[bool, str]:
        """把临时目录里的解压结果整理成最终形态。

        place_mode 决定"最终落在哪一层"：
        · into_parent：拖入的文件夹里只有这一个包 → 内容直接摊进该文件夹，
          文件夹本身就是容器，不再多包一层；
        · wrap：拖入的文件夹里有多个包 → 每个包的结果各占一个与包同名的子文件夹；
        · archive：直接拖的是压缩包文件 → 生成与包同名的文件夹。

        三种模式共用同一套"去壳"规则：
        · 解压结果只有一个文件 → 不建文件夹，直接把文件改名为"包名 + 原后缀"放到包旁边；
        · 顶层只有一个同名文件夹 → 直接搬它，避免 名字/名字 套娃；
        · 顶层全是"每夹只有一个文件"的文件夹 → 文件提到上一层；
        · 其余（散文件 / 混合 / 多个文件夹）→ 整体放进目标文件夹。
        """
        parent = archive.parent
        # 本次解压的最终落点；各成功分支在返回前设置，供 FileReport 记录。
        # 约定：单文件 → 具体文件；多文件/文件夹 → 文件夹；空包 → None。
        self.last_output: Optional[Path] = None

        # 先省略同名套娃（k1/k1/x → k1/x），后面所有判断都基于整理后的形态
        flattened = flatten_same_name_nesting(stage)
        if flattened:
            self.log(f"  · 省略套娃：合并同名文件夹 {flattened} 层")

        items = list_entries(stage)

        # 空压缩包：没什么可整理的
        if not items:
            shutil.rmtree(stage, ignore_errors=True)
            self.log("  · 压缩包里没有文件，未生成文件夹")
            return True, ""

        stem = (stem_hint or archive_stem(archive) or "解压结果").strip()

        # ---- 单包直铺：内容直接进拖入的那个文件夹（into_root 还要处理"只剩一个文件"）----
        if place_mode in ("into_parent", "into_root"):
            containers = [e for e in items
                          if e.is_dir() and e.name.casefold() == stem.casefold()]
            if containers:
                moved, error = self._merge_containers_into(stage, parent, containers)
                if error:
                    return False, error
                note = f"，保留空壳 {containers[0].name}" if self.settings.keep_shell else ""
                self.log(f"  · 内容已摊入：{parent.name}（{moved} 个文件{note}）")
            else:
                top = items[0] if len(items) == 1 and items[0].is_dir() else None
                if top is not None and top.name.casefold() != parent.name.casefold():
                    # 长名字规则：拖入的文件夹名 vs 解压出的套娃文件夹名
                    container = self._resolve_container_name(parent.name, top.name)
                    if container.casefold() == top.name.casefold():
                        # 长名字就是套娃文件夹本身 → 整个搬进来，保留其内部结构
                        hoisted = hoist_single_file_children(top)
                        if hoisted:
                            self.log(f"  · 省套娃：从 {hoisted} 个子文件夹里提出文件")
                        collapsed = collapse_single_chain(top)
                        if collapsed:
                            self.log(f"  · 省套娃：向上合并 {collapsed} 层目录")
                        error = move_into(top, parent, self.settings.overwrite)
                        if error:
                            return False, error
                        shutil.rmtree(stage, ignore_errors=True)
                        self.log(f"  · 已放到：{parent.name}\\{top.name}")
                    else:
                        moved, error = self._flatten_top_into(top, parent)
                        if error:
                            return False, error
                        shutil.rmtree(stage, ignore_errors=True)
                        note = f"，保留空壳 {top.name}" if self.settings.keep_shell else ""
                        self.log(f"  · 内容已摊入：{parent.name}（{moved} 个文件{note}）")
                else:
                    hoisted = hoist_single_file_children(stage)
                    if hoisted:
                        self.log(f"  · 省套娃：把 {hoisted} 个文件夹里的文件提到上层")
                    error = self._dump_into(stage, parent)
                    if error:
                        return False, error
                    self.log(f"  · 解压结果已摊入文件夹：{parent.name}")

            # 拖入的文件夹里只有一个包，且摊平后只剩一个文件：
            # 改名成"文件夹名 + 原后缀"挪到上一层，然后直接把这一层删掉
            if place_mode == "into_root":
                hoisted_to = self._hoist_single_file_out(parent)
                if hoisted_to is not None:
                    self.last_output = hoisted_to
                    return True, ""
            self.last_output = parent
            return True, ""

        # ---- 只有一个文件：不建文件夹，改名成"包名 + 原后缀"放回包所在目录 ----
        only_file = single_file_payload(stage)
        if (
            only_file is not None
            and len(items) == 1 and items[0].is_dir()
            and items[0].name == stem
            and (parent / stem).is_dir()
        ):
            # 例外：本身自带同名文件夹、而这个文件夹已经存在 → 并进去，
            # 不要在旁边另生成一个"包名.后缀"，否则同一份内容会被拆成两处。
            only_file = None
        if only_file is not None:
            new_name = f"{stem}{only_file.suffix}" if only_file.suffix else stem
            blocked = {(avoid_name or archive.name).lower(), archive.name.lower()}
            if new_name.lower() in blocked:
                # 改出来的名字正好等于压缩包自己（如 伪装.txt 里只有一个 txt），
                # 保留原文件名，别把解出来的文件顶替成压缩包的名字
                new_name = only_file.name
            source = only_file
            if only_file.name != new_name:
                try:
                    renamed = only_file.with_name(new_name)
                    os.replace(only_file, renamed)
                    source = renamed
                except OSError as exc:
                    self.log(f"  · 单文件改名失败（保留原名）：{exc}")
                    source = only_file
            error = move_into(source, parent, self.settings.overwrite)
            if error:
                return False, error
            shutil.rmtree(stage, ignore_errors=True)
            self.log(f"  · 压缩包里只有一个文件，直接改名为：{source.name}")
            # source 还在临时 stage 里，move_into 后真实落点是 parent / source.name
            self.last_output = parent / source.name
            return True, ""

        # ---- 只有一个顶层文件夹、且名字就是目标名：直接搬它（避免 名字/名字）----
        if len(items) == 1 and items[0].is_dir() \
                and items[0].name.casefold() == stem.casefold():
            top = items[0]
            hoisted = hoist_single_file_children(top)
            if hoisted:
                self.log(f"  · 省套娃：从 {hoisted} 个子文件夹里提出文件")
            collapsed = collapse_single_chain(top)
            if collapsed:
                self.log(f"  · 省套娃：向上合并 {collapsed} 层目录")
            if (parent / top.name).exists():
                self.log(f"  · 目标已存在同名文件夹，合并进：{top.name}")
            error = move_into(top, parent, self.settings.overwrite)
            if error:
                return False, error
            shutil.rmtree(stage, ignore_errors=True)
            self.log(f"  · 已放到：{top.name}")
            self.last_output = parent / top.name
            return True, ""

        # ---- 只有一个顶层文件夹、但名字与包名不同 ----
        if len(items) == 1 and items[0].is_dir() \
                and items[0].name.casefold() != stem.casefold():
            top = items[0]
            # 长名字规则：包名 vs 解压出的套娃文件夹名
            container = self._resolve_container_name(stem, top.name)
            if container.casefold() == top.name.casefold():
                # 长名字就是套娃文件夹本身 → 整个搬出去，保留其内部结构
                hoisted = hoist_single_file_children(top)
                if hoisted:
                    self.log(f"  · 省套娃：从 {hoisted} 个子文件夹里提出文件")
                collapsed = collapse_single_chain(top)
                if collapsed:
                    self.log(f"  · 省套娃：向上合并 {collapsed} 层目录")
                if (parent / top.name).exists():
                    self.log(f"  · 目标已存在同名文件夹，合并进：{top.name}")
                error = move_into(top, parent, self.settings.overwrite)
                if error:
                    return False, error
                shutil.rmtree(stage, ignore_errors=True)
                self.log(f"  · 已放到：{top.name}")
                self.last_output = parent / top.name
                return True, ""
            # 否则按（可能是长名字的）容器名建夹，把里面的文件全部摊到这一层
            moved, error = self._flatten_top_into(top, parent / container)
            if error:
                return False, error
            shutil.rmtree(stage, ignore_errors=True)
            note = f"，保留空壳 {top.name}" if self.settings.keep_shell else ""
            self.log(f"  · 内容已摊入：{container}（{moved} 个文件{note}）")
            self.last_output = parent / container
            return True, ""

        # ---- 顶层是"同名文件夹 + 其它文件/文件夹"：
        #      同名文件夹当容器摊平，其余顶层项原样搬进包名夹 ----
        containers = [e for e in items
                      if e.is_dir() and e.name.casefold() == stem.casefold()]
        if containers:
            moved, error = self._merge_containers_into(stage, parent / stem, containers)
            if error:
                return False, error
            note = f"，保留空壳 {containers[0].name}" if self.settings.keep_shell else ""
            self.log(f"  · 内容已摊入：{stem}（{moved} 个文件{note}）")
            self.last_output = parent / stem
            return True, ""

        # ---- 其余情况：整体放进"与包同名"的文件夹 ----
        hoisted = hoist_single_file_children(stage)
        if hoisted:
            self.log(f"  · 省套娃：把 {hoisted} 个文件夹里的文件提到上层")
        target = parent / stem
        if target.exists():
            self.log(f"  · 目标已存在同名文件夹，合并进：{stem}")
        error = move_dir_as(stage, target, self.settings.overwrite)
        if error:
            return False, error
        self.log(f"  · 解压结果已整理为文件夹：{stem}")
        self.last_output = target
        return True, ""

    def _hoist_single_file_out(self, folder: Path) -> Optional[Path]:
        """文件夹里只剩一个文件：改名成"文件夹名+后缀"移到上一层，再直接删掉这个文件夹。

        只在"拖入的就是这个文件夹"时调用（into_root），避免误删用户的子目录。
        删除走 rmtree（不进回收站）。
        返回外移后的文件路径；不适用或失败时返回 None。
        """
        remaining = list(iter_files(folder))
        if len(remaining) != 1:
            return None
        source = remaining[0]
        name = f"{folder.name}{source.suffix}" if source.suffix else folder.name
        try:
            destination = unique_target(folder.parent, name)
            shutil.move(str(source), str(destination))
        except OSError as exc:
            self.log(f"  · 单文件外移失败（留在原文件夹）：{exc}")
            return None
        try:
            shutil.rmtree(folder)
            gone = "，已删除该文件夹"
        except OSError as exc:
            gone = f"，但文件夹删不掉（{exc}）"
        self.log(f"  · 只剩一个文件，已改名为 {destination.name} 放到上一层{gone}")
        return destination

    def _merge_containers_into(self, stage: Path, target: Path,
                               folders: List[Path]) -> Tuple[int, str]:
        """把指定容器文件夹里的文件摊进 target，stage 里剩下的顶层项也原样搬进 target。

        空掉的容器文件夹按设置决定保留（只留最外层这一层）还是删掉。
        返回 (摊出去的文件数, 错误描述)。
        """
        try:
            target.mkdir(parents=True, exist_ok=True)
        except OSError as exc:
            return 0, str(exc)

        moved = 0
        for folder in folders:
            count, error = flatten_files_into(folder, target)
            moved += count
            if error:
                return moved, error
            prune_empty_dirs(folder)
            # 目标自己也叫这个名字时不能往里搬，否则就是 target/target 套娃
            if self.settings.keep_shell and folder.name.casefold() != target.name.casefold():
                error = move_into(folder, target, self.settings.overwrite)
                if error:
                    return moved, error
            else:
                shutil.rmtree(folder, ignore_errors=True)

        for entry in list_entries(stage):
            error = move_into(entry, target, self.settings.overwrite)
            if error:
                return moved, error
        shutil.rmtree(stage, ignore_errors=True)
        return moved, ""

    def _flatten_top_into(self, top: Path, target: Path) -> Tuple[int, str]:
        """把 top 里的文件全部摊到 target 根，top 自己作为空文件夹留在 target 里。

        返回 (摊出去的文件数, 错误描述)；没有错误时错误描述为 ""。
        """
        try:
            target.mkdir(parents=True, exist_ok=True)
        except OSError as exc:
            return 0, str(exc)
        moved, error = flatten_files_into(top, target)
        if error:
            return moved, error
        prune_empty_dirs(top)
        if self.settings.keep_shell:
            # 需要保留空壳：把摊空的文件夹本身也搬进目标
            error = move_into(top, target, self.settings.overwrite)
            if error:
                return moved, error
        else:
            shutil.rmtree(top, ignore_errors=True)
        return moved, ""

    def _dump_into(self, stage: Path, target_dir: Path) -> Optional[str]:
        """把 stage 下的每一项直接移动到 target_dir（同名按覆盖策略处理）。"""
        for entry in list_entries(stage):
            error = move_into(entry, target_dir, self.settings.overwrite)
            if error:
                return error
        shutil.rmtree(stage, ignore_errors=True)
        return None

    # ---- 坏包结果报告 ----
    def _write_bad_report(self, archive: Path, detail: str) -> None:
        """坏包（解压失败）时，在压缩包旁边生成「包名结果.txt」。

        记录：压缩包名、失败原因、试过的密码、最终匹配上的密码（失败时为"无"）。
        受设置 bad_report 控制（默认开启）。坏包本身**不会**被删除。
        """
        if not self.settings.bad_report:
            return
        if not detail or detail.startswith("已取消"):
            return
        stem = archive_stem(archive)
        target = archive.parent / f"{stem}结果.txt"
        tried = self._last_tried or []
        matched = self._last_matched or ""
        lines = [
            f"压缩包：{archive.name}",
            f"完整路径：{archive}",
            f"时间：{time.strftime('%Y-%m-%d %H:%M:%S')}",
            f"结果：解压失败",
            f"失败原因：{self._last_reason or detail}",
            "",
            f"尝试过的密码（{len(tried)} 个）：",
        ]
        for index, item in enumerate(tried, start=1):
            lines.append(f"  {index}. {display_password(item)}")
        lines.append("")
        lines.append(f"匹配的密码：{display_password(matched) if matched else '无（全部失败）'}")
        payload = "\n".join(lines) + "\n"
        try:
            target.write_text(payload, encoding="utf-8")
        except OSError as exc:
            self.log(f"  ! 无法写入结果文件：{exc}")
            return
        self.log(f"  · 已生成结果文件：{target.name}")

    # ---- 过滤删除：哈希命中就丢回收站 ----
    def _filter_by_hash(self, stage: Path) -> int:
        known = set(self.settings.filter_hashes)
        if not known:
            return 0
        removed = 0
        for item in list(iter_files(stage)):
            digest = file_sha256(item)
            if not digest or digest not in known:
                continue
            error = recycle_paths([str(item)])
            if error is not None:
                self.log(f"    - 哈希命中但回收站删除失败：{item.name}（{error}）")
                continue
            removed += 1
            self.log(f"    - 哈希命中，已移到回收站：{item.name}")
        return removed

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
FONT_HEADER = ("Microsoft YaHei UI", 13, "bold")
DROP_BG = "#f2f6f9"

# ---- 悬浮球配色（浅底 + 鲜艳图案）----
BALL_BG_FACE = "#eef3f8"
BALL_FG_FACE = "#2b3a48"
BALL_BG_OK = "#d6f5dc"
BALL_FG_OK = "#12b34a"
BALL_BG_BAD = "#fbdcdc"
BALL_FG_BAD = "#e11d1d"
BALL_BG_WARN = "#fdf1c7"
BALL_FG_WARN = "#f08a00"
BALL_SPIN = "#2f6fd0"
BALL_MIN_SIZE = 25
BALL_MAX_SIZE = 100
BALL_DEFAULT_SIZE = 64


class SettingsPanel(ttk.Frame):
    """密码组设置面板（可内嵌到主窗口）。

    布局要点：
    · 上方一行是"运行日志保存档位"下拉；
    · 中间左右各占一半：左边密码组编辑器，右边过滤删除（哈希）；
      过滤删除关闭时右边整块隐藏，左边恢复占满整行。
    """

    def __init__(self, master, app: "App", on_close=None):  # noqa: ANN001
        super().__init__(master, padding=10)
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
        self.var_keep_shell = tk.BooleanVar(value=app.settings.keep_shell)
        self.var_bad_report = tk.BooleanVar(value=app.settings.bad_report)
        self.var_long_name = tk.BooleanVar(value=app.settings.long_name_rule)
        self.var_extract_android = tk.BooleanVar(value=app.settings.extract_android)
        self.var_filter = tk.BooleanVar(value=app.settings.filter_delete)

        # ---- 第 1 行：运行日志档位 ----
        log_row = ttk.Frame(self)
        log_row.pack(fill="x")
        ttk.Label(log_row, text="运行日志保存：", font=FONT_UI).pack(side="left")
        self.cmb_log_mode = ttk.Combobox(
            log_row, values=LOG_MODE_LABELS, state="readonly", width=16,
        )
        self.cmb_log_mode.current(app.settings.log_mode)
        self.cmb_log_mode.pack(side="left")
        self.cmb_log_mode.bind("<<ComboboxSelected>>", self._on_log_mode_changed)
        ttk.Label(
            log_row,
            text="0 档不写文件 ｜ 1 档只记时间+成功文件 ｜ 2 档完整日志",
            foreground="#666666",
            font=FONT_UI,
        ).pack(side="left", padx=(10, 0))

        # ---- 第 2 行：过滤删除开关 ----
        self.chk_filter = ttk.Checkbutton(
            self,
            text="开启过滤删除（解压出的文件哈希命中记录时，把它移到回收站）",
            variable=self.var_filter,
            command=self._on_filter_toggled,
        )
        self.chk_filter.pack(anchor="w", pady=(6, 2))

        # ---- 第 3 段：左右对半 ----
        body = ttk.Frame(self)
        body.pack(fill="both", expand=True, pady=(4, 0))
        body.columnconfigure(0, weight=1, uniform="half")
        body.columnconfigure(1, weight=1, uniform="half")
        body.rowconfigure(0, weight=1)
        self.body = body

        left = ttk.LabelFrame(body, text=" 密码组 ", padding=6)
        left.grid(row=0, column=0, sticky="nsew", padx=(0, 4))
        ttk.Label(
            left,
            text=f"密码文件：{app.settings.password_file}",
            font=FONT_UI,
            wraplength=380,
            justify="left",
        ).pack(anchor="w")
        ttk.Label(
            left,
            text="一行一个密码；空行与 # 开头的行会被忽略；自动兼容 UTF-8 / GBK。",
            foreground="#666666",
            font=FONT_UI,
            wraplength=380,
            justify="left",
        ).pack(anchor="w", pady=(2, 4))
        self.text = ScrolledText(left, height=6, width=40,
                                   font=("Consolas", 10), wrap="none")
        self.text.pack(fill="both", expand=True)
        self._reload_text()

        right = ttk.LabelFrame(body, text=" 过滤删除（按哈希） ", padding=6)
        right.grid(row=0, column=1, sticky="nsew", padx=(4, 0))
        self.filter_frame = right
        ttk.Label(
            right,
            text="拖文件到这里，或粘贴文件/文件夹路径后按回车：记录它的哈希。",
            foreground="#666666",
            font=FONT_UI,
            wraplength=380,
            justify="left",
        ).pack(anchor="w")

        entry_row = ttk.Frame(right)
        entry_row.pack(fill="x", pady=(4, 4))
        self.entry_hash = ttk.Entry(entry_row, font=FONT_UI)
        self.entry_hash.pack(side="left", fill="x", expand=True)
        self.entry_hash.bind("<Return>", self._on_add_hash_path)
        ttk.Button(entry_row, text="添加…", width=6,
                   command=self._pick_hash_files).pack(side="left", padx=(4, 0))

        list_row = ttk.Frame(right)
        list_row.pack(fill="both", expand=True)
        self.hash_list = tk.Listbox(
            list_row, height=5, font=("Consolas", 9), activestyle="none",
            selectmode="extended", exportselection=False,
        )
        hash_scroll = ttk.Scrollbar(list_row, orient="vertical",
                                    command=self.hash_list.yview)
        self.hash_list.configure(yscrollcommand=hash_scroll.set)
        self.hash_list.pack(side="left", fill="both", expand=True)
        hash_scroll.pack(side="right", fill="y")
        # 多两条删除途径：Delete 键、右键菜单（防止"点了没反应"的困惑）
        self.hash_list.bind("<Delete>", self._on_hash_delete_key)
        self.hash_list.bind("<Button-3>", self._hash_menu)

        hash_buttons = ttk.Frame(right)
        hash_buttons.pack(fill="x", pady=(4, 0))
        self.lbl_hash_count = ttk.Label(hash_buttons, text="", foreground="#666666",
                                        font=FONT_UI)
        self.lbl_hash_count.pack(side="left")
        ttk.Button(hash_buttons, text="删除选中", width=9,
                   command=self._remove_selected_hashes).pack(side="right")
        ttk.Button(hash_buttons, text="清空记录", width=9,
                   command=self._clear_hashes).pack(side="right", padx=(0, 4))

        self._refresh_hash_list()
        self._apply_filter_visibility()

        # ---- 其它选项（两列排布，省高度）----
        options = ttk.LabelFrame(self, text=" 其它选项 ", padding=6)
        options.pack(fill="x", pady=(8, 0))
        options.columnconfigure(0, weight=1, uniform="optcol")
        options.columnconfigure(1, weight=1, uniform="optcol")
        ttk.Checkbutton(options, text="删除压缩包时放进回收站（取消 = 彻底删除）",
                        variable=self.var_recycle).grid(row=0, column=0, sticky="w")
        ttk.Checkbutton(options, text="同名文件时覆盖（取消 = 跳过同名）",
                        variable=self.var_overwrite).grid(row=0, column=1, sticky="w")
        ttk.Checkbutton(options, text="工具报警告时保留压缩包（更安全）",
                        variable=self.var_keep_warn).grid(row=1, column=0, sticky="w")
        ttk.Checkbutton(options, text="拖入新文件时清除旧队列和日志",
                        variable=self.var_clear_on_drop).grid(row=1, column=1, sticky="w")

        ttk.Checkbutton(options, text="摊平后保留被摊空的文件夹（默认不保留）",
                        variable=self.var_keep_shell).grid(
            row=2, column=0, sticky="w", pady=(2, 0))
        ttk.Checkbutton(options, text="也解压安装包：.apk .xapk .apks .cab .msi 等（默认跳过）",
                        variable=self.var_extract_android).grid(
            row=2, column=1, sticky="w", pady=(2, 0))

        ttk.Checkbutton(options, text="坏包（解压失败）时生成「包名结果.txt」记录原因与密码",
                        variable=self.var_bad_report).grid(
            row=3, column=0, columnspan=2, sticky="w", pady=(2, 0))

        ttk.Checkbutton(options,
                        text="名字相似时用长名字做容器（相似度≥50% 或互相包含，忽略大小写）",
                        variable=self.var_long_name).grid(
            row=4, column=0, columnspan=2, sticky="w", pady=(2, 0))

        # ---- 预留：外部工具辅助解包（解除伪装 / 特定加密压缩）----
        ext_row = ttk.Frame(options)
        ext_row.grid(row=5, column=0, columnspan=2, sticky="ew", pady=(4, 0))
        ttk.Checkbutton(ext_row, text="启用外部工具辅助解包（预留功能，默认关闭）",
                        variable=self.var_external_tool).pack(side="left")
        ttk.Button(ext_row, text="外部工具设置…",
                   command=self._open_external_tool_config).pack(side="right")

        known = app.settings.known_passwords
        known_row = ttk.Frame(options)
        known_row.grid(row=6, column=0, columnspan=2, sticky="ew", pady=(6, 0))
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

    # ---- 日志档位 ----
    def _on_log_mode_changed(self, event=None) -> None:  # noqa: ANN001
        mode = clamp_log_mode(self.cmb_log_mode.current())
        self.app.apply_log_mode(mode)

    # ---- 过滤删除 ----
    def _on_filter_toggled(self) -> None:
        enabled = bool(self.var_filter.get())
        self.app.settings.data["filter_delete"] = enabled
        self.app.settings.save()
        self._apply_filter_visibility()
        self.app.log(f"过滤删除已{'开启' if enabled else '关闭'}")

    def _apply_filter_visibility(self) -> None:
        enabled = bool(self.var_filter.get())
        if enabled:
            self.body.columnconfigure(1, weight=1, uniform="half")
            self.filter_frame.grid(row=0, column=1, sticky="nsew", padx=(4, 0))
        else:
            self.filter_frame.grid_remove()
            self.body.columnconfigure(1, weight=0, uniform="")

    def _refresh_hash_list(self) -> None:
        self.hash_list.delete(0, "end")
        values = self.app.settings.data.get("filter_hashes") or []
        for item in values:
            if isinstance(item, dict):
                name = str(item.get("n") or "") or "(未命名)"
                digest = str(item.get("h") or "")
            else:
                name, digest = "(未命名)", str(item or "")
            self.hash_list.insert("end", f"{digest[:16]}…  {name}")
        self.lbl_hash_count.configure(text=f"已记录 {len(values)} 个")

    def _record_hashes(self, paths: Iterable[str]) -> int:
        added = 0
        for raw in paths:
            target = Path(clean_path_text(str(raw)))
            try:
                if target.is_file():
                    items = [target]
                elif target.is_dir():
                    items = list(iter_files(target, 200))
                else:
                    self.app.log(f"过滤删除：路径无效 -> {target}")
                    continue
            except OSError:
                continue
            for item in items:
                digest = file_sha256(item)
                if not digest:
                    continue
                if self.app.settings.add_filter_hash(digest, item.name):
                    added += 1
        self._refresh_hash_list()
        if added:
            self.app.log(f"过滤删除：已记录 {added} 个文件的哈希")
        return added

    def record_paths(self, paths: Iterable[str]) -> int:
        """供主窗口拖拽回调调用：把拖进来的文件记成哈希。"""
        return self._record_hashes(paths)

    def _on_add_hash_path(self, event=None) -> None:  # noqa: ANN001
        text = self.entry_hash.get()
        if not text.strip():
            return
        self._record_hashes([text])
        self.entry_hash.delete(0, "end")

    def _pick_hash_files(self) -> None:
        from tkinter import filedialog
        paths = filedialog.askopenfilenames(parent=self, title="选择要记录哈希的文件")
        if paths:
            self._record_hashes(paths)

    def _remove_selected_hashes(self) -> None:
        """删除列表里选中的哈希记录（按哈希值删除，不依赖行号）。

        按值删除的好处：列表刷新/重复项/排序都不会删错行；
        删空了会明确提示，不再"点了没反应"。
        """
        selection = list(self.hash_list.curselection())
        if not selection:
            self.app.log("过滤删除：请先在列表里选中要删除的记录（也支持按 Delete 键 / 右键菜单）")
            return

        victims: set = set()
        values = list(self.app.settings.data.get("filter_hashes") or [])
        for index in selection:
            if 0 <= index < len(values):
                item = values[index]
                if isinstance(item, dict):
                    victims.add(str(item.get("h") or "").strip().lower())
                else:
                    victims.add(str(item or "").strip().lower())
        victims.discard("")

        kept = []
        for item in values:
            digest = (str(item.get("h") or "") if isinstance(item, dict) else str(item or ""))
            if digest.strip().lower() in victims:
                continue
            kept.append(item)

        removed = len(values) - len(kept)
        self.app.settings.data["filter_hashes"] = kept
        self.app.settings.save()
        self._refresh_hash_list()
        self.app.log(f"过滤删除：已删除 {removed} 条哈希记录（剩余 {len(kept)} 条）")

    def _on_hash_delete_key(self, event=None) -> str:  # noqa: ANN001
        self._remove_selected_hashes()
        return "break"

    def _hash_menu(self, event) -> str:  # noqa: ANN001
        """哈希列表右键菜单。"""
        index = self.hash_list.nearest(event.y)
        if index >= 0:
            self.hash_list.selection_clear(0, "end")
            self.hash_list.selection_set(index)
        menu = tk.Menu(self, tearoff=0)
        menu.add_command(label="删除选中", command=self._remove_selected_hashes)
        menu.add_command(label="清空记录", command=self._clear_hashes)
        try:
            menu.tk_popup(event.x_root, event.y_root)
        finally:
            menu.grab_release()
        return "break"

    def _clear_hashes(self) -> None:
        if not messagebox.askyesno("确认", "清空所有已记录的哈希？", parent=self):
            return
        self.app.settings.data["filter_hashes"] = []
        self.app.settings.save()
        self._refresh_hash_list()

    # ---- 其它 ----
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
        self.app.settings.data["keep_shell"] = bool(self.var_keep_shell.get())
        self.app.settings.data["bad_report"] = bool(self.var_bad_report.get())
        self.app.settings.data["long_name_rule"] = bool(self.var_long_name.get())
        self.app.settings.data["extract_android"] = bool(self.var_extract_android.get())
        self.app.settings.data["overwrite"] = bool(self.var_overwrite.get())
        self.app.settings.data["keep_on_warning"] = bool(self.var_keep_warn.get())
        self.app.settings.data["auto_clear_on_drop"] = bool(self.var_clear_on_drop.get())
        self.app.settings.data["external_tool_enable"] = bool(self.var_external_tool.get())
        self.app.settings.data["filter_delete"] = bool(self.var_filter.get())
        self.app.settings.data["log_mode"] = clamp_log_mode(self.cmb_log_mode.current())
        self.app.settings.save()
        self.app.logger.set_mode(self.app.settings.log_mode)
        self.app.log(f"密码组已保存（{len(load_password_file(self.app.settings.password_file))} 个密码）")


class App:
    def __init__(self, root: tk.Tk, dnd_ready: bool, settings: Optional[SettingsStore] = None):
        self.root = root
        self.dnd_ready = dnd_ready

        self.settings = settings if settings is not None else SettingsStore()
        self.logger = RunLogger(self.settings.dir, self.settings.log_mode)
        self.engine = build_engine(self.settings)

        self.queue_q: "queue.Queue[Tuple[str, Path, List[Path], str]]" = queue.Queue()
        self.ui_q: "queue.Queue[tuple]" = queue.Queue()
        self.stop_event = threading.Event()      # 终止当前任务 + 丢弃队列
        self.pause_event = threading.Event()     # 暂停：当前包处理完就停下等恢复
        self._shutdown = threading.Event()       # 真正退出程序
        self._stop_pending = False               # 已点终止，等当前任务收尾后清 stop_event
        self._held = None                        # 已出队但被暂停卡住的任务
        self.busy = False
        self.counter = 0
        self.stats = {"success": 0, "skipped": 0, "failed": 0, "cancelled": 0}
        # 只记录"仍在队列中/正在处理"的文件，处理完成后即释放，
        # 这样用户改了强转模式或密码后重新拖入同一文件可以重试。
        self._active_paths: set = set()
        self._volume_groups: dict = {}       # 同组分卷只入队一次：group key -> 已入队的文件名
        self._pending = 0                    # 已入队但还没处理完的任务数（判断"这一批"结束）
        # 队列行 → 打开用的路径信息（双击/右键菜单）。
        # 每项：{"src": Path, "output": Optional[Path], "status": str}
        # src 是原始压缩包；output 是解压成功后的落点（单文件→文件，多文件→文件夹）。
        self._row_info: dict = {}

        self._refresh_folders: set = set()   # 状态2：本批次待刷新的文件夹
        self._batch_had_success = False
        self._batch_counts = {"success": 0, "skipped": 0, "failed": 0, "cancelled": 0}

        # 悬浮球状态
        self._ball_mode = False
        self._ball_state = "face"            # face / busy / success / failed / mixed
        self._ball_spin_job = None
        self._ball_spin_angle = 0
        self._saved_geometry = ""
        self._flash_job = None

        self.processor = Processor(
            engine=self.engine,
            settings=self.settings,
            log=self._thread_log,
            abort=self.stop_event.is_set,
            password_provider=self._password_candidates,
            on_password_success=self._remember_password,
        )

        self._build_ui()
        self.filedrop = WindowsFileDrop(self._on_files_dropped, self._on_empty_drop)
        self.dnd_ok = self.filedrop.install(self.root)
        self._bind_dnd()

        self.worker = threading.Thread(target=self._worker_loop, name="unzip-worker", daemon=True)
        self.worker.start()
        self.root.after(80, self._pump_ui)
        self.root.protocol("WM_DELETE_WINDOW", self._on_close)

        self.log(f"{WINDOW_TITLE} v{APP_VERSION}")
        if self.dnd_ok:
            self.log("拖拽已就绪：把压缩包 / 文件夹直接拖进窗口即可。")
        else:
            self.log("提示：系统拖拽注册失败，请用下方「添加文件…」按钮。")
        self.log(f"引擎：{getattr(self.engine, 'name', '未知')}"
                 + (f"（{getattr(self.engine, 'exe', '')}）" if hasattr(self.engine, "exe") else ""))
        if getattr(self.engine, "name", "") not in ("Bandizip", "7-Zip"):
            self.log("警告：未检测到 Bandizip(bz.exe)，已退回内置引擎；"
                     "RAR / 加密 7z / 分卷可能无法解压。")
        self.log(f"运行日志：{self.logger.mode_text}")


    # ---------------- UI ----------------
    def _build_ui(self) -> None:
        root = self.root
        root.title(f"{WINDOW_TITLE} v{APP_VERSION}")
        saved = str(self.settings.data.get("window_geometry") or "").strip()
        scale = self.ui_scale()
        screen_w = root.winfo_screenwidth()
        screen_h = root.winfo_screenheight()
        root.geometry(saved if saved else self._default_geometry())
        self._min_size = (int(700 * scale), int(360 * scale))
        root.attributes("-topmost", bool(self.settings.data.get("always_on_top", True)))
        try:
            style = ttk.Style()
            if "vista" in style.theme_names():
                style.theme_use("vista")
        except tk.TclError:
            pass

        # ---- 正常模式的所有控件都挂在这个容器里，方便整体切换成悬浮球 ----
        self.main_container = ttk.Frame(root)
        self.main_container.pack(fill="both", expand=True)

        # ---- 可滚动容器：窗口缩小时上下滑动，左右始终铺满（不出现横向滚动）----
        self.vbar = ttk.Scrollbar(self.main_container, orient="vertical")
        self.canvas = tk.Canvas(
            self.main_container, highlightthickness=0, bd=0,
            bg=self._theme_bg(), yscrollcommand=self._on_scrollbar_set,
        )
        self.canvas.pack(side="left", fill="both", expand=True)
        self.vbar.configure(command=self.canvas.yview)
        self._scrollbar_visible = False

        holder = ttk.Frame(self.canvas)
        self.content = holder
        self._holder_id = self.canvas.create_window((0, 0), window=holder, anchor="nw")
        holder.bind("<Configure>", self._on_content_configure)
        self.canvas.bind("<Configure>", self._on_canvas_configure)
        # 鼠标滚轮只在指针位于内容区时接管，避免抢走日志/列表自己的滚动
        self.canvas.bind("<Enter>", lambda e: self._bind_wheel(True))
        self.canvas.bind("<Leave>", lambda e: self._bind_wheel(False))

        # ---- 顶部按钮行：四个按钮自适应四等分占满一行 ----
        top = ttk.Frame(holder, padding=(10, 6, 10, 4))
        top.pack(fill="x")
        for col in range(4):
            top.columnconfigure(col, weight=1, uniform="topbtns")
        # 四个按钮统一用 tk.Button + 相同字体/边框，保证宽高一致
        btn_kw = dict(font=FONT_TITLE, relief="groove", borderwidth=2)
        self.btn_settings = tk.Button(top, text="⚙ 密码组设置", command=self.toggle_settings_panel, **btn_kw)
        self.btn_settings.grid(row=0, column=0, sticky="ew", padx=3, ipady=4)
        self.btn_ball = tk.Button(top, text="◉ 悬浮球模式", command=self.toggle_ball_mode, **btn_kw)
        self.btn_ball.grid(row=0, column=1, sticky="ew", padx=3, ipady=4)
        self.btn_topmost = tk.Button(top, command=self.toggle_topmost, **btn_kw)
        self.btn_topmost.grid(row=0, column=2, sticky="ew", padx=3, ipady=4)
        self.btn_strong = tk.Button(top, command=self.toggle_strong, **btn_kw)
        self.btn_strong.grid(row=0, column=3, sticky="ew", padx=3, ipady=4)
        self._refresh_strong_button()
        self._refresh_topmost_button()
        self.btn_settings.configure(
            bg="#dfe7ee", fg="#1f3a5f", activebackground="#cddbe8",
            activeforeground="#1f3a5f",
        )
        self.btn_ball.configure(
            bg="#dfe7ee", fg="#1f3a5f", activebackground="#cddbe8",
            activeforeground="#1f3a5f",
        )

        # ---- 密码组设置面板（默认收起，点击按钮展开） ----
        self.settings_panel_holder = ttk.Frame(holder)
        self.settings_panel = None  # 懒加载
        self._settings_panel_visible = False

        # ---- 中间：拖拽区 + 队列 ----
        mid = ttk.LabelFrame(holder, text=" 拖拽 / 队列 ", padding=6)
        mid.pack(fill="both", expand=True, padx=10, pady=(4, 6))
        self.mid_frame = mid  # 供密码面板定位（插在它前面）

        # 专门的拖拽提示条（tkdnd 注册在这里，而不是 Treeview 上）
        self.drop_area = tk.Label(
            mid,
            text="⬇  把压缩包 / 文件夹拖到本窗口任意位置（可一次拖多个）  ⬇",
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

        queue_tools = ttk.Frame(mid)
        queue_tools.pack(fill="x", pady=(0, 4))
        ttk.Button(queue_tools, text="清空列表", command=self.clear_list).pack(side="right")
        ttk.Button(queue_tools, text="添加文件…",
                   command=self.pick_files).pack(side="right", padx=(0, 6))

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
        # 双击：智能打开（未解压/失败 → 原包；成功多文件 → 文件夹；成功单文件 → 文件）
        self.tree.bind("<Double-1>", self._on_queue_double_click)
        # 右键：显式选择打开文件或文件夹
        self.tree.bind("<Button-3>", self._on_queue_right_click)

        # ---- 日志 ----
        log_frame = ttk.LabelFrame(holder, text=" 运行日志 ", padding=4)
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
        bottom = ttk.Frame(holder, padding=(10, 0, 10, 10))
        bottom.pack(fill="x")
        self.progress = ttk.Progressbar(bottom, mode="indeterminate", length=180)
        self.progress.pack(side="left")
        self.lbl_stats = ttk.Label(bottom, text="", font=FONT_UI)
        self.lbl_stats.pack(side="left", padx=12)
        self.btn_stop = ttk.Button(bottom, text="⏹ 终止", command=self.stop_all)
        self.btn_stop.pack(side="right")
        self.btn_pause = ttk.Button(bottom, text="⏸ 暂停", command=self.toggle_pause)
        self.btn_pause.pack(side="right", padx=(0, 8))
        self._refresh_stats()

        # ---- 悬浮球容器（默认不显示）----
        self.ball_frame = tk.Frame(root, bg=BALL_BG_FACE, bd=0, highlightthickness=0)
        self.ball_canvas = tk.Canvas(
            self.ball_frame, bg=BALL_BG_FACE, bd=0, highlightthickness=0,
        )
        self.ball_canvas.pack(fill="both", expand=True)
        self.ball_canvas.bind("<Button-1>", self._ball_press)
        self.ball_canvas.bind("<B1-Motion>", self._ball_motion)
        self.ball_canvas.bind("<ButtonRelease-1>", self._ball_release)
        self.ball_canvas.bind("<Button-3>", self._ball_menu)
        self.ball_canvas.bind("<Configure>", lambda e: self._render_ball())
        self._ball_menu_obj = None

        # ---- 最小尺寸：宽度按内容实际需要，保证左右不被切掉；高度可缩，靠竖向滑条 ----
        self.root.update_idletasks()
        try:
            need_w = self.content.winfo_reqwidth()
        except tk.TclError:
            need_w = 0
        min_w = min(max(self._min_size[0], need_w), max(600, screen_w - 40))
        min_h = min(self._min_size[1], max(300, screen_h - 200))
        self._min_size = (min_w, min_h)
        self.root.minsize(min_w, min_h)
        self._sync_scrollbar()

    # ---------------- 自适应布局 / 滚动 ----------------
    def ui_scale(self) -> float:
        """当前显示缩放比例（96 dpi = 1.0，125% = 1.25 …）。"""
        try:
            return max(0.75, min(2.5, float(self.root.winfo_fpixels("1i")) / 96.0))
        except (tk.TclError, ValueError):
            return 1.0

    def _default_geometry(self) -> str:
        """默认窗口尺寸：按 DPI 放大，但不超过屏幕。"""
        scale = self.ui_scale()
        screen_w = self.root.winfo_screenwidth()
        screen_h = self.root.winfo_screenheight()
        win_w = min(int(900 * scale), max(640, screen_w - 60))
        win_h = min(int(700 * scale), max(420, screen_h - 100))
        return f"{win_w}x{win_h}"

    @staticmethod
    def _theme_bg() -> str:
        try:
            return ttk.Style().lookup("TFrame", "background") or "#f0f0f0"
        except tk.TclError:
            return "#f0f0f0"

    def _bind_wheel(self, on: bool) -> None:
        """鼠标在内容区时才接管滚轮，避免抢走日志 / 队列 / 哈希列表自己的滚动。"""
        try:
            if on:
                self.canvas.bind_all("<MouseWheel>", self._on_mousewheel)
            else:
                self.canvas.unbind_all("<MouseWheel>")
        except tk.TclError:
            pass

    def _on_mousewheel(self, event) -> str:  # noqa: ANN001
        widget = None
        try:
            widget = self.root.winfo_containing(event.x_root, event.y_root)
        except tk.TclError:
            pass
        probe = widget
        while probe is not None:
            if probe.winfo_class() in ("Text", "Listbox", "Treeview", "TCombobox"):
                return "break"
            if probe is self.canvas:
                break
            probe = getattr(probe, "master", None)
        if self._scrollbar_visible:
            step = int(-event.delta / 120) or (-1 if event.delta > 0 else 1)
            self.canvas.yview_scroll(step, "units")
        return "break"

    def _on_content_configure(self, event=None) -> None:  # noqa: ANN001
        self._sync_scroll_region()

    def _on_canvas_configure(self, event) -> None:  # noqa: ANN001
        # 宽度跟随窗口（左右不留白、也不横向滚动）；高度不够时按内容撑开并可上下滚
        need_h = max(event.height, self.content.winfo_reqheight())
        try:
            self.canvas.itemconfigure(self._holder_id, width=event.width, height=need_h)
            self.canvas.configure(scrollregion=(0, 0, event.width, need_h))
        except tk.TclError:
            pass
        self._sync_scrollbar()

    def _on_scrollbar_set(self, first: str, last: str) -> None:
        self.vbar.set(first, last)
        self._sync_scrollbar()

    def _sync_scroll_region(self) -> None:
        try:
            bbox = self.canvas.bbox("all")
            if bbox:
                self.canvas.configure(scrollregion=bbox)
        except tk.TclError:
            pass
        self._sync_scrollbar()

    def _sync_scrollbar(self) -> None:
        """内容比窗口高才显示竖向滑条。"""
        try:
            overflow = self.content.winfo_reqheight() > self.canvas.winfo_height() + 1
        except tk.TclError:
            return
        if overflow and not self._scrollbar_visible:
            self.vbar.pack(side="right", fill="y")
            self._scrollbar_visible = True
        elif not overflow and self._scrollbar_visible:
            self.vbar.pack_forget()
            self._scrollbar_visible = False
            try:
                self.canvas.yview_moveto(0)
            except tk.TclError:
                pass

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
            if self._ball_mode:
                self._set_ball_state("busy")
        else:
            self.progress.stop()
            if self._stop_pending:
                # 终止时的当前任务已经收尾，放开 stop_event，下一批还能正常跑
                self._stop_pending = False
                self.stop_event.clear()
            # 队列真正结束（本批任务全部处理完）时，状态2统一刷新。
            # 不能用 queue_q.empty() 判断：worker 可能已经把下一项取走了，
            # 队列瞬间为空会让"这一批"被提前判定结束（曾导致成功+失败却闪红叉）。
            if self._pending <= 0:
                if self._batch_had_success:
                    if self._auto_refresh_mode() == 2:
                        for folder in list(self._refresh_folders):
                            self._do_refresh(folder)
                    self._refresh_folders.clear()
                    self._batch_had_success = False
                self._finish_batch()

    # ---------------- 队列结束：整批结果反馈 ----------------
    def _finish_batch(self) -> None:
        """一批处理完：正常模式闪标题，悬浮球模式换图标。

        口径：成功 + 任何"没成功"（失败或跳过）→ 混合（黄）；全成功 → 绿；
        一个都没成功 → 红。
        """
        counts = self._batch_counts
        total = sum(counts.values())
        self._batch_counts = {"success": 0, "skipped": 0, "failed": 0, "cancelled": 0}
        if total <= 0:
            return
        success = counts["success"]
        # 跳过也算"没成功"，这样"有成功的也有跳过的"同样闪黄/黄叹号
        not_success = counts["failed"] + counts["skipped"]
        if success and not not_success:
            result = "success"
        elif not success:
            if counts["cancelled"] and not not_success:
                return
            result = "failed"
        else:
            result = "mixed"

        if self._ball_mode:
            self._set_ball_state(result)
            return
        # 只闪系统标题栏（"批量自动解压 v1.2.0" + 最小化/最大化/关闭 那一条），
        # 不再额外占一行控件
        self._flash_titlebar({"success": "#86e39a", "failed": "#f4a1a1",
                              "mixed": "#f7dc84"}[result])

    def _flash_titlebar(self, color: str, times: int = 3, interval: int = 260) -> None:
        """队列结束时让窗口标题栏闪几次（浅绿 / 浅红 / 浅黄）。

        Win11 上直接给标题栏上色（DWM），其它系统至少闪任务栏；
        闪完立刻恢复系统默认颜色，不会永久改掉外观。
        """
        if self._flash_job is not None:
            try:
                self.root.after_cancel(self._flash_job)
            except (tk.TclError, ValueError):
                pass
            self._flash_job = None

        hwnd = _window_handle(self.root)
        if hwnd:
            _flash_taskbar(hwnd, times)

        steps: List[Optional[str]] = []
        for _ in range(times):
            steps.extend([color, None])

        def _step(index: int = 0) -> None:
            if index >= len(steps):
                if hwnd:
                    _set_titlebar_color(hwnd, None)
                self._flash_job = None
                return
            if hwnd:
                _set_titlebar_color(hwnd, steps[index])
            self._flash_job = self.root.after(interval, lambda: _step(index + 1))

        _step(0)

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

    def apply_log_mode(self, mode: int) -> None:
        """切换磁盘日志档位（0 不保存 / 1 简易 / 2 完整）。"""
        mode = clamp_log_mode(mode)
        self.settings.data["log_mode"] = mode
        self.settings.save()
        self.logger.set_mode(mode)
        self.log(f"运行日志已改为：{self.logger.mode_text}")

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

    # ---------------- 暂停 / 终止 ----------------
    def toggle_pause(self) -> None:
        """暂停 / 继续：暂停后当前这个文件处理完就不再取新任务。"""
        if self.pause_event.is_set():
            self.pause_event.clear()
            self.log("已继续处理")
        else:
            self.pause_event.set()
            if self.busy:
                self.log("已暂停：当前文件处理完就停下（点「▶ 继续」恢复）")
            else:
                self.log("已暂停：队列暂时不走（点「▶ 继续」恢复）")
        self._refresh_pause_button()

    def _refresh_pause_button(self) -> None:
        paused = self.pause_event.is_set()
        try:
            self.btn_pause.configure(text="▶ 继续" if paused else "⏸ 暂停")
        except (tk.TclError, AttributeError):
            pass

    def _release_path(self, path: Path) -> None:
        """释放去重标记，允许之后重新拖入同一个文件重试。"""
        try:
            self._active_paths.discard(str(path.resolve()).lower())
        except OSError:
            self._active_paths.discard(str(path).lower())
        group = volume_group_key(path)
        if group is not None:
            self._volume_groups.pop(group, None)

    def stop_all(self) -> None:
        """终止：立刻中断当前解压，并丢弃队列里还没轮到的任务。"""
        dropped = 0
        while True:
            try:
                iid, path, _batch, _mode = self.queue_q.get_nowait()
            except queue.Empty:
                break
            dropped += 1
            self._pending = max(0, self._pending - 1)
            self._batch_counts["cancelled"] = self._batch_counts.get("cancelled", 0) + 1
            self.stats["cancelled"] = self.stats.get("cancelled", 0) + 1
            self._release_path(path)
            if self.tree.exists(iid):
                name = self.tree.item(iid, "values")[0]
                self.tree.item(iid, values=(name, "已取消", "已终止"), tags=("skip",))

        self.pause_event.clear()
        self._refresh_pause_button()

        if self.busy:
            self.stop_event.set()
            self._stop_pending = True
            try:
                self.engine.cancel()
            except Exception as exc:  # noqa: BLE001
                self.log(f"  ! 中断当前解压失败：{exc}")
            self.log(f"已终止：中断当前解压，队列清除 {dropped} 个")
        else:
            if dropped:
                self.log(f"已终止：队列清除 {dropped} 个")
            else:
                self.log("已终止：当前没有任务")
            self._refresh_stats()

    def clear_list(self) -> None:
        if self.busy:
            messagebox.showinfo("提示", "正在解压，请等当前文件处理完再清空。", parent=self.root)
            return
        for iid in self.tree.get_children():
            self.tree.delete(iid)
        self._row_info.clear()
        self._active_paths.clear()
        self._volume_groups.clear()
        self._pending = 0
        self._batch_counts = {"success": 0, "skipped": 0, "failed": 0, "cancelled": 0}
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
                self._row_info.pop(iid, None)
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
                self._row_info.pop(iid, None)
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

    def _on_empty_drop(self) -> None:
        """收到了 WM_DROPFILES 却解析不出路径——常见于拖拽源和本程序的权限不同。"""
        self.ui_q.put(("log", "！收到拖放，但没解析出文件路径"
                             "（如果是从管理员权限的资源管理器拖过来的，请用普通权限运行本程序）"))

    def _on_files_dropped(self, paths: List[str]) -> None:
        """WindowsFileDrop 的回调，运行在窗口过程里，转到 UI 线程处理。"""
        self.ui_q.put(("dnd", list(paths)))

    def _drop_over_filter_panel(self) -> bool:
        """判断这次拖放是不是落在"过滤删除"的输入框区域。"""
        if not self._settings_panel_visible or self.settings_panel is None:
            return False
        if not self.settings.filter_delete:
            return False
        try:
            px, py = self.root.winfo_pointerxy()
            widget = self.settings_panel.filter_frame
            if not widget.winfo_ismapped():
                return False
            left = widget.winfo_rootx()
            top = widget.winfo_rooty()
            right = left + widget.winfo_width()
            bottom = top + widget.winfo_height()
            return left <= px <= right and top <= py <= bottom
        except tk.TclError:
            return False

    def _handle_drop(self, paths: List[str]) -> None:
        """拖放总入口：落在哈希输入区就记哈希，否则照常排队解压。"""
        if not paths:
            return
        if self._drop_over_filter_panel():
            self.settings_panel.record_paths(paths)
            return
        self.add_paths(paths)

    # ---------------- 队列 ----------------
    def _expand_dropped(self, paths: Iterable[str]) -> List[Tuple[Path, str]]:
        """把"拖进来的东西"展开成 (待处理文件, 落点模式) 列表。

        · 拖的是文件 → ("archive")，解压结果放进与包同名的文件夹；
        · 拖的是文件夹 → 递归收里面的包；强转模式开启时，非压缩文件也一起收进来
          交给强转尝试（伪装后缀的包靠这一步才能解）。同一层里只有 1 个包时
          结果直接摊进这个文件夹（into_parent），有多个包时每个包各占一个
          同名子文件夹（wrap）。
        """
        result: List[Tuple[Path, str]] = []
        strong = self.settings.strong_mode
        for item in paths:
            path = Path(clean_path_text(str(item)))
            if not path.exists():
                self.log(f"忽略：路径不存在 -> {path}")
                continue
            if not path.is_dir():
                result.append((path, "archive"))
                continue

            skip_exts = () if self.settings.extract_android else SKIP_BY_DEFAULT_EXTS
            found = collect_folder_jobs(path, include_others=strong,
                                        skip_exts=skip_exts)
            if not found:
                self.log(f"文件夹里没有找到压缩包 -> {path.name}")
                continue
            picked = pick_first_volumes(found)
            # "几个包"只数真包（文件头是压缩格式）：说明.txt 这类杂物即使被
            # 强转模式收进来，也不该让本来只有一个包的文件夹变成"多包分包"。
            by_dir: dict = {}
            for member in picked:
                by_dir.setdefault(member.parent, []).append(member)
            modes: dict = {}
            for members in by_dir.values():
                # "几个包"要按"会被当压缩包处理"来数：
                # 坏包（后缀是 .zip 但文件头坏了）也算一个，否则旁边的好包
                # 会被误判成"独占文件夹"，内容直接摊进用户的文件夹里。
                real = [m for m in members
                        if is_probably_archive(m) or header_is_archive(m)]
                if len(real) == 1:
                    # 包就直接躺在拖入的那个文件夹里 → into_root：允许"单文件上移 + 删掉这个文件夹"
                    modes[real[0]] = "into_root" if real[0].parent == path else "into_parent"
                for member in members:
                    modes.setdefault(member, "wrap")
            tail = "（强转模式：非压缩文件也一并尝试）" if strong else ""
            self.log(f"展开文件夹：{path.name} → {len(picked)} 个待处理文件{tail}")
            for member in picked:
                result.append((member, modes[member]))
        return result

    # ---------------- 队列：双击 / 右键打开 ----------------
    @staticmethod
    def _os_open(path: Path) -> bool:
        """用系统默认方式打开文件或文件夹。返回是否成功发起。"""
        try:
            path = Path(path)
            if not path.exists():
                return False
            if os.name == "nt":
                os.startfile(str(path))  # noqa: S606 - 系统默认关联打开
            elif sys.platform == "darwin":
                subprocess.run(["open", str(path)], check=False)
            else:
                subprocess.run(["xdg-open", str(path)], check=False)
            return True
        except Exception:  # noqa: BLE001
            return False

    def _row_paths(self, iid: str) -> Tuple[Optional[Path], Optional[Path]]:
        """返回 (可打开的文件, 可打开的文件夹)。

        未解压 / 失败 / 跳过 → 文件是原始压缩包，文件夹是它所在目录；
        成功 → 文件是解压出的单文件（没有则 None），文件夹是解压出的文件夹。
        """
        info = self._row_info.get(iid)
        if info is None:
            return None, None
        src = info.get("src")
        output = info.get("output")
        status = info.get("status", "")
        if status == "success" and output is not None:
            output = Path(output)
            if output.is_file():
                return output, output.parent
            if output.is_dir():
                return None, output
            return None, None
        # 未成功：打开原包（若还在）与原包所在目录
        if src is not None:
            src = Path(src)
            return (src if src.is_file() else None), src.parent if src.parent.is_dir() else None
        return None, None

    def _on_queue_double_click(self, event) -> None:  # noqa: ANN001
        """双击：未解压/失败 → 原包；成功且只有一个文件 → 文件；否则 → 文件夹。"""
        iid = self._identify_row(event)
        if not iid:
            return
        info = self._row_info.get(iid, {})
        status = info.get("status", "")
        output = info.get("output")
        file_path, folder_path = self._row_paths(iid)
        if status == "success" and output is not None:
            # 解压成功：落点是单文件 → 开文件；多文件/文件夹 → 开文件夹
            out = Path(output)
            is_file = out.is_file()
            target = file_path if is_file else folder_path
        else:
            # 未解压 / 处理中 / 失败 / 跳过 / 取消：打开原压缩包本身
            target = file_path
        what = "文件" if target and Path(target).is_file() else "文件夹"
        if target is None or not self._os_open(target):
            name = self.tree.item(iid, "values")[0] if self.tree.exists(iid) else "该项"
            messagebox.showinfo("无法打开", f"找不到可打开的{what}：\n{name}", parent=self.root)

    def _on_queue_right_click(self, event) -> str:  # noqa: ANN001
        """右键：显式选择打开文件或文件夹。"""
        iid = self._identify_row(event)
        if not iid:
            return "break"
        self.tree.selection_set(iid)
        file_path, folder_path = self._row_paths(iid)
        menu = tk.Menu(self.root, tearoff=0)
        menu.add_command(label="打开文件",
                         command=lambda: self._menu_open(iid, "file"),
                         state="normal" if file_path else "disabled")
        menu.add_command(label="打开文件夹",
                         command=lambda: self._menu_open(iid, "folder"),
                         state="normal" if folder_path else "disabled")
        try:
            menu.tk_popup(event.x_root, event.y_root)
        finally:
            menu.grab_release()
        return "break"

    def _menu_open(self, iid: str, kind: str) -> None:
        file_path, folder_path = self._row_paths(iid)
        target = file_path if kind == "file" else folder_path
        what = "文件" if kind == "file" else "文件夹"
        if target is None or not self._os_open(target):
            messagebox.showinfo("无法打开", f"找不到可打开的{what}。", parent=self.root)

    def _identify_row(self, event) -> str:  # noqa: ANN001
        """取鼠标下的行 iid；点在空白处返回空串。"""
        iid = self.tree.identify_row(event.y)
        return iid or ""

    def add_paths(self, paths: Iterable[str]) -> None:
        added = 0
        cleared = False
        # 本批有效文件路径：作为分卷组判定的第二证据来源（同目录之外的队列文件）
        batch: List[Path] = []
        for path, mode in self._expand_dropped(paths):
            batch.append(path)
            try:
                key = str(path.resolve()).lower()
            except OSError:
                key = str(path).lower()
            if key in self._active_paths:
                self.log(f"忽略：重复文件（正在队列中）-> {path.name}")
                continue
            # 同一组分卷只入队一次（交给首卷解压），避免 1.001 / 1.002 被拆成两个任务。
            # 只有"真分卷"（同编号 ≥2 个且文件头是压缩格式）才算组，
            # 免得把 photo.2024.jpg / photo.2025.jpg 这类普通文件整组吃掉。
            group = volume_group_key(path)
            if group is not None:
                peers = find_volume_group(path, batch)
                if len(peers) < 2 or not header_is_archive(peers[0]):
                    group = None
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
            self._row_info[iid] = {"src": path, "output": None, "status": "pending"}
            self._pending += 1
            self.queue_q.put((iid, path, list(batch), mode))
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
        while not self._shutdown.is_set():
            if self._held is None:
                # 暂停状态：不取新任务，原地等（终止 / 退出都能立刻打断）
                if self.pause_event.is_set() and not self.stop_event.is_set():
                    time.sleep(0.1)
                    continue
                try:
                    item = self.queue_q.get(timeout=0.2)
                except queue.Empty:
                    continue
            else:
                # 上一次在"出队后才按暂停"的瞬间攥住的那一项
                item = self._held

            iid, path, batch_paths, mode = item

            if self._shutdown.is_set():
                return
            if self.pause_event.is_set() and not self.stop_event.is_set():
                # 已经取出来了但用户正好按了暂停：先攥着，别开始解压
                self._held = item
                time.sleep(0.05)
                continue
            self._held = None

            if self.stop_event.is_set():
                # 点终止时队列里还没轮到的，直接标为已取消
                self.ui_q.put(("cancelled", iid))
                continue
            self.ui_q.put(("status", iid, "处理中…", ""))
            self.ui_q.put(("rowstatus", iid, "processing"))
            self.ui_q.put(("busy", True))
            try:
                report = self.processor.process_one(path, batch_paths, place_mode=mode)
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
                    self._pending = max(0, self._pending - 1)
                    # 处理结束即释放去重标记，允许改设置后重新拖入重试
                    self._release_path(report.path)
                    self.stats[report.status] = self.stats.get(report.status, 0) + 1
                    self._batch_counts[report.status] = self._batch_counts.get(report.status, 0) + 1
                    self._refresh_stats()
                    mode = self._auto_refresh_mode()
                    if report.status == "success":
                        self._batch_had_success = True
                        # 简易日志：一行 = 时间 + 成功解压的文件
                        self.logger.write_success(report.path.name)
                        # 记录文件夹供状态2（队列结束）统一刷新
                        self._refresh_folders.add(report.path.parent)
                        # 状态1：每成功一个就刷新其所在文件夹
                        if mode == 1:
                            self._do_refresh(report.path.parent)
                    info = self._row_info.get(iid)
                    if info is not None:
                        info["status"] = report.status
                        info["output"] = report.output_path
                    if self.tree.exists(iid):
                        tag = {"success": "ok", "skipped": "skip", "failed": "bad"}.get(report.status, "")
                        name = self.tree.item(iid, "values")[0]
                        self.tree.item(iid, values=(name, report.status_text,
                                                    report.detail[:120]), tags=(tag,) if tag else ())
                elif kind == "rowstatus":
                    _, iid, status = message
                    info = self._row_info.get(iid)
                    if info is not None:
                        info["status"] = status
                elif kind == "cancelled":
                    _, iid = message
                    info = self._row_info.get(iid)
                    if info is not None:
                        info["status"] = "cancelled"
                    self._pending = max(0, self._pending - 1)
                    self.stats["cancelled"] = self.stats.get("cancelled", 0) + 1
                    self._batch_counts["cancelled"] = \
                        self._batch_counts.get("cancelled", 0) + 1
                    if self.tree.exists(iid):
                        name = self.tree.item(iid, "values")[0]
                        self.tree.item(iid, values=(name, "已取消", "已终止"), tags=("skip",))
                    self._refresh_stats()
                elif kind == "busy":
                    self._set_busy(bool(message[1]))
                elif kind == "dnd":
                    self._handle_drop(message[1] or [])
        except queue.Empty:
            pass
        except Exception:  # noqa: BLE001
            self.log("界面刷新异常：\n" + traceback.format_exc(limit=3))
        finally:
            self.root.after(80, self._pump_ui)

    # ---------------- 悬浮球模式 ----------------
    def toggle_ball_mode(self) -> None:
        self._set_ball_mode(not self._ball_mode)

    def _refresh_ball_button(self) -> None:
        if self._ball_mode:
            self.btn_ball.configure(text="◉ 悬浮球：开", bg="#cfe8d5", fg="#1a7f37",
                                    activebackground="#bfdfc7", activeforeground="#1a7f37")
        else:
            self.btn_ball.configure(text="◉ 悬浮球模式", bg="#dfe7ee", fg="#1f3a5f",
                                    activebackground="#cddbe8", activeforeground="#1f3a5f")

    def _set_ball_mode(self, on: bool) -> None:
        """进入 / 退出悬浮球模式。"""
        on = bool(on)
        if on == self._ball_mode:
            return
        self._ball_mode = on
        if on:
            try:
                self._saved_geometry = self.root.geometry()
            except tk.TclError:
                self._saved_geometry = ""
            self.main_container.pack_forget()
            self.ball_frame.pack(fill="both", expand=True)
            try:
                self.root.overrideredirect(True)
            except tk.TclError:
                pass
            size = int(self.settings.data.get("ball_size", BALL_DEFAULT_SIZE)
                       or BALL_DEFAULT_SIZE)
            size = max(BALL_MIN_SIZE, min(BALL_MAX_SIZE, size))
            x = self.root.winfo_x() + 160
            y = self.root.winfo_y() + 120
            try:
                self.root.minsize(BALL_MIN_SIZE, BALL_MIN_SIZE)
                self.root.maxsize(BALL_MAX_SIZE, BALL_MAX_SIZE)
            except tk.TclError:
                pass
            self.root.geometry(f"{size}x{size}+{x}+{y}")
            self.root.attributes("-topmost", True)
            self.root.update_idletasks()
            if self._ball_state == "busy":
                self._start_ball_spin()
            self._render_ball()
            self.log("已进入悬浮球模式（左键点图标可操作，右键出菜单）")
        else:
            self._stop_ball_spin()
            self.ball_frame.pack_forget()
            self.main_container.pack(fill="both", expand=True)
            try:
                self.root.overrideredirect(False)
            except tk.TclError:
                pass
            try:
                self.root.maxsize(self.root.winfo_screenwidth(),
                                  self.root.winfo_screenheight())
                self.root.minsize(*self._min_size)
            except tk.TclError:
                pass
            self.root.geometry(self._saved_geometry or self._default_geometry())
            self.root.attributes("-topmost", bool(self.settings.data.get("always_on_top", True)))
            try:
                self.root.deiconify()
                self.root.lift()
            except tk.TclError:
                pass
            self.log("已退出悬浮球模式")

        self.settings.data["ball_mode"] = on
        self.settings.save()
        self._refresh_ball_button()
        # 切换窗口样式后（HWND 会换一个）立刻重挂拖放，稍后再补一次更稳
        self._reinstall_drop()
        self.root.after(120, self._reinstall_drop)

    def _reinstall_drop(self) -> None:
        try:
            self.filedrop.refresh()
        except Exception:  # noqa: BLE001
            pass

    def _set_ball_state(self, state: str) -> None:
        """face / busy / success / failed / mixed"""
        self._ball_state = state
        if state == "busy":
            self._start_ball_spin()
        else:
            self._stop_ball_spin()
        if self._ball_mode:
            self._render_ball()

    # ---- 像素图案 ----
    _GLYPHS = {
        "(": [".##", "#..", "#..", "#..", "#..", "#..", ".##"],
        ")": ["##.", "..#", "..#", "..#", "..#", "..#", "##."],
        "∧": ["...", "...", ".#.", "#.#", "...", "...", "..."],
        "_": ["...", "...", "...", "...", "...", "###", "..."],
    }

    @classmethod
    def _compose(cls, *keys: str) -> List[str]:
        rows = []
        for y in range(max(len(cls._GLYPHS[k]) for k in keys)):
            rows.append("".join(cls._GLYPHS[k][y] for k in keys))
        return rows

    _PATTERN_FACE = None    # 延迟构造（类属性里用 cls 不方便）
    _PATTERN_CHECK = [
        "........",
        "......##",
        ".....##.",
        "....##..",
        "##..##..",
        ".####...",
        "..###...",
    ]
    _PATTERN_CROSS = [
        "##...##",
        "###.###",
        ".#####.",
        "..###..",
        ".#####.",
        "###.###",
        "##...##",
    ]
    _PATTERN_BANG = [
        ".###.",
        ".###.",
        ".###.",
        ".###.",
        ".###.",
        ".....",
        ".###.",
        ".###.",
    ]

    @classmethod
    def _face_pattern(cls) -> List[str]:
        if App._PATTERN_FACE is None:
            App._PATTERN_FACE = cls._compose("(", "∧", "_", "∧", ")")
        return App._PATTERN_FACE

    @staticmethod
    def _mix_color(color_a: str, color_b: str, ratio: float) -> str:
        ratio = max(0.0, min(1.0, ratio))
        a = tuple(int(color_a[i:i + 2], 16) for i in (1, 3, 5))
        b = tuple(int(color_b[i:i + 2], 16) for i in (1, 3, 5))
        mixed = tuple(int(a[i] + (b[i] - a[i]) * ratio) for i in range(3))
        return "#%02x%02x%02x" % mixed

    def _draw_pixels(self, pattern: List[str], color: str, size: int,
                     margin: int = 4) -> None:
        """把字符网格按像素块画出来（"#" 为实心）。"""
        canvas = self.ball_canvas
        canvas.delete("art")
        rows = len(pattern)
        cols = max((len(row) for row in pattern), default=1)
        usable = max(size - margin * 2, 1)
        cell = max(1, min(usable // max(cols, 1), usable // max(rows, 1)))
        width = cell * cols
        height = cell * rows
        x0 = max((size - width) // 2, 0)
        y0 = max((size - height) // 2, 0)
        for ry, row in enumerate(pattern):
            for cx, char in enumerate(row):
                if char != "#":
                    continue
                left = x0 + cx * cell
                top = y0 + ry * cell
                canvas.create_rectangle(
                    left, top, left + cell, top + cell,
                    fill=color, outline="", tags="art",
                )

    def _render_ball(self) -> None:
        if not self._ball_mode:
            return
        canvas = self.ball_canvas
        size = min(canvas.winfo_width(), canvas.winfo_height())
        if size < 5:
            return
        bg, fg = {
            "success": (BALL_BG_OK, BALL_FG_OK),
            "failed": (BALL_BG_BAD, BALL_FG_BAD),
            "mixed": (BALL_BG_WARN, BALL_FG_WARN),
        }.get(self._ball_state, (BALL_BG_FACE, BALL_FG_FACE))
        try:
            self.ball_frame.configure(bg=bg)
            canvas.configure(bg=bg)
        except tk.TclError:
            return

        if self._ball_state == "busy":
            self._draw_spinner(size)
            return

        pattern = {
            "success": self._PATTERN_CHECK,
            "failed": self._PATTERN_CROSS,
            "mixed": self._PATTERN_BANG,
        }.get(self._ball_state, self._face_pattern())
        self._draw_pixels(pattern, fg, size, margin=max(3, size // 12))
        # 细边框，让浅色底在小尺寸时也能看清
        try:
            canvas.create_rectangle(
                0, 0, size - 1, size - 1,
                outline=self._mix_color(fg, bg, 0.55), width=1, tags="art",
            )
        except tk.TclError:
            pass

    def _draw_spinner(self, size: int) -> None:
        """一个圆：从某点开始逆时针，颜色逐渐变浅（像素方块拼的环）。"""
        import math

        canvas = self.ball_canvas
        canvas.delete("art")
        center = size / 2.0
        radius = size * 0.33
        blocks = 12
        side = max(2.0, size * 0.11)
        for index in range(blocks):
            # 逆时针排列 + 从起点开始逐渐变浅
            theta = math.radians(self._ball_spin_angle + index * (360.0 / blocks))
            x = center + radius * math.cos(theta)
            y = center - radius * math.sin(theta)
            color = self._mix_color(BALL_SPIN, BALL_BG_FACE, index / float(blocks))
            canvas.create_rectangle(
                x - side / 2, y - side / 2, x + side / 2, y + side / 2,
                fill=color, outline="", tags="art",
            )

    def _start_ball_spin(self) -> None:
        if self._ball_spin_job is None:
            self._ball_spin_angle = 0
            self._spin_tick()

    def _stop_ball_spin(self) -> None:
        if self._ball_spin_job is not None:
            try:
                self.root.after_cancel(self._ball_spin_job)
            except (tk.TclError, ValueError):
                pass
            self._ball_spin_job = None

    def _spin_tick(self) -> None:
        if not self._ball_mode or self._ball_state != "busy":
            self._ball_spin_job = None
            return
        self._ball_spin_angle = (self._ball_spin_angle + 24) % 360
        self._render_ball()
        self._ball_spin_job = self.root.after(90, self._spin_tick)

    # ---- 鼠标交互 ----
    def _ball_press(self, event) -> None:  # noqa: ANN001
        self._ball_press_xy = (event.x_root, event.y_root)
        self._ball_origin = (self.root.winfo_x(), self.root.winfo_y())
        self._ball_size0 = max(self.root.winfo_width(), 1)
        edge = 7 if self._ball_size0 >= 40 else 4
        self._ball_resizing = (
            event.x <= edge or event.y <= edge
            or event.x >= self._ball_size0 - edge
            or event.y >= self._ball_size0 - edge
        )
        self._ball_moved = False

    def _ball_motion(self, event) -> None:  # noqa: ANN001
        if not hasattr(self, "_ball_press_xy"):
            return
        dx = event.x_root - self._ball_press_xy[0]
        dy = event.y_root - self._ball_press_xy[1]
        if abs(dx) > 3 or abs(dy) > 3:
            self._ball_moved = True
        if self._ball_resizing:
            size = int(self._ball_size0 + max(dx, dy))
            size = max(BALL_MIN_SIZE, min(BALL_MAX_SIZE, size))
            self.root.geometry(f"{size}x{size}+{self._ball_origin[0]}+{self._ball_origin[1]}")
        else:
            self.root.geometry(f"+{self._ball_origin[0] + dx}+{self._ball_origin[1] + dy}")

    def _ball_release(self, event) -> None:  # noqa: ANN001
        if getattr(self, "_ball_resizing", False) and getattr(self, "_ball_moved", False):
            size = max(BALL_MIN_SIZE, min(BALL_MAX_SIZE, self.root.winfo_width()))
            self.settings.data["ball_size"] = size
            self.settings.save()
        if not getattr(self, "_ball_moved", False):
            self._ball_left_click()

    def _ball_left_click(self) -> None:
        """左键：普通头像无反应；绿勾回到头像；红叉/黄感叹号退出悬浮球。"""
        state = self._ball_state
        if state in ("face", "busy"):
            return
        if state == "success":
            self._set_ball_state("face")
        else:
            self._set_ball_mode(False)

    def _ball_menu(self, event) -> str:  # noqa: ANN001
        menu = tk.Menu(self.root, tearoff=0)
        self._ball_menu_obj = menu
        var_ball = tk.BooleanVar(value=self._ball_mode)
        menu.add_checkbutton(label="悬浮球模式", variable=var_ball,
                             command=lambda: self._set_ball_mode(bool(var_ball.get())))
        menu.add_command(label="设置界面", command=self._ball_open_settings)
        var_strong = tk.BooleanVar(value=self.settings.strong_mode)
        menu.add_checkbutton(label="强转模式", variable=var_strong,
                             command=lambda: self._menu_set_strong(bool(var_strong.get())))
        menu.add_separator()
        menu.add_command(label="最小化", command=self._ball_minimize)
        menu.add_command(label="关闭", command=self._on_close)
        try:
            menu.tk_popup(event.x_root, event.y_root)
        finally:
            menu.grab_release()
        return "break"

    def _menu_set_strong(self, value: bool) -> None:
        self.settings.data["strong_mode"] = bool(value)
        self.settings.save()
        self._refresh_strong_button()
        self.log(f"强转模式已{'开启' if value else '关闭'}")

    def _ball_open_settings(self) -> None:
        self._set_ball_mode(False)
        if not self._settings_panel_visible:
            self.toggle_settings_panel()
        try:
            self.root.lift()
            self.root.focus_force()
        except tk.TclError:
            pass

    def _ball_minimize(self) -> None:
        self._set_ball_mode(False)
        try:
            self.root.iconify()
        except tk.TclError:
            pass

    # ---------------- 关闭 ----------------
    def _on_close(self) -> None:
        if self.busy:
            if not messagebox.askyesno("确认退出", "正在解压，确定要中断并退出吗？", parent=self.root):
                return
        if not self._ball_mode:
            try:
                self.settings.data["window_geometry"] = self.root.geometry()
            except tk.TclError:
                pass
        self._shutdown.set()
        self.pause_event.clear()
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
    GWL_EXSTYLE = -20
    WS_EX_ACCEPTFILES = 0x00000010

    def __init__(self, on_drop: Callable[[List[str]], None],
                 on_empty_drop: Optional[Callable[[], None]] = None):
        self._on_drop = on_drop
        self._on_empty_drop = on_empty_drop or (lambda: None)
        self._hwnd = 0
        self._old_proc = 0
        self._callback = None
        self._callbacks: List[object] = []
        self._libs = None
        self._active = False
        self._widget = None

    def refresh(self) -> bool:
        """窗口样式变化（例如进入/退出悬浮球）后重新挂一次拖放。

        Tk 改 overrideredirect 会重设窗口样式，WS_EX_ACCEPTFILES 有可能被清掉。
        HWND 没变时只补样式（不重复子类化，避免窗口过程被套多层）。
        """
        if self._widget is None:
            return False
        if not self._active:
            return self.install(self._widget)
        try:
            hwnd = self._resolve_hwnd()
            if not hwnd:
                return False
            if hwnd != self._hwnd:
                return self.install(self._widget)
            self._apply_style(hwnd)
            return True
        except Exception:  # noqa: BLE001
            return self.install(self._widget)

    # ---- Win32 准备 ----
    def _nt(self):
        if self._libs is None:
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
            self._libs = (ctypes, wintypes, user32, shell32)
        return self._libs

    def _resolve_hwnd(self) -> int:
        _ctypes, _wintypes, user32, _shell32 = self._nt()
        self._widget.update_idletasks()
        hwnd = user32.GetParent(self._widget.winfo_id()) or self._widget.winfo_id()
        return int(hwnd) if hwnd else 0

    def _apply_style(self, hwnd: int) -> None:
        _ctypes, _wintypes, user32, shell32 = self._nt()
        # WS_EX_ACCEPTFILES 属于"扩展样式"，要用 GWL_EXSTYLE(-20)
        style = user32.GetWindowLongPtrW(hwnd, self.GWL_EXSTYLE) or 0
        user32.SetWindowLongPtrW(hwnd, self.GWL_EXSTYLE,
                                 style | self.WS_EX_ACCEPTFILES)
        shell32.DragAcceptFiles(hwnd, True)

    def install(self, tk_widget: tk.Misc) -> bool:
        if os.name != "nt":
            return False
        self._widget = tk_widget
        try:
            ctypes, wintypes, user32, shell32 = self._nt()

            hwnd = self._resolve_hwnd()
            if not hwnd:
                return False
            self._hwnd = hwnd
            self._apply_style(hwnd)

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
                    else:
                        try:
                            self._on_empty_drop()
                        except Exception:  # noqa: BLE001
                            pass
                    return 0
                return user32.CallWindowProcW(
                    self._old_proc, hwnd_, msg, wparam, lparam
                )

            callback = WNDPROC(_proc)
            # 关键：回调对象必须一直活着，否则 Windows 拿到的函数指针会失效
            self._callbacks.append(callback)
            self._callback = callback
            self._old_proc = user32.SetWindowLongPtrW(
                hwnd, self.GWLP_WNDPROC, callback
            )
            self._active = True
            return True
        except Exception:  # noqa: BLE001
            return False

    @property
    def active(self) -> bool:
        return self._active


# ---------------------------------------------------------------- 入口

def _window_handle(root: tk.Tk) -> int:
    """取 Tk 顶层窗口的真实 HWND（失败返回 0）。"""
    if os.name != "nt":
        return 0
    try:
        import ctypes

        user32 = ctypes.WinDLL("user32", use_last_error=True)
        user32.GetParent.restype = ctypes.c_void_p
        user32.GetParent.argtypes = [ctypes.c_void_p]
        hwnd = user32.GetParent(ctypes.c_void_p(root.winfo_id()))
        return int(hwnd or root.winfo_id() or 0)
    except Exception:  # noqa: BLE001
        return 0


def _set_titlebar_color(hwnd: int, color: Optional[str]) -> bool:
    """给系统标题栏上色；color=None 恢复默认。

    先试 Win11 22H2+ 的 DWM `DWMWA_CAPTION_COLOR(35)`（COLORREF 是 0x00BBGGRR）。
    Win10 上该属性不被支持（DwmSetWindowAttribute 返回非 0），
    于是退回 `SetWindowCompositionAttribute` + `WCA_ACCENT_POLICY(19)`：
    用 `ACCENT_ENABLE_GRADIENT` 给整窗叠一层半透明色，视觉上等效于"标题栏变色"。
    两条路都失败才返回 False（此时只剩任务栏闪烁）。
    """
    if os.name != "nt" or not hwnd:
        return False
    if _set_titlebar_color_dwm(hwnd, color):
        return True
    return _set_titlebar_color_accent(hwnd, color)


def _parse_rgb(color: str) -> Optional[Tuple[int, int, int]]:
    text = (color or "").lstrip("#")
    if len(text) != 6:
        return None
    try:
        return int(text[0:2], 16), int(text[2:4], 16), int(text[4:6], 16)
    except ValueError:
        return None


def _set_titlebar_color_dwm(hwnd: int, color: Optional[str]) -> bool:
    """Win11 22H2+：DWM 属性 35 直接改标题栏颜色。"""
    try:
        import ctypes

        dwm = ctypes.WinDLL("dwmapi")
        if color:
            rgb = _parse_rgb(color)
            if rgb is None:
                return False
            r, g, b = rgb
            value = ctypes.c_uint(r | (g << 8) | (b << 16))
        else:
            value = ctypes.c_uint(0xFFFFFFFF)      # DWMWA_COLOR_DEFAULT
        ret = dwm.DwmSetWindowAttribute(
            ctypes.c_void_p(hwnd), 35, ctypes.byref(value), ctypes.sizeof(value)
        )
        return ret == 0
    except Exception:  # noqa: BLE001
        return False


#: WCA_ACCENT_POLICY
_WCA_ACCENT_POLICY = 19
_ACCENT_DISABLED = 0
_ACCENT_ENABLE_GRADIENT = 1


def _set_titlebar_color_accent(hwnd: int, color: Optional[str]) -> bool:
    """Win10 兜底：用 SetWindowCompositionAttribute 给窗口叠一层半透明色。

    AccentPolicy.GradientColor 的格式是 0xAABBGGRR（alpha 在最高位）。
    color=None 时把 AccentState 置回 ACCENT_DISABLED 撤销叠加。
    """
    try:
        import ctypes

        class AccentPolicy(ctypes.Structure):
            _fields_ = (
                ("AccentState", ctypes.c_int),
                ("AccentFlags", ctypes.c_int),
                ("GradientColor", ctypes.c_uint),
                ("AnimationId", ctypes.c_int),
            )

        class WindowCompositionAttributeData(ctypes.Structure):
            _fields_ = (
                ("Attribute", ctypes.c_int),
                ("Data", ctypes.c_void_p),
                ("SizeOfData", ctypes.c_int),
            )

        policy = AccentPolicy()
        if color:
            rgb = _parse_rgb(color)
            if rgb is None:
                return False
            r, g, b = rgb
            policy.AccentState = _ACCENT_ENABLE_GRADIENT
            policy.AccentFlags = 2          # 绘制边框
            # 0xAABBGGRR：alpha 取 0x99（约 60% 透明度），颜色足够醒目又不糊住内容
            policy.GradientColor = (0x99 << 24) | (b << 16) | (g << 8) | r
        else:
            policy.AccentState = _ACCENT_DISABLED
            policy.AccentFlags = 0
            policy.GradientColor = 0

        data = WindowCompositionAttributeData()
        data.Attribute = _WCA_ACCENT_POLICY
        data.Data = ctypes.cast(ctypes.byref(policy), ctypes.c_void_p)
        data.SizeOfData = ctypes.sizeof(policy)

        user32 = ctypes.WinDLL("user32", use_last_error=True)
        user32.SetWindowCompositionAttribute.restype = ctypes.c_int
        ret = user32.SetWindowCompositionAttribute(ctypes.c_void_p(hwnd),
                                                   ctypes.byref(data))
        return ret != 0
    except Exception:  # noqa: BLE001
        return False


def _flash_taskbar(hwnd: int, times: int = 3) -> bool:
    """闪烁任务栏 / 标题栏（所有 Windows 版本都支持）。"""
    if os.name != "nt" or not hwnd:
        return False
    try:
        import ctypes
        from ctypes import wintypes

        class FLASHWINFO(ctypes.Structure):
            _fields_ = (
                ("cbSize", wintypes.UINT),
                ("hwnd", ctypes.c_void_p),
                ("dwFlags", wintypes.UINT),
                ("uCount", wintypes.UINT),
                ("dwTimeout", wintypes.UINT),
            )

        user32 = ctypes.WinDLL("user32", use_last_error=True)
        user32.FlashWindowEx.argtypes = [ctypes.POINTER(FLASHWINFO)]
        user32.FlashWindowEx.restype = wintypes.BOOL
        FLASHW_CAPTION = 0x00000001
        FLASHW_TRAY = 0x00000002
        info = FLASHWINFO(
            ctypes.sizeof(FLASHWINFO), hwnd,
            FLASHW_CAPTION | FLASHW_TRAY, max(1, times) * 2, 0,
        )
        return bool(user32.FlashWindowEx(ctypes.byref(info)))
    except Exception:  # noqa: BLE001
        return False


def _apply_tk_scaling(root: tk.Tk) -> None:
    """按系统 DPI 设置 Tk 缩放，让 125%/150%/200% 下字号与控件跟着变大。"""
    try:
        dpi = float(root.winfo_fpixels("1i"))
    except (tk.TclError, ValueError):
        return
    if dpi <= 0:
        return
    try:
        root.tk.call("tk", "scaling", max(1.0, dpi / 72.0))
    except tk.TclError:
        pass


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
    root = tk.Tk()
    # 窗口 / 任务栏图标：源码运行取脚本同目录，打包后取 _MEIPASS 内嵌资源。
    # 找不到也不影响启动，只是用 Tk 默认图标。
    try:
        icon_path = _res_root() / "app_icon.ico"
        if not icon_path.is_file():
            icon_path = _app_root() / "app_icon.ico"
        if icon_path.is_file():
            root.iconbitmap(default=str(icon_path))
    except Exception:  # noqa: BLE001 - 图标失败不该让程序起不来
        pass
    return root, False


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
    _apply_tk_scaling(root)          # 跟随 Windows 125% / 150% / 200% 缩放
    app = App(root, dnd_ready)
    _ensure_default_password_file(app.settings)
    _force_show_window(root)
    # 上次退出时停在悬浮球上就恢复悬浮球
    if bool(app.settings.data.get("ball_mode", False)):
        root.after(260, app.toggle_ball_mode)

    # 把文件/文件夹拖到 exe 图标（或快捷方式、任务栏）上启动时，路径会作为命令行参数进来，
    # 这里接住它们，否则用户会觉得"拖上去没反应"。
    arguments = [str(item) for item in sys.argv[1:]
                 if not str(item).startswith("-") and Path(str(item)).exists()]
    if arguments:
        root.after(320, lambda: app.add_paths(arguments))
    root.mainloop()
    return 0


def _run_frozen_safely() -> int:
    """打包后的 exe 没有控制台，异常会"无声退出"。

    这里兜一层：真出异常就把调用栈写到 exe 同目录的「启动失败.log」，
    再抛出去让系统记录。源码运行时不会走这条路径。
    """
    try:
        return main()
    except BaseException:
        report = traceback.format_exc()
        candidates = [_app_root(), Path(os.environ.get("TEMP") or "."), Path.home()]
        for folder in candidates:
            try:
                (folder / "启动失败.log").write_text(report, encoding="utf-8")
                break
            except OSError:
                continue
        raise


if __name__ == "__main__":
    sys.exit(_run_frozen_safely() if _is_frozen() else main())