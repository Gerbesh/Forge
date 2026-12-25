@echo off
setlocal
if /i "%~1"=="build" (
  python "%~dp0tools\build.py" --player
) else (
  python "%~dp0tools\build.py"
)
if errorlevel 1 exit /b 1
"%~dp0out\cli\forge.exe" %*
exit /b %errorlevel%
