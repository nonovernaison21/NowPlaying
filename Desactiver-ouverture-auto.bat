@echo off
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v NowPlaying /f >nul 2>&1
echo Ouverture automatique desactivee.
timeout /t 3 >nul
