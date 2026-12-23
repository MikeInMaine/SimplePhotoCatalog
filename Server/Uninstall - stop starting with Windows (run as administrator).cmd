@echo off
rem Stops SimplePhotoCatalog Server and removes it from Windows startup. The shared library itself is kept
rem in %ProgramData%\SimplePhoto Server. Right-click this file and choose "Run as administrator".
net session >nul 2>&1
if errorlevel 1 (
  echo Please right-click this file and choose "Run as administrator".
  pause
  exit /b 1
)
schtasks /End /TN "SimplePhoto Server" >nul 2>&1
schtasks /Delete /TN "SimplePhoto Server" /F
netsh advfirewall firewall delete rule name="SimplePhoto Server"
echo Done. The library is still in "%ProgramData%\SimplePhoto Server".
pause
