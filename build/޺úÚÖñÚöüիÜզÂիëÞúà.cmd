@echo off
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
