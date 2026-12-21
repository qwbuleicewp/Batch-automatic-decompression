@echo off
chcp 936 >nul
setlocal
cd /d "%~dp0"

rem ============================================================
rem  自动解压软件 C# 版(v3.7.5)- 一键打包成 exe
rem
rem  产物：自动解压软件CSharp.exe（单文件，双击即用）
rem  用法：
rem    打包.bat                       自包含单文件（默认，约 140MB，
rem                                   拷到任何电脑都能跑，无需装 .NET）
rem    打包.bat framework             依赖框架版（约几百 KB，但目标电脑
rem                                   需装 .NET 8 桌面运行时）
rem
rem  本目录（over/）是可独立打包的最小源码集：把整个 over 文件夹拷到
rem  任意位置，双击本 bat 即可在本目录产出 自动解压软件CSharp.exe，
rem  不依赖上级目录或 Python 版任何文件（app_icon.ico / Kernel / slnx 都在本目录）。
rem  注意：密码 / 过滤 / 规则（passwords.txt、filter_hashes.txt、priority_rules.txt）与
rem  插件目录 mod/ 均不打包进本目录；打出的 exe 主程序可独立运行，如需插件功能，
rem  把 mod 文件夹放到 exe 同目录即可（配置目录 = exe 同目录）。
rem  刻意不用 delayed expansion（中文 + chcp 936 踩过坑）。
rem ============================================================

where dotnet >nul 2>&1
if errorlevel 1 (
    echo.
    echo [错误] 没有找到 dotnet 命令，请先安装 .NET SDK 8.0+。
    echo         https://dotnet.microsoft.com/download/dotnet/8.0
    pause
    exit /b 1
)

rem ---- 解析参数 ----
set "MODE=selfcontained"
for %%A in (%*) do (
    if /i "%%A"=="framework" set "MODE=framework"
)

echo.
echo 当前 .NET SDK:
dotnet --version
echo.
if /i "%MODE%"=="framework" (
    echo 模式：依赖框架版（体积小，目标机需装 .NET 8 桌面运行时）
) else (
    echo 模式：自包含单文件（体积大，目标机无需任何运行时）
)
echo.

echo [1/3] 正在发布 ...
if /i "%MODE%"=="framework" (
    dotnet publish "AutoUnzip\AutoUnzip.csproj" -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=false -p:DebugType=None -p:DebugSymbols=false --nologo
) else (
    dotnet publish "AutoUnzip\AutoUnzip.csproj" -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true -p:DebugType=None -p:DebugSymbols=false --nologo
)
if errorlevel 1 (
    echo.
    echo 发布失败，请查看上方报错。
    pause
    exit /b 1
)

echo.
echo [2/3] 复制 exe 到项目根目录 ...
set "SRC=AutoUnzip\bin\Release\net8.0-windows\win-x64\publish\自动解压软件.exe"
if not exist "%SRC%" (
    echo 未找到发布产物：%SRC%
    pause
    exit /b 1
)
copy /y "%SRC%" "自动解压软件CSharp.exe" >nul
if errorlevel 1 (
    echo 复制失败：可能 自动解压软件CSharp.exe 正在运行，请先关闭它再打包。
    pause
    exit /b 1
)

echo.
echo [3/3] 完成！
echo   可执行文件：%~dp0自动解压软件CSharp.exe
echo   大小：
for %%F in ("自动解压软件CSharp.exe") do echo         %%~zF 字节
echo.
if /i "%MODE%"=="framework" (
    echo 注意：这是依赖框架版，目标电脑需安装 .NET 8 桌面运行时。
    echo       想要随便拷到哪都能跑的版本，直接运行 打包.bat（不带参数）。
) else (
    echo 这是自包含单文件，双击即用，目标电脑无需安装 .NET 或 Python。
)
echo.
pause
