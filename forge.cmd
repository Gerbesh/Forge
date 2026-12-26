@echo off
setlocal
if /i "%~1"=="build" (
  python "%~dp0tools\build.py" --player
) else (
  python "%~dp0tools\build.py"
)
if errorlevel 1 exit /b 1
if /i "%~1"=="impact" goto impact
if /i "%~1"=="context" if /i "%~5"=="--source" goto impact
"%~dp0out\cli\forge.exe" %*
exit /b %errorlevel%
:impact
dotnet run --project "%~dp0tools\Impact" -c Release --no-launch-profile -- "%~dp0out\cli\Forge.SDK.dll" %*
exit /b %errorlevel%
