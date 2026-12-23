@echo off
rem Makes SimplePhotoCatalog Server start automatically whenever this PC starts (even before anyone signs in),
rem and lets other computers on your home network reach it. Right-click this file and choose "Run as administrator".
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
  echo.
  echo  Please right-click this file and choose "Run as administrator".
  echo.
  pause
  exit /b 1
)
rem Updating: stop the version that is running now, so the new one can start.
schtasks /End /TN "SimplePhoto Server" >nul 2>&1
taskkill /IM SimplePhotoCatalog-Server.exe /F >nul 2>&1
rem Also stop the server from before it was renamed.
taskkill /IM SimplePhoto-Server.exe /F >nul 2>&1
timeout /t 2 /nobreak >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install-task.ps1"
if errorlevel 1 (
  echo.
  echo  Installing the startup task did not work. Please send a photo of this window to whoever helps you.
  pause
  exit /b 1
)
rem Remove any old rules for this program (including "blocked" ones Windows makes when its firewall question
rem is cancelled), then allow it, so Windows never needs to ask about it.
netsh advfirewall firewall delete rule name=all program="%~dp0SimplePhotoCatalog-Server.exe" >nul 2>&1
netsh advfirewall firewall delete rule name="SimplePhoto Server" >nul 2>&1
netsh advfirewall firewall add rule name="SimplePhoto Server" dir=in action=allow program="%~dp0SimplePhotoCatalog-Server.exe" profile=private,domain >nul
netsh advfirewall firewall add rule name="SimplePhoto Server" dir=in action=allow protocol=TCP localport=5180 profile=private,domain
timeout /t 5 /nobreak >nul
echo.
echo  Done. SimplePhotoCatalog Server is running and will start with Windows.
echo  The name and access key to type into SimplePhotoCatalog are shown next.
echo.
notepad "%ProgramData%\SimplePhoto Server\how-to-connect.txt"
