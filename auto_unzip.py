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
   - 设置：展开/收起二级菜单面板（常规/密码/过滤/规则/插件/关于）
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

import ctypes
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
import tempfile
import threading
import time
import traceback
import webbrowser
import zipfile
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Iterable, List, Optional, Sequence, Tuple
import tkinter as tk
import tkinter.font as tkfont
from tkinter import messagebox, ttk
from tkinter.scrolledtext import ScrolledText

APP_NAME = "自动解压软件"
WINDOW_TITLE = "批量自动解压"   # 窗口显示名称（APP_NAME 仍用于配置目录等内部逻辑）
APP_VERSION = "2.1.0"
PROJECT_URL = "https://github.com/qwbuleicewp/Batch-automatic-decompression"
DISCLAIMER = (
    "本项目开源免费，仅供个人学习与交流使用。\n"
    "请勿用于商业用途；任何商业使用或二次分发导致的侵权、纠纷及损失，\n"
    "均由使用者自行承担，与项目作者无关。"
)
WATERMARK = "开源免费，仅供学习交流；商用侵权后果自负。"

# GM 模式（仅本机私有）：唯一效果是不显示水印。
# 判定条件已与插件解耦：配置目录下存在独立标记文件 GM_FLAG_FILE 即生效。
# 标记文件不随发布版分发，也没有界面入口；插件本身不再携带任何 GM 信息。
GM_FLAG_FILE = "gm.mode"
_GM_ACTIVE = False
_WATERMARK_VIEWS: list = []


def apply_gm_watermark(active: bool) -> None:
    """切换全局水印显示；GM 模式只影响水印，不改任何其它行为。"""
    global _GM_ACTIVE
    _GM_ACTIVE = bool(active)
    text = "" if _GM_ACTIVE else WATERMARK
    for view in list(_WATERMARK_VIEWS):
        try:
            if not view.winfo_exists():
                _WATERMARK_VIEWS.remove(view)
                continue
            view.set_watermark(text)
        except (tk.TclError, AttributeError):
            _WATERMARK_VIEWS.remove(view)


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

#: 真实格式 → 还原成文件时该补的后缀。
#: 插件适配器的输出文件名是主程序分配的 "output"（无后缀），直接投递主队列
#: 会被当成"非压缩文件"跳过，必须按文件头补上正确扩展名。
KIND_EXT = {
    "zip": ".zip", "rar": ".rar", "7z": ".7z", "gzip": ".gz",
    "bzip2": ".bz2", "xz": ".xz", "cab": ".cab", "zstd": ".zst", "tar": ".tar",
}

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
    "priority_rules": False,       # 优先规则：按文件名/后缀优先尝试指定密码（默认关）
    "priority_rules_file": "priority_rules.txt",
    "name_password": True,         # 从文件名/文件夹名的 () 或 （）里提取密码优先尝试（默认开）
    "name_password_add": True,     # 提取的密码成功后自动加入密码组（默认开）
    "allow_multi_instance": False, # 是否允许多个窗口（默认否：再次运行只把已有窗口置前一次）
    "plugin_enable": False,        # 插件（mod）总开关：默认关，开启后添加文件才建 mod 目录
    "gm_mode": False,              # 私有 GM 模式：仅隐藏水印，由独立标记 gm.mode 判定
    "plugin_panel_width": 0,      # 插件面板宽度：0=随窗口自动，>0 为固定档位
    "bil_options": {},             # bil 插件页选项快照（重建页面时恢复）
    "apate_mode": "复制体一键解除", # apate 解除方式（重建页面时恢复）
    "engine_bandizip": "",         # 自定义 bz.exe 路径（留空自动查找）
    "engine_7z": "",               # 自定义 7z.exe 路径
}

LOG_FILE_NAME = "运行日志.txt"      # 2 档：完整日志
SIMPLE_LOG_NAME = "简易日志.txt"    # 1 档：只记时间 + 成功解压的文件

#: 日志档位显示文字（下拉框与设置项共用，索引即档位）
LOG_MODE_LABELS = ("不保存", "简易保存", "完整保存")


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

    @property
    def priority_rules_file(self) -> Path:
        raw = str(self.data.get("priority_rules_file") or "priority_rules.txt")
        path = Path(raw)
        return path if path.is_absolute() else self.dir / raw

    def remember_password(self, password: str) -> None:
        if not password:
            return
        known = [p for p in self.known_passwords if p != password]
        known.insert(0, password)
        self.data["known_passwords"] = known[:30]
        self.save()

    def append_password_file(self, password: str) -> bool:
        """把密码追加到密码 txt 末尾（已存在则不动）。返回是否新增。"""
        if not password:
            return False
        existing = load_password_file(self.password_file)
        if password in existing:
            return False
        path = self.password_file
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            old = ""
            if path.is_file():
                old = path.read_bytes().decode("utf-8-sig", "replace")
            if old and not old.endswith("\n"):
                old += "\n"
            path.write_text(old + password + "\n", encoding="utf-8")
        except OSError:
            return False
        return True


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


#: 中文规则「部位」→ 内部匹配方式。规则按文件从上到下、优先级由高到低。
RULE_PART_OPS = {
    "文件名结尾": "endswith", "文件名末尾": "endswith", "结尾": "endswith",
    "文件名开头": "startswith", "开头": "startswith",
    "文件名包含": "contains", "包含": "contains",
    "后缀名": "ext", "后缀": "ext", "扩展名": "ext",
    "文件": "name", "文件名": "name", "文件名通配": "name", "全名": "name",
    "全部": "*", "任意": "*", "所有": "*", "所有文件": "*", "*": "*",
}


def load_priority_rules(path: Path) -> List[Tuple[str, str]]:
    """读取优先规则 txt，返回 [(条件表达式, 密码)] 列表。

    中文格式：一行一条 `部位:形式:密码`，例如：

        文件名结尾:~:888888
        后缀名:zip:123456
        文件名:*.rar:***

    从上到下优先级由高到低。密码可含冒号（只按前两个冒号切分）。
    同时兼容旧格式 `条件::密码`（如 endswith:~::***）。
    自动兼容 UTF-8 / GBK / UTF-16。
    """
    if not path.is_file():
        return []
    raw = path.read_bytes()
    text = None
    for encoding in ("utf-8-sig", "gb18030", "utf-16"):
        try:
            text = raw.decode(encoding)
            break
        except UnicodeDecodeError:
            continue
    if text is None:
        text = raw.decode("utf-8", "replace")

    rules: List[Tuple[str, str]] = []
    for line in text.splitlines():
        item = line.strip().lstrip("\ufeff").replace("：", ":")
        if not item or item.startswith("#"):
            continue

        # 新格式：部位:形式:密码（maxsplit=2，密码里允许再出现冒号）
        parts = item.split(":", 2)
        if len(parts) == 3:
            part, form, password = (p.strip() for p in parts)
            op = RULE_PART_OPS.get(part)
            if op and form and password:
                if op == "ext":
                    form = form.lstrip("*").lstrip(".")
                cond = "*" if op == "*" else f"{op}:{form}"
                rules.append((cond, password))
                continue

        # 兼容旧格式：条件::密码
        if "::" in item:
            cond, password = item.split("::", 1)
            cond, password = cond.strip(), password.strip()
            if cond and password:
                rules.append((cond, password))
    return rules


def _match_one_rule(cond: str, path: Path) -> bool:
    """判断单条条件是否匹配文件。cond 形如 `endswith:~` / `ext:.zip` 等。

    条件不区分大小写；值可以带或不带引号（自动去掉成对的 ' 或 "）。
    未知前缀一律返回 False，避免误伤。
    """
    # 单独的 * / all 表示匹配所有，无需冒号
    bare = cond.strip().strip('\'"').lower()
    if bare in ("*", "all", "全部", "任意"):
        return True
    if ":" not in cond:
        return False
    op, value = cond.split(":", 1)
    op = op.strip().lower()
    value = value.strip().strip('\'"')
    if not value:
        return False
    name = path.name
    low_name = name.lower()
    # stem（去掉最后一个后缀）也参与匹配：用户说"文件名结尾是 ~"时，
    # 通常指 文件~.zip 里的 文件~，而不是带 .zip 的完整名。
    low_stem = path.stem.lower()
    low_value = value.lower()

    if op in ("endswith", "suffix", "结尾"):
        return low_name.endswith(low_value) or low_stem.endswith(low_value)
    if op in ("startswith", "prefix", "开头"):
        return low_name.startswith(low_value) or low_stem.startswith(low_value)
    if op in ("contains", "包含", "has"):
        return low_value in low_name
    if op in ("ext", "extension", "后缀", "扩展名"):
        ext = path.suffix.lower()
        want = low_value if low_value.startswith(".") else "." + low_value
        return ext == want
    if op in ("name", "文件名", "文件名通配"):
        # 支持 * 与 ? 通配，不区分大小写
        import fnmatch
        return fnmatch.fnmatch(low_name, low_value)
    if op in ("*", "all", "全部", "任意"):
        return True
    return False


def match_priority_passwords(rules: Sequence[Tuple[str, str]], path: Path) -> List[str]:
    """按规则文件顺序，返回当前文件命中的优先密码（去重、保序）。"""
    result: List[str] = []
    seen = set()
    for cond, password in rules:
        if password in seen:
            continue
        if _match_one_rule(cond, path):
            seen.add(password)
            result.append(password)
    return result


def extract_name_passwords(path: Path) -> List[str]:
    """从文件名及父文件夹名里提取密码：() / （）里的内容，或 （ 后到 . 前。

    例：
      报告（123456）.zip       → 123456
      照片(abc).rar            → abc
      1（2）（1）（123）.zip    → 123, 1, 2（**从后往前**，最后一个最可能是真密码）
      资料（pass.word.zip      → pass（无闭合括号时取到第一个 . 前）
      父文件夹(pwd)/a.zip      → pwd（同时看父文件夹名）

    只取非空、长度 <= 64 的内容。多个括号时**从后往前**尝试。
    """
    found: List[str] = []

    def from_text(text: str) -> None:
        # 1) 成对括号：() 和 （），非贪婪
        for match in re.finditer(r"[（(]([^（）()]{1,64})[）)]", text):
            val = match.group(1).strip()
            if val and val not in found:
                found.append(val)
        # 2) 无闭合的左括号：取到第一个 . 前（兼容「名（密码.zip」）
        for match in re.finditer(r"[（(]([^（）()]{1,64})", text):
            val = match.group(1).split(".")[0].strip()
            if val and val not in found:
                found.append(val)

    # 文件名优先、父文件夹次之；各自内部按出现顺序收集，最后整体反转
    # → 多个括号从后往前尝试（用户习惯把真密码放最后一组括号里）。
    from_text(path.name)
    if path.parent and path.parent.name:
        from_text(path.parent.name)
    found.reverse()
    return found


def build_candidates(passwords: Sequence[str], known: Sequence[str],
                     priority: Sequence[str] = ()) -> List[str]:
    """候选密码顺序：空密码 > 优先规则 > 上次成功 > 已记住的成功密码 > 密码组。

    空密码必须排第一：Bandizip 对无密码压缩包传任何密码都会返回成功，
    若先试上次成功的密码，无密码文件会被误记成"用了那个密码"。
    priority 是当前文件按优先规则命中的密码，紧跟在空密码之后。
    """
    seen = {""}
    ordered = [""]
    for item in list(priority) + list(known) + list(passwords):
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
                         "（设置里勾选「解压安装包」可放开）")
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
            archive, place_mode=place_mode, avoid_name=display.name,
            original_name=display.name,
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
                    avoid_name=path.name, original_name=path.name,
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
                            avoid_name: str = "",
                            original_name: str = "") -> Tuple[bool, bool, str]:
        parent = archive.parent
        self.last_output: Optional[Path] = None
        stage = make_stage_dir(parent)
        if stage is None:
            return False, False, f"无法在 {parent} 创建临时目录（可能无写权限）"

        # 原始路径（强转模式下 archive 是临时改名的路径，规则与名字提取都基于原始名）
        match_path = Path(original_name) if original_name else archive

        # 从文件名 / 文件夹名 () （）里提取的密码
        self._name_passwords: List[str] = []
        if self.settings.data.get("name_password", True):
            self._name_passwords = extract_name_passwords(match_path)
            if self._name_passwords:
                self.log(f"  · 文件名提取密码：{len(self._name_passwords)} 个 -> "
                         + "、".join(display_password(p) for p in self._name_passwords))

        # 优先规则：按当前文件的原始文件名匹配
        priority: List[str] = []
        if self.settings.data.get("priority_rules", False):
            rules = load_priority_rules(self.settings.priority_rules_file)
            priority = match_priority_passwords(rules, match_path)
            if priority:
                self.log(f"  · 优先规则命中：{len(priority)} 个密码 -> "
                         + "、".join(display_password(p) for p in priority))

        # 名字提取的密码排在规则密码之后再并入（都紧跟空密码）
        candidates = build_candidates(
            self._passwords(), self.settings.known_passwords,
            list(priority) + list(self._name_passwords),
        )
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
        # 名字里提取的密码命中 → 按需写回密码组
        if (
            success_password
            and success_password in getattr(self, "_name_passwords", [])
            and self.settings.data.get("name_password_add", True)
        ):
            if self.settings.append_password_file(success_password):
                self.log(f"  · 已把文件名提取的密码加入密码组：{display_password(success_password)}")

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
# 插件面板专用字号（比主界面大一号，避免信息挤成一团）
FONT_PLUGIN = ("Microsoft YaHei UI", 11)
FONT_PLUGIN_TITLE = ("Microsoft YaHei UI", 12, "bold")
FONT_PLUGIN_LOG = ("Consolas", 10)
DROP_BG = "#f2f6f9"

# 插件面板宽度档位：0=随窗口自动；其余为固定宽（设置里可记住）
PLUGIN_WIDTH_CHOICES = (0, 480, 620)
PLUGIN_WIDTH_MIN = 360
PLUGIN_WIDTH_MAX = 2400

# 开启插件时的目标窗口（屏幕 2560x1600、缩放 150% 的基准）：
# 主界面 800 + 插件面板 700 = 1500 宽，1000 高；按屏幕占比与缩放等比放大/缩小。
PLUGIN_BASE_MAIN_W = 800
PLUGIN_BASE_SIDE_W = 700
PLUGIN_BASE_H = 1000
PLUGIN_BASE_SCALE = 1.5
PLUGIN_BASE_SCREEN = (2560, 1600)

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
    """设置面板：左侧二级菜单 + 右侧内容区（内嵌到主窗口）。

    菜单：常规 / 密码 / 过滤 / 规则 / 插件 / 关于。
    · 常规：通用设置；
    · 密码：整块内容区直接编辑 passwords.txt；
    · 过滤：开关 + 哈希规则输入框（关闭时整块灰显）；
    · 规则：开关 + 优先规则输入框（关闭时整块灰显）；
    · 插件：预留入口。
    """

    PAGES = ("常规", "密码", "过滤", "规则", "插件", "关于")

    def __init__(self, master, app: "App", on_close=None):  # noqa: ANN001
        super().__init__(master, padding=(8, 8, 8, 6))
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
        self.var_priority_rules = tk.BooleanVar(
            value=bool(app.settings.data.get("priority_rules", False))
        )
        self.var_name_password = tk.BooleanVar(
            value=bool(app.settings.data.get("name_password", True))
        )
        self.var_name_password_add = tk.BooleanVar(
            value=bool(app.settings.data.get("name_password_add", True))
        )
        self.var_allow_multi = tk.BooleanVar(
            value=bool(app.settings.data.get("allow_multi_instance", False))
        )
        self.var_plugin = tk.BooleanVar(
            value=bool(app.settings.data.get("plugin_enable", False))
        )

        style = ttk.Style()
        style.configure("Hint.TLabel", foreground="#666666")
        style.configure("Muted.TLabel", foreground="#b4b4b4")
        style.configure("Muted.TLabelframe.Label", foreground="#a0a0a0")
        style.configure("Link.TLabel", foreground="#0563c1",
                        font=("Microsoft YaHei UI", 10, "underline"))

        # ---- 左侧菜单 + 右侧内容区 ----
        shell = ttk.Frame(self)
        shell.pack(fill="both", expand=True)
        shell.columnconfigure(1, weight=1)
        shell.rowconfigure(0, weight=1)

        # 五个菜单项：每项约 35px 高，字体加大，项与项之间留空隙
        nav_box = tk.Frame(shell, bg="#f5f7fa", padx=6, pady=6)
        nav_box.grid(row=0, column=0, sticky="nw", padx=(0, 12))
        self.nav_buttons = []
        for index, label in enumerate(self.PAGES):
            btn = tk.Label(
                nav_box, text=f"   {label}   ",
                font=("Microsoft YaHei UI", 13), anchor="w",
                bg="#ffffff", fg="#222222", padx=12, pady=9,
                cursor="hand2", relief="flat",
            )
            btn.pack(fill="x", pady=(0, 8))
            btn.bind("<Button-1>", lambda _e, i=index: self._show_page(self.PAGES[i]))
            self.nav_buttons.append(btn)

        pages = ttk.Frame(shell)
        pages.grid(row=0, column=1, sticky="nsew")
        pages.columnconfigure(0, weight=1)
        pages.rowconfigure(0, weight=1)
        self.page_frames = {}
        for name in self.PAGES:
            frame = ttk.Frame(pages, padding=(6, 4))
            frame.grid(row=0, column=0, sticky="nsew")
            frame.grid_remove()
            self.page_frames[name] = frame

        self._build_general_page(self.page_frames["常规"])
        self._build_password_page(self.page_frames["密码"])
        self._build_filter_page(self.page_frames["过滤"])
        self._build_rules_page(self.page_frames["规则"])
        self._build_plugins_page(self.page_frames["插件"])
        self._build_about_page(self.page_frames["关于"])
        self._show_page(self.PAGES[0])

        buttons = ttk.Frame(self)
        buttons.pack(fill="x", pady=(8, 0))
        if self.on_close:
            ttk.Button(buttons, text="收起", width=8,
                       command=self.on_close).pack(side="right")
        ttk.Button(buttons, text="保存", width=8,
                   command=self._save).pack(side="right", padx=(0, 8))

    # ---- 左侧二级菜单 ----
    def _show_page(self, name: str) -> None:
        # 同步左侧高亮
        for index, btn in enumerate(self.nav_buttons):
            active = self.PAGES[index] == name
            btn.configure(
                bg="#2f6fd0" if active else "#ffffff",
                fg="#ffffff" if active else "#222222",
            )
        for key, frame in self.page_frames.items():
            if key == name:
                frame.grid(row=0, column=0, sticky="nsew")
                frame.tkraise()
            else:
                frame.grid_remove()
        self.current_page = name

    @classmethod
    def _set_children_state(cls, widget: tk.Misc, enabled: bool) -> None:
        """递归启用/禁用一个区域里的所有输入控件（关闭时整块灰显）。"""
        state = "normal" if enabled else "disabled"
        for child in widget.winfo_children():
            try:
                child.configure(state=state)
            except (tk.TclError, AttributeError):
                pass
            if isinstance(child, ttk.Label):
                try:
                    if str(child.cget("style") or "") in ("Hint.TLabel", "Muted.TLabel"):
                        child.configure(style="Hint.TLabel" if enabled else "Muted.TLabel")
                except tk.TclError:
                    pass
            cls._set_children_state(child, enabled)

    # ---- 常规 ----
    def _build_general_page(self, page: ttk.Frame) -> None:
        ttk.Label(page, text="常规设置", font=FONT_TITLE).pack(anchor="w")
        ttk.Separator(page, orient="horizontal").pack(fill="x", pady=(4, 6))

        log_row = ttk.Frame(page)
        log_row.pack(fill="x")
        ttk.Label(log_row, text="运行日志保存：", font=FONT_UI).pack(side="left")
        self.cmb_log_mode = ttk.Combobox(
            log_row, values=LOG_MODE_LABELS, state="readonly", width=16,
        )
        self.cmb_log_mode.current(self.app.settings.log_mode)
        self.cmb_log_mode.pack(side="left")
        self.cmb_log_mode.bind("<<ComboboxSelected>>", self._on_log_mode_changed)

        options = ttk.LabelFrame(page, text=" 其它选项 ", padding=8)
        options.pack(fill="x", pady=(8, 0))

        def add_check(text: str, variable: tk.BooleanVar, indent: int = 0) -> None:
            ttk.Checkbutton(options, text=text, variable=variable).pack(
                anchor="w", fill="x", padx=indent, pady=2)

        add_check("删除压缩包时放进回收站（取消 = 彻底删除）", self.var_recycle)
        add_check("同名文件时覆盖（取消 = 跳过同名）", self.var_overwrite)
        add_check("工具报警告时保留压缩包（更安全）", self.var_keep_warn)
        add_check("拖入新文件时清除旧队列和日志", self.var_clear_on_drop)
        add_check("摊平后保留被摊空的文件夹", self.var_keep_shell)
        add_check("解压安装安装包：*.apk、*.xapk、*.cab、*.msi等", self.var_extract_android)
        add_check("坏包（解压失败）时生成「包名结果.txt」记录原因与密码", self.var_bad_report)
        add_check("名字相似时用长名字做容器（相似度≥50% 或互相包含，忽略大小写）",
                  self.var_long_name)
        add_check("从文件名/文件夹名的 () （）里提取密码优先尝试", self.var_name_password)
        add_check("成功后自动加入密码组", self.var_name_password_add, indent=18)
        add_check("允许同时打开多个窗口", self.var_allow_multi)

    # ---- 密码：整窗口编辑密码组 ----
    def _build_password_page(self, page: ttk.Frame) -> None:
        ttk.Label(page, text="密码组（passwords.txt）", font=FONT_TITLE).pack(anchor="w")
        ttk.Label(
            page, text="一行一个密码；# 开头为注释行。改完点右下角「保存」生效。",
            style="Hint.TLabel", font=FONT_UI,
        ).pack(anchor="w", pady=(2, 4))
        self.text = ScrolledText(page, height=14, font=("Consolas", 10), wrap="none")
        self.text.pack(fill="both", expand=True)
        self._reload_text()

    # ---- 过滤：开关 + 灰显输入框 ----
    def _build_filter_page(self, page: ttk.Frame) -> None:
        ttk.Label(page, text="过滤删除（按哈希）", font=FONT_TITLE).pack(anchor="w")
        ttk.Separator(page, orient="horizontal").pack(fill="x", pady=(4, 6))
        self.chk_filter = ttk.Checkbutton(
            page,
            text="开启过滤删除（默认关闭；命中哈希的文件移到回收站）",
            variable=self.var_filter,
            command=self._on_filter_toggled,
        )
        self.chk_filter.pack(anchor="w", pady=(0, 6))

        right = ttk.LabelFrame(page, text=" 过滤规则（拖文件到这里，或粘贴路径后回车） ", padding=6)
        right.pack(fill="both", expand=True)
        self.filter_frame = right
        ttk.Label(
            right,
            text="拖文件到这里，或粘贴文件/文件夹路径后按回车：记录它的哈希。",
            style="Hint.TLabel", font=FONT_UI, wraplength=900, justify="left",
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
            list_row, height=7, font=("Consolas", 9), activestyle="none",
            selectmode="extended", exportselection=False,
            disabledforeground="#b4b4b4",
        )
        hash_scroll = ttk.Scrollbar(list_row, orient="vertical",
                                    command=self.hash_list.yview)
        self.hash_list.configure(yscrollcommand=hash_scroll.set)
        self.hash_list.pack(side="left", fill="both", expand=True)
        hash_scroll.pack(side="right", fill="y")
        self.hash_list.bind("<Delete>", self._on_hash_delete_key)
        self.hash_list.bind("<Button-3>", self._hash_menu)

        hash_buttons = ttk.Frame(right)
        hash_buttons.pack(fill="x", pady=(4, 0))
        self.lbl_hash_count = ttk.Label(hash_buttons, text="", style="Hint.TLabel",
                                        font=FONT_UI)
        self.lbl_hash_count.pack(side="left")
        ttk.Button(hash_buttons, text="删除选中", width=9,
                   command=self._remove_selected_hashes).pack(side="right")
        ttk.Button(hash_buttons, text="清空记录", width=9,
                   command=self._clear_hashes).pack(side="right", padx=(0, 4))

        self._refresh_hash_list()
        self._apply_filter_visibility()

    # ---- 规则：开关 + 灰显输入框 ----
    def _build_rules_page(self, page: ttk.Frame) -> None:
        ttk.Label(page, text="优先规则（部位:形式:密码）", font=FONT_TITLE).pack(anchor="w")
        ttk.Separator(page, orient="horizontal").pack(fill="x", pady=(4, 6))
        self.chk_priority = ttk.Checkbutton(
            page,
            text="启用优先规则",
            variable=self.var_priority_rules,
            command=self._on_priority_toggled,
        )
        self.chk_priority.pack(anchor="w", pady=(0, 6))

        self.rules_frame = ttk.LabelFrame(
            page, text=" 规则编辑区（一行一条：部位:形式:密码；越靠上优先级越高） ", padding=6)
        self.rules_frame.pack(fill="both", expand=True)
        ttk.Label(
            self.rules_frame,
            text="部位：文件名结尾 / 文件名开头 / 文件名包含 / 后缀名 / 文件名 / 全部",
            style="Hint.TLabel", font=FONT_UI, justify="left",
        ).pack(anchor="w")
        ttk.Label(
            self.rules_frame,
            text="例：文件名结尾:~:888888　｜　后缀名:zip:123456　｜　# 开头为注释",
            style="Hint.TLabel", font=FONT_UI, justify="left",
        ).pack(anchor="w", pady=(2, 0))
        self.rules_text = ScrolledText(self.rules_frame, height=10,
                                       font=("Microsoft YaHei UI", 10), wrap="none")
        self.rules_text.pack(fill="both", expand=True, pady=(4, 0))
        self._reload_rules_text()
        self._apply_priority_visibility()

    # ---- 插件 ----
    def _build_plugins_page(self, page: ttk.Frame) -> None:
        ttk.Label(page, text="插件", font=FONT_TITLE).pack(anchor="w")
        ttk.Separator(page, orient="horizontal").pack(fill="x", pady=(4, 6))
        box = ttk.LabelFrame(page, text=" 插件管理 ", padding=12)
        box.pack(fill="both", expand=True, pady=(4, 0))
        ttk.Checkbutton(
            box, text="启用插件", variable=self.var_plugin,
            command=self._on_plugin_toggled,
        ).pack(anchor="w")
        ttk.Label(box, text="规则见 docs/插件参考标准.md",
                  style="Hint.TLabel", font=FONT_UI).pack(anchor="w", pady=(4, 0))

        self.plugin_list_frame = ttk.LabelFrame(box, text=" 已扫描插件 ", padding=6)
        self.plugin_text = ScrolledText(
            self.plugin_list_frame, height=10, font=("Consolas", 9),
            state="disabled", wrap="none",
        )
        self.plugin_text.pack(fill="both", expand=True)
        self._apply_plugin_visibility()

    def _on_plugin_toggled(self) -> None:
        enabled = bool(self.var_plugin.get())
        self.app.settings.data["plugin_enable"] = enabled
        self.app.settings.save()
        self._apply_plugin_visibility()
        self.app._ensure_restoreab_rule()
        self.app._load_plugin_password_from_rule()
        self.app._sync_plugin_side_panel()

    def _apply_plugin_visibility(self) -> None:
        if bool(self.var_plugin.get()):
            self.plugin_list_frame.pack(fill="both", expand=True, pady=(8, 0))
            self._scan_plugins()
        else:
            self.plugin_list_frame.pack_forget()

    def _scan_plugins(self) -> None:
        """扫描 mod 目录，显示插件名称与版本。"""
        infos = self.app._scan_plugin_infos()
        lines = [
            f"{info['path'].name}  ->  {info['manifest'].get('name', '?')} "
            f"v{info['manifest'].get('version', '?')} "
            f"[{info['manifest'].get('visibility', '?')}]"
            for info in infos
        ]
        if not lines:
            lines.append("未发现插件")
        self.plugin_text.configure(state="normal")
        self.plugin_text.delete("1.0", "end")
        self.plugin_text.insert("1.0", "\n".join(lines) + "\n")
        self.plugin_text.configure(state="disabled")
        self.app._refresh_plugin_choices()

    # ---- 关于 ----
    def _build_about_page(self, page: ttk.Frame) -> None:
        ttk.Label(page, text="关于", font=FONT_TITLE).pack(anchor="w")
        ttk.Separator(page, orient="horizontal").pack(fill="x", pady=(4, 10))

        ttk.Label(page, text=f"{WINDOW_TITLE} v{APP_VERSION}",
                  font=("Microsoft YaHei UI", 12, "bold")).pack(anchor="w")
        ttk.Label(page, text="开源地址：", style="Hint.TLabel",
                  font=FONT_UI).pack(anchor="w", pady=(12, 0))
        self.lnk_github = ttk.Label(
            page, text=PROJECT_URL, style="Link.TLabel", cursor="hand2",
        )
        self.lnk_github.pack(anchor="w")
        self.lnk_github.bind("<Button-1>", self._open_project_url)

        box = ttk.LabelFrame(page, text=" 免责声明 ", padding=10)
        box.pack(fill="x", pady=(18, 0))
        self.lbl_disclaimer = ttk.Label(
            box, text=DISCLAIMER, font=FONT_UI, justify="left", wraplength=720)
        self.lbl_disclaimer.pack(anchor="w")

    def _open_project_url(self, event=None) -> None:  # noqa: ANN001
        """用系统默认浏览器打开项目开源地址。"""
        try:
            opened = webbrowser.open(PROJECT_URL)
        except Exception:
            opened = False
        if not opened:
            messagebox.showerror("打开失败", f"无法打开默认浏览器，请手动访问：\n{PROJECT_URL}",
                                 parent=self)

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
        """开关关闭时把整个过滤规则输入区灰显（保留布局不隐藏）。"""
        enabled = bool(self.var_filter.get())
        self.filter_frame.configure(style="TLabelframe" if enabled else "Muted.TLabelframe")
        self._set_children_state(self.filter_frame, enabled)

    def _on_priority_toggled(self) -> None:
        """优先规则开关：立即保存启用状态并切换编辑区显示。"""
        enabled = bool(self.var_priority_rules.get())
        self.app.settings.data["priority_rules"] = enabled
        self.app.settings.save()
        self._apply_priority_visibility()
        self.app.log(f"优先规则已{'开启' if enabled else '关闭'}")

    def _apply_priority_visibility(self) -> None:
        """开关关闭时把整个规则编辑区灰显（保留布局不隐藏）。"""
        enabled = bool(self.var_priority_rules.get())
        self.rules_frame.configure(style="TLabelframe" if enabled else "Muted.TLabelframe")
        self._set_children_state(self.rules_frame, enabled)

    def _reload_rules_text(self) -> None:
        """从 priority_rules.txt 读回规则编辑框。"""
        self.rules_text.delete("1.0", "end")
        try:
            self.rules_text.insert(
                "1.0",
                self.app.settings.priority_rules_file.read_text(encoding="utf-8-sig"),
            )
        except OSError:
            pass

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

        # 规则文本（和密码组一样直接在面板里编辑）
        rules_payload = "\n".join(
            line.rstrip() for line in self.rules_text.get("1.0", "end-1c").splitlines()
        ).strip("\n")
        if rules_payload:
            rules_payload += "\n"
        try:
            rpath = self.app.settings.priority_rules_file
            rpath.parent.mkdir(parents=True, exist_ok=True)
            rpath.write_text(rules_payload, encoding="utf-8")
        except OSError as exc:
            messagebox.showerror("保存失败", f"无法写入规则文件：\n{exc}", parent=self)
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
        self.app.settings.data["priority_rules"] = bool(self.var_priority_rules.get())
        self.app.settings.data["name_password"] = bool(self.var_name_password.get())
        self.app.settings.data["name_password_add"] = bool(self.var_name_password_add.get())
        self.app.settings.data["allow_multi_instance"] = bool(self.var_allow_multi.get())
        self.app.settings.data["plugin_enable"] = bool(self.var_plugin.get())
        self.app._sync_plugin_side_panel()
        self.app.settings.data["log_mode"] = clamp_log_mode(self.cmb_log_mode.current())
        self.app.settings.save()
        self.app.logger.set_mode(self.app.settings.log_mode)
        self.app.log(f"密码组已保存（{len(load_password_file(self.app.settings.password_file))} 个密码）")


# ---------------- Windows 文件操作 / 拖出（纯 ctypes）----------------
_CF_HDROP = 15
_LAST_DRAG_HRESULT: Optional[int] = None


def _win32_clipboard_apis():
    """返回已正确声明原型的 user32 / kernel32。

    Win64 上 HANDLE 是指针，若用 ctypes 默认的 c_int 返回值会被截断/符号扩展，
    导致 GlobalLock 返回 NULL、SetClipboardData 失败——这是之前队列复制失效的根因。
    """
    import ctypes
    from ctypes import wintypes

    user32 = ctypes.WinDLL("user32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

    kernel32.GlobalAlloc.argtypes = [wintypes.UINT, ctypes.c_size_t]
    kernel32.GlobalAlloc.restype = wintypes.HGLOBAL
    kernel32.GlobalLock.argtypes = [wintypes.HGLOBAL]
    kernel32.GlobalLock.restype = wintypes.LPVOID
    kernel32.GlobalUnlock.argtypes = [wintypes.HGLOBAL]
    kernel32.GlobalUnlock.restype = wintypes.BOOL
    kernel32.GlobalFree.argtypes = [wintypes.HGLOBAL]
    kernel32.GlobalFree.restype = wintypes.HGLOBAL
    kernel32.GlobalSize.argtypes = [wintypes.HGLOBAL]
    kernel32.GlobalSize.restype = ctypes.c_size_t

    user32.OpenClipboard.argtypes = [wintypes.HWND]
    user32.OpenClipboard.restype = wintypes.BOOL
    user32.EmptyClipboard.argtypes = []
    user32.EmptyClipboard.restype = wintypes.BOOL
    user32.SetClipboardData.argtypes = [wintypes.UINT, wintypes.HANDLE]
    user32.SetClipboardData.restype = wintypes.HANDLE
    user32.GetClipboardData.argtypes = [wintypes.UINT]
    user32.GetClipboardData.restype = wintypes.HANDLE
    user32.RegisterClipboardFormatW.argtypes = [wintypes.LPCWSTR]
    user32.RegisterClipboardFormatW.restype = wintypes.UINT
    user32.IsClipboardFormatAvailable.argtypes = [wintypes.UINT]
    user32.IsClipboardFormatAvailable.restype = wintypes.BOOL
    user32.CloseClipboard.argtypes = []
    user32.CloseClipboard.restype = wintypes.BOOL
    return user32, kernel32


def _set_clipboard_files(paths: Sequence[Path], cut: bool = False,
                         effect: Optional[int] = None) -> bool:
    if os.name != "nt" or not paths:
        return False
    try:
        import ctypes
        from ctypes import wintypes

        user32, kernel32 = _win32_clipboard_apis()
        paths_w = [str(Path(p).resolve()) + "\x00" for p in paths]
        payload = "".join(paths_w) + "\x00"
        raw = payload.encode("utf-16-le")

        class DROPFILES(ctypes.Structure):
            _fields_ = [
                ("pFiles", wintypes.DWORD),
                ("pt", wintypes.POINT),
                ("fNC", wintypes.BOOL),
                ("fWide", wintypes.BOOL),
            ]

        df = DROPFILES()
        df.pFiles = ctypes.sizeof(DROPFILES)
        df.fWide = 1
        size = ctypes.sizeof(DROPFILES) + len(raw)
        hg = kernel32.GlobalAlloc(0x0002, size)  # GMEM_MOVEABLE
        if not hg:
            return False
        ptr = kernel32.GlobalLock(hg)
        if not ptr:
            kernel32.GlobalFree(hg)
            return False
        ctypes.memmove(ptr, ctypes.byref(df), ctypes.sizeof(df))
        ctypes.memmove(ctypes.c_void_p(ptr + ctypes.sizeof(df)), raw, len(raw))
        kernel32.GlobalUnlock(hg)

        if not user32.OpenClipboard(0):
            kernel32.GlobalFree(hg)
            return False
        try:
            user32.EmptyClipboard()
            if not user32.SetClipboardData(_CF_HDROP, hg):
                kernel32.GlobalFree(hg)
                return False
            effect_fmt = user32.RegisterClipboardFormatW("Preferred DropEffect")
            if effect_fmt:
                drop_effect = effect if effect is not None else (2 if cut else 1)
                eh = kernel32.GlobalAlloc(0x0002, 4)
                if eh:
                    ep = kernel32.GlobalLock(eh)
                    if ep:
                        ctypes.memmove(ep, ctypes.byref(wintypes.DWORD(drop_effect)), 4)
                        kernel32.GlobalUnlock(eh)
                        user32.SetClipboardData(effect_fmt, eh)
            return True
        finally:
            user32.CloseClipboard()
    except Exception:
        return False


def _get_clipboard_files() -> List[Path]:
    if os.name != "nt":
        return []
    try:
        import ctypes
        from ctypes import wintypes

        user32, kernel32 = _win32_clipboard_apis()
        if not user32.IsClipboardFormatAvailable(_CF_HDROP):
            return []
        if not user32.OpenClipboard(0):
            return []
        try:
            hg = user32.GetClipboardData(_CF_HDROP)
            if not hg:
                return []
            ptr = kernel32.GlobalLock(hg)
            if not ptr:
                return []
            try:
                class DROPFILES(ctypes.Structure):
                    _fields_ = [
                        ("pFiles", wintypes.DWORD),
                        ("pt", wintypes.POINT),
                        ("fNC", wintypes.BOOL),
                        ("fWide", wintypes.BOOL),
                    ]

                df = ctypes.cast(ptr, ctypes.POINTER(DROPFILES)).contents
                base = ctypes.cast(ptr, ctypes.c_void_p).value or 0
                total = kernel32.GlobalSize(hg)
                raw = ctypes.string_at(base + df.pFiles, max(0, total - df.pFiles))
            finally:
                kernel32.GlobalUnlock(hg)
            text = raw.decode("utf-16-le", "replace")
            parts = []
            for part in text.split("\x00"):
                if part:
                    parts.append(Path(part))
                else:
                    if parts:
                        break
            return parts
        finally:
            user32.CloseClipboard()
    except Exception:
        return []


def _clipboard_is_cut() -> bool:
    if os.name != "nt":
        return False
    try:
        import ctypes
        from ctypes import wintypes

        user32, kernel32 = _win32_clipboard_apis()
        fmt = user32.RegisterClipboardFormatW("Preferred DropEffect")
        if not fmt or not user32.IsClipboardFormatAvailable(fmt):
            return False
        if not user32.OpenClipboard(0):
            return False
        try:
            hg = user32.GetClipboardData(fmt)
            if not hg:
                return False
            ptr = kernel32.GlobalLock(hg)
            if not ptr:
                return False
            effect = ctypes.cast(ptr, ctypes.POINTER(wintypes.DWORD)).contents.value
            kernel32.GlobalUnlock(hg)
            return effect == 2
        finally:
            user32.CloseClipboard()
    except Exception:
        return False


def _delete_paths(paths: Sequence[Path], recycle: bool = True) -> Tuple[int, int]:
    ok = fail = 0
    for path in paths:
        try:
            if recycle and os.name == "nt":
                import ctypes
                from ctypes import wintypes

                class SHFILEOPSTRUCTW(ctypes.Structure):
                    _fields_ = [
                        ("hwnd", wintypes.HWND),
                        ("wFunc", wintypes.UINT),
                        ("pFrom", wintypes.LPCWSTR),
                        ("pTo", wintypes.LPCWSTR),
                        ("fFlags", ctypes.c_uint16),
                        ("fAnyOperationsAborted", wintypes.BOOL),
                        ("hNameMappings", ctypes.c_void_p),
                        ("lpszProgressTitle", wintypes.LPCWSTR),
                    ]

                op = SHFILEOPSTRUCTW()
                op.hwnd = 0
                op.wFunc = 3  # FO_DELETE
                buf = ctypes.create_unicode_buffer(str(path) + "\x00\x00")
                op.pFrom = ctypes.cast(buf, wintypes.LPCWSTR)
                op.fFlags = 0x10 | 0x40  # FOF_ALLOWUNDO | FOF_NOCONFIRMATION
                shell32 = ctypes.WinDLL("shell32", use_last_error=True)
                shell32.SHFileOperationW.argtypes = [ctypes.POINTER(SHFILEOPSTRUCTW)]
                shell32.SHFileOperationW.restype = ctypes.c_int
                res = shell32.SHFileOperationW(ctypes.byref(op))
                if res == 0 and not op.fAnyOperationsAborted:
                    ok += 1
                else:
                    fail += 1
            else:
                if path.is_dir():
                    shutil.rmtree(path)
                elif path.exists():
                    path.unlink()
                ok += 1
        except Exception:
            fail += 1
    return ok, fail


def _show_properties(path: Path) -> bool:
    if not path.exists():
        return False
    try:
        if os.name == "nt":
            from ctypes import wintypes

            shell32 = ctypes.WinDLL("shell32", use_last_error=True)
            shell32.ShellExecuteW.argtypes = [
                wintypes.HWND, wintypes.LPCWSTR, wintypes.LPCWSTR,
                wintypes.LPCWSTR, wintypes.LPCWSTR, ctypes.c_int,
            ]
            shell32.ShellExecuteW.restype = wintypes.HINSTANCE
            result = shell32.ShellExecuteW(
                None, "properties", str(path), None, None, 5)
            return int(result) > 32
        return True
    except Exception:
        return False


# Shell 拖放返回码（必须是正式 HRESULT，不是 1/2/3 之类的小整数）
DRAGDROP_S_DROP = 0x00040100
DRAGDROP_S_CANCEL = 0x00040101
DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102


class _DropSourceCTypes:
    """最小 IDropSource 实现，供 SHDoDragDrop 使用。"""

    def __init__(self) -> None:
        import ctypes
        from ctypes import wintypes

        self._ref = 1
        HRESULT = ctypes.c_long
        ULONG = ctypes.c_ulong
        DWORD = wintypes.DWORD
        BOOL = wintypes.BOOL
        QI = ctypes.WINFUNCTYPE(HRESULT, ctypes.c_void_p,
                                ctypes.c_void_p, ctypes.POINTER(ctypes.c_void_p))
        ADDREF = ctypes.WINFUNCTYPE(ULONG, ctypes.c_void_p)
        RELEASE = ctypes.WINFUNCTYPE(ULONG, ctypes.c_void_p)
        QCD = ctypes.WINFUNCTYPE(HRESULT, ctypes.c_void_p, BOOL, DWORD)
        GF = ctypes.WINFUNCTYPE(HRESULT, ctypes.c_void_p, DWORD)

        def query_interface(this, riid, ppv):
            if not ppv:
                return -2147467261  # E_POINTER
            ppv[0] = this
            self._ref += 1
            return 0

        def add_ref(this):
            self._ref += 1
            return self._ref

        def release(this):
            self._ref -= 1
            return self._ref

        def query_continue_drag(this, escape, keys):
            if escape:
                return DRAGDROP_S_CANCEL
            if not (keys & 0x0001):  # MK_LBUTTON 松开 = 放下
                return DRAGDROP_S_DROP
            return 0  # S_OK：继续拖

        def give_feedback(this, effect):
            return DRAGDROP_S_USEDEFAULTCURSORS

        self._callbacks = (QI(query_interface), ADDREF(add_ref), RELEASE(release),
                           QCD(query_continue_drag), GF(give_feedback))

        class Vtbl(ctypes.Structure):
            _fields_ = [
                ("QueryInterface", QI), ("AddRef", ADDREF), ("Release", RELEASE),
                ("QueryContinueDrag", QCD), ("GiveFeedback", GF),
            ]

        self._vtbl = Vtbl(*self._callbacks)

        class Com(ctypes.Structure):
            _fields_ = [("lpVtbl", ctypes.POINTER(Vtbl))]

        self._com = Com(ctypes.pointer(self._vtbl))
        self.ptr = ctypes.cast(ctypes.pointer(self._com), ctypes.c_void_p)


def _release_com_object(ptr: ctypes.c_void_p) -> None:
    """释放只实现了 IUnknown 前三个方法的 COM 对象。"""
    if not ptr:
        return
    try:
        import ctypes

        vtable = ctypes.cast(ptr, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))).contents
        release_proto = ctypes.WINFUNCTYPE(ctypes.c_ulong, ctypes.c_void_p)
        release = release_proto(vtable[2])
        release(ptr)
    except Exception:
        pass


def _shell_drag_data(paths: Sequence[Path]):
    """用 Shell PIDL 建 IDataObject，拖放影像与资源管理器一致。"""
    import ctypes
    from ctypes import wintypes

    class GUID(ctypes.Structure):
        _fields_ = [
            ("Data1", wintypes.DWORD),
            ("Data2", wintypes.WORD),
            ("Data3", wintypes.WORD),
            ("Data4", ctypes.c_ubyte * 8),
        ]

    iid_idataobject = GUID(0x0000010E, 0, 0,
                           (0xC0, 0, 0, 0, 0, 0, 0, 0x46))
    shell32 = ctypes.WinDLL("shell32", use_last_error=True)
    shell32.ILCreateFromPathW.argtypes = [wintypes.LPCWSTR]
    shell32.ILCreateFromPathW.restype = ctypes.c_void_p
    shell32.ILFree.argtypes = [ctypes.c_void_p]
    shell32.ILFree.restype = None
    shell32.SHCreateDataObject.argtypes = [
        ctypes.c_void_p, wintypes.UINT, ctypes.POINTER(ctypes.c_void_p),
        ctypes.c_void_p, ctypes.POINTER(GUID), ctypes.POINTER(ctypes.c_void_p),
    ]
    shell32.SHCreateDataObject.restype = ctypes.c_long

    pidls = []
    for path in paths:
        pidl = shell32.ILCreateFromPathW(str(Path(path).resolve()))
        if pidl:
            pidls.append(pidl)
    if not pidls:
        return None, shell32, pidls
    array = (ctypes.c_void_p * len(pidls))(*pidls)
    data = ctypes.c_void_p()
    hr = shell32.SHCreateDataObject(
        None, len(pidls), array, None,
        ctypes.byref(iid_idataobject), ctypes.byref(data),
    )
    # PIDL 必须活到 SHDoDragDrop 结束，不能在这里 ILFree（否则数据对象是悬空的）
    if hr != 0 or not data:
        for pidl in pidls:
            shell32.ILFree(pidl)
        return None, shell32
    _PIDL_HOLD[int(data.value)] = (shell32, pidls)
    return data, shell32


#: 数据对象 -> 其持有的 PIDL，拖放结束后再释放（保持 _shell_drag_data 原签名）
_PIDL_HOLD: dict = {}


def _release_shell_drag_data(data) -> None:
    if not data:
        return
    try:
        key = int(data.value)
    except (AttributeError, ValueError, TypeError):
        key = 0
    entry = _PIDL_HOLD.pop(key, None)
    _release_com_object(data)
    if entry:
        shell32, pidls = entry
        for pidl in pidls:
            try:
                shell32.ILFree(pidl)
            except Exception:  # noqa: BLE001
                pass


def _top_level_hwnd(root: tk.Misc) -> int:
    """取 Tk 窗口的顶层 HWND（winfo_id 是子窗口，Shell 拖放需要顶层窗口）。"""
    try:
        import ctypes
        from ctypes import wintypes

        user32 = ctypes.WinDLL("user32", use_last_error=True)
        user32.GetParent.argtypes = [wintypes.HWND]
        user32.GetParent.restype = wintypes.HWND
        child = int(root.winfo_id())
        parent = int(user32.GetParent(child) or 0)
        return parent or child
    except Exception:
        try:
            return int(root.winfo_id())
        except Exception:
            return 0


def _drag_out_files(hwnd: int, paths: Sequence[Path]) -> bool:
    global _LAST_DRAG_HRESULT
    _LAST_DRAG_HRESULT = None
    if os.name != "nt" or not paths:
        return False
    # 始终写一份剪贴板，拖动失败时用户仍能 Ctrl+V 粘贴
    _set_clipboard_files(paths, effect=7)
    try:
        import ctypes
        from ctypes import wintypes

        ole32 = ctypes.WinDLL("ole32", use_last_error=True)
        ole32.OleInitialize.argtypes = [ctypes.c_void_p]
        ole32.OleInitialize.restype = ctypes.c_long
        ole32.OleUninitialize.argtypes = []
        ole32.OleUninitialize.restype = None

        com_init = ole32.OleInitialize(None)
        data, shell32 = _shell_drag_data(paths)
        if not data:
            # 兜底：仍用剪贴板 IDataObject，至少保证基本拖放可用
            if not _set_clipboard_files(paths, effect=7):
                if com_init >= 0:
                    ole32.OleUninitialize()
                return False
            ole32.OleGetClipboard.argtypes = [ctypes.POINTER(ctypes.c_void_p)]
            ole32.OleGetClipboard.restype = ctypes.c_long
            data = ctypes.c_void_p()
            if ole32.OleGetClipboard(ctypes.byref(data)) != 0:
                if com_init >= 0:
                    ole32.OleUninitialize()
                return False
        try:
            shell32.SHDoDragDrop.argtypes = [
                wintypes.HWND, ctypes.c_void_p, ctypes.c_void_p,
                wintypes.DWORD, ctypes.POINTER(wintypes.DWORD),
            ]
            shell32.SHDoDragDrop.restype = ctypes.c_long
            source = _DropSourceCTypes()
            effect = wintypes.DWORD(7)  # COPY | MOVE | LINK
            hr = shell32.SHDoDragDrop(ctypes.c_void_p(hwnd), data, source.ptr, 7,
                                      ctypes.byref(effect))
            _LAST_DRAG_HRESULT = int(hr) & 0xffffffff
            return hr >= 0
        finally:
            _release_shell_drag_data(data)
            if com_init >= 0:
                ole32.OleUninitialize()
    except Exception:
        return False


# ---------------------------------------------------------------- 队列拖出：Windows 规则
#: 用系统自带 PowerShell 列出已打开的资源管理器窗口（HWND -> 当前目录）
_PS_LIST_EXPLORER_WINDOWS = r"""
$ErrorActionPreference = 'SilentlyContinue'
$shell = New-Object -ComObject Shell.Application
foreach ($w in $shell.Windows()) {
    $p = $w.Document.Folder.Self.Path
    if ($p) { Write-Output ("$($w.HWND)|$p") }
}
"""


def _drive_of(path) -> str:
    """取盘符 / UNC 根，作为同盘判定的依据。"""
    p = Path(path)
    try:
        p = p.resolve()
    except OSError:
        pass
    return (p.drive or str(p.anchor) or "").upper()


def transfer_paths(paths: Sequence[Path], target_dir: Path,
                   move: Optional[bool] = None) -> Tuple[list, list]:
    """把文件/文件夹搬到目标目录：同盘移动、跨盘复制（Windows 资源管理器规则）。

    move=None 时按每个源与目标的盘符自动判定；显式给 True/False 可强制。
    批量搬运分散到有上限的线程池，I/O 与多核并用；单项失败不影响其它项。
    返回 ([(源, 目标, 动作)], [错误])。
    """
    from concurrent.futures import ThreadPoolExecutor
    dest = Path(target_dir)
    dest.mkdir(parents=True, exist_ok=True)
    jobs = []
    for raw in paths:
        src = Path(raw)
        if not src.exists():
            continue
        target = dest / src.name
        stem, suffix = os.path.splitext(src.name)
        n = 1
        while target.exists():
            target = dest / f"{stem} ({n}){suffix}"
            n += 1
        same = _drive_of(src) == _drive_of(dest)
        jobs.append((src, target, same if move is None else bool(move)))
    if not jobs:
        return [], []

    def one(job):
        src, dst, do_move = job
        if do_move:
            shutil.move(str(src), str(dst))
        elif src.is_dir():
            shutil.copytree(src, dst)
        else:
            shutil.copy2(src, dst)
        return src, dst, "移动" if do_move else "复制"

    results, errors = [], []
    workers = min(4, max(1, (os.cpu_count() or 2) // 2), len(jobs))
    with ThreadPoolExecutor(max_workers=workers,
                            thread_name_prefix="queue-transfer") as pool:
        futures = [pool.submit(one, job) for job in jobs]
        for future in futures:
            try:
                results.append(future.result())
            except Exception as exc:  # noqa: BLE001
                errors.append(str(exc))
    return results, errors


def _drop_hit(x: int, y: int) -> Tuple[int, str]:
    """返回鼠标落点的顶层窗口句柄与窗口类名（轻量，可在拖动中反复调用）。"""
    if os.name != "nt":
        return 0, ""
    try:
        from ctypes import wintypes

        class POINT(ctypes.Structure):
            _fields_ = [("x", wintypes.LONG), ("y", wintypes.LONG)]

        user32 = ctypes.WinDLL("user32", use_last_error=True)
        user32.WindowFromPoint.argtypes = [POINT]
        user32.WindowFromPoint.restype = wintypes.HWND
        user32.GetAncestor.argtypes = [wintypes.HWND, wintypes.UINT]
        user32.GetAncestor.restype = wintypes.HWND
        user32.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR,
                                         ctypes.c_int]
        hwnd = int(user32.WindowFromPoint(POINT(int(x), int(y))) or 0)
        if not hwnd:
            return 0, ""
        top = int(user32.GetAncestor(hwnd, 2) or hwnd)  # GA_ROOT
        buf = ctypes.create_unicode_buffer(256)
        user32.GetClassNameW(top, buf, 256)
        return top, buf.value
    except Exception:  # noqa: BLE001
        return 0, ""


def _desktop_dir() -> Path:
    """系统桌面目录（考虑 OneDrive 重定向）。"""
    try:
        from ctypes import wintypes
        shell32 = ctypes.WinDLL("shell32", use_last_error=True)
        shell32.SHGetFolderPathW.argtypes = [
            wintypes.HWND, ctypes.c_int, wintypes.HANDLE,
            wintypes.DWORD, wintypes.LPWSTR,
        ]
        shell32.SHGetFolderPathW.restype = ctypes.c_long
        buf = ctypes.create_unicode_buffer(1024)
        if shell32.SHGetFolderPathW(None, 0x0010, None, 0, buf) == 0 and buf.value:
            return Path(buf.value)
    except Exception:  # noqa: BLE001
        pass
    return Path.home() / "Desktop"


def _explorer_dir_for_hwnd(hwnd: int) -> Optional[Path]:
    """查该资源管理器窗口当前显示的目录（Windows 自带 Shell COM）。"""
    try:
        proc = subprocess.run(
            ["powershell", "-NoProfile", "-NonInteractive", "-Command",
             _PS_LIST_EXPLORER_WINDOWS],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
            timeout=10, creationflags=0x08000000,  # CREATE_NO_WINDOW
        )
        for line in (proc.stdout or "").splitlines():
            if "|" not in line:
                continue
            handle, path = line.split("|", 1)
            if handle.strip() == str(hwnd) and path.strip():
                return Path(path.strip())
    except Exception:  # noqa: BLE001
        pass
    return None


def _drop_target_dir_at(x: int, y: int) -> Optional[Path]:
    """落点目录：桌面 / 已打开的资源管理器窗口；识别不到返回 None。"""
    top, cls = _drop_hit(x, y)
    if cls in ("Progman", "WorkerW"):
        return _desktop_dir()
    if cls in ("CabinetWClass", "ExploreWClass"):
        return _explorer_dir_for_hwnd(top)
    return None


class CanvasTreeView(tk.Canvas):
    """轻量 Canvas 版队列：水印画在最底层，行文字画在上面。"""

    def __init__(self, master: tk.Misc, row_h: int | None = None,
                 header_h: int | None = None, font=None, **kwargs) -> None:
        super().__init__(master, highlightthickness=0, bd=0, bg="#ffffff", **kwargs)
        self.configure(takefocus=1)
        self._columns: List[str] = []
        self._heads: dict = {}
        self._widths: dict = {}
        self._anchors: dict = {}
        self._items: List[str] = []
        self._data: dict = {}
        self._selection: set = set()
        self._last_index: int | None = None
        self._yscroll = None
        self._offset = 0
        self._row_h = int(row_h or 22)
        self._header_h = int(header_h or 26)
        self._font = font or FONT_UI
        self._tag_colors: dict = {}
        self._watermark_text = "" if _GM_ACTIVE else WATERMARK
        _WATERMARK_VIEWS.append(self)
        spec = self._font if isinstance(self._font, (tuple, list)) else (str(self._font),)
        self._measure_font = tkfont.Font(
            root=self, family=spec[0],
            size=spec[1] if len(spec) > 1 else 10,
            weight=spec[2] if len(spec) > 2 else "normal")
        self._visible_cells: list = []
        self._tip = None
        self._tip_job = None
        self._tip_cell = None
        self._tip_pos = (0, 0)
        self.bind("<Configure>", lambda _e: self._draw())
        self.bind("<MouseWheel>", self._on_wheel)
        self.bind("<Motion>", self._on_cell_motion)
        self.bind("<Leave>", lambda _e: self._hide_tip())

    def set_watermark(self, text: str) -> None:
        self._watermark_text = text
        self._draw()

    # ---- 表格式列裁切 + 悬停全名 ----
    def _clip_text(self, text: str, width: int) -> str:
        """按列宽截断，超出部分不显示（末尾省略号），像资源管理器列表一样。"""
        avail = max(0, int(width) - 12)
        if avail <= 0 or not text:
            return ""
        font = self._measure_font
        if font.measure(text) <= avail:
            return text
        ell = "…"
        lo, hi = 0, len(text)
        while lo < hi:
            mid = (lo + hi + 1) // 2
            if font.measure(text[:mid] + ell) <= avail:
                lo = mid
            else:
                hi = mid - 1
        return text[:lo] + ell

    def _cell_at(self, x: int, y: int):
        for cell in self._visible_cells:
            if cell["x0"] <= x < cell["x1"] and cell["y0"] <= y < cell["y1"]:
                return cell
        return None

    def _cancel_tip_job(self) -> None:
        job = getattr(self, "_tip_job", None)
        if job:
            try:
                self.after_cancel(job)
            except tk.TclError:
                pass
            self._tip_job = None

    def _hide_tip(self) -> None:
        self._cancel_tip_job()
        tip = getattr(self, "_tip", None)
        if tip is not None:
            try:
                tip.destroy()
            except tk.TclError:
                pass
            self._tip = None
        self._tip_cell = None

    def _show_tip(self) -> None:
        self._tip_job = None
        cell = getattr(self, "_tip_cell", None)
        if not cell or not self.winfo_exists():
            return
        if self._tip is not None:
            try:
                self._tip.destroy()
            except tk.TclError:
                pass
        tip = tk.Toplevel(self)
        tip.overrideredirect(True)
        try:
            tip.attributes("-topmost", True)
        except tk.TclError:
            pass
        tk.Label(tip, text=cell["full"], font=FONT_UI, bg="#ffffe0",
                 fg="#222222", relief="solid", bd=1, padx=6, pady=3,
                 justify="left", wraplength=520).pack()
        x, y = getattr(self, "_tip_pos", (0, 0))
        sw, sh = self.winfo_screenwidth(), self.winfo_screenheight()
        tip.geometry(f"+{max(0, min(x + 14, sw - 540))}"
                     f"+{max(0, min(y + 18, sh - 90))}")
        self._tip = tip

    def _on_cell_motion(self, event) -> None:  # noqa: ANN001
        # 按住左键是拖动，不弹提示（避免与拖影/拖放冲突）
        if event.state & 0x0100:
            self._hide_tip()
            return
        cell = self._cell_at(event.x, event.y)
        if cell is None or not cell["clipped"]:
            self._hide_tip()
            return
        if cell is self._tip_cell and self._tip is not None:
            return
        self._tip_cell = cell
        self._tip_pos = (event.x_root, event.y_root)
        self._cancel_tip_job()
        self._tip_job = self.after(350, self._show_tip)

    # ---- Treeview-compatible API ----
    def heading(self, column: str, text: str = "") -> None:
        self._heads[column] = text

    def column(self, column: str, width: int = 100, anchor: str = "w") -> None:
        if column not in self._columns:
            self._columns.append(column)
        self._widths[column] = width
        self._anchors[column] = anchor

    def configure(self, **kwargs) -> None:
        if "yscrollcommand" in kwargs:
            self._yscroll = kwargs["yscrollcommand"]
        for key, value in kwargs.items():
            if key != "yscrollcommand":
                try:
                    super().configure(**{key: value})
                except tk.TclError:
                    pass

    def tag_configure(self, tag: str, **kwargs) -> None:
        if "foreground" in kwargs:
            self._tag_colors[tag] = kwargs["foreground"]

    def insert(self, parent: str, index: str, iid: str,
               values=(), tags=()) -> None:
        self._items.append(iid)
        self._data[iid] = {"values": tuple(values), "tags": tuple(tags)}
        self._draw()

    def delete(self, iid: str) -> None:
        if iid not in self._data:
            return
        self._items = [x for x in self._items if x != iid]
        self._data.pop(iid, None)
        self._selection.discard(iid)
        if self._last_index is not None and self._last_index >= len(self._items):
            self._last_index = max(0, len(self._items) - 1)
        self._draw()

    def exists(self, iid: str) -> bool:
        return iid in self._data

    def get_children(self):
        return tuple(self._items)

    def item(self, iid: str, option: str = "", **kwargs):
        if iid not in self._data:
            return "" if option else None
        if kwargs:
            for key in ("values", "tags"):
                if key in kwargs:
                    self._data[iid][key] = tuple(kwargs[key])
            self._draw()
            return None
        return self._data[iid].get(option)

    def selection_set(self, iid: str) -> None:
        self._selection = {iid} if iid in self._data else set()
        self._draw()

    def selection_get(self):
        return tuple(i for i in self._items if i in self._selection)

    def selection_add(self, iid: str) -> None:
        if iid in self._data:
            self._selection.add(iid)
            self._draw()

    def selection_remove(self, iid: str) -> None:
        self._selection.discard(iid)
        self._draw()

    def selection_toggle(self, iid: str) -> None:
        if iid in self._selection:
            self.selection_remove(iid)
        else:
            self.selection_add(iid)

    def select_all(self) -> None:
        self._selection = set(self._items)
        self._draw()

    def index_of(self, iid: str) -> int:
        try:
            return self._items.index(iid)
        except ValueError:
            return -1

    def row_at(self, index: int) -> str:
        return self._items[index] if 0 <= index < len(self._items) else ""

    def select_range(self, anchor: str, target: str) -> None:
        a, b = self.index_of(anchor), self.index_of(target)
        if a < 0 or b < 0:
            return
        for iid in self._items[min(a, b):max(a, b) + 1]:
            self._selection.add(iid)
        self._draw()

    def identify_row(self, y: int) -> str:
        if y < self._header_h:
            return ""
        idx = int((y - self._header_h) / self._row_h) + self._offset
        return self._items[idx] if 0 <= idx < len(self._items) else ""

    def yview(self, *args) -> None:
        if not args:
            return
        if args[0] == "moveto":
            frac = max(0.0, min(1.0, float(args[1])))
            self._offset = int(frac * max(0, len(self._items) - 1))
        elif args[0] == "scroll" and len(args) >= 2:
            self._offset = max(0, self._offset + int(args[1]))
        self._draw()

    def _on_wheel(self, event) -> None:  # noqa: ANN001
        self.yview("scroll", -1 if event.delta > 0 else 1)
        if self._yscroll:
            total = max(1, len(self._items))
            top = self._offset / total
            bottom = min(1.0, (self._offset + self._visible_count()) / total)
            self._yscroll(top, bottom)

    def _visible_count(self) -> int:
        return max(1, int((self.winfo_height() - self._header_h) / self._row_h))

    def _draw(self) -> None:
        self._hide_tip()
        tk.Canvas.delete(self, "all")
        self._visible_cells = []
        w, h = self.winfo_width(), self.winfo_height()
        if w <= 2 or h <= 2:
            return
        # 最底层：淡灰背景水印
        self.create_text(w / 2, h / 2, text=self._watermark_text,
                         font=("Microsoft YaHei UI", 16, "bold"),
                         fill="#d8d8d8", anchor="center", tags=("watermark",))
        self.tag_lower("watermark")

        x = 0
        for col in self._columns:
            width = self._widths.get(col, 100)
            self.create_text(x + 6, 5, text=self._heads.get(col, col),
                             anchor="nw",
                             font=(self._font[0], self._font[1], "bold"),
                             fill="#333333")
            x += width

        start = max(0, min(self._offset, max(0, len(self._items) - 1)))
        end = min(len(self._items), start + self._visible_count() + 1)
        for row, iid in enumerate(self._items[start:end]):
            y = self._header_h + row * self._row_h
            info = self._data[iid]
            color = "#222222"
            for tag in info["tags"]:
                if tag in self._tag_colors:
                    color = self._tag_colors[tag]
                    break
            if iid in self._selection:
                self.create_rectangle(0, y, w, y + self._row_h,
                                      outline="#2f6fd0", fill="")
            x = 0
            for index, col in enumerate(self._columns):
                width = self._widths.get(col, 100)
                values = info["values"]
                full = str(values[index]) if index < len(values) else ""
                shown = self._clip_text(full, width)
                self.create_text(x + 6, y + 3, text=shown, anchor="nw",
                                 font=self._font, fill=color)
                self._visible_cells.append({
                    "x0": x, "x1": x + width,
                    "y0": y, "y1": y + self._row_h,
                    "full": full, "clipped": shown != full,
                })
                x += width
        if self._yscroll:
            total = max(1, len(self._items))
            top = self._offset / total
            bottom = min(1.0, (self._offset + self._visible_count()) / total)
            self._yscroll(top, bottom)


class CanvasLogView(ttk.Frame):
    """轻量 Canvas 版日志：水印在最底层，日志文字在上层。"""

    def __init__(self, master: tk.Misc, height: int = 10,
                 line_h: int | None = None, font=None, **kwargs) -> None:
        super().__init__(master)
        self._line_h = int(line_h or 16)
        self._font = font or ("Consolas", 9)
        self._canvas = tk.Canvas(self, highlightthickness=0, bd=0, bg="#ffffff",
                                 height=height * self._line_h)
        self._scroll = ttk.Scrollbar(self, orient="vertical",
                                     command=self.yview)
        self._canvas.pack(side="left", fill="both", expand=True)
        self._scroll.pack(side="right", fill="y")
        self._canvas.configure(yscrollcommand=self._scroll.set)
        self._lines: List[str] = []
        self._tags: List[str] = []
        self._tag_colors: dict = {}
        self._state = "normal"
        self._offset = 0
        self._watermark_text = "" if _GM_ACTIVE else WATERMARK
        _WATERMARK_VIEWS.append(self)
        self._canvas.bind("<Configure>", lambda _e: self._draw())
        self._canvas.bind("<MouseWheel>", self._on_wheel)

    def set_watermark(self, text: str) -> None:
        self._watermark_text = text
        self._draw()

    def tag_configure(self, tag: str, **kwargs) -> None:
        if "foreground" in kwargs:
            self._tag_colors[tag] = kwargs["foreground"]

    def configure(self, **kwargs) -> None:
        if "state" in kwargs:
            self._state = str(kwargs["state"])
        for key, value in kwargs.items():
            if key != "state":
                try:
                    super().configure(**{key: value})
                except tk.TclError:
                    pass

    def cget(self, key: str):
        if key == "state":
            return self._state
        return super().cget(key)

    def insert(self, index: str, text: str, tag: str | None = None) -> None:
        if self._state == "disabled":
            return
        lines = str(text).splitlines()
        if not lines and text:
            lines = [str(text)]
        if index.startswith("1."):
            pos = max(0, int(index.split(".")[0]) - 1)
            self._lines[pos:pos] = lines
            self._tags[pos:pos] = [tag or ""] * len(lines)
        else:
            self._lines.extend(lines)
            self._tags.extend([tag or ""] * len(lines))
        self._draw()

    def delete(self, start: str, end: str) -> None:
        if start == "1.0" and end == "end":
            self._lines.clear()
            self._tags.clear()
            self._offset = 0
            self._draw()

    def get(self, start: str, end: str) -> str:
        s_line, _s_col = self._parse_index(start)
        e_line, e_col = self._parse_index(end)
        if not self._lines:
            return ""
        e_line = min(e_line, len(self._lines) - 1)
        parts = list(self._lines[s_line:e_line + 1])
        if not parts:
            return ""
        if e_col >= 0 and e_line < len(self._lines):
            parts[-1] = parts[-1][:e_col]
        return "\n".join(parts)

    def _parse_index(self, index: str):
        if index == "end":
            return len(self._lines), -1
        if index == "end-1c":
            return len(self._lines) - 1, -1
        try:
            line_s, col_s = index.split(".")
            return max(0, int(line_s) - 1), int(col_s)
        except (ValueError, AttributeError):
            return 0, 0

    def see(self, index: str) -> None:
        self._offset = max(0, len(self._lines) - self._visible_count() + 1)
        self._draw()

    def yview(self, *args) -> None:
        if not args:
            return
        if args[0] == "moveto":
            frac = max(0.0, min(1.0, float(args[1])))
            self._offset = int(frac * max(0, len(self._lines)))
        elif args[0] == "scroll" and len(args) >= 2:
            self._offset = max(0, self._offset + int(args[1]))
        self._draw()

    def _on_wheel(self, event) -> None:  # noqa: ANN001
        self.yview("scroll", -1 if event.delta > 0 else 1)

    def _visible_count(self) -> int:
        return max(1, int(self._canvas.winfo_height() / self._line_h))

    def _draw(self) -> None:
        c = self._canvas
        c.delete("all")
        w, h = c.winfo_width(), c.winfo_height()
        if w <= 2 or h <= 2:
            return
        c.create_text(w / 2, h / 2, text=self._watermark_text,
                      font=("Microsoft YaHei UI", 12, "bold"),
                      fill="#d8d8d8", anchor="center", tags=("watermark",))
        c.tag_lower("watermark")
        start = max(0, min(self._offset, max(0, len(self._lines) - 1)))
        end = min(len(self._lines), start + self._visible_count() + 1)
        for row, line in enumerate(self._lines[start:end]):
            c.create_text(6, row * self._line_h + 2, text=line, anchor="nw",
                          font=self._font, fill="#222222")
        total = max(1, len(self._lines))
        top = self._offset / total
        bottom = min(1.0, (self._offset + self._visible_count()) / total)
        self._scroll.set(top, bottom)


# ---------------------------------------------------------------- 手机缓存目录

#: 国内 / 国际 B 站缓存目录。rel 用于盘符形态；packages 用于 MTP 形态找包名。
PHONE_BIL_VARIANTS = {
    "国内 bilibili": {
        "rel": Path("Android/data/tv.danmaku.bili/download"),
        "packages": ("tv.danmaku.bili",),
    },
    "国际 bilibili": {
        "rel": Path("Android/data/com.bilbil.app.in/download"),
        "packages": ("com.bilbil.app.in", "com.bilibili.app.in"),
    },
}
DEFAULT_PHONE_BIL_VARIANT = "国内 bilibili"

#: 手机被电脑识别时常套一层存储名（xx手机/内部存储/Android/data/...）
PHONE_STORAGE_LAYERS = (
    "", "内部存储", "内部存储空间", "手机存储", "Internal storage",
    "Internal shared storage", "Phone storage", "sdcard",
)

#: 先确认设备管理器里确实有手机 / U 盘，再去找缓存目录（系统自带 PowerShell）
_PS_LIST_PHONE_DEVICES = r"""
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
"""

#: MTP 形态：递归找选定包名下的 download，支持设备/内部存储/Android/data/... 多层
_PS_FIND_PHONE_BIL_CACHE = r"""
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'SilentlyContinue'
$packages = @(__PACKAGES__)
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
"""

#: 最近一次 MTP 缓存目录的显示名（Shell 命名空间不是本地路径）
LAST_PHONE_CACHE_DISPLAY = ""


def _ps_run(script: str, timeout: int) -> str:
    if os.name != "nt":
        return ""
    try:
        proc = subprocess.run(
            ["powershell", "-NoProfile", "-NonInteractive", "-Command", script],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
            timeout=timeout, creationflags=0x08000000,  # CREATE_NO_WINDOW
        )
        return proc.stdout or ""
    except (OSError, subprocess.SubprocessError):
        return ""


def phone_devices_present() -> List[str]:
    """设备管理器预检：返回检测到的手机 / 便携设备 / 可移动盘描述。"""
    lines = [x.strip() for x in _ps_run(_PS_LIST_PHONE_DEVICES, 15).splitlines()]
    skip = ("control device", "enumerator", "converted portable", "枚举", "控制设备")
    return [x for x in lines
            if x.startswith(("DEVICE|", "REMOVABLE|"))
            and not any(word in x.lower() for word in skip)]


def bil_cache_candidates(variant: str = DEFAULT_PHONE_BIL_VARIANT):
    """盘符形态下所有候选路径：每个盘符 × 每种存储层（含"设备/内部存储"多套一层）。"""
    info = PHONE_BIL_VARIANTS.get(variant, PHONE_BIL_VARIANTS[DEFAULT_PHONE_BIL_VARIANT])
    rel = info["rel"]
    for letter in "ABCDEFGHIJKLMNOPQRSTUVWXYZ":
        drive = Path(f"{letter}:\\")
        for layer in PHONE_STORAGE_LAYERS:
            yield drive / (Path(layer) / rel if layer else rel)


def find_phone_bil_cache_path(variant: str = DEFAULT_PHONE_BIL_VARIANT) -> Path | None:
    """盘符形态（U 盘 / 手机存储挂载）下按版本找 B 站缓存目录。"""
    for candidate in bil_cache_candidates(variant):
        try:
            if candidate.is_dir():
                return candidate
        except OSError:
            continue
    return None


def open_phone_bil_cache_shell(variant: str = DEFAULT_PHONE_BIL_VARIANT) -> bool:
    """MTP 形态：按版本递归找缓存目录并打开资源管理器窗口。"""
    global LAST_PHONE_CACHE_DISPLAY
    LAST_PHONE_CACHE_DISPLAY = ""
    info = PHONE_BIL_VARIANTS.get(variant, PHONE_BIL_VARIANTS[DEFAULT_PHONE_BIL_VARIANT])
    packages = ",".join("'" + p + "'" for p in info["packages"])
    script = _PS_FIND_PHONE_BIL_CACHE.replace("__PACKAGES__", packages)
    out = _ps_run(script, 45)
    for line in out.splitlines():
        if line.strip().startswith("FOUND|"):
            LAST_PHONE_CACHE_DISPLAY = line.strip().split("|", 1)[1]
            return True
    return False


class App:
    def __init__(self, root: tk.Tk, dnd_ready: bool, settings: Optional[SettingsStore] = None):
        self.root = root
        self.dnd_ready = dnd_ready

        self.settings = settings if settings is not None else SettingsStore()
        self.logger = RunLogger(self.settings.dir, self.settings.log_mode)
        self.engine = build_engine(self.settings)
        self._ensure_restoreab_rule()
        self._refresh_gm_mode()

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
        self.filedrop = WindowsFileDrop(
            self._on_files_dropped, self._on_empty_drop,
            on_activate=self._on_activate_request,
        )
        self.dnd_ok = self.filedrop.install(self.root)
        self._bind_dnd()

        self.worker = threading.Thread(target=self._worker_loop, name="unzip-worker", daemon=True)
        self.worker.start()
        self.root.after(80, self._pump_ui)
        self.root.after(800, self._periodic_plugin_refresh)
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


    # ---------------- 私有 GM 模式：只影响水印 ----------------
    def _gm_flag_present(self) -> bool:
        """GM 唯一解锁条件：配置目录下有独立标记文件 gm.mode。

        与插件完全解耦——装没装 apate、插件里有什么字段都不影响判定。
        """
        try:
            return (Path(self.settings.dir) / GM_FLAG_FILE).is_file()
        except OSError:
            return False

    def _refresh_gm_mode(self) -> None:
        gm = self._gm_flag_present()
        self.settings.data["gm_mode"] = gm
        self.settings.save()
        apply_gm_watermark(gm)

    # ---------------- 右侧插件面板 ----------------
    def _build_plugin_side_panel(self, root: tk.Tk) -> None:
        self._plugin_side_visible = False
        self._plugin_side_collapsed = False
        self._plugin_base_width = 0      # 未开插件时的主界面宽度
        self._plugin_base_geometry = ""  # 未开插件时的完整窗口几何
        self._plugin_expanded = False    # 是否已因开启插件自动加宽窗口
        self._plugin_auto_panel = 0      # 开启时按屏幕占比算出的面板宽度
        self.plugin_pages: dict = {}
        self._plugin_processing: set = set()
        self.current_plugin_page = "默认"
        # ttk 的 Button/Checkbutton 不接受 -font，字号统一由具名样式控制
        style = ttk.Style(root)
        style.configure("Plugin.TButton", font=FONT_PLUGIN, padding=(5, 3))
        style.configure("Plugin.TCheckbutton", font=FONT_PLUGIN)
        self.plugin_side = ttk.Frame(root, width=420, padding=(10, 8))
        self.plugin_side_content = ttk.Frame(self.plugin_side)
        self.plugin_side_collapsed = ttk.Frame(self.plugin_side)

        head = ttk.Frame(self.plugin_side_content)
        head.pack(fill="x")
        self.plugin_title_label = ttk.Label(head, text="插件面板", font=FONT_PLUGIN_TITLE)
        self.plugin_title_label.pack(side="left")
        self.btn_plugin_width = ttk.Button(
            head, text="宽度 自动", width=11, style="Plugin.TButton",
            command=self._cycle_plugin_side_width)
        self.btn_plugin_width.pack(side="right", padx=(4, 0))
        ttk.Button(head, text="◀ 收起", width=8, style="Plugin.TButton",
                   command=self._toggle_plugin_side_collapse).pack(side="right")

        ttk.Label(self.plugin_side_content, text="使用插件：",
                  font=FONT_PLUGIN).pack(anchor="w", pady=(10, 2))
        self.cmb_plugin_select = ttk.Combobox(
            self.plugin_side_content, values=("默认",), state="readonly",
            font=FONT_PLUGIN)
        self.cmb_plugin_select.current(0)
        self.cmb_plugin_select.pack(fill="x")
        self.cmb_plugin_select.bind("<<ComboboxSelected>>", self._on_plugin_page_changed)

        self.plugin_pages_container = ttk.Frame(self.plugin_side_content)
        self.plugin_pages_container.pack(fill="both", expand=True, pady=(8, 0))

        ttk.Button(self.plugin_side_collapsed, text="插件 ▶", style="Plugin.TButton",
                   command=self._toggle_plugin_side_collapse).pack(fill="y", expand=True)

        self._build_default_plugin_page()
        self.plugin_side_content.pack(fill="both", expand=True)
        self.plugin_side.pack_propagate(False)
        root.bind("<Configure>", self._on_root_configure_for_plugin, add="+")
        self._sync_plugin_side_panel()
        self._apply_plugin_side_width()

    def _root_geometry_size(self) -> Tuple[int, int]:
        """取当前窗口宽高。窗口未映射时 geometry() 会返回 1x1，必须跳过。"""
        candidates = (str(self.root.geometry()),
                      str(self.settings.data.get("window_geometry") or ""),
                      self._default_geometry())
        for text in candidates:
            try:
                match = re.match(r"(\d+)x(\d+)", text)
                if match and int(match.group(1)) > 200 and int(match.group(2)) > 100:
                    return int(match.group(1)), int(match.group(2))
            except (tk.TclError, ValueError):
                continue
        try:
            w, h = int(self.root.winfo_width()), int(self.root.winfo_height())
            if w > 200 and h > 100:
                return w, h
        except (tk.TclError, ValueError):
            pass
        return 900, 700

    @staticmethod
    def _geometry_position(geo: str) -> str:
        match = re.match(r"\d+x\d+([+-]\d+[+-]\d+)", str(geo))
        return match.group(1) if match else ""

    def _plugin_side_width(self) -> int:
        """面板宽度：自动档 = 未开插件时的主界面宽度（窗口整体加宽一份），
        也可用「宽度」按钮锁档。
        """
        base = int(getattr(self, "_plugin_base_width", 0) or 0)
        if base <= 0:
            base, _ = self._root_geometry_size()
        auto = max(PLUGIN_WIDTH_MIN, min(PLUGIN_WIDTH_MAX, base))
        # 屏幕放不下"再加一份"时，面板就用实际能分到的新增宽度
        auto = int(getattr(self, "_plugin_auto_panel", 0) or auto)
        try:
            chosen = int(self.settings.data.get("plugin_panel_width", 0) or 0)
        except (TypeError, ValueError):
            chosen = 0
        if chosen not in PLUGIN_WIDTH_CHOICES:
            chosen = 0
        return chosen or auto

    def _apply_plugin_side_width(self) -> None:
        if not getattr(self, "plugin_side", None) or not self.plugin_side.winfo_exists():
            return
        width = 36 if self._plugin_side_collapsed else self._plugin_side_width()
        self.plugin_side.configure(width=width)
        btn = getattr(self, "btn_plugin_width", None)
        if btn is not None:
            try:
                chosen = int(self.settings.data.get("plugin_panel_width", 0) or 0)
            except (TypeError, ValueError):
                chosen = 0
            btn.configure(text="宽度 自动" if chosen == 0 else f"宽度 {chosen}")

    def _cycle_plugin_side_width(self) -> None:
        try:
            current = int(self.settings.data.get("plugin_panel_width", 0) or 0)
        except (TypeError, ValueError):
            current = 0
        if current not in PLUGIN_WIDTH_CHOICES:
            current = 0
        nxt = PLUGIN_WIDTH_CHOICES[(PLUGIN_WIDTH_CHOICES.index(current) + 1)
                                   % len(PLUGIN_WIDTH_CHOICES)]
        self.settings.data["plugin_panel_width"] = nxt
        self.settings.save()
        self._apply_plugin_side_width()
        self.log(f"插件面板宽度：{'随窗口自动' if nxt == 0 else str(nxt) + ' 像素'}")

    def _on_root_configure_for_plugin(self, event=None) -> None:  # noqa: ANN001
        """主窗口拉大时插件面板同步变宽（子控件不缩成一团）。"""
        if getattr(self, "_plugin_side_visible", False):
            self._apply_plugin_side_width()

    def _build_default_plugin_page(self) -> None:
        page = ttk.Frame(self.plugin_pages_container)
        ttk.Label(page, text="失败 / 跳过：", font=FONT_PLUGIN).pack(anchor="w")
        text = ScrolledText(page, width=48, height=16,
                            font=FONT_PLUGIN_LOG, wrap="word")
        text.pack(fill="both", expand=True)
        text.configure(state="disabled")
        self.plugin_failed_text = text
        self.plugin_pages["默认"] = {
            "frame": page, "kind": "default", "text": text}

    def _build_bil_options(self, parent: tk.Misc) -> None:
        """bil 插件页 = 独立软件的选项面板（重新封装，不是只留两个下拉）。"""
        saved = self.settings.data.get("bil_options") or {}
        if not isinstance(saved, dict):
            saved = {}
        mode_map = {"0": "0 只音频", "1": "1 合成视频", "3": "3 音频+视频"}
        dup_map = {"bracket": "自动重命名", "overwrite": "覆盖",
                   "skip_keep": "跳过", "skip_delete": "跳过"}
        self.bil_mode_var = tk.StringVar(
            value=mode_map.get(str(saved.get("mode") or "3"), "3 音频+视频"))
        self.bil_video_ext_var = tk.StringVar(
            value=str(saved.get("video_ext") or "m4s"))
        self.bil_output_mode_var = tk.StringVar(
            value="自定义目录" if saved.get("output_mode") == "custom" else "源目录旁")
        self.bil_output_dir_var = tk.StringVar(
            value=str(saved.get("output_dir") or ""))
        self.bil_excel_var = tk.BooleanVar(value=bool(saved.get("use_excel")))
        self.bil_dup_var = tk.StringVar(
            value=dup_map.get(str(saved.get("duplicates") or "bracket"), "自动重命名"))
        variant = str(saved.get("variant") or DEFAULT_PHONE_BIL_VARIANT)
        self.bil_variant_var = tk.StringVar(
            value=variant if variant in PHONE_BIL_VARIANTS else DEFAULT_PHONE_BIL_VARIANT)
        self.bil_phone_input_var = tk.StringVar(value="当前输入：（拖入或点手机缓存）")
        self.bil_status_var = tk.StringVar(value="就绪")

        # 一行一个选择项：Label 在左、控件在右并随面板宽度伸缩。
        # 旧版一行塞两组，右半边会被挤出面板（"后缀"/"输出位"/"输出目"被截断）。
        parent.columnconfigure(1, weight=1)

        def add_row(index, label, widget):
            ttk.Label(parent, text=label, font=FONT_PLUGIN).grid(
                row=index, column=0, sticky="w", padx=(0, 6), pady=3)
            widget.grid(row=index, column=1, sticky="ew", pady=3)

        add_row(0, "输出模式：", ttk.Combobox(
            parent, values=("0 只音频", "1 合成视频", "3 音频+视频"),
            state="readonly", width=14, font=FONT_PLUGIN,
            textvariable=self.bil_mode_var))
        add_row(1, "视频后缀：", ttk.Combobox(
            parent, values=("m4s", "mp4"), state="readonly", width=14,
            font=FONT_PLUGIN, textvariable=self.bil_video_ext_var))
        add_row(2, "重复项：", ttk.Combobox(
            parent, values=("自动重命名", "覆盖", "跳过"), state="readonly",
            width=14, font=FONT_PLUGIN, textvariable=self.bil_dup_var))
        add_row(3, "输出位置：", ttk.Combobox(
            parent, values=("源目录旁", "自定义目录"), state="readonly",
            width=14, font=FONT_PLUGIN, textvariable=self.bil_output_mode_var))

        dir_row = ttk.Frame(parent)
        dir_row.columnconfigure(0, weight=1)
        self.ent_bil_output_dir = ttk.Entry(
            dir_row, textvariable=self.bil_output_dir_var, font=FONT_PLUGIN)
        self.ent_bil_output_dir.grid(row=0, column=0, sticky="ew")
        ttk.Button(dir_row, text="浏览…", width=7, style="Plugin.TButton",
                   command=self._bil_pick_output_dir).grid(
                       row=0, column=1, padx=(4, 0))
        add_row(4, "输出目录：", dir_row)
        add_row(5, "B 站版本：", ttk.Combobox(
            parent, values=tuple(PHONE_BIL_VARIANTS), state="readonly",
            width=14, font=FONT_PLUGIN, textvariable=self.bil_variant_var))

        ttk.Checkbutton(parent, text="保留视频来源（Excel 索引存软件目录）",
                        variable=self.bil_excel_var,
                        style="Plugin.TCheckbutton").grid(
                            row=6, column=0, columnspan=2,
                            sticky="w", pady=(8, 2))

        # 按钮分两行：默认自动宽度下也不会把最后一个按钮文字截断
        btns = ttk.Frame(parent)
        btns.columnconfigure(0, weight=1)
        btns.columnconfigure(1, weight=1)
        btns.grid(row=7, column=0, columnspan=2, sticky="ew", pady=(6, 0))
        items = (("手机缓存", self._open_phone_bil_cache),
                 ("完整工具", self._bil_open_full_tool),
                 ("输出目录", self._bil_open_output_dir))
        for index, (text, command) in enumerate(items):
            if index < 2:
                ttk.Button(btns, text=text, style="Plugin.TButton",
                           command=command).grid(
                               row=0, column=index, sticky="ew",
                               padx=(0 if index == 0 else 4, 0), pady=2)
            else:
                ttk.Button(btns, text=text, style="Plugin.TButton",
                           command=command).grid(
                               row=1, column=0, columnspan=2,
                               sticky="ew", pady=(2, 0))

        ttk.Label(parent, textvariable=self.bil_phone_input_var,
                  font=FONT_PLUGIN, style="Hint.TLabel").grid(
                      row=8, column=0, columnspan=2, sticky="w", pady=(8, 0))
        self.bil_progress = ttk.Progressbar(parent, mode="determinate", maximum=100)
        self.bil_progress.grid(row=9, column=0, columnspan=2,
                               sticky="ew", pady=(8, 0))
        ttk.Label(parent, textvariable=self.bil_status_var, font=FONT_PLUGIN,
                  style="Hint.TLabel").grid(row=10, column=0, columnspan=2,
                                           sticky="w", pady=(2, 0))
        # 选项一改就落盘：插件页重建（刷新下拉/开关插件）不会丢用户选择
        for var in (self.bil_mode_var, self.bil_video_ext_var,
                    self.bil_output_mode_var, self.bil_output_dir_var,
                    self.bil_excel_var, self.bil_dup_var, self.bil_variant_var):
            var.trace_add("write", self._save_bil_options)

    def _save_bil_options(self, *_args) -> None:
        if getattr(self, "_saving_bil_options", False):
            return
        self._saving_bil_options = True
        try:
            self.settings.data["bil_options"] = self._bil_options()
            self.settings.save()
        finally:
            self._saving_bil_options = False

    def _bil_pick_output_dir(self) -> None:
        from tkinter import filedialog
        choice = filedialog.askdirectory(parent=self.root, title="bil 输出文件夹")
        if not choice:
            return
        self.bil_output_dir_var.set(choice)
        self.bil_output_mode_var.set("自定义目录")
        saved = self.settings.data.get("bil_options") or {}
        if not isinstance(saved, dict):
            saved = {}
        saved["output_dir"] = choice
        saved["output_mode"] = "custom"
        self.settings.data["bil_options"] = saved
        self.settings.save()

    def _bil_open_output_dir(self) -> None:
        custom = self.bil_output_dir_var.get().strip()
        target = Path(custom) if custom else None
        if target is None or not target.is_dir():
            self.log("还没有可打开的输出目录：请先用「浏览…」选择，或处理一次缓存")
            return
        self._os_open(target)

    def _bil_open_full_tool(self) -> None:
        """「完整工具」= 双击插件 exe 的主机模式（不带 --serve 就进独立 GUI）。"""
        name = self.cmb_plugin_select.get()
        entry = self._find_plugin_adapter(name)
        if entry is None:
            self.log("未找到 bil 插件")
            return
        if entry.suffix.lower() != ".zip":
            # 目录形态：exe 与 ffmpeg 同目录，直接双击即可
            try:
                os.startfile(str(entry))
            except OSError as exc:
                self.log(f"打开完整工具失败：{exc}")
            return
        cache = Path(self.settings.dir) / "tmp" / "bil_standalone"

        def work() -> None:
            try:
                cache.mkdir(parents=True, exist_ok=True)
                exe = cache / "bil.exe"
                if not exe.is_file():
                    with zipfile.ZipFile(entry) as zf:
                        for member in ("bil.exe", "ffmpeg.exe"):
                            if member in zf.namelist() and not (cache / member).is_file():
                                with zf.open(member) as src, \
                                        (cache / member).open("wb") as dst:
                                    shutil.copyfileobj(src, dst)
                if exe.is_file():
                    os.startfile(str(exe))
                else:
                    self.ui_q.put(("log", "插件包里没有 bil.exe"))
            except Exception as exc:  # noqa: BLE001
                self.ui_q.put(("log", f"打开完整工具失败：{exc}"))

        threading.Thread(target=work, name="bil-standalone", daemon=True).start()

    def _bil_interrupt_current(self) -> None:
        ctx = self.plugin_pages.get(self.cmb_plugin_select.get())
        workdir = ctx.get("current_work") if ctx else ""
        if not workdir:
            self._plugin_log(self.cmb_plugin_select.get(), "当前没有正在处理的任务")
            return
        self._write_bil_control(Path(workdir) / "control.json", "stop")
        self._plugin_log(self.cmb_plugin_select.get(), "已请求中断当前任务")

    @staticmethod
    def _write_bil_control(path: Path, action: str) -> None:
        """纯文件控制通道：adapter 轮询它决定继续 / 暂停 / 中断。"""
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            tmp = path.with_name(path.name + ".tmp")
            tmp.write_text(json.dumps({"action": action, "ts": time.time()},
                                      ensure_ascii=False), encoding="utf-8")
            os.replace(tmp, path)
        except OSError:
            pass

    def _rebuild_plugin_pages(self) -> None:
        for name, page in list(self.plugin_pages.items()):
            if name == "默认":
                continue
            page["frame"].destroy()
            self.plugin_pages.pop(name, None)
        panel_w = self._plugin_side_width()
        for info in self._scan_plugin_infos():
            name = info["manifest"].get("name", info["path"].stem)
            ident = str(info["manifest"].get("id", "")).lower()
            kind = "restoreab" if "restoreab" in ident else (
                "apate" if "apate" in ident else (
                    "bil" if "bil" in ident else "generic"))
            page = ttk.Frame(self.plugin_pages_container)
            ctx: dict = {"frame": page, "kind": kind, "plugin": name,
                         "row_info": {}, "processing": False, "paused": False,
                         "stop": False, "done": set(), "current_work": ""}

            # ---- 专属选项区：固定高度，先 pack ----
            opts = ttk.Frame(page)
            opts.pack(fill="x")
            if kind == "restoreab":
                ttk.Label(opts, text="restoreab 密码：", font=FONT_PLUGIN).pack(anchor="w")
                self.var_plugin_password = tk.StringVar(value="")
                self.ent_plugin_password = ttk.Entry(
                    opts, textvariable=self.var_plugin_password, show="",
                    font=FONT_PLUGIN)
                self.ent_plugin_password.pack(fill="x")
                self.var_plugin_password.trace_add("write", self._on_plugin_password_changed)
                self._load_plugin_password_from_rule()
            elif kind == "apate":
                ttk.Label(opts, text="解除方式：", font=FONT_PLUGIN).pack(anchor="w")
                self.apate_mode_var = tk.StringVar(
                    value=str(self.settings.data.get("apate_mode") or "复制体一键解除"))
                ttk.Combobox(
                    opts, values=("复制体一键解除", "正常解除一次"),
                    state="readonly", textvariable=self.apate_mode_var,
                    font=FONT_PLUGIN,
                ).pack(fill="x")
            elif kind == "bil":
                self._build_bil_options(opts)

            # ---- 队列区：包一层 Frame，避免 side=left/right 与后面的
            #      side=top 控件混 pack（旧版会把按钮、日志全挤成 1x1）----
            ttk.Label(page, text="插件队列（拖入文件）：",
                      font=FONT_PLUGIN).pack(anchor="w", pady=(8, 2))
            queue_frame = ttk.Frame(page)
            queue_frame.pack(fill="both", expand=True)
            tree = CanvasTreeView(queue_frame, height=6, row_h=28,
                                  header_h=32, font=FONT_PLUGIN)
            tree.heading("name", text="文件")
            tree.heading("status", text="状态")
            tree.heading("detail", text="说明")
            tree.column("name", width=max(150, int(panel_w * 0.44)), anchor="w")
            tree.column("status", width=max(64, int(panel_w * 0.16)), anchor="center")
            tree.column("detail", width=max(110, int(panel_w * 0.38)), anchor="w")
            scroll = ttk.Scrollbar(queue_frame, orient="vertical", command=tree.yview)
            tree.configure(yscrollcommand=scroll.set)
            tree.pack(side="left", fill="both", expand=True)
            scroll.pack(side="right", fill="y")
            ctx["tree"] = tree
            bind_map = (
                ("<Button-1>", self._on_queue_button1),
                ("<B1-Motion>", self._on_queue_motion),
                ("<ButtonRelease-1>", self._on_queue_button_release),
                ("<Double-1>", self._on_queue_double_click),
                ("<Button-3>", self._on_queue_right_click),
                ("<Control-a>", self._on_queue_select_all),
                ("<Control-c>", self._on_queue_copy),
                ("<Control-x>", self._on_queue_cut),
                ("<Control-v>", self._on_queue_paste),
                ("<Delete>", self._on_queue_delete_key),
            )
            for seq, handler in bind_map:
                tree.bind(seq, lambda e, h=handler, n=name: self._plugin_event(n, h, e))

            # ---- 按钮行：固定高度 ----
            buttons = ttk.Frame(page)
            buttons.pack(fill="x", pady=(6, 0))
            toggle_btn = ttk.Button(
                buttons, text="开始", width=10, style="Plugin.TButton",
                command=lambda n=name: self._toggle_plugin_queue(n))
            toggle_btn.pack(side="left")
            ctx["toggle_btn"] = toggle_btn
            if kind == "bil":
                ttk.Button(buttons, text="中断当前", width=10, style="Plugin.TButton",
                           command=self._bil_interrupt_current).pack(side="left", padx=(6, 0))
            ttk.Button(buttons, text="清空队列", width=10, style="Plugin.TButton",
                       command=lambda n=name: self._clear_plugin_queue(n)).pack(side="right")

            # ---- 日志区：固定高度，不与队列抢空间 ----
            ttk.Label(page, text="插件日志：", font=FONT_PLUGIN).pack(
                anchor="w", pady=(8, 2))
            log_view = CanvasLogView(page, height=8, line_h=18,
                                     font=FONT_PLUGIN_LOG)
            log_view.configure(state="disabled")
            log_view.pack(fill="both")
            ctx["log_view"] = log_view
            self.plugin_pages[name] = ctx

    def _on_plugin_page_changed(self, event=None) -> None:  # noqa: ANN001
        name = self.cmb_plugin_select.get() or "默认"
        for page_name, ctx in self.plugin_pages.items():
            if page_name == name:
                ctx["frame"].pack(fill="both", expand=True)
            else:
                ctx["frame"].pack_forget()
        self.current_plugin_page = name

    def _plugin_event(self, name: str, handler, event):  # noqa: ANN001
        ctx = self.plugin_pages.get(name)
        if not ctx:
            return None
        saved = (self.tree, self._row_info, self.log_view)
        try:
            self.tree = ctx["tree"]
            self._row_info = ctx["row_info"]
            self.log_view = ctx["log_view"]
            self.tree.focus_set()
            return handler(event)
        finally:
            self.tree, self._row_info, self.log_view = saved

    def _plugin_log(self, name: str, text: str) -> None:
        ctx = self.plugin_pages.get(name)
        if not ctx:
            return
        log_view = ctx["log_view"]
        stamp = time.strftime("%H:%M:%S")
        log_view.configure(state="normal")
        for line in str(text).splitlines() or [""]:
            log_view.insert("end", f"[{stamp}] {line}\n")
        log_view.see("end")
        log_view.configure(state="disabled")

    def _plugin_target_geometry(self) -> Tuple[int, int, int]:
        """按屏幕占比等比算出开启插件时的窗口尺寸，返回 (总宽, 总高, 面板宽)。

        基准：屏幕 2560x1600、缩放 150% 时窗口 (800+700)x1000；
        主界面 / 面板按 8:7 分配；换屏幕或改缩放时按屏幕占比等比放大缩小，
        不拉伸比例、不超出屏幕。只在开启插件那一刻算一次。
        """
        scale = self.ui_scale()
        try:
            screen_w = int(self.root.winfo_screenwidth())
            screen_h = int(self.root.winfo_screenheight())
        except (tk.TclError, ValueError):
            screen_w, screen_h = PLUGIN_BASE_SCREEN
        ratio = (min(screen_w / PLUGIN_BASE_SCREEN[0],
                     screen_h / PLUGIN_BASE_SCREEN[1])
                 * (scale / PLUGIN_BASE_SCALE))
        ratio = round(ratio, 2)          # 消除 DPI 采样误差，基准屏上正好 1500x1000
        ratio = max(0.5, min(2.0, ratio))
        total_w = int((PLUGIN_BASE_MAIN_W + PLUGIN_BASE_SIDE_W) * ratio)
        total_h = int(PLUGIN_BASE_H * ratio)
        total_w = min(total_w, max(640, screen_w - 20))
        total_h = min(total_h, max(420, screen_h - 40))
        panel = int(total_w * PLUGIN_BASE_SIDE_W /
                    (PLUGIN_BASE_MAIN_W + PLUGIN_BASE_SIDE_W))
        panel = max(PLUGIN_WIDTH_MIN, min(panel, total_w - PLUGIN_WIDTH_MIN))
        return total_w, total_h, panel

    def _restore_plugin_window(self) -> None:
        """关闭插件时完整还原开启前的窗口几何（宽、高、位置）。"""
        geo = str(getattr(self, "_plugin_base_geometry", "") or "")
        if re.match(r"\d+x\d+[+-]", geo):
            try:
                self.root.geometry(geo)
            except tk.TclError:
                pass
        else:
            width, height = self._root_geometry_size()
            base = int(getattr(self, "_plugin_base_width", 0) or 0)
            if base and width > base:
                pos = self._geometry_position(str(self.root.geometry()))
                self.root.geometry(f"{base}x{height}{pos}")
        self._plugin_expanded = False
        self._plugin_auto_panel = 0

    def _sync_plugin_side_panel(self) -> None:
        enabled = bool(self.settings.data.get("plugin_enable", False))
        want = enabled and not getattr(self, "_ball_mode", False)
        if want and not self._plugin_side_visible and not self._plugin_expanded:
            # 关 -> 开：按屏幕占比等比设定窗口 (800+700)x1000（150% 基准），
            # 主界面与面板 8:7；只在开启时算一次，之后用户自由调整。
            geo = str(self.root.geometry())
            match = re.match(r"(\d+)x(\d+)(.*)", geo)
            if not match or int(match.group(1)) <= 200 or int(match.group(2)) <= 100:
                # 窗口尚未映射时 geometry() 返回 1x1，用默认几何构造有效基准
                base_w, base_h = self._root_geometry_size()
                geo = f"{base_w}x{base_h}{self._geometry_position(geo)}"
            self._plugin_base_geometry = geo
            self._plugin_base_width, _ = self._root_geometry_size()
            total_w, total_h, panel = self._plugin_target_geometry()
            self._plugin_auto_panel = panel
            try:
                screen_w = int(self.root.winfo_screenwidth())
                screen_h = int(self.root.winfo_screenheight())
            except (tk.TclError, ValueError):
                screen_w, screen_h = PLUGIN_BASE_SCREEN
            pos = re.match(r"\d+x\d+([+-]\d+)([+-]\d+)",
                           self._plugin_base_geometry)
            x, y = (int(pos.group(1)), int(pos.group(2))) if pos else (0, 0)
            x = max(0, min(x, max(0, screen_w - total_w)))
            y = max(0, min(y, max(0, screen_h - total_h)))
            self.root.geometry(f"{total_w}x{total_h}+{x}+{y}")
            self._plugin_expanded = True
        if want:
            if not self.plugin_side.winfo_manager():
                self.plugin_side.pack(side="right", fill="y")
            self._plugin_side_visible = True
            self._apply_plugin_side_width()
            self._refresh_plugin_choices()
            self._refresh_failed_list()
        else:
            self.plugin_side.pack_forget()
            self._plugin_side_visible = False
            if self._plugin_expanded:
                self._restore_plugin_window()

    def _toggle_plugin_side_collapse(self) -> None:
        self._plugin_side_collapsed = not self._plugin_side_collapsed
        self.plugin_side_content.pack_forget()
        self.plugin_side_collapsed.pack_forget()
        if self._plugin_side_collapsed:
            self.plugin_side.configure(width=36)
            self.plugin_side_collapsed.pack(fill="both", expand=True)
        else:
            self.plugin_side_content.pack(fill="both", expand=True)
            self._apply_plugin_side_width()

    def _scan_plugin_infos(self) -> List[dict]:
        infos: List[dict] = []
        mod_dir = Path(self.settings.dir) / "mod"
        if not mod_dir.is_dir():
            return infos
        for path in sorted(mod_dir.iterdir(), key=lambda p: p.name.lower()):
            manifest = None
            try:
                if path.is_dir():
                    mpath = path / "plugin.json"
                    if mpath.is_file():
                        manifest = json.loads(mpath.read_text(encoding="utf-8-sig"))
                elif path.suffix.lower() == ".zip":
                    with zipfile.ZipFile(path) as zf:
                        for name in zf.namelist():
                            if name.lower().endswith("plugin.json"):
                                manifest = json.loads(zf.read(name).decode("utf-8-sig"))
                                break
            except (OSError, ValueError, zipfile.BadZipFile):
                manifest = None
            if isinstance(manifest, dict):
                infos.append({"path": path, "manifest": manifest})
        # zip 与目录常同时存在（开发者目录里就是），按 id 去重，避免下拉里
        # 出现两个同名插件、页面字典互相覆盖。目录形态优先（不用每次解压）。
        unique: dict = {}
        for info in infos:
            ident = str(info["manifest"].get("id") or info["path"].stem).lower()
            old = unique.get(ident)
            if old is None or (info["path"].is_dir() and not old["path"].is_dir()):
                unique[ident] = info
        return sorted(unique.values(), key=lambda i: i["path"].name.lower())

    def _refresh_plugin_choices(self) -> None:
        if not getattr(self, "cmb_plugin_select", None):
            return
        names = ["默认"] + [i["manifest"].get("name", i["path"].stem)
                           for i in self._scan_plugin_infos()]
        self.cmb_plugin_select.configure(values=tuple(names))
        if self.cmb_plugin_select.current() < 0 or self.cmb_plugin_select.current() >= len(names):
            self.cmb_plugin_select.current(0)
        self._rebuild_plugin_pages()
        self._on_plugin_page_changed()

    def _refresh_failed_list(self) -> None:
        if not getattr(self, "plugin_failed_text", None) or not getattr(self, "tree", None):
            return
        rows = []
        for iid in self.tree.get_children():
            values = self.tree.item(iid, "values")
            if len(values) >= 2 and values[1] in ("失败", "跳过", "已取消"):
                detail = values[2] if len(values) > 2 else ""
                rows.append(f"{values[0]}  [{values[1]}]  {detail}")
        text = "\n".join(rows) if rows else "无"
        self.plugin_failed_text.configure(state="normal")
        self.plugin_failed_text.delete("1.0", "end")
        self.plugin_failed_text.insert("1.0", text)
        self.plugin_failed_text.configure(state="disabled")

    # ---- 插件队列（拖入插件面板）----
    def _plugin_ui_snapshot(self, kind: str) -> dict:
        """主线程在启动 worker 前调用：把 UI 值拍成普通 Python 值。

        Tk 变量与控件**只能**在主线程访问。插件 worker 线程一律只读这份快照，
        否则 StringVar.get() 会抛 "main thread is not in main loop" 把整个
        worker 线程打崩，队列行永远停在「排队中」。
        """
        snap: dict = {"kind": kind, "password": "",
                      "apate_mode": "复制体一键解除", "bil": {}}
        pwd = getattr(self, "var_plugin_password", None)
        if pwd is not None:
            snap["password"] = pwd.get()
        mode = getattr(self, "apate_mode_var", None)
        if mode is not None:
            snap["apate_mode"] = mode.get()
        snap["bil"] = self._bil_options()
        # 插件页被重建（开关插件 / 刷新下拉）后要恢复用户刚选的设置
        self.settings.data["bil_options"] = dict(snap["bil"])
        self.settings.data["apate_mode"] = snap["apate_mode"]
        self.settings.save()
        return snap

    def _plugin_candidate_passwords(self, source: Path,
                                    plugin_password: Optional[str] = None) -> List[str]:
        """密码候选（可从后台线程调用：绝不读 Tk 变量）。

        plugin_password 由主线程在启动 worker 前快照传入；不给时从规则文件读，
        规则文件是普通文件 IO，线程安全。
        """
        # restoreab 只跑自己的还原逻辑：设定密码 -> 空密码 -> 密码组从上到下。
        # 刻意不用 build_candidates / known_passwords / 优先规则 / 强转那套流程。
        result: List[str] = []
        seen: set = set()

        def add(value: str) -> None:
            if value not in seen:
                seen.add(value)
                result.append(value)

        pwd = plugin_password if plugin_password is not None else self._read_restoreab_password()
        if pwd:
            add(pwd)
        add("")
        try:
            for item in load_password_file(self.settings.password_file):
                add(item)
        except OSError:
            pass
        return result

    def _plugin_archive_result(self, name: str, source: Path,
                               restored: Path, workdir: str) -> None:
        folder = source.parent / f"{source.stem}_解压"
        folder.mkdir(parents=True, exist_ok=True)
        # 适配器输出叫 "output"，没有后缀；按真实文件头补扩展名，主队列才认得。
        ext = KIND_EXT.get(sniff_kind(restored), "") or restored.suffix or ".zip"
        base = folder / f"{source.stem}_还原{ext}"
        target = base
        index = 1
        while target.exists():
            stem, suffix = os.path.splitext(base.name)
            target = base.parent / f"{stem} ({index}){suffix}"
            index += 1
        if restored.resolve() != target.resolve():
            shutil.move(str(restored), str(target))
        shutil.rmtree(workdir, ignore_errors=True)
        self.ui_q.put(("plugin_log", name, f"已还原为压缩包：{target}"))
        self.ui_q.put(("add_plugin_archive", str(target)))

    def _plugin_nonarchive_result(self, name: str, source: Path,
                                  restored: Path, workdir: str) -> None:
        folder = source.parent / source.stem
        folder.mkdir(parents=True, exist_ok=True)
        dest_src = folder / source.name
        # 只复制，不移动用户原文件（插件执行约束：原文件永不改动）
        if source.resolve() != dest_src.resolve() and source.exists() and source.is_file():
            shutil.copy2(str(source), str(dest_src))
        dest_restored = folder / f"解除_{source.stem}{restored.suffix or '.bin'}"
        shutil.move(str(restored), str(dest_restored))
        shutil.rmtree(workdir, ignore_errors=True)
        self.ui_q.put(("plugin_log", name,
                       f"解除结果不是压缩包，已与源文件一起放入：{folder}"))

    @staticmethod
    def _cleanup_plugin_work(workdir: str) -> None:
        # onefile 插件 exe 退出后 Windows 可能短暂仍占用文件（杀软扫描 / 子进程收尾），
        # 重试几次再放弃，避免 tmp/plugin_work_* 残留。
        if not workdir:
            return
        for _ in range(3):
            shutil.rmtree(workdir, ignore_errors=True)
            if not Path(workdir).exists():
                return
            time.sleep(0.2)

    @staticmethod
    def _parallel_io(items, fn, limit: Optional[int] = None):
        """批量文件搬运分散到多个线程：I/O 与外部进程并行，不把负载压在单核。

        线程数有上限（最多 4），避免机械盘/网络盘被并发拖垮；异常逐个向上抛，
        由调用方决定如何记账。
        """
        items = list(items)
        if not items:
            return []
        from concurrent.futures import ThreadPoolExecutor
        workers = limit or min(4, max(1, (os.cpu_count() or 2) // 2), len(items))
        with ThreadPoolExecutor(max_workers=workers,
                               thread_name_prefix="plugin-io") as pool:
            return list(pool.map(fn, items))

    def _deliver_restoreab_result(self, name: str, source: Path,
                                  result: dict, iid: str,
                                  pwd_text: str = "") -> None:
        """restoreab：把 B 层产物搬出临时目录交到用户手上。

        适配器返回的是"已解压出来的文件"（或还原出的 rar/7z 容器），旧实现只写
        一行日志就把产物留在 tmp/plugin_work_* 里，用户什么也拿不到。
        """
        workdir = result.get("workdir", "")
        try:
            produced = [Path(p) for p in (result.get("files") or []) if p]
            if not produced:
                self.ui_q.put(("plugin_log", name, f"还原失败：{source.name}（没有产物）"))
                self.ui_q.put(("plugin_row_status", name, iid, "失败", "没有产物"))
                return
            out_dir = Path(result.get("output") or "")
            base = source.parent / f"{source.stem}_还原"
            target = base
            index = 1
            while target.exists():
                target = base.parent / f"{base.name}({index})"
                index += 1
            target.mkdir(parents=True, exist_ok=True)

            moves: List[Tuple[Path, Path]] = []
            for item in produced:
                if not item.is_file():
                    continue
                try:
                    rel = item.relative_to(out_dir) if str(out_dir) else Path(item.name)
                except ValueError:
                    rel = Path(item.name)
                dest = target / rel
                stem, suffix = os.path.splitext(dest.name)
                n = 1
                while dest.exists():
                    dest = dest.parent / f"{stem} ({n}){suffix}"
                    n += 1
                dest.parent.mkdir(parents=True, exist_ok=True)
                moves.append((item, dest))

            def one(pair):
                src, dst = pair
                shutil.move(str(src), str(dst))
                return dst

            delivered = self._parallel_io(moves, one)
            archives = [p for p in delivered if is_probably_archive(p)]
            for arc in archives:
                self.ui_q.put(("add_plugin_archive", str(arc)))
            self.ui_q.put(("plugin_row_output", name, iid, str(target)))
            suffix = f"（密码：{pwd_text}）" if pwd_text else ""
            self.ui_q.put(("plugin_log", name,
                           f"还原成功：{len(delivered)} 个文件 -> {target}{suffix}"))
            self.ui_q.put(("plugin_row_status", name, iid, "成功",
                           f"{len(delivered)} 个文件" + ("/已投递解压" if archives else "")))
        except Exception as exc:  # noqa: BLE001
            self.ui_q.put(("plugin_log", name, f"还原交付异常：{source.name} - {exc}"))
            self.ui_q.put(("plugin_row_status", name, iid, "失败", str(exc)[:120]))
        finally:
            self._cleanup_plugin_work(workdir)

    def _run_apate_flow(self, name: str, plugin: str, source: Path, iid: str,
                        mode: str = "") -> None:
        """解除伪装。mode 由主线程快照传入，worker 里绝不读 Tk 变量。

        循环解除时中间产物常常不是压缩包（例如又套了一层伪装），此时让适配器
        跳过"必须是压缩包"的校验，把中间文件交回给下一轮继续解。
        """
        loop = (mode or "复制体一键解除") == "复制体一键解除"
        current = source
        max_rounds = 5 if loop else 1
        revealed = False
        workdirs: List[str] = []
        try:
            for _round in range(max_rounds):
                last = _round == max_rounds - 1
                opts = {"allow_non_archive": True} if (loop and not last) else {}
                result = self._run_plugin_on_copy(plugin, current, "", options=opts)
                workdir = result.get("workdir", "")
                if workdir:
                    workdirs.append(workdir)
                if not result.get("ok"):
                    self.ui_q.put(("plugin_log", name,
                                   f"解除失败：{source.name} - {result.get('error', '')}"))
                    self.ui_q.put(("plugin_row_status", name, iid, "跳过", "解除失败"))
                    return
                restored = Path(result.get("output", ""))
                if not restored.is_file():
                    continue
                revealed = True
                if header_is_archive(restored):
                    self._plugin_archive_result(name, source, restored, workdir)
                    self.ui_q.put(("plugin_row_status", name, iid, "成功", "已还原并解压"))
                    return
                if not last:
                    # 适配器的输出文件名就是主程序分配的 "output"。若直接拿它当
                    # 下一轮的源，src_copy 与 output 会撞成同一个文件（WinError 32）。
                    # 在同一个 work 目录里换个名字再交给下一轮，收尾时自动清理。
                    mid = Path(workdir) / f"mid_{_round + 1}.bin"
                    shutil.copy2(str(restored), str(mid))
                    current = mid
                    continue
                self._plugin_nonarchive_result(name, source, restored, workdir)
                self.ui_q.put(("plugin_row_status", name, iid, "跳过", "非压缩包"))
                return
            if not revealed:
                self.ui_q.put(("plugin_log", name, f"跳过：{source.name}（最多 5 次仍未解除）"))
                self.ui_q.put(("plugin_row_status", name, iid, "跳过", "解除次数用尽"))
        finally:
            for work in workdirs:
                shutil.rmtree(work, ignore_errors=True)

    @staticmethod
    def _open_folder(target) -> bool:
        try:
            if isinstance(target, Path):
                os.startfile(str(target))
            else:
                subprocess.Popen(["explorer.exe", str(target)])
            return True
        except (OSError, ValueError, AttributeError):
            return False

    def _open_phone_bil_cache(self) -> None:
        """先做设备管理器预检，再按国内/国际版本定位缓存目录并作为输入。"""
        variant_var = getattr(self, "bil_variant_var", None)
        variant = (variant_var.get() if variant_var is not None
                   else DEFAULT_PHONE_BIL_VARIANT)
        if variant not in PHONE_BIL_VARIANTS:
            variant = DEFAULT_PHONE_BIL_VARIANT
        # 1) 设备管理器里确实有手机 / U 盘才继续
        devices = phone_devices_present()
        if not devices:
            self.log("未检测到手机或 U 盘：请先在设备管理器确认设备已识别，"
                     "手机还需开启「文件传输 / MTP」模式")
            return
        self.log(f"已检测到 {len(devices)} 个便携 / 可移动设备，"
                 f"按「{variant}」查找缓存目录…")
        # 2) 盘符形态：本地路径，可直接作为 bil 的输入
        folder = find_phone_bil_cache_path(variant)
        if folder is not None:
            if hasattr(self, "bil_phone_input_var"):
                self.bil_phone_input_var.set(f"当前输入：{folder}")
            self._open_folder(folder)
            self.log(f"已打开并设为输入：{folder}")
            name = self.cmb_plugin_select.get()
            ctx = self.plugin_pages.get(name)
            if ctx is not None and ctx.get("kind") == "bil":
                self._add_plugin_queue([str(folder)])
            else:
                self.log("已记录输入目录；切到 bil 插件页后可拖入或再次点击本按钮加入队列")
            return
        # 3) MTP 形态：Shell 命名空间不是本地路径，只能打开窗口
        if open_phone_bil_cache_shell(variant):
            display = LAST_PHONE_CACHE_DISPLAY or "download"
            if hasattr(self, "bil_phone_input_var"):
                self.bil_phone_input_var.set(f"MTP 缓存（{variant}）：{display}")
            self.log(f"已打开 MTP 缓存目录（{variant} / {display}）；"
                     "MTP 不是本地路径，请把 download 文件夹复制到电脑后再拖入插件面板")
            return
        rel = PHONE_BIL_VARIANTS[variant]["rel"]
        self.log(f"未找到 {variant} 缓存目录（应位于 …/{rel}）；"
                 "请确认设备已连接、目录存在，或切换 B 站版本")

    def _bil_options(self) -> dict:
        """主线程快照 bil 页全部选项（独立软件的能力都以选项形式透传给适配器）。"""
        mode_var = getattr(self, "bil_mode_var", None)
        ext_var = getattr(self, "bil_video_ext_var", None)
        out_var = getattr(self, "bil_output_mode_var", None)
        dir_var = getattr(self, "bil_output_dir_var", None)
        excel_var = getattr(self, "bil_excel_var", None)
        dup_var = getattr(self, "bil_dup_var", None)
        mode = mode_var.get()[:1] if mode_var is not None else "0"
        ext = (ext_var.get().lower().lstrip(".")
               if ext_var is not None else "m4s")
        if mode not in ("0", "1", "3"):
            mode = "0"
        if ext not in ("m4s", "mp4"):
            ext = "m4s"
        output_mode = "custom" if (out_var is not None
                                   and out_var.get() == "自定义目录") else "sibling"
        output_dir = dir_var.get().strip() if dir_var is not None else ""
        use_excel = bool(excel_var is not None and excel_var.get())
        dup_map = {"自动重命名": "bracket", "覆盖": "overwrite", "跳过": "skip_keep"}
        duplicates = dup_map.get(dup_var.get() if dup_var is not None else "", "bracket")
        variant_var = getattr(self, "bil_variant_var", None)
        variant = (variant_var.get() if variant_var is not None
                   else DEFAULT_PHONE_BIL_VARIANT)
        if variant not in PHONE_BIL_VARIANTS:
            variant = DEFAULT_PHONE_BIL_VARIANT
        return {"mode": mode, "video_ext": ext, "output_mode": output_mode,
                "output_dir": output_dir, "use_excel": use_excel,
                "duplicates": duplicates, "variant": variant}

    def _run_bil_flow(self, name: str, plugin: str, source: Path, iid: str,
                      options: Optional[dict] = None) -> None:
        """bil 插件：只处理副本，输出放到源文件夹旁边的 <原名>_bil。

        options 必须由主线程快照后传入（worker 不能读 Tk 变量）；缺省值仅供
        主线程下的诊断/测试直接调用。
        """
        workdir = ""
        ctx = self.plugin_pages.get(name)
        opts = dict(options if options is not None else self._bil_options())
        # 纯文件双通道：状态文件给主程序读进度/日志，控制文件给主程序写暂停/中断。
        opts["status_file"] = "%WORKDIR%/status.json"
        opts["control_file"] = "%WORKDIR%/control.json"
        # Excel 索引固定保存在主程序 exe 同目录，不随产物搬走
        opts["app_dir"] = str(_app_root())

        def on_work(work: str) -> None:
            if ctx is not None:
                ctx["current_work"] = work
                ctx["status_lines"] = 0
            self._write_bil_control(Path(work) / "control.json", "run")

        try:
            result = self._run_plugin_on_copy(
                plugin, source, "", options=opts, on_workdir=on_work)
            workdir = result.get("workdir", "")
            status_ok = bool(workdir) and (Path(workdir) / "status.json").is_file()
            if not result.get("ok"):
                self.ui_q.put(("plugin_log", name,
                               f"整理失败：{source.name} - {result.get('error', '')}"))
                self.ui_q.put(("plugin_row_status", name, iid, "失败",
                               str(result.get("error", ""))[:120]))
                return
            produced = [Path(p) for p in (result.get("files") or []) if p]
            produced = [p for p in produced if p.is_file()]
            if not produced:
                self.ui_q.put(("plugin_log", name, f"整理失败：{source.name}（无输出文件）"))
                self.ui_q.put(("plugin_row_status", name, iid, "失败", "无输出文件"))
                return

            custom = opts.get("output_mode") == "custom" and opts.get("output_dir")
            if custom:
                target = Path(str(opts["output_dir"]))
                target.mkdir(parents=True, exist_ok=True)
            else:
                base = source.parent / f"{source.name}_bil"
                target = base
                index = 1
                while target.exists():
                    target = base.parent / f"{base.name}({index})"
                    index += 1
                target.mkdir(parents=True, exist_ok=True)
            out_dir = Path(result.get("output") or "")
            overwrite = opts.get("duplicates") == "overwrite"

            moves: List[Tuple[Path, Path]] = []
            for item in produced:
                try:
                    rel = item.relative_to(out_dir) if str(out_dir) else Path(item.name)
                except ValueError:
                    rel = Path(item.name)
                dest = target / rel
                if dest.exists():
                    if overwrite:
                        try:
                            dest.unlink()
                        except OSError:
                            pass
                    else:
                        stem, suffix = os.path.splitext(dest.name)
                        n = 1
                        while dest.exists():
                            dest = dest.parent / f"{stem} ({n}){suffix}"
                            n += 1
                dest.parent.mkdir(parents=True, exist_ok=True)
                moves.append((item, dest))

            def one(pair):
                src, dst = pair
                shutil.move(str(src), str(dst))
                return dst

            delivered = self._parallel_io(moves, one)
            self.ui_q.put(("plugin_row_output", name, iid, str(target)))
            self.ui_q.put(("plugin_log", name, f"已整理 {len(delivered)} 个文件：{target}"))
            if not status_ok:
                for line in (result.get("log") or [])[-30:]:
                    self.ui_q.put(("plugin_log", name, str(line)))
            self.ui_q.put(("plugin_row_status", name, iid, "成功", f"{len(delivered)} 个文件"))
            self.ui_q.put(("bil_status", "整理完成", 100))
        except Exception as exc:  # noqa: BLE001
            self.ui_q.put(("plugin_log", name, f"整理异常：{source.name} - {exc}"))
            self.ui_q.put(("plugin_row_status", name, iid, "失败", str(exc)[:120]))
        finally:
            # 收尾前把最后一份状态交给主线程，避免 800ms 轮询漏掉尾部日志。
            if workdir:
                try:
                    data = json.loads((Path(workdir) / "status.json").read_text(
                        encoding="utf-8"))
                    if isinstance(data, dict):
                        self.ui_q.put(("bil_status_data", name, data))
                except (OSError, ValueError):
                    pass
            if ctx is not None:
                ctx["current_work"] = ""
            self._cleanup_plugin_work(workdir)

    def _set_plugin_button(self, name: str, text: str) -> None:
        ctx = self.plugin_pages.get(name)
        btn = ctx.get("toggle_btn") if ctx else None
        if btn is not None and btn.winfo_exists():
            btn.configure(text=text)

    def _add_plugin_queue(self, paths: List[str]) -> None:
        name = self.cmb_plugin_select.get()
        ctx = self.plugin_pages.get(name)
        if not ctx or ctx.get("kind") == "default":
            self.log("插件队列：请先在下拉框选择具体插件，再拖入文件")
            return
        tree = ctx["tree"]
        added = 0
        if ctx.get("kind") == "bil":
            # bil 处理的是「缓存文件夹」本身，不能像压缩包那样展开成文件。
            entries: list = []
            for raw in paths:
                path = Path(clean_path_text(str(raw)))
                if not path.exists():
                    self._plugin_log(name, f"忽略：路径不存在 -> {path}")
                    continue
                if not path.is_dir() and path.name.lower() != "entry.json":
                    self._plugin_log(name, f"忽略：请拖入缓存文件夹或 entry.json -> {path.name}")
                    continue
                entries.append((path, "folder"))
        else:
            entries = self._expand_dropped(paths)
        for path, _mode in entries:
            iid = f"p{time.time_ns()}_{added}"
            tree.insert("", "end", iid=iid, values=(path.name, "排队中", ""))
            ctx["row_info"][iid] = {"src": path, "output": None, "status": "pending"}
            added += 1
        if added:
            self._plugin_log(name, f"已加入插件队列：{added} 个文件")
            self._process_plugin_queue(name)  # 拖入后默认直接开始

    def _clear_plugin_queue(self, name: str | None = None) -> None:
        name = name or self.cmb_plugin_select.get()
        ctx = self.plugin_pages.get(name)
        if not ctx or "tree" not in ctx:
            return
        ctx["stop"] = True
        ctx["paused"] = False
        if ctx.get("kind") == "bil" and ctx.get("current_work"):
            self._write_bil_control(Path(ctx["current_work"]) / "control.json", "stop")
        for iid in ctx["tree"].get_children():
            ctx["tree"].delete(iid)
        ctx["row_info"].clear()
        ctx["done"].clear()
        self._set_plugin_button(name, "开始")
        self._plugin_log(name, "队列已清空")

    def _toggle_plugin_queue(self, name: str | None = None) -> None:
        name = name or self.cmb_plugin_select.get()
        ctx = self.plugin_pages.get(name)
        if not ctx or "tree" not in ctx:
            return
        if not ctx.get("processing"):
            self._process_plugin_queue(name)
        elif not ctx.get("paused"):
            ctx["paused"] = True
            self._set_plugin_button(name, "继续")
            self._plugin_log(name, "已暂停（当前文件处理完后停下）")
            if ctx.get("kind") == "bil" and ctx.get("current_work"):
                self._write_bil_control(Path(ctx["current_work"]) / "control.json", "pause")
        else:
            ctx["paused"] = False
            self._set_plugin_button(name, "暂停")
            self._plugin_log(name, "已继续")
            if ctx.get("kind") == "bil" and ctx.get("current_work"):
                self._write_bil_control(Path(ctx["current_work"]) / "control.json", "resume")

    def _process_plugin_queue(self, name: str | None = None) -> None:
        name = name or self.cmb_plugin_select.get()
        ctx = self.plugin_pages.get(name)
        if not ctx or "tree" not in ctx or ctx.get("processing"):
            return
        if not ctx["tree"].get_children():
            return
        ctx["processing"] = True
        ctx["paused"] = False
        ctx["stop"] = False
        ctx["done"] = set()
        self._set_plugin_button(name, "暂停")
        # 关键：所有 UI 值必须在主线程拍快照，worker 只读普通值。
        snapshot = self._plugin_ui_snapshot(ctx.get("kind"))

        def worker() -> None:
            try:
                while not ctx.get("stop"):
                    while ctx.get("paused") and not ctx.get("stop"):
                        time.sleep(0.1)
                    if ctx.get("stop"):
                        break
                    pending = [iid for iid in ctx["tree"].get_children()
                               if iid not in ctx["done"]]
                    if not pending:
                        break
                    iid = pending[0]
                    info = ctx["row_info"].get(iid)
                    if not info:
                        ctx["done"].add(iid)
                        continue
                    source = info["src"]
                    self.ui_q.put(("plugin_log", name, f"处理：{source.name}"))
                    if ctx.get("kind") == "restoreab":
                        succeeded = False
                        for pwd in self._plugin_candidate_passwords(
                                source, snapshot.get("password")):
                            result = self._run_plugin_on_copy(
                                ctx["plugin"], source, pwd)
                            if result.get("ok"):
                                self._deliver_restoreab_result(
                                    name, source, result, iid,
                                    display_password(pwd))
                                succeeded = True
                                break
                            self._cleanup_plugin_work(result.get("workdir", ""))
                        if not succeeded:
                            self.ui_q.put(("plugin_log", name,
                                           f"失败：{source.name}（所有密码均失败）"))
                            self.ui_q.put(("plugin_row_status", name, iid,
                                           "失败", "密码失败"))
                    elif ctx.get("kind") == "apate":
                        self._run_apate_flow(name, ctx["plugin"], source, iid,
                                             snapshot.get("apate_mode", ""))
                    elif ctx.get("kind") == "bil":
                        self._run_bil_flow(name, ctx["plugin"], source, iid,
                                           dict(snapshot.get("bil") or {}))
                    else:
                        result = self._run_plugin_on_copy(ctx["plugin"], source, "")
                        status = "成功" if result.get("ok") else "失败"
                        self.ui_q.put(("plugin_row_status", name, iid, status,
                                       result.get("error", "")))
                    ctx["done"].add(iid)
            finally:
                ctx["processing"] = False
                ctx["paused"] = False
                self.ui_q.put(("plugin_button", name, "开始"))

        threading.Thread(target=worker, name="plugin-page-worker", daemon=True).start()

    # ---- restoreab 专用密码（与优先规则联动）----
    def _restoreab_installed(self) -> bool:
        return any("restoreab" in info["path"].name.lower()
                   for info in self._scan_plugin_infos())

    def _ensure_restoreab_rule(self) -> None:
        if not self._restoreab_installed():
            return
        path = self.settings.priority_rules_file
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            text = path.read_text(encoding="utf-8-sig") if path.is_file() else ""
            lines = text.splitlines()
            for line in lines:
                item = line.strip().lstrip("\ufeff").replace("：", ":")
                parts = item.split(":", 2)
                if len(parts) == 3 and parts[0] == "文件" and parts[1] == "restoreab":
                    return
            if lines and lines[-1].strip():
                lines.append("")
            lines.append("# restoreab 插件专用密码（可在插件面板修改）")
            lines.append("文件:restoreab:coop")
            path.write_text("\n".join(lines) + "\n", encoding="utf-8")
        except OSError:
            pass

    def _read_restoreab_password(self) -> str:
        path = self.settings.priority_rules_file
        try:
            if not path.is_file():
                return ""
            for line in path.read_text(encoding="utf-8-sig").splitlines():
                item = line.strip().lstrip("\ufeff").replace("：", ":")
                parts = item.split(":", 2)
                if len(parts) == 3 and parts[0] == "文件" and parts[1] == "restoreab":
                    return parts[2].strip()
        except OSError:
            pass
        return ""

    def _load_plugin_password_from_rule(self) -> None:
        if not hasattr(self, "var_plugin_password"):
            return
        value = self._read_restoreab_password()
        entry_ok = (getattr(self, "ent_plugin_password", None) is not None
                    and self.ent_plugin_password.winfo_exists())
        if value == self.var_plugin_password.get():
            if entry_ok:
                self.ent_plugin_password.icursor("end")
            return
        self._setting_plugin_password = True
        try:
            self.var_plugin_password.set(value)
            if entry_ok:
                self.ent_plugin_password.icursor("end")
        finally:
            self._setting_plugin_password = False

    def _on_plugin_password_changed(self, *_args) -> None:
        if getattr(self, "_setting_plugin_password", False):
            return
        path = self.settings.priority_rules_file
        password = self.var_plugin_password.get()
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            text = path.read_text(encoding="utf-8-sig") if path.is_file() else ""
            lines = text.splitlines()
            replaced = False
            for index, line in enumerate(lines):
                item = line.strip().lstrip("\ufeff").replace("：", ":")
                parts = item.split(":", 2)
                if len(parts) == 3 and parts[0] == "文件" and parts[1] == "restoreab":
                    lines[index] = f"文件:restoreab:{password}"
                    replaced = True
                    break
            if not replaced and self._restoreab_installed():
                if lines and lines[-1].strip():
                    lines.append("")
                lines.append("文件:restoreab:" + password)
            path.write_text("\n".join(lines) + "\n", encoding="utf-8")
        except OSError:
            pass
        panel = getattr(self, "settings_panel", None)
        if panel is not None and getattr(panel, "var_priority_rules", None) and panel.var_priority_rules.get():
            panel._reload_rules_text()

    def _apply_bil_status(self, ctx: dict, data: dict) -> None:
        """主线程：把一份状态快照反映到进度条、状态文字与增量日志。"""
        try:
            done = int(data.get("done") or 0)
            total = int(data.get("total") or 0)
        except (TypeError, ValueError):
            done, total = 0, 0
        pct = int(done * 100 / total) if total else 0
        state = str(data.get("state") or "running")
        label = {"paused": "已暂停", "stopping": "正在中断", "pausing": "正在暂停",
                 "done": "整理完成"}.get(state, "处理中")
        var = getattr(self, "bil_status_var", None)
        if var is not None:
            var.set(f"{label}  {done}/{total or '?'} 项")
        bar = getattr(self, "bil_progress", None)
        if bar is not None and bar.winfo_exists():
            bar.configure(value=pct)
        logs = data.get("logs") or []
        seen = int(ctx.get("status_lines") or 0)
        if len(logs) > seen:
            for line in logs[seen:]:
                self._plugin_log(ctx["plugin"], str(line))
            ctx["status_lines"] = len(logs)

    def _poll_bil_status(self) -> None:
        """读适配器写出的状态文件：实时进度 + 增量日志（纯文件通道，跨进程可靠）。"""
        for ctx in self.plugin_pages.values():
            if ctx.get("kind") != "bil" or not ctx.get("current_work"):
                continue
            path = Path(ctx["current_work"]) / "status.json"
            try:
                data = json.loads(path.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                continue
            if isinstance(data, dict):
                self._apply_bil_status(ctx, data)
            break

    def _periodic_plugin_refresh(self) -> None:
        if self._shutdown.is_set():
            return
        if self._plugin_side_visible and not self._plugin_side_collapsed:
            self._refresh_failed_list()
        self._poll_bil_status()
        self.root.after(800, self._periodic_plugin_refresh)

    # ---------------- 插件调用：始终复制副本 ----------------
    @staticmethod
    def _plugin_python() -> str:
        if not getattr(sys, "frozen", False):
            return sys.executable
        return shutil.which("py") or shutil.which("python") or sys.executable

    @staticmethod
    def _plugin_entry_name(manifest: dict) -> str:
        """入口可以是 adapter.py（外部 Python）或 exe（插件自带运行时）。"""
        return str(manifest.get("entrypoint") or "adapter.py")

    @staticmethod
    def _find_entry_file(root: Path, entry_name: str) -> Path | None:
        candidates = [root / entry_name]
        try:
            for child in root.iterdir():
                if child.is_dir():
                    candidates.append(child / entry_name)
        except OSError:
            pass
        return next((c for c in candidates if c.is_file()), None)

    def _find_plugin_adapter(self, name: str) -> Path | None:
        for info in self._scan_plugin_infos():
            manifest = info["manifest"]
            if manifest.get("name") != name:
                continue
            path = info["path"]
            entry_name = self._plugin_entry_name(manifest)
            if path.is_dir():
                entry = self._find_entry_file(path, entry_name)
                return entry
            if path.suffix.lower() == ".zip":
                return path
        return None

    def _run_plugin_on_copy(self, plugin_name: str, source: Path,
                            password: str = "",
                            options: Optional[dict] = None,
                            on_workdir: Optional[Callable[[str], None]] = None) -> dict:
        """插件只处理临时副本，绝不改动原文件。"""
        adapter = self._find_plugin_adapter(plugin_name)
        if adapter is None:
            return {"ok": False, "error": f"未找到插件适配器：{plugin_name}"}
        timeout = 60.0
        entry_name = "adapter.py"
        for info in self._scan_plugin_infos():
            if info["manifest"].get("name") == plugin_name:
                entry_name = self._plugin_entry_name(info["manifest"])
                try:
                    timeout = max(1.0, min(3600.0,
                                           float(info["manifest"].get("timeout_ms", 60000)) / 1000))
                except (TypeError, ValueError):
                    pass
                break
        tmp_root = Path(self.settings.dir) / "tmp"
        tmp_root.mkdir(parents=True, exist_ok=True)
        work = Path(tempfile.mkdtemp(prefix="plugin_work_", dir=str(tmp_root)))
        if on_workdir is not None:
            try:
                on_workdir(str(work))
            except Exception:  # noqa: BLE001 - 通知失败不影响插件执行
                pass
        try:
            src_copy = work / source.name
            if source.is_dir():
                shutil.copytree(source, src_copy, symlinks=True)
            else:
                shutil.copy2(source, src_copy)
            adapter_dir = work / "plugin"
            adapter_dir.mkdir(exist_ok=True)
            if adapter.suffix.lower() == ".zip":
                with zipfile.ZipFile(adapter) as zf:
                    zf.extractall(adapter_dir)
                entry = self._find_entry_file(adapter_dir, entry_name)
            else:
                # 目录形态插件：整目录带过去（含适配器依赖、ffmpeg 等二进制）。
                # 大文件优先硬链接，失败再回退复制；__pycache__ 不搬。
                for item in adapter.parent.iterdir():
                    if item.name == "__pycache__":
                        continue
                    dest = adapter_dir / item.name
                    if item.is_dir():
                        shutil.copytree(item, dest)
                    else:
                        try:
                            os.link(item, dest)
                        except OSError:
                            shutil.copy2(item, dest)
                entry = self._find_entry_file(adapter_dir, entry_name)
            if entry is None or not entry.is_file():
                return {"ok": False, "error": f"插件包缺少入口：{entry_name}",
                        "workdir": str(work)}
            # %WORKDIR% 让插件可以把状态/控制文件放进本次临时目录，主程序
            # 无需预知 work 路径就能做实时进度与暂停/中断。
            resolved = {}
            for key, value in (options or {}).items():
                if isinstance(value, str):
                    value = value.replace("%WORKDIR%", str(work))
                resolved[key] = value
            req = json.dumps({
                "action": "reveal",
                "path": str(src_copy),
                "output": str(work / "output"),
                "password": password,
                "options": resolved,
            }, ensure_ascii=False)
            if entry.suffix.lower() == ".py":
                cmd = [self._plugin_python(), "-X", "utf8", str(entry), "--serve"]
            else:
                # 双模插件 exe：带 --serve 进从机模式（双击才是独立 GUI 主机）
                cmd = [str(entry), "--serve"]
            # 静默：Windows 下不弹控制台黑框（py 解释器与 console exe 都需要）
            flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
            proc = subprocess.run(
                cmd,
                input=req, text=True, capture_output=True, encoding="utf-8",
                timeout=timeout, creationflags=flags,
            )
            try:
                res = json.loads(proc.stdout)
            except (ValueError, TypeError):
                res = {"ok": False, "error": proc.stderr.strip() or "插件返回格式错误"}
            res["workdir"] = str(work)
            res["source_copy"] = str(src_copy)
            return res
        except Exception as exc:
            return {"ok": False, "error": str(exc), "workdir": str(work)}

    def _run_plugin_on_selected(self) -> None:
        if not self._plugin_side_visible:
            return
        plugin = self.cmb_plugin_select.get()
        if not plugin or plugin == "默认":
            messagebox.showinfo("提示", "请先选择一个插件。", parent=self.root)
            return
        selected_list = self.tree.selection_get()
        selected = selected_list[0] if selected_list else ""
        if not selected or selected not in self._data_hack():
            messagebox.showinfo("提示", "请先在队列里选中一个失败/跳过的项目。", parent=self.root)
            return
        info = self._row_info.get(selected)
        if not info or not info.get("src"):
            messagebox.showinfo("提示", "该行没有可处理的源文件。", parent=self.root)
            return
        self.log(f"插件处理（副本）：{plugin} -> {info['src'].name}")
        password = self.var_plugin_password.get() if "restoreab" in plugin.lower() else ""
        result = self._run_plugin_on_copy(plugin, Path(info["src"]), password)
        if result.get("ok"):
            self.log(f"插件输出：{result.get('output', '')}（临时目录：{result.get('workdir', '')}）")
        else:
            self.log(f"插件失败：{result.get('error', '未知错误')}")

    def _data_hack(self) -> dict:
        """兼容 CanvasTreeView 内部数据，供选中项校验。"""
        return getattr(self.tree, "_data", {})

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
        # ---- 右侧插件面板（默认隐藏，启用插件后显示）----
        self._build_plugin_side_panel(root)

        # ---- 正常模式的所有控件都挂在这个容器里，方便整体切换成悬浮球 ----
        self.main_container = ttk.Frame(root)
        self.main_container.pack(side="left", fill="both", expand=True)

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
        self.btn_settings = tk.Button(top, text="⚙ 设置", command=self.toggle_settings_panel, **btn_kw)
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

        # ---- 设置面板（默认收起，点击按钮展开） ----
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

        self.tree = CanvasTreeView(mid, height=8)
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
        # 右键：Windows 风格菜单
        self.tree.bind("<Button-3>", self._on_queue_right_click)
        # 单选/多选、长按拖出、快捷键
        self.tree.bind("<Button-1>", self._on_queue_button1)
        self.tree.bind("<B1-Motion>", self._on_queue_motion)
        self.tree.bind("<ButtonRelease-1>", self._on_queue_button_release)
        self.tree.bind("<Control-a>", self._on_queue_select_all)
        self.tree.bind("<Control-c>", self._on_queue_copy)
        self.tree.bind("<Control-x>", self._on_queue_cut)
        self.tree.bind("<Control-v>", self._on_queue_paste)
        self.tree.bind("<Delete>", self._on_queue_delete_key)
        root.bind("<Delete>", self._on_root_delete)

        # ---- 日志 ----
        log_frame = ttk.LabelFrame(holder, text=" 运行日志 ", padding=4)
        log_frame.pack(fill="both", expand=True, padx=10, pady=(0, 6))
        self.log_frame = log_frame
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
        self.log_view = CanvasLogView(log_frame, height=10)
        self.log_view.configure(state="disabled")
        self.log_view.pack(fill="both", expand=True)

        # ---- 底部 ----
        bottom = ttk.Frame(holder, padding=(10, 0, 10, 10))
        bottom.pack(fill="x")
        self.bottom_frame = bottom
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
        """展开/收起内嵌的设置面板（展开时临时隐藏队列和日志）。"""
        if self._settings_panel_visible:
            self.settings_panel_holder.pack_forget()
            self.mid_frame.pack(
                fill="both", expand=True, padx=10, pady=(4, 6),
                before=self.bottom_frame,
            )
            self.log_frame.pack(
                fill="both", expand=True, padx=10, pady=(0, 6),
                before=self.bottom_frame,
            )
            self._settings_panel_visible = False
            self.btn_settings.configure(text="⚙ 设置")
            self._sync_scrollbar()
            return
        if self.settings_panel is None:
            self.settings_panel = SettingsPanel(
                self.settings_panel_holder, self, on_close=self.toggle_settings_panel
            )
            self.settings_panel.pack(fill="both", expand=True)
        else:
            self.settings_panel._reload_text()
            self.settings_panel._reload_rules_text()
            if self.settings_panel.var_plugin.get():
                self.settings_panel._scan_plugins()
        self.settings_panel_holder.pack(
            fill="both", expand=True, padx=10, pady=(0, 6),
            before=self.mid_frame,  # 插在按钮行下方、队列区上方
        )
        self.mid_frame.pack_forget()
        self.log_frame.pack_forget()
        self._settings_panel_visible = True
        self.btn_settings.configure(text="⚙ 设置（收起）")
        self._sync_scrollbar()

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

    def _on_activate_request(self, paths: List[str]) -> None:
        """单实例：第二个实例请求置前（在窗口过程线程里调用）。"""
        self.ui_q.put(("activate", list(paths)))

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

    def _plugin_drop_target(self) -> str:
        """当前鼠标是否落在可用的具体插件页上，返回插件名。"""
        if not self._plugin_side_visible or self._plugin_side_collapsed:
            return ""
        if not self._drop_over_plugin_panel():
            return ""
        name = self.cmb_plugin_select.get()
        return "" if not name or name == "默认" else name

    def _set_plugin_drop_hint(self, active: bool) -> None:
        label = getattr(self, "plugin_title_label", None)
        if label is None or not label.winfo_exists():
            return
        label.configure(text="松开以加入插件队列" if active else "插件面板")

    def _drop_over_plugin_panel(self) -> bool:
        """判断这次拖放是否落在右侧插件面板。"""
        if not self._plugin_side_visible or not self.plugin_side.winfo_ismapped():
            return False
        try:
            px, py = self.root.winfo_pointerxy()
            widget = self.plugin_side
            left, top = widget.winfo_rootx(), widget.winfo_rooty()
            right = left + widget.winfo_width()
            bottom = top + widget.winfo_height()
            return left <= px <= right and top <= py <= bottom
        except tk.TclError:
            return False

    def _handle_drop(self, paths: List[str]) -> None:
        """拖放总入口：哈希区记哈希，插件面板进插件队列，其余照常解压。"""
        if not paths:
            return
        if self._drop_over_filter_panel():
            self.settings_panel.record_paths(paths)
            return
        if self._drop_over_plugin_panel():
            self._add_plugin_queue(paths)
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
        if status in ("success", "成功") and output is not None:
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
        if status in ("success", "成功") and output is not None:
            # 解压成功：落点是单文件 → 开文件；多文件/文件夹 → 开文件夹
            out = Path(output)
            is_file = out.is_file()
            target = file_path if is_file else folder_path
        else:
            # 未解压 / 处理中 / 失败 / 跳过 / 取消：打开原包；
            # 若队列项是文件夹（如 bil 缓存目录），就打开它所在的文件夹
            target = file_path or folder_path
        what = "文件" if target and Path(target).is_file() else "文件夹"
        if target is None or not self._os_open(target):
            name = self.tree.item(iid, "values")[0] if self.tree.exists(iid) else "该项"
            messagebox.showinfo("无法打开", f"找不到可打开的{what}：\n{name}", parent=self.root)

    def _on_queue_right_click(self, event) -> str:  # noqa: ANN001
        """右键：Windows 风格文件菜单。"""
        iid = self._identify_row(event)
        if not iid:
            return "break"
        if iid not in self.tree.selection_get():
            self.tree.selection_set(iid)
        file_path, folder_path = self._row_paths(iid)
        menu = tk.Menu(self.root, tearoff=0)
        menu.add_command(label="打开文件",
                         command=lambda: self._menu_open(iid, "file"),
                         state="normal" if file_path else "disabled")
        menu.add_command(label="打开文件夹",
                         command=lambda: self._menu_open(iid, "folder"),
                         state="normal" if folder_path else "disabled")
        menu.add_separator()
        plugin_menu = tk.Menu(menu, tearoff=0)
        plugin_infos = self._scan_plugin_infos()
        plugin_enabled = bool(self.settings.data.get("plugin_enable", False))
        plugin_ready = (plugin_enable and self._plugin_side_visible
                        and not self._plugin_side_collapsed)
        for info in plugin_infos:
            pname = info["manifest"].get("name", info["path"].stem)
            state = "normal" if plugin_ready and pname in self.plugin_pages else "disabled"
            plugin_menu.add_command(
                label=pname, state=state,
                command=lambda n=pname: self._use_plugin_on_selected(n))
        if not plugin_infos:
            plugin_menu.add_command(label="未安装插件", state="disabled")
        menu.add_cascade(label="使用插件", menu=plugin_menu)
        menu.add_separator()
        menu.add_command(label="复制", command=lambda: self._copy_selected(False))
        menu.add_command(label="剪切", command=lambda: self._copy_selected(True))
        menu.add_command(label="删除", command=self._delete_selected)
        menu.add_command(label="属性", command=self._properties_selected)
        try:
            menu.tk_popup(event.x_root, event.y_root)
        finally:
            menu.grab_release()
        return "break"

    def _use_plugin_on_selected(self, name: str) -> None:
        paths = self._selected_target_paths()
        if not paths:
            return
        self.cmb_plugin_select.set(name)
        self._on_plugin_page_changed()
        self._add_plugin_queue([str(p) for p in paths])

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

    # ---- Windows 风格选择 / 拖出 / 右键 / 快捷键 ----
    def _operation_path_for_iid(self, iid: str) -> Optional[Path]:
        info = self._row_info.get(iid, {})
        if info.get("status") in ("success", "成功") and info.get("output"):
            out = Path(info["output"])
            if out.exists():
                return out
        src = info.get("src")
        if src is not None:
            path = Path(src)
            return path if path.exists() else None
        return None

    def _selected_iids(self):
        return self.tree.selection_get()

    def _selected_target_paths(self) -> List[Path]:
        paths = []
        for iid in self._selected_iids():
            path = self._operation_path_for_iid(iid)
            if path is not None:
                paths.append(path)
        return paths

    def _on_queue_button1(self, event) -> None:  # noqa: ANN001
        self.tree.focus_set()
        iid = self._identify_row(event)
        if iid:
            if event.state & 0x0001:  # Shift
                anchor = self.tree.row_at(getattr(self.tree, "_last_index", -1)) or iid
                self.tree.select_range(anchor, iid)
            elif event.state & 0x0004:  # Ctrl
                self.tree.selection_toggle(iid)
            else:
                if iid not in self.tree.selection_get():
                    self.tree.selection_set(iid)
                self.tree._last_index = self.tree.index_of(iid)
        else:
            self.tree.selection_set("")
        self._queue_drag_state = {
            "x": event.x_root, "y": event.y_root, "started": False}

    # ---- 拖出软件界面：同盘移动、跨盘复制 ----
    def _ensure_external_drag(self, paths: List[Path], x: int, y: int) -> None:
        ext = getattr(self, "_ext_drag", None)
        if ext is None:
            tip = tk.Toplevel(self.root)
            tip.overrideredirect(True)
            try:
                tip.attributes("-topmost", True)
                tip.attributes("-alpha", 0.92)
            except tk.TclError:
                pass
            label = tk.Label(tip, text="", font=FONT_PLUGIN, bg="#f2f7ff",
                             fg="#204a87", relief="solid", bd=1, padx=10, pady=6)
            label.pack()
            ext = {"tip": tip, "label": label, "paths": list(paths),
                   "target": None}
            self._ext_drag = ext
            self._drag_dir_cache = {}  # 本次拖动的落点解析缓存（按顶层 HWND）
        ext["paths"] = list(paths) or ext["paths"]
        top, cls = _drop_hit(x, y)
        cache = getattr(self, "_drag_dir_cache", None)
        if cache is None:
            cache = {}
            self._drag_dir_cache = cache
        if top in cache:
            folder = cache[top]
        else:
            # 只对每个窗口解析一次，避免 motion 里反复启动 PowerShell
            folder = _drop_target_dir_at(x, y)
            cache[top] = folder
        if cls in ("Progman", "WorkerW"):
            hint = "桌面"
        elif cls in ("CabinetWClass", "ExploreWClass"):
            hint = folder.name if folder else "资源管理器窗口"
        else:
            hint = "目标文件夹"
        if folder is not None:
            same = all(_drive_of(p) == _drive_of(folder) for p in ext["paths"])
            action = "移动" if same else "复制"
        else:
            action = "移动/复制"
        ext["target"] = folder
        ext["label"].configure(
            text=f"{action} {len(ext['paths'])} 个项目 → {hint}")
        ext["tip"].geometry(f"+{int(x) + 16}+{int(y) + 16}")

    def _stop_external_drag(self) -> None:
        ext = getattr(self, "_ext_drag", None)
        if ext is not None:
            try:
                ext["tip"].destroy()
            except tk.TclError:
                pass
            self._ext_drag = None

    def _finish_external_drag(self, x: int, y: int, ext: dict,
                              tree, row_info: dict) -> None:
        """松开在软件外：解析落点后按盘符规则执行，后台线程搬运不卡界面。"""
        # 优先复用拖动过程中已解析并显示在拖影上的落点，保证"显示=实际执行"
        target = ext.get("target")
        if target is None:
            target = _drop_target_dir_at(x, y)
        if target is None:
            from tkinter import filedialog
            choice = filedialog.askdirectory(parent=self.root,
                                            title="拖放目标：请选择文件夹")
            if not choice:
                self.log("拖放已取消：未识别到可放置的文件夹")
                return
            target = Path(choice)
        paths = list(ext["paths"])
        self.log(f"拖出中：{len(paths)} 个项目 → {target}（同盘移动 / 跨盘复制）")

        def work() -> None:
            results, errors = transfer_paths(paths, target)
            self.ui_q.put(("drag_done", str(target), results, errors,
                           tree, row_info))

        threading.Thread(target=work, name="queue-drag-transfer", daemon=True).start()

    def _remove_queue_iids(self, iids, tree=None, row_info=None) -> int:
        """只移动队列信息（删行），不动磁盘文件；活动中的任务不动。"""
        tree = tree or self.tree
        row_info = self._row_info if row_info is None else row_info
        removed = 0
        for iid in iids:
            if not tree.exists(iid):
                continue
            values = tree.item(iid, "values")
            status = str(values[1]) if len(values) > 1 else ""
            if status in ("排队中", "处理中"):
                continue  # 已投递给 worker，删行会造成"行没了但仍在解压"
            info = row_info.get(iid) or {}
            src = info.get("src")
            tree.delete(iid)
            row_info.pop(iid, None)
            if src is not None:
                self._release_path(Path(src))
            removed += 1
        return removed

    def _on_queue_motion(self, event) -> None:  # noqa: ANN001
        state = getattr(self, "_queue_drag_state", None)
        if not state:
            return
        if not state.get("started"):
            if abs(event.x_root - state["x"]) + abs(event.y_root - state["y"]) < 8:
                return
            state["started"] = True
            # 已投递给 worker 的"排队中/处理中"项不参与拖动，否则行与磁盘
            # 文件会不同步（行被移走、解压任务却还在跑）。
            pairs = []
            for iid in self._selected_iids():
                values = self.tree.item(iid, "values")
                status = str(values[1]) if len(values) > 1 else ""
                if status in ("排队中", "处理中"):
                    continue
                path = self._operation_path_for_iid(iid)
                if path is not None:
                    pairs.append((iid, path))
            state["iids"] = tuple(i for i, _ in pairs)
            state["paths"] = [p for _, p in pairs]
        self._set_plugin_drop_hint(bool(self._plugin_drop_target()))
        paths = state.get("paths") or []
        top, _cls = _drop_hit(event.x_root, event.y_root)
        own = _top_level_hwnd(self.root)
        if paths and top and top != own and not self._plugin_drop_target():
            self._ensure_external_drag(paths, event.x_root, event.y_root)
        else:
            self._stop_external_drag()

    def _on_queue_button_release(self, event) -> None:  # noqa: ANN001
        state = getattr(self, "_queue_drag_state", None)
        ext = getattr(self, "_ext_drag", None)
        if state and state.get("started"):
            paths = state.get("paths") or []
            iids = list(state.get("iids") or ())
            name = self._plugin_drop_target()
            if ext is not None and paths:
                self._finish_external_drag(event.x_root, event.y_root, ext,
                                           self.tree, self._row_info)
            elif name and paths:
                # 软件内：只把队列信息搬到插件队列，磁盘文件一律不动
                self.cmb_plugin_select.set(name)
                self._on_plugin_page_changed()
                self._add_plugin_queue([str(p) for p in paths])
                moved = self._remove_queue_iids(iids)
                self.log(f"已把 {moved} 条队列信息移到插件「{name}」"
                         f"（源文件/文件夹未移动）")
        self._stop_external_drag()
        self._set_plugin_drop_hint(False)
        self._queue_drag_state = None

    def _on_queue_select_all(self, event=None) -> str:  # noqa: ANN001
        self.tree.select_all()
        return "break"

    def _copy_selected(self, cut: bool = False) -> None:
        paths = self._selected_target_paths()
        if paths and _set_clipboard_files(paths, cut=cut):
            self.log(f"已{'剪切' if cut else '复制'} {len(paths)} 个项目到剪贴板")
        else:
            self.log("没有可复制的项目")

    def _on_queue_copy(self, event=None) -> str:  # noqa: ANN001
        self._copy_selected(False)
        return "break"

    def _on_queue_cut(self, event=None) -> str:  # noqa: ANN001
        self._copy_selected(True)
        return "break"

    def _paste_target_dir(self) -> Optional[Path]:
        selected = self.tree.selection_get()
        if selected:
            path = self._operation_path_for_iid(selected[0])
            if path is not None:
                return path if path.is_dir() else path.parent
        from tkinter import filedialog
        choice = filedialog.askdirectory(parent=self.root, title="粘贴到文件夹")
        return Path(choice) if choice else None

    def _on_queue_paste(self, event=None) -> str:  # noqa: ANN001
        sources = _get_clipboard_files()
        if not sources:
            self.log("剪贴板中没有文件")
            return "break"
        target_dir = self._paste_target_dir()
        if target_dir is None or not target_dir.is_dir():
            return "break"
        cut = _clipboard_is_cut()
        done = 0
        for src in sources:
            if not src.exists():
                continue
            dst = target_dir / src.name
            if dst.exists():
                if not messagebox.askyesno("同名文件", f"目标已存在：{dst.name}\n覆盖吗？",
                                           parent=self.root):
                    continue
                if dst.is_dir():
                    shutil.rmtree(dst)
                else:
                    dst.unlink()
            try:
                if cut:
                    shutil.move(str(src), str(dst))
                elif src.is_dir():
                    shutil.copytree(src, dst)
                else:
                    shutil.copy2(src, dst)
                done += 1
            except (OSError, shutil.Error):
                pass
        self.log(f"已粘贴 {done} 个项目到：{target_dir}")
        if cut:
            self._clear_system_clipboard()
        return "break"

    @staticmethod
    def _clear_system_clipboard() -> None:
        if os.name != "nt":
            return
        try:
            user32, _kernel32 = _win32_clipboard_apis()
            if user32.OpenClipboard(0):
                user32.EmptyClipboard()
                user32.CloseClipboard()
        except Exception:
            pass

    def _delete_selected(self) -> None:
        paths = self._selected_target_paths()
        if not paths:
            self.log("没有可删除的项目")
            return
        ok, fail = _delete_paths(paths, recycle=bool(self.settings.recycle_bin))
        self.log(f"已删除 {ok} 个项目，失败 {fail} 个")
        for iid in list(self._selected_iids()):
            if self.tree.exists(iid):
                self.tree.delete(iid)
                self._row_info.pop(iid, None)
        self._refresh_stats()

    def _on_queue_delete_key(self, event=None) -> str:  # noqa: ANN001
        self._delete_selected()
        return "break"

    def _on_root_delete(self, event=None) -> None:  # noqa: ANN001
        """焦点在队列树时，Delete 快速删除（树自身绑定会 break，不会到这里）。"""
        try:
            focused = self.root.focus_get()
        except tk.TclError:
            return
        trees = [self.tree] + [p.get("tree") for p in self.plugin_pages.values()
                               if p.get("tree") is not None]
        if focused in trees:
            self._delete_selected()

    def _properties_selected(self) -> None:
        paths = self._selected_target_paths()
        if not paths:
            return
        for path in paths[:10]:
            _show_properties(path)

    def _ensure_mod_dir(self) -> None:
        """插件开启且用户添加文件时才创建 mod 目录；默认启动绝不创建。"""
        folder = Path(self.settings.dir) / "mod"
        try:
            if not folder.exists():
                folder.mkdir(parents=True, exist_ok=True)
                self.log(f"已创建插件目录：{folder}")
            zips = sorted(folder.glob("*.zip")) if folder.is_dir() else []
            if zips:
                self.log(f"mod 目录发现 {len(zips)} 个插件包："
                         + "、".join(z.name for z in zips))
        except OSError as exc:
            self.log(f"插件目录不可用：{exc}")

    def add_paths(self, paths: Iterable[str]) -> None:
        paths = list(paths)
        if paths and bool(self.settings.data.get("plugin_enable", False)):
            self._ensure_mod_dir()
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
                elif kind == "activate":
                    # 单实例：另一个实例请求把本窗口置前
                    _bring_to_front(self.root)
                    paths = message[1] or []
                    if paths:
                        self._handle_drop(list(paths))
                elif kind == "plugin_button":
                    self._set_plugin_button(message[1], message[2])
                elif kind == "plugin_log":
                    self._plugin_log(message[1], message[2])
                elif kind == "add_plugin_archive":
                    self.add_paths([message[1]])
                elif kind == "plugin_row_status":
                    page = self.plugin_pages.get(message[1])
                    iid = message[2]
                    if page and iid in page.get("row_info", {}):
                        old = page["row_info"][iid]
                        name = old.get("src").name if old.get("src") else iid
                        tag = {"成功": "ok", "失败": "bad"}.get(message[3], "skip")
                        page["tree"].item(iid, values=(name, message[3], message[4]),
                                          tags=(tag,))
                        old["status"] = message[3]
                elif kind == "drag_done":
                    _, dest, results, errs, tree, row_info = message
                    moves = sum(1 for r in results if r[2] == "移动")
                    copies = len(results) - moves
                    self.log(f"拖出完成：移动 {moves} 项、复制 {copies} 项 → {dest}")
                    if errs:
                        self.log(f"拖放失败 {len(errs)} 项：{str(errs[0])[:120]}")
                    # 移动后不删行，而是把行的 src / output 同步到新落点，
                    # 这样双击仍能在新位置打开（用户要的"队列同步一下"）。
                    updates = {str(r[0]).lower(): r[1] for r in results
                               if r[2] == "移动"}
                    changed = 0
                    for iid, info in list(row_info.items()):
                        hit = None
                        for key in ("src", "output"):
                            value = info.get(key)
                            if value and str(value).lower() in updates:
                                hit = (key, str(value).lower())
                                break
                        if not hit:
                            continue
                        key, old = hit
                        new = updates[old]
                        self._release_path(Path(old))
                        info[key] = new
                        if key == "src":
                            out = info.get("output")
                            if (out and str(out).lower() not in updates
                                    and not Path(out).exists()):
                                info["output"] = None  # 旧落点已失效
                            if tree.exists(iid):
                                values = tree.item(iid, "values")
                                tree.item(iid, values=(new.name, *values[1:]))
                        changed += 1
                    if changed:
                        self.log(f"队列已同步到新落点：{changed} 行")
                elif kind == "bil_status_data":
                    page = self.plugin_pages.get(message[1])
                    if page is not None and isinstance(message[2], dict):
                        self._apply_bil_status(page, message[2])
                elif kind == "bil_status":
                    var = getattr(self, "bil_status_var", None)
                    if var is not None:
                        var.set(str(message[1]))
                    bar = getattr(self, "bil_progress", None)
                    if bar is not None and bar.winfo_exists():
                        bar.configure(value=int(message[2]))
                elif kind == "plugin_row_output":
                    page = self.plugin_pages.get(message[1])
                    info = page.get("row_info", {}).get(message[2]) if page else None
                    if isinstance(info, dict):
                        info["output"] = Path(message[3])
                elif kind == "plugin_queue_refresh":
                    pass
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
            self.plugin_side.pack_forget()
            self._plugin_side_visible = False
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
            self.main_container.pack(side="left", fill="both", expand=True)
            self._sync_plugin_side_panel()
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
                geo = str(self.root.geometry())
                # 插件开启时窗口被自动加宽过；保存未加宽的基准尺寸，避免下次启动累加
                if getattr(self, "_plugin_expanded", False):
                    base = str(getattr(self, "_plugin_base_geometry", "") or "")
                    if re.match(r"\d+x\d+[+-]", base):
                        geo = base
                    elif self._plugin_base_width:
                        match = re.match(r"(\d+)x(\d+)(.*)", geo)
                        if match:
                            geo = f"{self._plugin_base_width}x{match.group(2)}{match.group(3)}"
                self.settings.data["window_geometry"] = geo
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
                 on_empty_drop: Optional[Callable[[], None]] = None,
                 on_activate: Optional[Callable[[List[str]], None]] = None):
        self._on_drop = on_drop
        self._on_empty_drop = on_empty_drop or (lambda: None)
        # 单实例：第二个实例请求置前（可带拖入的文件路径）
        self._on_activate = on_activate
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

            # 注册消息：第二个实例请求把本窗口置前（可能带文件路径）
            activate_msg = user32.RegisterWindowMessageW(SINGLE_INSTANCE_MSG_NAME)

            def _proc(hwnd_, msg, wparam, lparam):
                if activate_msg and msg == activate_msg:
                    paths: List[str] = []
                    if lparam:
                        try:
                            class COPYDATASTRUCT(ctypes.Structure):
                                _fields_ = [
                                    ("dwData", ctypes.c_size_t),
                                    ("cbData", ctypes.c_ulong),
                                    ("lpData", ctypes.c_void_p),
                                ]
                            cds = ctypes.cast(ctypes.c_void_p(lparam),
                                              ctypes.POINTER(COPYDATASTRUCT)).contents
                            if cds.cbData and cds.lpData:
                                raw = ctypes.string_at(cds.lpData, cds.cbData)
                                text = raw.decode("utf-16-le", "replace")
                                paths = [x for x in text.splitlines() if x]
                        except Exception:  # noqa: BLE001
                            pass
                    try:
                        if self._on_activate:
                            self._on_activate(paths)
                    except Exception:  # noqa: BLE001
                        pass
                    return 0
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

# ---------------------------------------------------------------- 单实例
#: 命名互斥量：全局唯一，用于判断"是否已有实例在跑"。
SINGLE_INSTANCE_MUTEX = "Local\\AutoUnzip_SingleInstance_v1"
#: 自定义消息：第二个实例请求已有实例把窗口置前。
#: 用 RegisterWindowMessage 保证跨进程拿到同一个消息号。
SINGLE_INSTANCE_MSG_NAME = "AutoUnzip_BringToFront_v1"

# 模块级保存句柄，防止被 GC 释放导致互斥量提前失效
_single_instance_mutex_handle = None


def _acquire_single_instance() -> bool:
    """尝试获取单实例互斥量。返回 True=本进程是第一个实例。

    用 `Local\\` 前缀表示仅当前登录会话内有效。
    """
    global _single_instance_mutex_handle
    if os.name != "nt":
        return True
    try:
        import ctypes
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.CreateMutexW.argtypes = [wintypes.LPVOID, wintypes.BOOL,
                                          wintypes.LPCWSTR]
        kernel32.CreateMutexW.restype = wintypes.HANDLE
        handle = kernel32.CreateMutexW(None, True, SINGLE_INSTANCE_MUTEX)
        if not handle:
            return True
        # ERROR_ALREADY_EXISTS = 183 → 已有实例
        if ctypes.get_last_error() == 183:
            kernel32.CloseHandle(handle)
            return False
        _single_instance_mutex_handle = handle  # 保持引用
        return True
    except Exception:  # noqa: BLE001
        # 拿不到互斥量就当多开，别让程序起不来
        return True


def _notify_existing_instance(paths: Optional[Sequence[str]] = None) -> None:
    """通知已有实例：把窗口置前；如有拖入文件参数一并转交。"""
    if os.name != "nt":
        return
    try:
        import ctypes
        from ctypes import wintypes

        user32 = ctypes.WinDLL("user32", use_last_error=True)
        msg = user32.RegisterWindowMessageW(SINGLE_INSTANCE_MSG_NAME)
        if not msg:
            return
        payload = "\n".join(str(p) for p in (paths or []) if p)
        # WM_COPYDATA 传文件路径（跨进程安全）
        if payload:
            class COPYDATASTRUCT(ctypes.Structure):
                _fields_ = [
                    ("dwData", ctypes.c_size_t),
                    ("cbData", ctypes.c_ulong),
                    ("lpData", ctypes.c_void_p),
                ]

            buf = ctypes.create_unicode_buffer(payload)
            cds = COPYDATASTRUCT()
            cds.dwData = 1
            cds.cbData = len(payload) * 2  # UTF-16 字节数
            cds.lpData = ctypes.cast(buf, ctypes.c_void_p)
            user32.SendMessageTimeoutW(
                0xFFFF,  # HWND_BROADCAST
                msg, 0, ctypes.byref(cds),
                0x0002,  # SMTO_ABORTIFHUNG
                1500, None,
            )
        else:
            user32.PostMessageW(0xFFFF, msg, 0, 0)
    except Exception:  # noqa: BLE001
        pass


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


def _ensure_default_priority_rules(settings: SettingsStore) -> None:
    """首次运行时生成带示例与语法说明的优先规则文件（默认不启用）。"""
    path = settings.priority_rules_file
    if path.is_file():
        return
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(
            "# 优先规则：一行一条「部位:形式:密码」；# 开头为注释\n"
            "# 从上到下优先级由高到低；命中后该密码在「空密码」之后优先尝试。\n"
            "# 需要在设置面板勾选「启用优先规则」才生效。\n"
            "#\n"
            "# 部位（写中文）：\n"
            "#   文件名结尾    形式写 ~ 等，例：文件名结尾:~:888888\n"
            "#   文件名开头    例：文件名开头:报告:123456\n"
            "#   文件名包含    例：文件名包含:加密:abc\n"
            "#   后缀名        例：后缀名:zip:123456（写 *.zip 或 .zip 也行）\n"
            "#   文件名        完整文件名，支持 * ? 通配，例：文件名:*.rar:***\n"
            "#   全部          匹配所有文件，例：全部:*:888888\n"
            "#\n"
            "# 示例（去掉行首 # 即可启用）：\n"
            "# 文件名结尾:~:888888\n"
            "# 后缀名:zip:123456\n",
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
        # 只把窗口提到前台一次，不读写 -topmost，避免改动用户的置顶设置
    except tk.TclError:
        pass


def main() -> int:
    _enable_local_libs()
    _enable_dpi_awareness()

    # 命令行参数（拖到 exe 图标 / 快捷方式上启动时传入）
    arguments = [str(item) for item in sys.argv[1:]
                 if not str(item).startswith("-") and Path(str(item)).exists()]

    # 单实例检查：在创建窗口之前判断，避免闪一下第二个窗口。
    # 先读设置（此时还没有 App，直接读一份轻量 SettingsStore）。
    try:
        _boot_settings = SettingsStore()
        allow_multi = bool(_boot_settings.data.get("allow_multi_instance", False))
    except Exception:  # noqa: BLE001
        allow_multi = False
    if not allow_multi:
        if not _acquire_single_instance():
            # 已有实例：请求它置前（并转交本次拖入的文件），自己直接退出
            _notify_existing_instance(arguments)
            return 0

    root, dnd_ready = _create_root()
    _apply_tk_scaling(root)          # 跟随 Windows 125% / 150% / 200% 缩放
    app = App(root, dnd_ready)
    _ensure_default_password_file(app.settings)
    _ensure_default_priority_rules(app.settings)
    _force_show_window(root)
    # 上次退出时停在悬浮球上就恢复悬浮球
    if bool(app.settings.data.get("ball_mode", False)):
        root.after(260, app.toggle_ball_mode)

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