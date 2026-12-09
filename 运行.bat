@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

rem ============================================================
rem  自动解压软件 - 源码启动器
rem
rem  自动挑一个带 tkinter 的 Python：优先 3.12（与 build.bat 一致），
rem  找不到再退 3.14 / 3.13。
rem  注意：只判版本号不够 —— 有的 Python 没装 tkinter，
rem  那样启动会直接报 ModuleNotFoundError。
rem
rem  这里刻意不用 delayed expansion：实测在含中文 + chcp 65001 的批处理里，
rem  setlocal enableddelayedexpansion 会报 "Invalid parameter to SETLOCAL command"。
rem ============================================================

set "PY="
for %%V in (3.12 3.14 3.13) do (
    if not defined PY (
        py -%%V -c "import tkinter" >nul 2>&1
        if not errorlevel 1 set "PY=py -%%V"
    )
)

if not defined PY (
    echo.
    echo [错误] 没有找到带 tkinter 的 Python 3.12 / 3.14 / 3.13。
    echo        请安装 Python 并勾选 "tcl/tk and IDLE"。
    echo        验证：py -3.12 -c "import tkinter"
    pause
    exit /b 1
)

echo 正在启动 自动解压软件 ...
%PY% -X utf8 auto_unzip.py
if errorlevel 1 (
    echo.
    echo 启动失败。可用 "py -0" 查看已安装的 Python 版本。
    pause
)
