@echo off
setlocal

cd /d "%~dp0.."

python Scripts\build.py %*
exit /b %errorlevel%
