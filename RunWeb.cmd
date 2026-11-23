@echo off
rem DNF_ScriptViewer web viewer (Debug, test inputs included): http://localhost:5103
rem Double-click to run. The browser opens after a few seconds. Close this window to stop the server.
cd /d "%~dp0"
start "" cmd /c "timeout /t 8 >nul & start http://localhost:5103"
dotnet run --project src\DNF_ScriptViewer.Web --launch-profile http
pause
