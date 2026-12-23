@echo off
if exist "%ProgramData%\SimplePhoto Server\how-to-connect.txt" (
  notepad "%ProgramData%\SimplePhoto Server\how-to-connect.txt"
) else (
  echo SimplePhotoCatalog Server hasn't run yet. Start SimplePhotoCatalog-Server.exe or run the Install file first.
  pause
)
