@echo off
chcp 65001 >nul
setlocal enabledelayedexpansion

rem ============================================================
rem  自动解压软件 - 一键打包脚本
rem  产物：dist\自动解压软件.exe （单文件，无需安装 Python 即可运行）
rem
rem  【已实测】在 Win11 上用 Python 3.14 打包出的 exe，在 Windows 10 上
rem  可以正常运行。所以"Python 版本太新导致老 Win10 跑不了"并不成立。
rem
rem  这里仍然**优先用 3.12**，只是为了版本统一（与 运行.bat 一致），
rem  不是兼容性必需。找不到 3.12 就依次退 3.13 / 3.14。
rem ============================================================

cd /d "%~dp0"

set "PY="
set "PYVER="

echo [1/6] 选择 Python 解释器（优先 3.12，找不到退 3.13 / 3.14）...
for %%V in (3.12 3.13 3.14) do (
    if not defined PY (
        py -%%V -c "import sys, tkinter" >nul 2>&1
        if not errorlevel 1 (
            set "PY=py -%%V"
            set "PYVER=%%V"
        )
    )
)

if not defined PY (
    echo.
    echo [错误] 没有找到可用的 Python 3.12 / 3.13 / 3.14（需自带 tkinter）。
    echo        建议安装 Python 3.12：
    echo        https://www.python.org/downloads/release/python-31210/
    echo        安装时请勾选 "tcl/tk and IDLE"。
    pause
    exit /b 1
)

echo 使用 Python %PYVER%

echo.
echo [2/6] 检查 / 安装 PyInstaller（仅打包时需要，打包后 exe 不依赖它）...
%PY% -m PyInstaller --version >nul 2>&1
if errorlevel 1 (
    echo 正在安装 PyInstaller ...
    %PY% -m pip install -U "pyinstaller>=6.0"
    if errorlevel 1 (
        echo 安装失败，请检查网络或 pip 源。
        pause
        exit /b 1
    )
) else (
    echo PyInstaller 已安装。
)

echo.
echo [3/6] 清理旧产物 ...
if exist build rmdir /s /q build
if exist dist rmdir /s /q dist
if exist auto_unzip.spec del /q auto_unzip.spec
if exist "自动解压软件.spec" del /q "自动解压软件.spec"

echo.
echo [4/6] 开始打包（单文件 + 无控制台窗口）...
rem --noupx     不压缩 exe，避免被杀软误报、也避免老系统解压失败
rem --windowed  无控制台窗口
%PY% -m PyInstaller ^
    --noconfirm ^
    --clean ^
    --onefile ^
    --windowed ^
    --noupx ^
    --name 自动解压软件 ^
    auto_unzip.py
if errorlevel 1 (
    echo.
    echo 打包失败，请查看上方错误信息。
    pause
    exit /b 1
)

echo.
echo [5/6] 复制 exe 到项目根目录 ...
if exist "dist\自动解压软件.exe" (
    copy /y "dist\自动解压软件.exe" "自动解压软件.exe" >nul
    echo 已生成：%~dp0自动解压软件.exe
) else (
    echo 未找到 dist\自动解压软件.exe，打包异常。
    pause
    exit /b 1
)

echo.
echo [6/6] 自检：实际启动一次 exe，确认能起来（约 6 秒，会短暂弹出窗口）...
rem 这一步是为了在打包机上就发现"打出来跑不了"的问题，
rem 而不是等拷到目标机才发现。exe 是 --windowed，崩了不会有控制台输出。
if exist "启动失败.log" del /q "启动失败.log"
start "" "%~dp0自动解压软件.exe"
ping -n 7 127.0.0.1 >nul
rem 用 PowerShell 判存活：比 tasklist+find 稳（find 在某些 PATH 下会命中 Unix 的 find）
powershell -NoProfile -Command "if (Get-Process -Name '自动解压软件' -ErrorAction SilentlyContinue) { exit 0 } else { exit 1 }"
if errorlevel 1 (
    echo.
    echo [自检失败] exe 启动后立刻退出了，拷到目标机同样跑不了。
    if exist "启动失败.log" (
        echo         调用栈已写入：%~dp0启动失败.log
        echo         下面是最后几行：
        powershell -NoProfile -Command "Get-Content -Encoding UTF8 '启动失败.log' -Tail 12" 2>nul
    ) else (
        echo         没有生成 启动失败.log，常见原因：
        echo           - 被杀毒软件拦截/隔离
        echo           - 缺 VC++ 运行库（装 Visual C++ Redistributable 2015-2022 x64）
        echo           - 32/64 位架构不匹配
    )
    echo.
    echo         排查建议：先关掉杀毒软件再试；或临时去掉 --windowed 重新打包，
    echo         这样崩溃信息会直接打在控制台上。
    pause
    exit /b 1
) else (
    echo [自检通过] exe 能正常启动并保持运行。
    taskkill /f /im "自动解压软件.exe" >nul 2>&1
    powershell -NoProfile -Command "Get-Process -Name '自动解压软件' -ErrorAction SilentlyContinue | Stop-Process -Force" >nul 2>&1
)

echo.
echo ============================================================
echo  打包完成并通过自检！（Python %PYVER%）
echo  可执行文件：%~dp0自动解压软件.exe
echo.
echo  使用方法：把 自动解压软件.exe 复制到任意电脑，
echo            双击即可运行，不需要安装 Python。
echo.
echo  注意：
echo   1. 首次运行会在 exe 同目录生成 settings.json / passwords.txt /
echo      运行日志.txt，属正常现象。
echo   2. 程序会优先调用目标电脑已安装的 Bandizip(bz.exe) 解压，
echo      未安装时退回 7-Zip，再退回内置引擎
echo      （内置引擎可解 zip/tar/gz，不支持 RAR / 加密 7z / 分卷）。
echo   3. 目标系统是 Windows 10（Win11 上用 3.14 打的包在 Win10 上实测可正常运行）。
echo   4. 目标机若报缺 VCRUNTIME140.dll，请安装
echo      "Visual C++ Redistributable 2015-2022 (x64)"。
echo   5. 目标机若双击没反应：先看同目录有没有「启动失败.log」，
echo      里面有 Python 调用栈，可据此定位。
echo ============================================================
pause
