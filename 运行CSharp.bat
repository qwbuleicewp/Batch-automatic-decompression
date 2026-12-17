@echo off
chcp 936 >nul
setlocal
cd /d "%~dp0"

rem ============================================================
rem  自动解压软件 C# 版(v3.0.0)- 源码运行器
rem
rem  和 Python 的 运行.bat 一样：直接跑源码，不打包、不需要 exe。
rem  本质：dotnet run 会先做(增量)编译，再启动 WPF 程序。
rem  首次运行需联网还原 NuGet 依赖（约几十秒），之后很快。
rem
rem  刻意不用 delayed expansion：中文 + chcp 936 下 setlocal
rem  enabledelayedexpansion 会报 "Invalid parameter to SETLOCAL command"
rem  （Python 版踩过这个坑，这里沿用同样的写法规避）。
rem ============================================================

where dotnet >nul 2>&1
if errorlevel 1 (
    echo.
    echo [错误] 没有找到 dotnet 命令。
    echo        C# 版需要安装 .NET SDK 8.0 或更高版本。
    echo        下载：https://dotnet.microsoft.com/download/dotnet/8.0
    pause
    exit /b 1
)

echo.
echo 正在检查 .NET SDK ...
dotnet --version
echo.
echo 正在以源码方式启动 C# 版（首次编译稍慢，请稍候）...
echo 关闭程序窗口或按 Ctrl+C 即可退出。
echo.

dotnet run --project "AutoUnzip\AutoUnzip.csproj" -c Debug
if errorlevel 1 (
    echo.
    echo 启动失败。可手动执行下面这条命令查看完整报错：
    echo   dotnet build AutoUnzip.slnx -c Debug
    pause
)
