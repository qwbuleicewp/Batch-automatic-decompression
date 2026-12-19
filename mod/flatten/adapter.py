# -*- coding: utf-8 -*-
# SPDX-License-Identifier: MIT
# Copyright (c) 2026 批量自动解压 (Batch-automatic-decompression) 作者
# 本程序按 MIT 许可发布，按“原样”提供，不附带任何担保；详见同目录 LICENSE。
"""批量文件夹平摊整理插件（MIT 开源）—— 协议壳。

三模式（对应项目进度说明 三-四）：
  模式一·正常平摊    子文件夹里的文件移到外层（名字不改）；
                     名字+哈希一致 → 后移的移入回收站（纯重复）；
                     名字相同、哈希不同 → 全部加后缀 -_x（x 从 1 起）；
                     名字不同、哈希一致 → 该组统一加前缀 !_-_x_（x 为组号）；
                     搬空的子文件夹移入回收站。
  模式二·重命名平摊  文件移到外层并改名为所在子文件夹名（多个文件加 -_x 序号）；
                     移动后哈希一致的组统一加前缀 !_-_x_；搬空的子文件夹移入回收站。
  模式三·检查恢复    仅检查本次拖入文件里的 -_x、!_-_x_ 标记：
                     组号只剩 1 个时删前缀恢复原名；基础名已无重复时删后缀恢复原名。

为什么本插件是「协议壳」而不是完整适配器：
  需求明确「**直接整理拖入目录中的文件**、重命名、将空文件夹/纯重复文件移入回收站
  （可还原）；结果落回原目录，不产生额外输出文件夹」——这是对原目录的就地重构，
  与通用插件协议的「只处理临时副本」模式不兼容（副本模式的产物交付无法表达
  「搬空的子文件夹进回收站」「就地移动/改名」）。因此主程序 v3.1.0 起对该插件走
  **C# 专属流程**（AutoUnzip/MainWindow.xaml.cs 的 RunFlatten →
  AutoUnzip.Kernel/Core/FlattenOrganizer.cs），直接操作原目录、复用 Kernel 的
  FileSha256 / UniqueTarget / RecyclePaths（回收站），且不依赖本机 Python。

  本 adapter 只实现 manifest / detect（供协议自检与识别），reveal 恒返回说明性失败，
  主程序内不会调用它（kind=flatten 恒走 C# 专属流程）。

协议：stdin 一行 UTF-8 JSON -> stdout 一行 ASCII JSON（ensure_ascii=True）。
"""
from __future__ import annotations

import json
import sys
from pathlib import Path


def _reply(obj: dict) -> None:
    print(json.dumps(obj, ensure_ascii=True), flush=True)


def _manifest() -> dict:
    paths = [Path(__file__).with_name("plugin.json")]
    for path in paths:
        try:
            return {"ok": True,
                    "manifest": json.loads(path.read_text(encoding="utf-8-sig"))}
        except (OSError, ValueError):
            continue
    return {"ok": False, "error": "找不到插件清单 plugin.json"}


def detect(path_str: str) -> dict:
    """识别输入是否适合平摊整理：模式一/二要文件夹，模式三接受文件或文件夹。"""
    path = Path(path_str)
    try:
        if not path.exists():
            return {"ok": True, "matched": False, "confidence": 0.0,
                    "reason": "路径不存在"}
        if path.is_dir():
            subs = [p for p in path.iterdir() if p.is_dir()]
            return {"ok": True, "matched": True,
                    "confidence": 0.9 if subs else 0.5,
                    "reason": f"文件夹（含 {len(subs)} 个子文件夹）"}
        return {"ok": True, "matched": True, "confidence": 0.6,
                "reason": "单个文件：适合模式三·检查恢复"}
    except OSError as exc:
        return {"ok": True, "matched": False, "confidence": 0.0, "reason": str(exc)}


def reveal(req: dict) -> dict:
    """主程序内恒走 C# 专属流程（直接整理原目录），这里只给说明性失败。"""
    return {
        "ok": False,
        "error": ("平摊整理由主程序专属流程直接处理（需直接整理原目录并使用回收站），"
                  "请从主程序的插件页使用本插件。"),
    }


def _serve() -> None:
    try:
        raw = sys.stdin.buffer.read() if hasattr(sys.stdin, "buffer") else \
            sys.stdin.read().encode("utf-8")
        req = json.loads(raw.decode("utf-8"))
    except (ValueError, TypeError, UnicodeDecodeError) as exc:
        _reply({"ok": False, "error": f"invalid request: {exc}"})
        return
    action = req.get("action", "")
    if action == "manifest":
        _reply(_manifest())
    elif action == "detect":
        _reply(detect(req.get("path", "")))
    elif action == "reveal":
        _reply(reveal(req))
    else:
        _reply({"ok": False, "error": f"unknown action: {action}"})


if __name__ == "__main__":
    if "--serve" in sys.argv[1:]:
        _serve()
    else:
        _reply({"ok": False, "error": "本插件无独立 GUI，请从主程序插件页使用"})
