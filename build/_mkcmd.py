# -*- coding: utf-8 -*-
"""生成交付用的「解除锁定并安装.cmd」。
单独放一个生成脚本，是因为 .cmd 必须用 GBK + CRLF 存盘，
否则 cmd.exe 里中文全是乱码。"""
import io, os

CMD = u"""@echo off
chcp 936 >nul
setlocal
title 课堂工具箱 · 解除锁定并安装
set "HERE=%~dp0"
set "PKG="
for /f "delims=" %%F in ('dir /b /a-d /o-d "%HERE%课堂工具箱-安装包-*.exe" 2^>nul') do if not defined PKG set "PKG=%HERE%%%F"
if not defined PKG goto nopkg

echo.
echo   安装包：%PKG%
echo.
echo   第一步：清除「网络标记」（Zone.Identifier）
powershell -NoProfile -ExecutionPolicy Bypass -Command "$p=$env:PKG; try { Unblock-File -LiteralPath $p -ErrorAction Stop; Write-Host '        已清除。双击不会再弹 SmartScreen。' } catch { Write-Host ('        清除失败：' + $_.Exception.Message) }"
echo.
echo   第二步：启动安装程序
start "" "%PKG%"
exit /b 0

:nopkg
echo.
echo   没有在本文件夹里找到「课堂工具箱-安装包-*.exe」。
echo   请把本文件和安装包放在同一个文件夹里，再双击本文件。
echo.
pause
exit /b 1
"""

out = os.path.join(os.path.dirname(os.path.abspath(__file__)), u"解除锁定并安装.cmd")
io.open(out, "w", encoding="gbk", newline="\r\n").write(CMD)
print("ok", out, os.path.getsize(out), "bytes")
