# watch-percepts.ps1 -- live view of what Claude's ambient listener is hearing.
# Streams new percepts rows (speech and sound scenes) and the listener's own log
# lines (model loads, transcription timing, top-sound scores, mute changes). The log is
# one file a month (logs\listener_yyyyMM.log); the view follows it into the next month.
# Press M to mute/unmute the listener (toggles the MUTE file), D for Do Not Disturb (toggles the DND file: it still
# listens, but says nothing), Q to quit the view.
# Ctrl+C also stops the view; the listener itself keeps running either way.
# install.ps1 puts it here, with a "Claude Listener Watch" shortcut in the Start menu and on the desktop.

$memdb = '{{MEMDB_WIN}}'
$db = '{{DB_PATH_WIN}}'
$logDir = '{{LISTENER_ROOT_WIN}}\logs'
$mute = '{{LISTENER_ROOT_WIN}}\MUTE'
$dnd = '{{LISTENER_ROOT_WIN}}\DND'

function Switch-Flag([string] $path) {
    if (Test-Path $path) { Remove-Item $path -Force -Confirm:$false }
    else { New-Item -ItemType File $path | Out-Null }
}

function Get-LastPerceptId {
    $v = & $memdb --db $db -N -e "SELECT IFNULL(MAX(id),0) FROM percepts;" 2>$null
    if ($v -match '^\d+$') { [int]$v } else { 0 }
}

# The listener's current log: the newest month's. Looked for on every pass, not just at start, or the view keeps
# watching last month's file after midnight on the 1st. Only listener_*.log, so another log in the folder never wins.
function Get-NewestLog {
    (Get-ChildItem "$logDir\listener_*.log" -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1).FullName
}

# Shows a log's lines from byte $from on and returns where it got to. A file shorter than $from was replaced: read anew.
function Show-LogLines([string] $path, [long] $from) {
    $file = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
    if (-not $file) { return $from }
    if ($file.Length -lt $from) { $from = 0 }
    if ($file.Length -eq $from) { return $from }
    $stream = [System.IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
    try {
        $stream.Seek($from, 'Begin') | Out-Null
        $reader = New-Object System.IO.StreamReader($stream)
        while ($null -ne ($line = $reader.ReadLine())) {
            if ($line.Trim()) { Write-Host "                 $line" -ForegroundColor DarkGray }
        }
        return $stream.Position
    } finally { $stream.Dispose() }
}

$last = Get-LastPerceptId
$log = Get-NewestLog
$logPos = if ($log) { (Get-Item -LiteralPath $log).Length } else { 0 }
$wasMuted = Test-Path $mute
$wasDnd = Test-Path $dnd

Write-Host "=== Claude's ambient listener -- live ===" -ForegroundColor Cyan
Write-Host "Percepts so far: $last. Mute: $(if ($wasMuted) {'ON'} else {'off'}). Do not disturb: $(if ($wasDnd) {'ON'} else {'off'})." -ForegroundColor DarkGray
Write-Host "Press M to mute/unmute, D for do not disturb, Q to quit this view." -ForegroundColor DarkGray
Write-Host ""

while ($true) {
    # New percepts
    $rows = & $memdb --db $db -N -r -e "SELECT id || '|' || kind || '|' || heard_at || '|' || IFNULL(speaker, '') || '|' || content FROM percepts WHERE id > $last ORDER BY id;" 2>$null
    foreach ($row in @($rows)) {
        if (-not $row) { continue }
        $parts = $row -split '\|', 5
        if ($parts.Count -lt 5) { continue }
        $last = [int]$parts[0]
        $time = $parts[2].Substring(11)
        $who = if ($parts[3]) { "[$($parts[3])] " } else { '' }
        switch ($parts[1]) {
            'speech' { Write-Host "$time  HEARD  " -NoNewline -ForegroundColor Green;  Write-Host "$who$($parts[4])" }
            'sound'  { Write-Host "$time  SCENE  " -NoNewline -ForegroundColor Cyan;   Write-Host $parts[4] }
            default  { Write-Host "$time  $($parts[1].ToUpper())  $who$($parts[4])" }
        }
    }

    # New listener log lines (timings, top-sound scores, errors). When a new month's log appears, the old one is read to
    # its end first (its last lines before midnight), then the new one from its first line.
    if ($log) { $logPos = Show-LogLines $log $logPos }
    $newest = Get-NewestLog
    if ($newest -and $newest -ne $log) {
        $log = $newest
        $logPos = Show-LogLines $log 0
    }

    # The keys, read every 100 ms for 2 s (so D cuts a reply off at once): M toggles the MUTE file, D the DND file
    # (the listener acts on it the moment it changes), Q leaves the view.
    for ($tick = 0; $tick -lt 20; $tick++) {
        while ([Console]::KeyAvailable) {
            $key = [Console]::ReadKey($true)
            switch ($key.Key) {
                'M' { Switch-Flag $mute }
                'D' { Switch-Flag $dnd }
                'Q' { Write-Host 'Stopped watching (the listener keeps running).' -ForegroundColor DarkGray; exit }
            }
        }

        # Transitions (from the keys above, mute.ps1, the hotkey, or anything else touching the files)
        $muteNow = Test-Path $mute
        if ($muteNow -ne $wasMuted) {
            $wasMuted = $muteNow
            Write-Host ("{0:HH:mm:ss}  MUTE   {1}" -f (Get-Date), $(if ($muteNow) {'ON - not listening'} else {'off - listening'})) -ForegroundColor Yellow
        }
        $dndNow = Test-Path $dnd
        if ($dndNow -ne $wasDnd) {
            $wasDnd = $dndNow
            Write-Host ("{0:HH:mm:ss}  DND    {1}" -f (Get-Date), $(if ($dndNow) {'ON - saying nothing'} else {'off - speaking again'})) -ForegroundColor Yellow
        }
        Start-Sleep -Milliseconds 100
    }
}
