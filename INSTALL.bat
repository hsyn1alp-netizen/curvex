@echo off
chcp 65001 >nul
title Curvex - Kurulum / Install
echo ==========================================================
echo   Curvex kurulumu basliyor / Curvex setup starting
echo   Log: config\install.log
echo ==========================================================
powershell -NoProfile -ExecutionPolicy Bypass -Command "$log='%~dp0config\install.log'; try { & '%~dp0install.ps1' -NoRegister *>&1 | Tee-Object -FilePath $log } catch { $_ | Out-String | Tee-Object -FilePath $log -Append; exit 1 }; if ($LASTEXITCODE) { exit $LASTEXITCODE }"
if errorlevel 1 (
  echo.
  echo [HATA/ERROR] Kurulum tamamlanamadi - config\install.log dosyasina bakin.
  echo              Setup failed - see config\install.log
  pause
  exit /b 1
)
echo.
echo Claude masaustu uygulamasina kaydediliyor / Registering with Claude Desktop...
powershell -NoProfile -ExecutionPolicy Bypass -Command "& '%~dp0tools\register-claude-desktop.ps1' *>&1 | Tee-Object -FilePath '%~dp0config\install.log' -Append"
echo.
echo ==========================================================
echo   Bitti. Claude uygulamasini TAMAMEN kapatip yeniden acin.
echo   Done. Fully quit Claude (tray icon - Quit) and reopen it.
echo   Ayrintilar / details: config\install.log
echo ==========================================================
pause
