@echo off
setlocal
cd /d "%~dp0"

set "APP_EXE=%~dp0bin\JeekWindowsOptimizer.exe"
powershell -NoProfile -Command "$exe = [System.IO.Path]::GetFullPath($env:APP_EXE); Get-Process JeekWindowsOptimizer -ErrorAction SilentlyContinue | Where-Object { try { $_.Path -eq $exe } catch { $false } } | ForEach-Object { Stop-Process -Id $_.Id -Force; $_.WaitForExit(5000) | Out-Null }"

dotnet build JeekWindowsOptimizer\JeekWindowsOptimizer.csproj
if errorlevel 1 (
    pause
    exit /b 1
)

start "" "%APP_EXE%"

endlocal
