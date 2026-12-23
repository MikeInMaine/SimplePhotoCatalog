@echo off
rem Shows whether SimplePhotoCatalog Server is running, and its recent log.
echo.
echo  ===== Startup task =====
schtasks /Query /TN "SimplePhoto Server" /V /FO LIST 2>nul | findstr /I /C:"Status" /C:"Last Run Time" /C:"Last Result" /C:"Task To Run"
if errorlevel 1 echo  The startup task is NOT installed. Run the Install file as administrator.
echo.
echo  ===== Is it listening on port 5180? =====
netstat -ano | findstr /R /C:":5180 .*LISTENING" >nul
if errorlevel 1 (echo  NO - SimplePhotoCatalog Server is not running.) else (echo  YES - SimplePhotoCatalog Server is running.)
echo.
echo  ===== Network type (must be Private for other computers to connect) =====
powershell -NoProfile -Command "Get-NetConnectionProfile | ForEach-Object { '  ' + $_.InterfaceAlias + ': ' + $_.NetworkCategory }"
echo.
echo  ===== Last lines of the server log =====
powershell -NoProfile -Command "if (Test-Path \"$env:ProgramData\SimplePhoto Server\server-log.txt\") { Get-Content \"$env:ProgramData\SimplePhoto Server\server-log.txt\" -Tail 15 } else { 'No log yet.' }"
echo.
pause
