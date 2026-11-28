@echo off
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Desktop')+'\En ce moment.lnk'); $s.TargetPath='%~dp0Programme\NowPlaying.exe'; $s.WorkingDirectory='%~dp0Programme'; $s.Save()"
echo Raccourci cree sur le bureau.
timeout /t 3 >nul
