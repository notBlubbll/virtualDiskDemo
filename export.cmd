@echo off
cd /d "%~dp0"
echo Exporting SandboxContainer.vdisk to SandboxContainer.zip ...
bin\Release\net11.0\VirtualStorage.exe --export SandboxContainer.zip
echo.
echo Done. Open SandboxContainer.zip in 7-Zip or Explorer to browse the capsule.
pause
