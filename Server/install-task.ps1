# Registers SimplePhotoCatalog Server as a Windows scheduled task that keeps it running.
# Called by "Install - start with Windows (run as administrator).cmd".
$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot
$exe = Join-Path $dir 'SimplePhotoCatalog-Server.exe'
$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $dir

# 1) When Windows starts (a minute later, so the network is ready).
$boot = New-ScheduledTaskTrigger -AtStartup
$boot.Delay = 'PT1M'
# 2) Every 5 minutes, start it if it isn't running. This also covers "Shut down" with Windows Fast Startup
#    (which doesn't count as a start), waking from sleep, and the server stopping for any reason.
$check = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 9999)

$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1)
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest

Register-ScheduledTask -TaskName 'SimplePhoto Server' -Action $action -Trigger @($boot, $check) `
    -Settings $settings -Principal $principal -Force | Out-Null
Start-ScheduledTask -TaskName 'SimplePhoto Server'
Write-Host ' The SimplePhotoCatalog Server task is installed.'
