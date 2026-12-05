@echo off
setlocal
cd /d "%~dp0"
python build_spectrum.py --upload %*
set "RELEASE_EXIT=%errorlevel%"
pause
exit /b %RELEASE_EXIT%
