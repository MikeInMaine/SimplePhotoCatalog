# Runs the finished program on a few made-up photos with a pretend AI, and checks what happens after clicking Start:
#   1. it works through the photos without asking anything, and the counter of the first check moves
#   2. photos that are gone show up as an "N missing" link, not a question
#   3. with "Ask me before continuing after Start" on, it asks first
#   4. a problem (the AI isn't running) does show a message
#   5. the window keeps responding while the library has photos on a PC that is switched off
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference = 'Stop'
# This test replaces the program's settings and library, so never run it on a computer where someone uses the program.
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This test only runs on GitHub, because it would replace your photo library.' }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing.Common
$A = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'SimplePhoto'
$photos = Join-Path $env:RUNNER_TEMP 'smoke-photos'

function Condition($property, $value) { [System.Windows.Automation.PropertyCondition]::new($property, $value) }
function Find($root, $id) { $root.FindFirst($Tree::Descendants, (Condition $A::AutomationIdProperty $id)) }
function Status { (Find $script:window 'StatusText').Current.Name }

# The message box that is open now, or nothing.
function Dialog {
    $all = [System.Windows.Automation.AndCondition]::new((Condition $A::ProcessIdProperty $script:app.Id), (Condition $A::ClassNameProperty '#32770'))
    foreach ($root in $A::RootElement, $script:window) {
        $d = $root.FindFirst($Tree::Children, $all)
        if ($d) { return $d }
    }
}
function DialogText($d) {
    Start-Sleep 1 # the box may still be opening
    $texts = $d.FindAll($Tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $d.Current.Name + ': ' + (($texts | ForEach-Object { $_.Current.Name }) -join ' ')
}

function Open($settings) {
    New-Item $data -ItemType Directory -Force | Out-Null
    (@{ RootFolder = $photos; Provider = 'Ollama'; OllamaModel = 'gemma4' } + $settings) | ConvertTo-Json | Set-Content (Join-Path $data 'settings.json')
    $script:app = Start-Process $Exe -PassThru
    for ($i = 0; $i -lt 60 -and -not $app.HasExited -and $app.MainWindowHandle -eq 0; $i++) { Start-Sleep 1; $app.Refresh() }
    if ($app.HasExited) { throw "The program closed by itself, exit code $($app.ExitCode)" }
    $script:window = $A::FromHandle($app.MainWindowHandle)
    Start-Sleep 3
    Write-Host "Opened: $($window.Current.Name)"
}
function Click-Start {
    (Find $window 'StartButton').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Close-App { Stop-Process $app; $app.WaitForExit() }

# Waits for the run to end. Any message box is a failure.
function Wait-Finished($expected) {
    $script:seen = @()
    $end = (Get-Date).AddMinutes(2)
    while ((Get-Date) -lt $end) {
        # Read the status line often while the first check runs, to see its counter move.
        for ($n = 0; $n -lt 20; $n++) { $script:seen += Status; Start-Sleep -Milliseconds 20 }
        $d = Dialog
        if ($d) { throw "A message appeared: $(DialogText $d)" }
        if ((Find $window 'StartButton').Current.IsEnabled -and (Status) -like $expected) { Write-Host "  $(Status)"; return }
    }
    throw "It didn't finish. Status: $(Status)"
}
function Wait-Dialog($expected) {
    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep -Milliseconds 500
        $d = Dialog
        if ($d) {
            $t = DialogText $d
            if ($t -notlike $expected) { throw "The wrong message appeared: $t" }
            Write-Host "  Message shown: $t"
            return
        }
    }
    throw "No message appeared. Status: $(Status)"
}
function New-Photo($name, $color) {
    $b = [System.Drawing.Bitmap]::new(400, 300)
    $g = [System.Drawing.Graphics]::FromImage($b)
    $g.Clear($color)
    $b.Save((Join-Path $photos $name), [System.Drawing.Imaging.ImageFormat]::Jpeg)
    $g.Dispose(); $b.Dispose()
}

New-Item $photos -ItemType Directory -Force | Out-Null
New-Photo 'red.jpg' ([System.Drawing.Color]::Red)
1..41 | ForEach-Object { New-Photo "photo$_.jpg" ([System.Drawing.Color]::FromArgb(0, 0, $_ * 6)) }

# The pretend AI is a separate program, so it can simply be closed at the end.
$aiFile = Join-Path $env:RUNNER_TEMP 'pretend-ai.ps1'
Set-Content $aiFile {
    $l = [System.Net.HttpListener]::new()
    $l.Prefixes.Add('http://localhost:11434/')
    $l.Start()
    while ($true) {
        $c = $l.GetContext()
        [void][System.IO.StreamReader]::new($c.Request.InputStream).ReadToEnd()
        $answer = if ($c.Request.Url.AbsolutePath -eq '/api/tags') { @{ models = @(@{ name = 'gemma4:latest' }) } }
        else {
            $photo = @{ title = 'Test photo'; description = 'A plain color.'; keywords = @('test') }
            @{ message = @{ content = ($photo | ConvertTo-Json) } }
        }
        $bytes = [Text.Encoding]::UTF8.GetBytes(($answer | ConvertTo-Json -Depth 5))
        $c.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        $c.Response.Close()
    }
}
$ai = Start-Process pwsh -ArgumentList '-NoProfile', '-File', $aiFile -PassThru -WindowStyle Hidden
Start-Sleep 5

try {
    Write-Host '1. Start works through the photos without asking'
    Open @{}
    Click-Start
    Wait-Finished 'Finished! 42 described.*'
    $counts = @($seen -match '^(Checking new photos|Reading dates of new photos)\.\.\. [1-9]\d* of 42' | Select-Object -Unique)
    if ($counts.Count -eq 0) { throw "The counter didn't move: $(($seen | Select-Object -Unique -First 10) -join ' | ')" }
    Write-Host "  The counter moved, for example: $($counts[0])"

    Write-Host '2. A photo that is gone is a link, not a question'
    Remove-Item (Join-Path $photos 'red.jpg')
    New-Photo 'green.jpg' ([System.Drawing.Color]::Green)
    Click-Start
    Wait-Finished 'Finished! 1 described.*'
    $names = $window.FindAll($Tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }
    if (-not ($names -like '*1 missing*')) { throw 'The "1 missing" link is not shown' }
    Close-App

    Write-Host '3. With the setting on, it asks first'
    New-Photo 'yellow.jpg' ([System.Drawing.Color]::Yellow)
    New-Photo 'red.jpg' ([System.Drawing.Color]::Red) # back again, so nothing is missing
    Open @{ AskBeforeRun = $true }
    Click-Start
    Wait-Dialog 'Ready to start*Found 44 photos*Continue?*'
    Close-App

    Write-Host '4. A problem shows a message'
    Open @{ OllamaUrl = 'http://localhost:11999' }
    Click-Start
    Wait-Dialog "*can't reach Ollama*"
    Close-App

    Write-Host '5. The window keeps responding when part of the library is out of reach'
    # Pretend every photo was last seen on a PC that doesn't answer (nothing uses this address).
    $py = Join-Path $env:RUNNER_TEMP 'move.py'
    Set-Content $py @'
import sqlite3, sys
c = sqlite3.connect(sys.argv[1])
c.execute(r"UPDATE photos SET path = '\\10.255.255.1\photos\' || id || '.jpg'")
c.commit()
print(' ', c.total_changes, 'photos moved out of reach')
'@
    python $py (Join-Path $data 'photos.db')
    if ($LASTEXITCODE -ne 0) { throw 'Could not change the test library' }
    Open @{}
    Click-Start
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $last = ''
    $asked = $sw.Elapsed
    while ($true) {
        Start-Sleep -Milliseconds 300
        # Each round asks the window several things, so a frozen window makes a round take long.
        $wait = ($sw.Elapsed - $asked).TotalSeconds
        if ($wait -gt 5) { throw "The window froze for $([int]$wait) seconds. Status before: $last" }
        $asked = $sw.Elapsed
        $now = Status
        $d = Dialog
        if ($d) { throw "A message appeared: $(DialogText $d)" }
        if ($now -ne $last) { Write-Host "  $([int]$sw.Elapsed.TotalSeconds) s: $now" }
        $last = $now
        if ((Find $window 'StartButton').Current.IsEnabled -and $now -like 'Finished! 1 described.*') { break }
        if ($sw.Elapsed.TotalMinutes -gt 3) { throw "It didn't finish. Status: $now" }
    }
    Close-App
    Write-Host 'All good.'
}
catch {
    Get-Content (Join-Path $data 'log.txt') -Tail 40 -ErrorAction SilentlyContinue
    throw
}
finally {
    if ($app -and -not $app.HasExited) { Stop-Process $app }
    if (-not $ai.HasExited) { Stop-Process $ai }
}
