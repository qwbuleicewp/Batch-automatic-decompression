# -*- coding: utf-8 -*-
# SPDX-License-Identifier: MIT
# Copyright (c) 2026 批量自动解压 (Batch-automatic-decompression) 作者
# 本程序按 MIT 许可发布，按“原样”提供，不附带任何担保；详见同目录 LICENSE。
"""imgzip 独立窗口：制作伪装队列 + 拖入打开/还原队列。

Tk 不是线程安全的：所有后台线程只往 ui_q 塞纯值消息，UI 更新统一在
主线程 _pump() 里完成。拖放走 Win32 WM_DROPFILES（不依赖 tkinterdnd2）。
"""
from __future__ import annotations

import os
import queue
import shutil
import threading
import time
import tkinter as tk
from pathlib import Path
from tkinter import filedialog, messagebox, ttk
from tkinter.scrolledtext import ScrolledText

import adapter
import plugin_host

FONT = ("Microsoft YaHei UI", 10)
FONT_TITLE = ("Microsoft YaHei UI", 14, "bold")
FONT_HINT = ("Microsoft YaHei UI", 10)


class WinDrop:
    """简化版 WM_DROPFILES 接收器：只负责把路径交给回调。"""

    WM_DROPFILES = 0x0233
    GWLP_WNDPROC = -4
    GWL_EXSTYLE = -20
    WS_EX_ACCEPTFILES = 0x00000010

    def __init__(self, on_drop):
        self._on_drop = on_drop
        self._widget = None
        self._hwnd = 0
        self._old_proc = 0
        self._callback = None
        self._callbacks = []
        self._libs = None
        self._active = False

    def _libs_get(self):
        if self._libs is None:
            import ctypes
            from ctypes import wintypes
            user = ctypes.WinDLL("user32", use_last_error=True)
            shell = ctypes.WinDLL("shell32", use_last_error=True)
            user.GetParent.restype = wintypes.HWND
            user.GetParent.argtypes = [wintypes.HWND]
            user.GetWindowLongPtrW.restype = ctypes.c_void_p
            user.GetWindowLongPtrW.argtypes = [wintypes.HWND, ctypes.c_int]
            user.SetWindowLongPtrW.restype = ctypes.c_void_p
            user.SetWindowLongPtrW.argtypes = [wintypes.HWND, ctypes.c_int, ctypes.c_void_p]
            user.CallWindowProcW.restype = ctypes.c_void_p
            user.CallWindowProcW.argtypes = [ctypes.c_void_p, wintypes.HWND,
                                             wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
            shell.DragAcceptFiles.argtypes = [wintypes.HWND, wintypes.BOOL]
            shell.DragQueryFileW.argtypes = [ctypes.c_void_p, wintypes.UINT,
                                             ctypes.c_wchar_p, wintypes.UINT]
            shell.DragQueryFileW.restype = wintypes.UINT
            shell.DragFinish.argtypes = [ctypes.c_void_p]
            self._libs = (ctypes, wintypes, user, shell)
        return self._libs

    @property
    def active(self) -> bool:
        return self._active

    def install(self, widget) -> bool:
        if os.name != "nt":
            return False
        self._widget = widget
        try:
            ctypes, wintypes, user, shell = self._libs_get()
            widget.update_idletasks()
            hwnd = int(user.GetParent(widget.winfo_id()) or widget.winfo_id())
            if not hwnd:
                return False
            self._hwnd = hwnd
            style = user.GetWindowLongPtrW(hwnd, self.GWL_EXSTYLE) or 0
            user.SetWindowLongPtrW(hwnd, self.GWL_EXSTYLE,
                                   style | self.WS_EX_ACCEPTFILES)
            shell.DragAcceptFiles(hwnd, True)

            WNDPROC = ctypes.WINFUNCTYPE(ctypes.c_void_p, wintypes.HWND,
                                         wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM)

            def _proc(hwnd_, msg, wparam, lparam):
                if msg == self.WM_DROPFILES:
                    paths = []
                    try:
                        handle = ctypes.c_void_p(wparam)
                        count = shell.DragQueryFileW(handle, 0xFFFFFFFF, None, 0)
                        for index in range(count):
                            size = shell.DragQueryFileW(handle, index, None, 0)
                            buf = ctypes.create_unicode_buffer(size + 1)
                            shell.DragQueryFileW(handle, index, buf, size + 1)
                            if buf.value:
                                paths.append(buf.value)
                        shell.DragFinish(handle)
                    except Exception:  # noqa: BLE001
                        pass
                    if paths:
                        try:
                            self._on_drop(paths)
                        except Exception:  # noqa: BLE001
                            pass
                    return 0
                return user.CallWindowProcW(self._old_proc, hwnd_, msg, wparam, lparam)

            callback = WNDPROC(_proc)
            self._callbacks.append(callback)  # 保活，防止函数指针失效
            self._callback = callback
            self._old_proc = user.SetWindowLongPtrW(hwnd, self.GWLP_WNDPROC, callback)
            self._active = True
            return True
        except Exception:  # noqa: BLE001
            return False


class App(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title("图片封面压缩包伪装")
        self.geometry(plugin_host.default_geometry())
        self.minsize(880, 620)

        self.ui_q: "queue.Queue[tuple]" = queue.Queue()
        self.seq = 0
        self.make_rows: dict[str, dict] = {}
        self.open_rows: dict[str, dict] = {}
        self.make_done: set[str] = set()
        self.running = False

        nb = ttk.Notebook(self)
        nb.pack(fill="both", expand=True, padx=10, pady=10)
        self.nb = nb
        self.make_frame = ttk.Frame(nb, padding=10)
        self.open_frame = ttk.Frame(nb, padding=10)
        nb.add(self.make_frame, text="① 制作伪装")
        nb.add(self.open_frame, text="② 打开 / 还原")

        self._build_make_tab()
        self._build_open_tab()

        self.drop = WinDrop(lambda paths: self.ui_q.put(
            ("drop", "make" if self.nb.index(self.nb.select()) == 0 else "open", paths)))
        self.after(120, self._install_drop)
        self.after(60, self._pump)

    # ---------------- UI 构建 ----------------
    def _build_make_tab(self) -> None:
        frame = self.make_frame
        ttk.Label(frame, text="把压缩包拖进窗口（zip / rar / 7z），按包内顺序取第一张图片做封面",
                  font=FONT_TITLE).pack(anchor="w", pady=(0, 8))

        row = ttk.Frame(frame)
        row.pack(fill="x")
        ttk.Label(row, text="输出目录：", font=FONT, width=10).pack(side="left")
        self.out_var = tk.StringVar()
        ttk.Entry(row, textvariable=self.out_var, font=FONT).pack(
            side="left", fill="x", expand=True)
        ttk.Button(row, text="选择…", command=self._pick_out).pack(side="left", padx=(6, 0))

        row = ttk.Frame(frame)
        row.pack(fill="x", pady=(6, 0))
        ttk.Label(row, text="解压密码：", font=FONT, width=10).pack(side="left")
        self.pwd_var = tk.StringVar()
        ttk.Entry(row, textvariable=self.pwd_var, font=FONT, show="*").pack(
            side="left", fill="x", expand=True)
        ttk.Label(row, text="留空即可；只用于读取加密包", font=FONT_HINT,
                  foreground="#666666").pack(side="left", padx=(8, 0))

        row = ttk.Frame(frame)
        row.pack(fill="x", pady=(6, 0))
        self.delete_var = tk.BooleanVar(value=True)
        ttk.Checkbutton(row, text="是否删除文件（成功后原压缩包移入回收站，不保留原文件）",
                        variable=self.delete_var).pack(side="left")

        self.make_hint = ttk.Label(
            frame, text="拖放区：把压缩包拖到这里，或点「选择压缩包…」",
            font=FONT, foreground="#1a7f37", padding=8, relief="groove")
        self.make_hint.pack(fill="x", pady=(10, 6))

        self.make_tree = self._tree(frame, ("文件", "状态", "说明"),
                                    on_delete=self._remove_make)
        row = ttk.Frame(frame)
        row.pack(fill="x", pady=(6, 0))
        ttk.Button(row, text="选择压缩包…", command=self._pick_archives).pack(side="left")
        ttk.Button(row, text="开始制作", command=self._start_make).pack(side="left", padx=6)
        ttk.Button(row, text="移除选中", command=self._remove_make).pack(side="left")
        ttk.Button(row, text="清空队列", command=self._clear_make).pack(side="left", padx=6)
        ttk.Button(row, text="打开结果目录", command=self._open_result_dir).pack(side="left")
        self.make_log = self._logbox(frame)

    def _build_open_tab(self) -> None:
        frame = self.open_frame
        ttk.Label(frame, text="拖入「封面.jpg」→ 自动追加原压缩包后缀（如 .zip）并用默认应用打开",
                  font=FONT_TITLE).pack(anchor="w", pady=(0, 8))
        self.open_hint = ttk.Label(
            frame, text="拖放区：把伪装文件拖到这里，或点「选择伪装文件…」",
            font=FONT, foreground="#1a7f37", padding=8, relief="groove")
        self.open_hint.pack(fill="x", pady=(0, 6))
        self.open_tree = self._tree(frame, ("文件", "状态", "说明"),
                                    on_delete=self._restore_selected)
        row = ttk.Frame(frame)
        row.pack(fill="x", pady=(6, 0))
        ttk.Button(row, text="选择伪装文件…", command=self._pick_disguised).pack(side="left")
        ttk.Button(row, text="打开选中", command=self._open_selected).pack(side="left", padx=6)
        ttk.Button(row, text="恢复选中", command=self._restore_selected).pack(side="left")
        ttk.Button(row, text="全部恢复", command=self._restore_all).pack(side="left", padx=6)
        ttk.Button(row, text="清空队列(恢复后缀)", command=self._clear_open).pack(side="left")
        self.open_log = self._logbox(frame)

    @staticmethod
    def _tree(parent, headings, on_delete=None):
        wrap = ttk.Frame(parent)
        wrap.pack(fill="both", expand=True)
        tree = ttk.Treeview(wrap, columns=("name", "status", "detail"),
                            show="headings", height=8)
        tree.heading("name", text=headings[0])
        tree.heading("status", text=headings[1])
        tree.heading("detail", text=headings[2])
        tree.column("name", width=280, anchor="w")
        tree.column("status", width=90, anchor="center")
        tree.column("detail", width=420, anchor="w")
        tree.pack(side="left", fill="both", expand=True)
        bar = ttk.Scrollbar(wrap, orient="vertical", command=tree.yview)
        tree.configure(yscrollcommand=bar.set)
        bar.pack(side="right", fill="y")
        tree.bind("<Delete>", lambda e: on_delete() if on_delete else None)
        return tree

    @staticmethod
    def _logbox(parent):
        box = ScrolledText(parent, height=8, font=("Consolas", 10), wrap="word")
        box.pack(fill="both", expand=True, pady=(8, 0))
        box.configure(state="disabled")
        return box

    # ---------------- 工具 ----------------
    def _next_iid(self) -> str:
        self.seq += 1
        return f"r{self.seq}"

    def _log(self, tab: str, text: str) -> None:
        box = self.make_log if tab == "make" else self.open_log
        box.configure(state="normal")
        box.insert("end", f"[{time.strftime('%H:%M:%S')}] {text}\n")
        box.see("end")
        box.configure(state="disabled")

    def _install_drop(self) -> None:
        ok = self.drop.install(self)
        self.make_hint.configure(
            text="拖放区：把压缩包拖到这里，或点「选择压缩包…」" if ok else
                 "拖放不可用，请用「选择压缩包…」按钮")
        self.open_hint.configure(
            text="拖放区：把伪装文件拖到这里，或点「选择伪装文件…」" if ok else
                 "拖放不可用，请用「选择伪装文件…」按钮")

    # ---------------- 消息泵 ----------------
    def _pump(self) -> None:
        try:
            while True:
                msg = self.ui_q.get_nowait()
                kind = msg[0]
                if kind == "log":
                    self._log(msg[1], msg[2])
                elif kind == "drop":
                    self._on_dropped(msg[1], msg[2])
                elif kind == "make_add":
                    self._make_add(msg[1])
                elif kind == "make_status":
                    self._tree_status(self.make_tree, msg[1], msg[2], msg[3])
                elif kind == "make_done":
                    self.running = False
                elif kind == "open_add":
                    self._open_add(msg[1])
                elif kind == "open_status":
                    self._tree_status(self.open_tree, msg[1], msg[2], msg[3])
                elif kind == "open_current":
                    row = self.open_rows.get(msg[1])
                    if row is not None:
                        row["current"] = Path(msg[2])
                        row["suffix"] = msg[3]
                elif kind == "open_remove":
                    self.open_rows.pop(msg[1], None)
                    if self.open_tree.exists(msg[1]):
                        self.open_tree.delete(msg[1])
                elif kind == "open_clear_done":
                    all_ids, failed = set(msg[1]), set(msg[2])
                    for iid in all_ids - failed:
                        self.open_rows.pop(iid, None)
                        if self.open_tree.exists(iid):
                            self.open_tree.delete(iid)
                    for iid in failed:
                        self._tree_status(self.open_tree, iid, "恢复失败",
                                          "文件被占用，关闭程序后重试")
        except queue.Empty:
            pass
        self.after(60, self._pump)

    @staticmethod
    def _tree_status(tree, iid: str, status: str, detail: str) -> None:
        if not tree.exists(iid):
            return
        values = list(tree.item(iid, "values"))
        while len(values) < 3:
            values.append("")
        values[1] = status
        values[2] = detail
        tree.item(iid, values=values)

    # ---------------- 入队 ----------------
    def _on_dropped(self, tab: str, paths: list) -> None:
        if tab == "make":
            self._make_add(paths)
        else:
            self._open_add(paths, start=True)

    def _make_add(self, paths) -> None:
        added = 0
        for raw in paths:
            path = Path(str(raw))
            if not path.is_file():
                continue
            iid = self._next_iid()
            self.make_rows[iid] = {"path": path}
            self.make_done.discard(iid)
            self.make_tree.insert("", "end", iid=iid,
                                  values=(path.name, "排队", str(path.parent)))
            added += 1
        if added:
            self._log("make", f"加入制作队列 {added} 个文件")

    def _open_add(self, paths, start: bool = False) -> None:
        added = []
        for raw in paths:
            path = Path(str(raw))
            if not path.is_file():
                continue
            iid = self._next_iid()
            self.open_rows[iid] = {"original": path, "current": path, "suffix": ""}
            self.open_tree.insert("", "end", iid=iid,
                                  values=(path.name, "排队", str(path.parent)))
            added.append((iid, path))
            if start:
                threading.Thread(target=self._open_worker, args=(iid, path),
                                 name="imgzip-open", daemon=True).start()
        if added:
            self._log("open", f"加入打开队列 {len(added)} 个文件")

    # ---------------- 制作 ----------------
    def _pick_out(self) -> None:
        choice = filedialog.askdirectory(parent=self, title="选择输出文件夹")
        if choice:
            self.out_var.set(choice)

    def _pick_archives(self) -> None:
        paths = filedialog.askopenfilenames(parent=self, title="选择压缩包",
                                            filetypes=[("压缩包", "*.zip *.rar *.7z"),
                                                       ("所有文件", "*.*")])
        if paths:
            self._make_add(list(paths))

    def _pick_disguised(self) -> None:
        paths = filedialog.askopenfilenames(parent=self, title="选择伪装文件",
                                            filetypes=[("所有文件", "*.*")])
        if paths:
            self._open_add(list(paths), start=True)

    def _remove_make(self) -> None:
        for iid in list(self.make_tree.selection()):
            self.make_rows.pop(iid, None)
            self.make_done.discard(iid)
            if self.make_tree.exists(iid):
                self.make_tree.delete(iid)

    def _clear_make(self) -> None:
        if self.running:
            messagebox.showinfo("提示", "正在制作，请等本轮结束", parent=self)
            return
        for iid in self.make_tree.get_children():
            self.make_tree.delete(iid)
        self.make_rows.clear()
        self.make_done.clear()

    def _start_make(self) -> None:
        if self.running:
            return
        pending = [iid for iid in self.make_rows if iid not in self.make_done]
        if not pending:
            messagebox.showinfo("提示", "队列里没有待处理文件", parent=self)
            return
        out_raw = self.out_var.get().strip()
        password = self.pwd_var.get()
        delete_src = bool(self.delete_var.get())
        self.running = True
        threading.Thread(target=self._make_worker,
                         args=(pending, out_raw, password, delete_src),
                         name="imgzip-make", daemon=True).start()

    def _make_worker(self, pending, out_raw: str, password: str,
                     delete_src: bool) -> None:
        work = adapter.unique_workdir("imgzip_make_")
        stage = work / "out"
        try:
            for iid in pending:
                info = self.make_rows.get(iid)
                if not info:
                    continue
                src = info["path"]
                self.ui_q.put(("make_status", iid, "处理中", "解压并取封面"))
                try:
                    res = adapter.reveal({
                        "path": str(src), "output": str(stage),
                        "password": password,
                        "options": {
                            "extract_dir": str(work / "extract"),
                            "app_dir": str(plugin_host.app_dir()),
                        },
                    })
                    for line in (res.get("log") or []):
                        self.ui_q.put(("log", "make", line))
                    if not res.get("ok"):
                        self.ui_q.put(("make_status", iid, "失败",
                                       str(res.get("error", ""))[:160]))
                        continue
                    produced = [Path(p) for p in (res.get("files") or [])
                                if Path(p).is_file()]
                    if not produced:
                        self.ui_q.put(("make_status", iid, "失败", "没有产物"))
                        continue
                    # 默认落在原文件同目录，删掉原包后产物就在原地。
                    base = Path(out_raw) if out_raw else src.parent
                    base.mkdir(parents=True, exist_ok=True)
                    delivered = []
                    for item in produced:
                        dest = adapter.unique_dest(base, item.name)
                        shutil.move(str(item), str(dest))
                        delivered.append(dest)
                    self.ui_q.put(("make_status", iid, "成功",
                                   "; ".join(str(p) for p in delivered)))
                    self.ui_q.put(("log", "make",
                                   f"已交付 {len(delivered)} 个文件到 {base}，拖到「打开/还原」页即可用默认应用打开"))
                    # 只有产物确实落地且与源文件不同，才把原包移入回收站。
                    if delete_src and all(p.resolve() != src.resolve() for p in delivered):
                        if adapter.recycle_file(src):
                            self.ui_q.put(("log", "make",
                                           f"已按开关删除原压缩包（回收站）：{src.name}"))
                        else:
                            self.ui_q.put(("log", "make",
                                           f"警告：原压缩包删除失败，已保留：{src.name}"))
                except Exception as exc:  # noqa: BLE001
                    self.ui_q.put(("make_status", iid, "失败",
                                   f"{type(exc).__name__}: {exc}"[:160]))
                finally:
                    shutil.rmtree(stage, ignore_errors=True)
                    self.make_done.add(iid)
        finally:
            shutil.rmtree(work, ignore_errors=True)
            self.ui_q.put(("make_done",))

    def _open_result_dir(self) -> None:
        target = None
        raw = self.out_var.get().strip()
        if raw and Path(raw).is_dir():
            target = Path(raw)
        else:
            for info in self.make_rows.values():
                if info["path"].parent.is_dir():
                    target = info["path"].parent
                    break
        if target is None:
            messagebox.showinfo("提示", "还没有可打开的结果目录", parent=self)
        else:
            adapter.open_with_default(target)

    # ---------------- 打开 / 还原 ----------------
    def _open_worker(self, iid: str, path: Path) -> None:
        try:
            if path.suffix.lower() in (".zip", ".rar", ".7z"):
                self.ui_q.put(("open_status", iid, "跳过", "已经是压缩包后缀"))
                return
            suffix = adapter.sniff_disguised(path)
            if not suffix:
                self.ui_q.put(("open_status", iid, "失败", "识别不到内嵌压缩包"))
                return
            target = Path(str(path) + suffix)
            if target.exists():
                self.ui_q.put(("open_status", iid, "失败", f"目标已存在：{target.name}"))
                return
            os.replace(path, target)
            opened = adapter.open_with_default(target)
            self.ui_q.put(("open_current", iid, str(target), suffix))
            self.ui_q.put(("open_status", iid, "已打开" if opened else "已改名",
                           f"+{suffix}"))
            self.ui_q.put(("log", "open", f"{path.name} -> {target.name}（默认应用）"))
        except OSError as exc:
            self.ui_q.put(("open_status", iid, "失败", str(exc)[:160]))

    def _open_selected(self) -> None:
        for iid in list(self.open_tree.selection()):
            row = self.open_rows.get(iid)
            if row and not row["suffix"]:
                threading.Thread(target=self._open_worker, args=(iid, row["current"]),
                                 name="imgzip-open", daemon=True).start()

    def _restore_selected(self) -> None:
        iids = list(self.open_tree.selection())
        # 还没改过后缀的行，Delete 直接移出队列；改过的行先恢复再移除。
        pending = [iid for iid in iids
                   if (self.open_rows.get(iid) or {}).get("suffix")]
        if not pending:
            for iid in iids:
                self.open_rows.pop(iid, None)
                if self.open_tree.exists(iid):
                    self.open_tree.delete(iid)
            return
        self._restore(pending)

    def _restore_all(self) -> None:
        self._restore(list(self.open_rows))

    def _restore(self, iids) -> None:
        targets = []
        for iid in iids:
            row = self.open_rows.get(iid)
            if row and row["suffix"]:
                targets.append((iid, row["original"], row["current"]))
        if not targets:
            messagebox.showinfo("提示", "没有需要恢复后缀的文件", parent=self)
            return
        for iid, _original, _current in targets:
            self.ui_q.put(("open_status", iid, "恢复中", ""))
        threading.Thread(target=self._restore_worker, args=(targets,),
                         name="imgzip-restore", daemon=True).start()

    def _restore_worker(self, targets, all_ids=None) -> None:
        failed = []
        for iid, original, current in targets:
            if adapter.restore_suffix(original, current):
                self.ui_q.put(("open_remove", iid))
                self.ui_q.put(("log", "open", f"已恢复后缀：{original.name}"))
            else:
                failed.append(iid)
                self.ui_q.put(("log", "open",
                               f"恢复失败，文件可能被占用：{current.name}"))
        if all_ids is not None:
            self.ui_q.put(("open_clear_done", list(all_ids), failed))

    def _clear_open(self) -> None:
        """清空队列 = 先把带压缩包后缀的文件改回伪装后缀，再移除队列行。"""
        all_ids = list(self.open_rows)
        if not all_ids:
            return
        targets = [(iid, self.open_rows[iid]["original"], self.open_rows[iid]["current"])
                   for iid in all_ids if self.open_rows[iid]["suffix"]]
        if not targets:
            self.ui_q.put(("open_clear_done", all_ids, []))
            return
        for iid, _original, _current in targets:
            self.ui_q.put(("open_status", iid, "恢复中", ""))
        self.ui_q.put(("log", "open", f"清空队列：正在恢复 {len(targets)} 个文件的后缀"))
        threading.Thread(target=self._restore_worker, args=(targets, all_ids),
                         name="imgzip-clear", daemon=True).start()


def run() -> None:
    plugin_host.hide_console()
    plugin_host.redirect_stdio()
    App().mainloop()
