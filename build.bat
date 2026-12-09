@echo off
chcp 936 >nul
setlocal
cd /d "%~dp0"

rem ============================================================
rem  自动解压软件 - 一键打包脚本
rem  产物：dist\自动解压软件.exe （单文件，无需安装 Python 即可运行）
rem  发布：打包完成后自动同步 5 个文件到 over\ 目录：
rem        auto_unzip.py / build.bat / README.md / 运行.bat / 自动解压软件.exe
rem        （图标已内嵌进 exe，over 目录不放单独的 .ico 文件）
rem
rem  用法：
rem    build.bat       增量打包（默认，快）
rem    build.bat clean 完整清理后重新打包（慢，排查诡异问题时用）
rem
rem  【已实测】在 Win11 上用 Python 3.14 打包出的 exe，在 Windows 10 上
rem  可以正常运行。所以"Python 版本太新导致老 Win10 跑不了"并不成立。
rem  优先用 3.12 只是为了与 运行.bat 版本统一，不是兼容性必需。
rem
rem  注意：本脚本**刻意不用 delayed expansion**（!var!）。
rem  实测在含中文的批处理里，setlocal enabledelayedexpansion
rem  会报 "Invalid parameter to SETLOCAL command" 且延迟展开实际未生效，
rem  导致读缓存的那段逻辑静默失效。改用 for /f 的循环变量，稳。
rem ============================================================

rem ---- 参数 ----
set "DOCLEAN="
for %%A in (%*) do (
    if /i "%%A"=="clean" set "DOCLEAN=1"
)

set "PY="
set "PYVER="
set "PYCACHE=%~dp0.build_python"

rem ---- 图标参数（可选）：有 app_icon.ico 才用；over 发布目录不带 ico 也能打包 ----
set "ICON_ARG="
if exist "app_icon.ico" set "ICON_ARG=--icon app_icon.ico --add-data app_icon.ico;."

rem ============================================================
echo [1/6] 选择 Python 解释器 ...
rem  先试上次记住的那个：避免每次重新探测，换了版本就会连带重新装 PyInstaller
if exist "%PYCACHE%" (
    for /f "usebackq delims=" %%V in ("%PYCACHE%") do (
        py -%%V -c "import sys, tkinter" >nul 2>&1
        if not errorlevel 1 (
            set "PY=py -%%V"
            set "PYVER=%%V"
            echo   沿用上次记录：py -%%V
        ) else (
            echo   上次记录的解释器（py -%%V）不可用了，重新探测 ...
        )
    )
)
if not defined PY (
    for %%V in (3.12 3.13 3.14) do (
        if not defined PY (
            py -%%V -c "import sys, tkinter" >nul 2>&1
            if not errorlevel 1 (
                set "PY=py -%%V"
                set "PYVER=%%V"
            )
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
> "%PYCACHE%" echo %PYVER%
echo   使用：%PY%（已记住到 .build_python，下次直接沿用）

rem ============================================================
echo.
echo [2/6] 检查 PyInstaller ...
rem  只在真的没装时才安装；不加 -U，避免每次都联网查新版
%PY% -c "import PyInstaller" >nul 2>&1
if errorlevel 1 (
    echo   未安装，正在安装（只有首次需要，约 1-2 分钟）...
    %PY% -m pip install "pyinstaller>=6.0"
    if errorlevel 1 (
        echo 安装失败，请检查网络或 pip 源。
        pause
        exit /b 1
    )
    echo   安装完成。
) else (
    echo   已安装，跳过。
)

rem ============================================================
echo.
echo [3/6] 准备 ...
if defined DOCLEAN (
    echo   完整清理：build / dist / spec
    if exist build rmdir /s /q build
    if exist dist rmdir /s /q dist
    if exist auto_unzip.spec del /q auto_unzip.spec
    if exist "自动解压软件.spec" del /q "自动解压软件.spec"
) else (
    echo   增量打包：保留 build 缓存，快很多。
    echo   要完整清理请运行：build.bat clean
)

rem ============================================================
echo.
echo [4/6] 开始打包（单文件 + 无控制台窗口）...
rem --noupx     不压缩 exe，避免被杀软误报
rem --windowed  无控制台窗口
if defined DOCLEAN (
    %PY% -m PyInstaller --noconfirm --clean --onefile --windowed --noupx %ICON_ARG% --name 自动解压软件 auto_unzip.py
) else (
    %PY% -m PyInstaller --noconfirm --onefile --windowed --noupx %ICON_ARG% --name 自动解压软件 auto_unzip.py
)
if errorlevel 1 (
    echo.
    echo 打包失败，请查看上方错误信息。
    pause
    exit /b 1
)

rem ============================================================
echo.
echo [5/6] 复制 exe 到项目根目录 ...
if exist "dist\自动解压软件.exe" (
    copy /y "dist\自动解压软件.exe" "自动解压软件.exe" >nul
    echo   已生成：%~dp0自动解压软件.exe
) else (
    echo 未找到 dist\自动解压软件.exe，打包异常。
    pause
    exit /b 1
)

echo.
echo [6/6] 同步发布文件到 over\ 目录 ...
if not exist over mkdir over
copy /y "auto_unzip.py"   "over\auto_unzip.py" >nul
copy /y "build.bat"       "over\build.bat" >nul
copy /y "README.md"       "over\README.md" >nul
copy /y "运行.bat"         "over\运行.bat" >nul
copy /y "自动解压软件.exe" "over\自动解压软件.exe" >nul
echo   已同步 5 个文件：%~dp0over\
echo   （图标已内嵌进 exe，over 目录内没有单独的 .ico 文件）

echo.
echo ============================================================
echo  打包完成！（%PY%）
echo  可执行文件：%~dp0自动解压软件.exe
echo  发布目录：%~dp0over\ （5 个文件，可直接整个拷走）
echo.
echo  使用方法：把 自动解压软件.exe 复制到任意电脑，
echo            双击即可运行，不需要安装 Python。
echo.
echo  提示：
echo   1. 首次运行会在 exe 同目录生成 settings.json / passwords.txt /
echo      运行日志.txt，属正常现象。
echo   2. 程序会优先调用目标电脑已安装的 Bandizip(bz.exe) 解压，
echo      未安装时退回 7-Zip，再退回内置引擎
echo      （内置引擎可解 zip/tar/gz，不支持 RAR / 加密 7z / 分卷）。
echo   3. 目标机若报缺 VCRUNTIME140.dll，请安装
echo      "Visual C++ Redistributable 2015-2022 (x64)"。
echo   4. 目标机若双击没反应：先看同目录有没有「启动失败.log」，
echo      里面有 Python 调用栈，可据此定位。
echo   5. 下次打包直接再运行本脚本即可，会沿用同一个 Python、跳过安装。
echo ============================================================
rem 成功路径不再 pause：打包完成后命令窗口自动关闭。
rem 失败分支仍保留 pause，方便看清错误信息。
