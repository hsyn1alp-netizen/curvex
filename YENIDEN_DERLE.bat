@echo off
chcp 65001 >nul
echo Curvex yeniden derleniyor... (log: config\test\build.log)
taskkill /IM CurvexExecution.exe /F >nul 2>&1
timeout /t 2 /nobreak >nul
powershell -NoProfile -ExecutionPolicy Bypass -Command "& '%~dp0build.ps1' *>&1 | Tee-Object -FilePath '%~dp0config\test\build.log'"
echo.
echo Bitti. Bu pencereyi kapatabilirsiniz.
timeout /t 15
