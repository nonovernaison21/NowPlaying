@echo off
rem Lance l'appli au demarrage de Windows (cachee dans la zone de notification, elle s'ouvre quand la musique demarre)
reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v NowPlaying /t REG_SZ /d "\"%~dp0Programme\NowPlaying.exe\" --tray" /f >nul
start "" "%~dp0Programme\NowPlaying.exe" --tray
echo Ouverture automatique activee.
timeout /t 3 >nul
