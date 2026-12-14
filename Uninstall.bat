@echo off
title Uninstall RDB Search
cd /d "%~dp0"

echo This will remove RDB Search from this PC.
echo It deletes the app, its saved index and the Start with Windows entry.
echo Your own files will not be touched. No administrator permission is needed.
echo.
set /p "ANSWER=Type Y and press Enter to uninstall: "
if /i not "%ANSWER%"=="Y" (
    echo Cancelled.
    pause
    exit /b 0
)

rem Stop the app if it is running in the tray.
taskkill /im RDBSearch.exe /f >nul 2>&1
ping 127.0.0.1 -n 2 >nul

rem Remove Start with Windows entry (current user only, no admin).
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v RDBSearch /f >nul 2>&1

rem Remove saved index and journal.
if exist "%LOCALAPPDATA%\RDBSearch" rmdir /s /q "%LOCALAPPDATA%\RDBSearch"

rem Remove app files in this folder.
del /f /q "RDBSearch.exe" >nul 2>&1
del /f /q "RDBSearch.cs" >nul 2>&1
del /f /q "RDBSearch.ico" >nul 2>&1
del /f /q "README-Bangla.txt" >nul 2>&1
del /f /q "START-HERE-Double-Click.bat" >nul 2>&1
del /f /q "app.manifest" >nul 2>&1
del /f /q "SECURITY-Bangla.txt" >nul 2>&1
del /f /q "SHA256.txt" >nul 2>&1

echo.
echo RDB Search has been removed.
echo This uninstall file and its folder will now delete themselves.
ping 127.0.0.1 -n 3 >nul

rem Self-delete: a bat cannot delete itself while running, so hand
rem the last step to a hidden cmd that runs after this window closes.
start "" /min cmd /c "ping 127.0.0.1 -n 2 >nul & del /f /q "%~f0" & rmdir "%~dp0""
exit /b 0
