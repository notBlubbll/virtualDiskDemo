@echo off
echo Creating unmount sentinel...
echo. > "%TEMP%\VirtualStorage.unmount"
echo Waiting for VirtualStorage to release Z:...
timeout /t 8 /nobreak >nul
net use Z: /delete /y >nul 2>&1
echo Done. Z: unmounted.
pause
