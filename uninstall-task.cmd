@echo off
chcp 65001 >nul
rem 移除关机清理计划任务
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell.exe -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','%~dp0install-task.ps1','-Uninstall' -Verb RunAs"
echo.
echo 已请求管理员权限；UAC 弹窗请点「是」。
pause
