@echo off
setlocal
cd /d "%~dp0"

rem Release Native AOT publish into publish\. Strips PDBs/LIBs and copies Data/Tools.
rd /s /q "publish" 2>nul

dotnet publish JeekWindowsOptimizer\JeekWindowsOptimizer.csproj -c Release -r win-x64 -o publish
if errorlevel 1 (
    pause
    exit /b 1
)

dotnet publish tools\JeekWindowsOptimizerMcp\JeekWindowsOptimizerMcp.csproj -c Release -r win-x64 -p:PublishAot=true -o publish
if errorlevel 1 echo Warning: MCP adapter publish failed

xcopy /e /i /y "bin\Data" "publish\Data" >nul
xcopy /e /i /y "bin\Tools" "publish\Tools" >nul
copy /y "bin\dotnet-install.ps1" "publish\" >nul

del /q /s publish\*.pdb publish\*.lib 2>nul

endlocal
