@echo off
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\dump-swconst.ps1"
timeout /t 3 /nobreak >nul
