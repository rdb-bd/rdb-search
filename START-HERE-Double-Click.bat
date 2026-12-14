@echo off
title RDB Search
cd /d "%~dp0"

rem Builds RDBSearch.exe with the compiler already inside Windows.
rem No administrator permission. No install. Nothing is downloaded.
rem If the app code is newer than the exe, it rebuilds first, so an
rem updated copy always runs the newest version.

if exist "RDBSearch.exe" (
    powershell -NoProfile -Command "if ((Get-Item 'RDBSearch.cs').LastWriteTime -le (Get-Item 'RDBSearch.exe').LastWriteTime) { exit 0 } else { exit 1 }"
    if not errorlevel 1 (
        start "" "RDBSearch.exe"
        exit /b 0
    )
    echo New version found, updating RDB Search...
)

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo Windows compiler not found on this PC.
    echo RDB Search needs Windows 10 or 11 with .NET Framework, which is normally built in.
    pause
    exit /b 1
)

rem Close any running copy first, otherwise Windows locks the exe
rem and the new version cannot be written over it.
taskkill /im RDBSearch.exe /f >nul 2>&1
ping 127.0.0.1 -n 2 >nul

echo Building RDB Search, please wait a few seconds...
"%CSC%" /nologo /target:winexe /optimize+ /out:"RDBSearch.exe" /win32icon:"RDBSearch.ico" /win32manifest:"app.manifest" /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll "RDBSearch.cs"

if not exist "RDBSearch.exe" (
    echo.
    echo Build failed. Please send a screenshot of this window.
    pause
    exit /b 1
)

echo Done. Opening RDB Search...
start "" "RDBSearch.exe"
exit /b 0
