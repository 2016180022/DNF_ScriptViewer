@echo off
rem DNF_ScriptViewer release build check: publish (Release, no test inputs) and serve it at http://localhost:5200
rem Double-click to run. Close this window to stop the server. Needs Python 3 for the local static server.
cd /d "%~dp0"
set "PUB=src\DNF_ScriptViewer.Web\bin\Release\net10.0\publish\wwwroot"

echo [1/2] Publish (Release)...
dotnet publish src\DNF_ScriptViewer.Web -c Release -v q -nologo
if errorlevel 1 (
  echo Publish failed.
  pause
  exit /b 1
)

echo [2/2] Serving %PUB% at http://localhost:5200
start "" cmd /c "timeout /t 2 >nul & start http://localhost:5200"
py -3 -m http.server 5200 --bind 127.0.0.1 --directory "%PUB%"
pause
