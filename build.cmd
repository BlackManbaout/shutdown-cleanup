@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul
rem 编译 ShutdownCleanup：只依赖 .NET Framework 4.x 自带的 csc，不需要任何第三方工具链。
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo [x] 找不到 csc.exe（需要 .NET Framework 4.x）
  exit /b 1
)
if not exist "%~dp0dist" mkdir "%~dp0dist"
"%CSC%" /nologo /codepage:65001 /target:exe /platform:anycpu /optimize+ ^
  /r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll ^
  /out:"%~dp0dist\ShutdownCleanup.exe" "%~dp0src\ShutdownCleanup.cs"
if errorlevel 1 (
  echo [x] 编译失败
  exit /b 1
)
copy /y "%~dp0config.json" "%~dp0dist\config.json" >nul
echo [ok] dist\ShutdownCleanup.exe
