@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo 正在启动 自动解压软件 ...
py -3.14 -X utf8 auto_unzip.py
if errorlevel 1 (
    echo.
    echo 启动失败。请确认已安装 Python 3.14（py -3.14 -V 可验证）。
    pause
)
