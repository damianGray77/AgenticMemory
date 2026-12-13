<#
.SYNOPSIS
    Install the claude_memory system into a Claude Code installation on Windows.

.DESCRIPTION
    Nothing to download and no database server: the database is a single SQLite file, driven by
    memdb.exe, which this script compiles from memdb\src with the C# compiler that ships with
    Windows, on top of the SQLite engine that also ships with Windows (winsqlite3.dll).

      1. memdb      compile memdb.exe into <ClaudeHome>\bin
      2. Files      home\*                -> the Claude config folder (~\.claude)
                    consolidator-runner\* -> the consolidation runner folder (C:\Tools\consolidator)
                    reflector-runner\*    -> the reflection runner folder (C:\Tools\reflector)
      3. Database   create or update the database file: tables, full-text indexes, seed rows, views
      3b. Listener  OPTIONAL, off unless -WithListener (or it is already installed, so an upgrade
                    keeps it): listener\src\* -> the voice listener folder (C:\Tools\listener),
                    built with the dotnet SDK when it is installed, and its voice identification
                    pieces with MSVC when Visual Studio's C++ tools are. After the database, because
                    the listener checks for its tables only when it starts. The downloaded speech
                    models stay manual -- see listener\README.md
      4. Settings   SessionStart/SessionEnd hooks in ~\.claude\settings.json, and Claude Code's
                    built-in auto memory turned off (the database replaces it)
      5. Tasks      the 3-hourly consolidation and reflection scheduled tasks, which run claude
                    headless (on by default; -SkipScheduledTasks leaves them out), and, with
                    -RegisterListenerTask, the at-logon listener task

    Run it from a normal PowerShell window, not from inside a Claude Code session: Windows may refuse
    a Claude session's shell permission to create or change scheduled tasks ("Access is denied").

    Safe to re-run, which is also how you upgrade: a file that would change is backed up first to
    ~\.claude\backups\claude-memory-install-<stamp>\, tables are only created when missing, views
    are replaced, reference queries refreshed, and existing config rows kept.

.PARAMETER UserName
    Your name as the skills should use it ("ask <name>", "<name>'s decisions").

.PARAMETER DbPath
    Where the database file lives. Default: <ClaudeHome>\claude_memory.db.

.PARAMETER BackupRoot
    Where each run's backups go, in a claude-memory-install-<stamp> folder: the database copy taken
    before it changes, and every file that would be replaced. Default: <ClaudeHome>\backups. The
    database copy is as big as the database, so point this at a roomy drive if the system drive is not.

.PARAMETER WireSessionClose
    Also add session_close.sh as a SessionEnd hook, so a session's row is marked completed when it
    ends instead of being swept to 'abandoned' by the next boot.

.PARAMETER ClaudeCli
    The claude command-line program the scheduled tasks run. Default: claude.exe / claude.cmd on the
    PATH, else %USERPROFILE%\.local\bin\claude.exe (where Anthropic's native installer puts it). The
    Claude desktop app's own copy does not count: a scheduled task cannot reach it. Without a CLI the
    scheduled tasks are left out, with a warning saying how to add them.

.PARAMETER SkipScheduledTasks
    Leave out the two scheduled tasks that are otherwise registered every run:
      ClaudeMemoryConsolidation  the consolidate-memory-db skill, headless, every 3 hours at :07
      ClaudeReflection           the reflect skill, headless, every 3 hours at :37 (its one-pass-per-day
                                 guard makes the day's first slot the one that reflects)
    Both run only while you are logged on, as you, with your Claude login, and catch up after sleep.

.PARAMETER RegisterConsolidationTask
    No longer needed (the task is on by default); accepted so older command lines still work.

.PARAMETER RegisterReflectionTask
    No longer needed (the task is on by default); accepted so older command lines still work.

.PARAMETER WithListener
    Also install the voice listener (C:\Tools\listener). Off by default; an install that already has
    Listener.exe keeps being updated without it. -SkipListener overrides both.

.PARAMETER RegisterListenerTask
    Register (and start) the Windows scheduled task that runs the voice listener at logon. Implies
    -WithListener. Only useful once the speech models are in <ListenerRoot>\models -- see
    listener\README.md. Voices are named once clips are labelled in VoiceLabeller.exe.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -UserName Alex

.EXAMPLE
    .\install.ps1 -UserName Alex -WithListener -ClaudeCli C:\Tools\npm\claude.cmd
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $UserName,
    [string] $ClaudeHome = (Join-Path $env:USERPROFILE '.claude'),
    [string] $DbPath,
    [string] $ConsolidatorRoot = 'C:\Tools\consolidator',
    [string] $ListenerRoot = 'C:\Tools\listener',
    [string] $ReflectorRoot = 'C:\Tools\reflector',
    [string] $ClaudeCli,
    [string] $BackupRoot,
    [switch] $WireSessionClose,
    [switch] $RegisterConsolidationTask,
    [string] $TaskName = 'ClaudeMemoryConsolidation',
    [switch] $RegisterReflectionTask,
    [string] $ReflectionTaskName = 'ClaudeReflection',
    [switch] $RegisterListenerTask,
    [string] $ListenerTaskName = 'ClaudeListener',
    [switch] $SkipFiles,
    [switch] $SkipDatabase,
    [switch] $SkipSettings,
    [switch] $SkipScheduledTasks,
    [switch] $WithListener,
    [switch] $SkipListener
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $repo 'tools\common.ps1')
$manifest = Import-PowerShellDataFile (Join-Path $repo 'manifest.psd1')
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
# (PowerShell names are case-blind: this replaces the -BackupRoot parameter's value with the run's own folder.)
$backupRoot = Join-Path $(if ($BackupRoot) { $BackupRoot } else { Join-Path $ClaudeHome 'backups' }) "claude-memory-install-$stamp"
$ClaudeHome = $ClaudeHome.TrimEnd('\', '/')
if (-not $DbPath) { $DbPath = Join-Path $ClaudeHome 'claude_memory.db' }
$memdb = Join-Path $ClaudeHome 'bin\memdb.exe'

function Write-Step([string] $Message) { Write-Host ''; Write-Host "== $Message" -ForegroundColor Cyan }
function Write-Item([string] $State, [string] $What) { Write-Host ("   {0,-10} {1}" -f $State, $What) }

# Stops the running listener (it holds bin\Listener.exe locked) and returns whether one ran. Each Listener.exe
# goes with the launchers above it that name the listener folder in their command line -- the task's conhost, or
# a launcher script that would only start it again, which Register-ScheduledTask -Force leaves running -- and
# with everything below it: the voice brain and noticer claude sessions, which Stop-Process alone leaves behind.
function Stop-Listener([string] $Root, [string] $TaskName) {
    # Native stderr redirected under 'Stop' is a terminating error in Windows PowerShell, and taskkill /T
    # writes to stderr whenever a child exits before it gets there.
    $ErrorActionPreference = 'Continue'
    $rootDir = $Root.TrimEnd('\') + '\'
    $listeners = @(Get-CimInstance Win32_Process -Filter "Name = 'Listener.exe'" | Where-Object {
        -not $_.ExecutablePath -or $_.ExecutablePath.StartsWith($rootDir, [StringComparison]::OrdinalIgnoreCase) })
    if ($listeners.Count -eq 0) { return $false }

    $tops = foreach ($p in $listeners) {
        $top = $p
        while ($true) {
            $parent = Get-CimInstance Win32_Process -Filter "ProcessId = $($top.ParentProcessId)"
            # A parent younger than its child is an unrelated process that reused an exited parent's id.
            if (-not $parent -or $parent.CreationDate -gt $top.CreationDate -or -not $parent.CommandLine -or
                $parent.CommandLine.IndexOf($rootDir, [StringComparison]::OrdinalIgnoreCase) -lt 0) { break }
            $top = $parent
        }
        $top.ProcessId
    }
    schtasks /end /tn $TaskName 2>$null | Out-Null
    foreach ($id in @($tops | Sort-Object -Unique)) { taskkill /PID $id /T /F 2>$null | Out-Null }
    Start-Sleep -Seconds 2
    return $true
}

# =============================================================================================
# Inputs
# =============================================================================================
Write-Step 'Checking inputs'

# The name is written into SQL string literals and prose; keep its alphabet simple.
if ($UserName -notmatch '^[A-Za-z][A-Za-z .-]*$') { throw '-UserName: letters, spaces, dots and hyphens only.' }
if ($DbPath -match "'") { throw '-DbPath must not contain a single quote.' }

if (-not $ClaudeCli) {
    foreach ($name in @('claude.exe', 'claude.cmd')) {
        $cmd = Get-Command $name -ErrorAction SilentlyContinue
        if ($cmd) { $ClaudeCli = $cmd.Source; break }
    }
    if (-not $ClaudeCli) {
        $native = Join-Path $env:USERPROFILE '.local\bin\claude.exe'
        if (Test-Path -LiteralPath $native) { $ClaudeCli = $native }
    }
}
$cliFound = [bool]$ClaudeCli
if ($cliFound) { Write-Item 'claude' $ClaudeCli }
else {
    $ClaudeCli = 'claude'
    Write-Warning ('claude command-line program not found, so the consolidation and reflection tasks will be left out ' +
        '(the Claude desktop app''s own copy cannot be run by a scheduled task). Install it in PowerShell with ' +
        '"irm https://claude.ai/install.ps1 | iex", run "claude" once to sign in, then run this installer again.')
}

# The listener is opt-in. An install that already has it keeps being updated, so re-running the
# installer on a machine that uses it does not quietly freeze it at an old version.
$installListener = -not $SkipListener -and (
    $WithListener -or $RegisterListenerTask -or (Test-Path -LiteralPath (Join-Path $ListenerRoot 'bin\Listener.exe')))
$registerTasks = -not $SkipScheduledTasks -and $cliFound

$bash = Get-Command bash -ErrorAction SilentlyContinue
if (-not $bash -and -not (Test-Path 'C:\Program Files\Git\bin\bash.exe')) {
    Write-Warning 'bash not found. The session boot hook and the scanner need Git for Windows (Git Bash).'
}

$map = Get-TokenMap -UserName $UserName -ClaudeHome $ClaudeHome -DbPath $DbPath `
    -ConsolidatorRoot $ConsolidatorRoot -ClaudeCli $ClaudeCli -ListenerRoot $ListenerRoot -ReflectorRoot $ReflectorRoot
Write-Item 'home' $map.CLAUDE_HOME_WIN
Write-Item 'database' $map.DB_PATH_WIN
Write-Item 'runner' $map.CONSOLIDATOR_ROOT_WIN

# =============================================================================================
# Rendering
# =============================================================================================
function Expand-Template([string] $Source) {
    $text = Read-Utf8 $Source
    foreach ($k in $map.Keys) { $text = $text.Replace("{{$k}}", [string]$map[$k]) }
    $left = @([regex]::Matches($text, '\{\{[A-Z_]+\}\}') | ForEach-Object { $_.Value } | Select-Object -Unique)
    if ($left.Count -gt 0) { throw "Unfilled token(s) $($left -join ', ') in $Source" }
    # Bash scripts must be LF whatever git checked out.
    if ($Source.EndsWith('.sh')) { $text = $text.Replace("`r`n", "`n") }
    return $text
}

function Save-Backup([string] $Target, [string] $Root) {
    $rel = $Target.Substring($Root.TrimEnd('\').Length).TrimStart('\')
    $dest = Join-Path $backupRoot $rel
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
    Copy-Item -LiteralPath $Target -Destination $dest -Force
}

# Write $Text to $Target, backing up a different existing file first. Returns what happened.
function Set-InstalledFile([string] $Target, [string] $Text, [string] $Root) {
    if (Test-Path -LiteralPath $Target) {
        if ((Read-Utf8 $Target) -ceq $Text) { return 'unchanged' }
        Save-Backup $Target $Root
        Write-Utf8 $Target $Text
        return 'updated'
    }
    Write-Utf8 $Target $Text
    return 'created'
}

# A Windows shortcut (.lnk) that runs a PowerShell script in its own window. Saved only when missing or pointing
# elsewhere, so one already right keeps whatever was set on it by hand (window size, font). Returns what happened.
function Set-Shortcut([string] $Path, [string] $Script, [string] $WorkDir, [string] $Description, [string] $Icon) {
    $target = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $arguments = "-NoExit -ExecutionPolicy Bypass -File `"$Script`""
    $existed = Test-Path -LiteralPath $Path
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($Path)
    if ($existed -and $link.TargetPath -eq $target -and $link.Arguments -eq $arguments -and $link.WorkingDirectory -eq $WorkDir) {
        return 'unchanged'
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path) | Out-Null
    $link.TargetPath = $target
    $link.Arguments = $arguments
    $link.WorkingDirectory = $WorkDir
    $link.Description = $Description
    $link.IconLocation = $Icon
    $link.Save()
    if ($existed) { 'updated' } else { 'created' }
}

# CLAUDE.md may already hold someone's own instructions. Keep them: the rules go in a marked block
# that a re-install replaces in place. A CLAUDE.md that IS the rules (an earlier install into an
# empty folder) is simply replaced.
$blockBegin = '<!-- BEGIN claude-memory rules (managed by install.ps1) -->'
$blockEnd   = '<!-- END claude-memory rules -->'
function Merge-ClaudeMd([string] $Target, [string] $Rules) {
    if (-not (Test-Path -LiteralPath $Target)) { return $Rules }
    $existing = Read-Utf8 $Target
    $b = $existing.IndexOf($blockBegin)
    $e = $existing.IndexOf($blockEnd)
    if ($b -ge 0 -and $e -gt $b) {
        return $existing.Substring(0, $b) + $blockBegin + "`n" + $Rules.TrimEnd() + "`n" + $existing.Substring($e)
    }
    if ($existing.Contains('The Database Is Your Memory')) { return $Rules }
    return $existing.TrimEnd() + "`n`n" + $blockBegin + "`n" + $Rules.TrimEnd() + "`n" + $blockEnd + "`n"
}

# =============================================================================================
# 1. memdb
# =============================================================================================
if (-not $SkipFiles -or -not (Test-Path -LiteralPath $memdb)) {
    Write-Step "Compiling memdb.exe into $(Split-Path -Parent $memdb)"
    # csc stamps every build differently, so compare the SOURCE: an unchanged memdb.exe is left alone
    # (replacing it would also fail while another session is running it).
    $srcText = (@(Get-ChildItem -LiteralPath (Join-Path $repo 'memdb\src') -Filter *.cs | Sort-Object Name) +
                @(Get-Item -LiteralPath (Join-Path $repo 'memdb\build.ps1')) |
                ForEach-Object { $_.Name + "`n" + (Read-Utf8 $_.FullName) }) -join "`n"
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $srcHash = -join ($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($srcText)) | ForEach-Object { $_.ToString('x2') })
    $hashFile = Join-Path (Split-Path -Parent $memdb) 'memdb.srchash'
    $oldHash = if (Test-Path -LiteralPath $hashFile) { (Read-Utf8 $hashFile).Trim() } else { '' }
    if ((Test-Path -LiteralPath $memdb) -and $oldHash -eq $srcHash) {
        Write-Item 'unchanged' 'bin\memdb.exe'
    } else {
        $built = Join-Path $env:TEMP "claude-memory-memdb-$stamp.exe"
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'memdb\build.ps1') -OutFile $built | Out-Null
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $built)) { throw 'memdb build failed; run memdb\build.ps1 to see the compiler output.' }
        try {
            if (Test-Path -LiteralPath $memdb) {
                Save-Backup $memdb $ClaudeHome
                try { Copy-Item -LiteralPath $built -Destination $memdb -Force }
                catch { throw "Could not replace $memdb (is a memdb command still running?). Close it and re-run. $_" }
                Write-Item 'updated' 'bin\memdb.exe'
            } else {
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $memdb) | Out-Null
                Copy-Item -LiteralPath $built -Destination $memdb -Force
                Write-Item 'created' 'bin\memdb.exe'
            }
            Write-Utf8 $hashFile ($srcHash + "`n")
        } finally { Remove-Item -LiteralPath $built -ErrorAction SilentlyContinue }
    }

    # memdb finds the database next to its bin folder unless told otherwise.
    $defaultDb = [System.IO.Path]::GetFullPath((Join-Path $ClaudeHome 'claude_memory.db'))
    $pathFile = Join-Path (Split-Path -Parent $memdb) 'memdb.dbpath'
    if ([System.IO.Path]::GetFullPath($DbPath) -ne $defaultDb) {
        Write-Item (Set-InstalledFile $pathFile ("# database used by memdb.exe (written by install.ps1)`n" + $DbPath + "`n") $ClaudeHome) 'bin\memdb.dbpath'
    } elseif (Test-Path -LiteralPath $pathFile) {
        Save-Backup $pathFile $ClaudeHome; Remove-Item -LiteralPath $pathFile; Write-Item 'removed' 'bin\memdb.dbpath'
    }
}

# =============================================================================================
# 2. Files
# =============================================================================================
if (-not $SkipFiles) {
    Write-Step "Installing files into $($map.CLAUDE_HOME_WIN)"
    foreach ($rel in $manifest.Home) {
        $text = Expand-Template (Join-Path $repo "home\$rel")
        $target = Join-Path $ClaudeHome $rel
        if ($rel -eq 'CLAUDE.md') { $text = Merge-ClaudeMd $target $text }
        Write-Item (Set-InstalledFile $target $text $ClaudeHome) $rel
    }

    Write-Step "Installing the consolidation runner into $($map.CONSOLIDATOR_ROOT_WIN)"
    foreach ($rel in $manifest.Runner) {
        $text = Expand-Template (Join-Path $repo "consolidator-runner\$rel")
        Write-Item (Set-InstalledFile (Join-Path $ConsolidatorRoot $rel) $text $ConsolidatorRoot) $rel
    }
    foreach ($d in @('logs', 'runs')) { New-Item -ItemType Directory -Force -Path (Join-Path $ConsolidatorRoot $d) | Out-Null }

    Write-Step "Installing the reflection runner into $($map.REFLECTOR_ROOT_WIN)"
    foreach ($rel in $manifest.Reflector) {
        $text = Expand-Template (Join-Path $repo "reflector-runner\$rel")
        Write-Item (Set-InstalledFile (Join-Path $ReflectorRoot $rel) $text $ReflectorRoot) $rel
    }
    foreach ($d in @('logs', 'runs')) { New-Item -ItemType Directory -Force -Path (Join-Path $ReflectorRoot $d) | Out-Null }
}

# =============================================================================================
# 3. Database
# =============================================================================================
if (-not $SkipDatabase) {
    Write-Step "Building database $($map.DB_PATH_WIN)"
    $isNew = -not (Test-Path -LiteralPath $DbPath)
    if (-not $isNew) {
        # A consistent copy first: VACUUM INTO works while other sessions have the database open.
        $copy = Join-Path $backupRoot ('claude_memory-before-install.db')
        New-Item -ItemType Directory -Force -Path $backupRoot | Out-Null
        Invoke-MemdbCapture -Memdb $memdb -Arguments @('--db', $DbPath, '-e', ("VACUUM INTO '" + $copy.Replace('\', '/') + "';")) | Out-Null
        Write-Item 'backed up' $copy
    }
    $tmp = Join-Path $env:TEMP "claude-memory-install-$stamp"
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    try {
        $i = 0
        foreach ($step in $manifest.Database) {
            $kind, $rel = $step -split ':', 2
            $src = Join-Path $repo ("{0}\{1}" -f ($(if ($kind -eq 'db') { 'db' } else { 'home' })), $rel)
            $i++
            $rendered = Join-Path $tmp ('{0:D2}_{1}' -f $i, [System.IO.Path]::GetFileName($rel))
            Write-Utf8 $rendered (Expand-Template $src)
            $memdbArgs = @('--db', $DbPath, '-f', $rendered)
            if ($i -eq 1) { $memdbArgs = @('--create') + $memdbArgs }
            Invoke-MemdbCapture -Memdb $memdb -Arguments $memdbArgs | Out-Null
            Write-Item 'applied' $step
        }
        # CREATE TABLE IF NOT EXISTS leaves a table that is already there as it was, so a column added to the schema
        # later is added here to a database that lacks it.
        foreach ($c in $manifest.AddedColumns) {
            $has = (Invoke-MemdbCapture -Memdb $memdb -Arguments @('--db', $DbPath, '-N', '-e',
                "SELECT count(*) FROM pragma_table_info('$($c.Table)') WHERE name = '$($c.Column)';")).Trim()
            if ($has -eq '0') {
                Invoke-MemdbCapture -Memdb $memdb -Arguments @('--db', $DbPath, '-e',
                    "ALTER TABLE $($c.Table) ADD COLUMN $($c.Column) $($c.Definition);") | Out-Null
                Write-Item 'added' "$($c.Table).$($c.Column)"
            }
        }
        # Restructures a column cannot be added for (the database was backed up above).
        foreach ($u in $manifest.Upgrades) {
            $due = (Invoke-MemdbCapture -Memdb $memdb -Arguments @('--db', $DbPath, '-N', '-e', $u.When)).Trim()
            if ($due -ne '0') {
                $upgradeSql = Join-Path $tmp 'upgrade.sql'
                Write-Utf8 $upgradeSql $u.Sql
                Invoke-MemdbCapture -Memdb $memdb -Arguments @('--db', $DbPath, '-f', $upgradeSql) | Out-Null
                Write-Item 'upgraded' $u.Name
            }
        }
        $verbatim = (Invoke-MemdbCapture -Memdb $memdb -Arguments @('--db', $DbPath, '-N', '-e',
            "SELECT count(*) FROM transcripts WHERE trim_version = 0;")).Trim()
        if ($verbatim -ne '0') {
            Write-Item 'note' ("$verbatim transcript(s) were archived before trimming; to trim them and return the space run: " +
                "powershell -NoProfile -ExecutionPolicy Bypass -File `"$($map.CLAUDE_HOME_WIN)\archive_transcripts.ps1`" -Retrim")
        }
    } finally {
        Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }

    $sql = "SELECT " +
        "(SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite%' AND name NOT LIKE '%fts%'), " +
        "(SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE%fts5%'), " +
        "(SELECT COUNT(*) FROM sqlite_schema WHERE type = 'view'), " +
        "(SELECT COUNT(*) FROM reference_queries), (SELECT COUNT(*) FROM consolidation_config);"
    $row = (Invoke-MemdbCapture -Memdb $memdb -Arguments @('--db', $DbPath, '-N', '-e', $sql)).Trim() -split "`t"
    $procs = @((Invoke-MemdbCapture -Memdb $memdb -Arguments @('--procs')).Trim() -split "`r?`n" | Where-Object { $_ })
    $exp = $manifest.Expect
    Write-Item 'tables' ("{0} (expected {1})" -f $row[0], $exp.Tables)
    Write-Item 'fts' ("{0} full-text indexes (expected {1})" -f $row[1], $exp.FtsIndexes)
    Write-Item 'views' ("{0} (expected {1})" -f $row[2], $exp.Views)
    Write-Item 'procs' ("{0} in memdb (expected {1})" -f $procs.Count, $exp.Procedures)
    Write-Item 'seed' ("{0} reference queries, {1} config rows" -f $row[3], $row[4])
    if ([int]$row[0] -lt $exp.Tables -or [int]$row[1] -lt $exp.FtsIndexes -or [int]$row[2] -lt $exp.Views -or $procs.Count -lt $exp.Procedures) {
        throw 'The database or memdb is missing objects; see above.'
    }
}

# =============================================================================================
# 3b. Voice listener (source + build; the downloaded speech models stay manual)
# =============================================================================================
if (-not $SkipFiles -and $installListener) {
    Write-Step "Installing the voice listener into $($map.LISTENER_ROOT_WIN)"
    foreach ($rel in $manifest.Listener) {
        $text = Expand-Template (Join-Path $repo "listener\$rel")
        Write-Item (Set-InstalledFile (Join-Path $ListenerRoot $rel) $text $ListenerRoot) $rel
    }
    # The config is personal, per-machine tuning: seeded from the template once, never overwritten.
    $listenerConfig = Join-Path $ListenerRoot 'listener.json'
    if (Test-Path -LiteralPath $listenerConfig) { Write-Item 'kept' 'listener.json' }
    else {
        Write-Utf8 $listenerConfig (Expand-Template (Join-Path $repo 'listener\listener.template.json'))
        Write-Item 'created' 'listener.json (from listener.template.json -- put your names/jargon in Prompt)'
    }
    foreach ($d in @('logs', 'models')) { New-Item -ItemType Directory -Force -Path (Join-Path $ListenerRoot $d) | Out-Null }
    # Source files the listener no longer has (an old install's copy would still be compiled).
    foreach ($rel in @('src\SpeakerId.cs', 'src\Worker.cs', 'worker-settings.json', 'src\VoiceApproval.cs')) {
        $old = Join-Path $ListenerRoot $rel
        if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old; Write-Item 'removed' $rel }
    }
    # The home-built describer's model is the one model the repo carries (it is ours; the others are
    # downloads). Copied when missing; one already there is kept, as a model trained on this machine may be.
    $desModel = Join-Path $ListenerRoot 'models\describer.model'
    $repoModel = Join-Path $repo 'listener\describer\describer.model'
    if (-not (Test-Path -LiteralPath $desModel)) {
        Copy-Item -LiteralPath $repoModel -Destination $desModel
        Write-Item 'copied' 'models\describer.model'
    } elseif ((Get-FileHash -LiteralPath $desModel).Hash -ne (Get-FileHash -LiteralPath $repoModel).Hash) {
        Write-Item 'kept' 'models\describer.model (differs from the repo''s)'
    }
    # The live view (watch-percepts.ps1), opened from "Claude Listener Watch" in the Start menu and on the desktop.
    $watch = Join-Path $ListenerRoot 'watch-percepts.ps1'
    foreach ($place in @('Programs', 'Desktop')) {
        $lnk = Join-Path ([Environment]::GetFolderPath($place)) 'Claude Listener Watch.lnk'
        $state = Set-Shortcut $lnk $watch $ListenerRoot "Live view of Claude's ambient listener" "$env:SystemRoot\System32\SndVol.exe,0"
        Write-Item $state "$lnk"
    }

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Warning "dotnet SDK not found: listener source installed but not built. Install the .NET 10 SDK, then: dotnet publish $ListenerRoot\src -c Release -o $ListenerRoot\bin"
    } else {
        # A running daemon holds bin\Listener.exe locked; stop it for the publish and restart after.
        $wasRunning = Stop-Listener $ListenerRoot $ListenerTaskName
        & dotnet publish (Join-Path $ListenerRoot 'src') -c Release -o (Join-Path $ListenerRoot 'bin') -v q | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Listener build failed; run: dotnet build $ListenerRoot\src -c Release" }
        Write-Item 'built' 'bin\Listener.exe'
        # The labelling window (VoiceLabeller.exe, with voiceid.dll) and describer.dll need MSVC. Optional:
        # without them the listener runs, but names no voices (the home-trained candidate needs describer.dll
        # and labels). Built in its own process so vcvars64's environment stays out of this one; still inside
        # the stopped-daemon window, because Listener.exe holds describer.dll open. An open VoiceLabeller.exe
        # (links the code statically) blocks only its own replacement.
        $vidBuild = Join-Path $ListenerRoot 'voiceid\build.ps1'
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
        if (-not (Test-Path -LiteralPath $vswhere)) {
            Write-Warning "Visual Studio C++ tools not found: VoiceLabeller.exe and describer.dll not built (the listener still runs, but names no voices). Install the 'Desktop development with C++' workload, then re-run."
        } else {
            & powershell -NoProfile -ExecutionPolicy Bypass -File $vidBuild -OutDir (Join-Path $ListenerRoot 'bin') -Test | Out-Null
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "voiceid build failed (is VoiceLabeller.exe open?); the listener still runs. Retry: powershell -File $vidBuild -OutDir $ListenerRoot\bin -Test"
            } else { Write-Item 'built' 'bin\voiceid.dll, bin\VoiceLabeller.exe' }
            # The home-built describer's dll (no CUDA needed; the NPU through DirectML when there is one). It runs
            # with models\describer.model (HomeDescriber, copied above); without it no voice is named.
            $desBuild = Join-Path $ListenerRoot 'describer\build.ps1'
            & powershell -NoProfile -ExecutionPolicy Bypass -File $desBuild -OutDir (Join-Path $ListenerRoot 'bin') -DllOnly | Out-Null
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "describer.dll build failed; the listener still runs, but names no voices. Retry: powershell -File $desBuild -OutDir $ListenerRoot\bin -DllOnly"
            } else { Write-Item 'built' 'bin\describer.dll' }
        }
        if ($RegisterListenerTask) {
            # conhost --headless: no console window at logon. No time limit (schtasks' default stops a
            # task after 72 hours), on battery too, one copy only, and back up a minute after a crash.
            $action = New-ScheduledTaskAction -Execute 'conhost.exe' `
                -Argument "--headless $(Join-Path $ListenerRoot 'bin\Listener.exe')" -WorkingDirectory $ListenerRoot
            $trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
            $taskSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
                -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
            $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
            Register-ScheduledTask -TaskName $ListenerTaskName -Action $action -Trigger $trigger -Settings $taskSettings -Principal $principal `
                -Description "Claude voice listener (AgenticMemory): transcribes the room into claude_memory percepts. A MUTE file in $ListenerRoot silences capture." `
                -Force | Out-Null
            schtasks /run /tn $ListenerTaskName | Out-Null
            Write-Item 'task' "$ListenerTaskName (at logon; started)"
        } elseif ($wasRunning) {
            schtasks /run /tn $ListenerTaskName 2>$null | Out-Null
            Write-Item 'restarted' $ListenerTaskName
        }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $ListenerRoot 'models\parakeet\encoder.int8.onnx'))) {
        Write-Warning "Speech models are not under $ListenerRoot\models yet -- the listener cannot run without them. Sources: listener\README.md. Voices are named once clips are labelled in $ListenerRoot\bin\VoiceLabeller.exe."
    }
}

# =============================================================================================
# 4. settings.json hooks
# =============================================================================================
function Set-Prop($Object, [string] $Name, $Value) {
    if ($Object.PSObject.Properties[$Name]) { $Object.$Name = $Value }
    else { $Object | Add-Member -NotePropertyName $Name -NotePropertyValue $Value }
}

function New-Obj([object[]] $Pairs) {
    # Ordered properties without relying on [pscustomobject] casts of hashtable variables, which
    # Windows PowerShell 5.1 does not convert.
    $o = New-Object psobject
    for ($j = 0; $j -lt $Pairs.Count; $j += 2) { $o | Add-Member -NotePropertyName $Pairs[$j] -NotePropertyValue $Pairs[$j + 1] }
    return $o
}

# Re-indent ConvertTo-Json output: Windows PowerShell 5.1 pads with ragged runs of spaces.
function Format-Json([string] $Json) {
    $sb = New-Object System.Text.StringBuilder
    $depth = 0; $inStr = $false; $esc = $false
    foreach ($c in $Json.ToCharArray()) {
        if ($inStr) {
            [void]$sb.Append($c)
            if ($esc) { $esc = $false } elseif ($c -eq [char]'\') { $esc = $true } elseif ($c -eq [char]'"') { $inStr = $false }
            continue
        }
        if ($c -eq [char]'"') { $inStr = $true; [void]$sb.Append($c) }
        elseif ($c -eq [char]'{' -or $c -eq [char]'[') { $depth++; [void]$sb.Append($c).Append("`n").Append('  ' * $depth) }
        elseif ($c -eq [char]'}' -or $c -eq [char]']') { $depth--; [void]$sb.Append("`n").Append('  ' * $depth).Append($c) }
        elseif ($c -eq [char]',') { [void]$sb.Append(",`n").Append('  ' * $depth) }
        elseif ($c -eq [char]':') { [void]$sb.Append(': ') }
        elseif (-not [char]::IsWhiteSpace($c)) { [void]$sb.Append($c) }
    }
    $out = [regex]::Replace($sb.ToString(), '([\[{])\s+([\]}])', '$1$2')
    # 5.1 also escapes these for HTML safety; plain characters are valid JSON and easier to read.
    foreach ($pair in @(@('\u0027', "'"), @('\u0026', '&'), @('\u003c', '<'), @('\u003e', '>'))) { $out = $out.Replace($pair[0], $pair[1]) }
    return $out + "`n"
}

if (-not $SkipSettings) {
    Write-Step "Wiring hooks into $($map.CLAUDE_HOME_WIN)\settings.json"
    $settingsPath = Join-Path $ClaudeHome 'settings.json'
    $settings = $null
    if (Test-Path -LiteralPath $settingsPath) {
        $raw = Read-Utf8 $settingsPath
        if ($raw.Trim()) { $settings = $raw | ConvertFrom-Json }
    }
    if ($null -eq $settings) { $settings = New-Object psobject }
    if (-not $settings.PSObject.Properties['hooks']) { Set-Prop $settings 'hooks' (New-Object psobject) }

    # -Rewake: the hook runs in the background (async) and, by exiting 2, wakes the idle session with its stderr
    # as the next message (asyncRewake). A background hook shows no status line, so it takes none.
    function Add-Hook([string] $HookEvent, [string] $Matcher, [string] $Command, [int] $Timeout, [string] $Status, [string] $Marker, [switch] $Rewake) {
        $groups = @()
        if ($settings.hooks.PSObject.Properties[$HookEvent]) { $groups = @($settings.hooks.$HookEvent) }
        foreach ($g in $groups) {
            foreach ($h in @($g.hooks)) {
                if ($h -and $h.command -and ([string]$h.command).Contains($Marker)) { Write-Item 'present' "$HookEvent $Marker"; return }
            }
        }
        $hook = New-Obj @('type', 'command', 'command', $Command, 'timeout', $Timeout)
        if ($Status) { Set-Prop $hook 'statusMessage' $Status }
        if ($Rewake) { Set-Prop $hook 'async' $true; Set-Prop $hook 'asyncRewake' $true }
        if ($Matcher) { $group = New-Obj @('matcher', $Matcher, 'hooks', @($hook)) }
        else          { $group = New-Obj @('hooks', @($hook)) }
        Set-Prop $settings.hooks $HookEvent (@($groups) + @($group))
        Write-Item 'added' "$HookEvent $Marker"
    }

    $archiveCmd = "powershell -NoProfile -ExecutionPolicy Bypass -File `"$($map.CLAUDE_HOME_WIN)\archive_transcripts.ps1`""
    $bootCmd    = "bash `"$($map.CLAUDE_HOME_FWD)/session_boot.sh`""
    $closeCmd   = "bash `"$($map.CLAUDE_HOME_FWD)/session_close.sh`""
    Add-Hook 'SessionStart' ''        $archiveCmd 120 'Archiving session transcripts...'   'archive_transcripts.ps1'
    # Boot is two hooks because Claude Code takes at most 10,000 characters from each one: part 1
    # opens the session and prints behaviours and rules, part 2 prints recent work, the reflection
    # and status (session_boot.sh, top). Part 1 first: its marker would also match part 2's command.
    Add-Hook 'SessionStart' 'startup' $bootCmd    60  'Booting session from claude_memory...' 'session_boot.sh'
    Add-Hook 'SessionStart' 'startup' "$bootCmd --part 2" 60 'Loading recent work from claude_memory...' 'session_boot.sh" --part 2'
    Add-Hook 'SessionEnd'   ''        $archiveCmd 120 'Archiving session transcripts...'   'archive_transcripts.ps1'
    if ($WireSessionClose) {
        Add-Hook 'SessionEnd' ''      $closeCmd   30  'Closing claude_memory session...'   'session_close.sh'
    }
    # Session reports: the listener says aloud when a session finishes, asks, or waits for permission, and a spoken
    # answer goes back to it (listener\README.md, "Session reports"). Only once Listener.exe is built: the hook is it.
    $listenerExe = Join-Path $ListenerRoot 'bin\Listener.exe'
    if ($installListener -and (Test-Path -LiteralPath $listenerExe)) {
        $reportCmd = '"' + $listenerExe.Replace('\', '/') + '" session-hook'
        # Stop waits in the background for a spoken answer, up to SessionReportStaleMinutes (60) plus the answer window.
        Add-Hook 'Stop'         ''                  "$reportCmd stop"       3900 ''                                  'session-hook stop' -Rewake
        # A question holds the screen while the listener reads it out (it shows anyway if no answer comes).
        Add-Hook 'PreToolUse'   'AskUserQuestion'   "$reportCmd choice"     360  'Asking aloud through the listener...' 'session-hook choice'
        # Announced only: a spoken "yes" is never taken as permission.
        Add-Hook 'Notification' 'permission_prompt' "$reportCmd permission" 30   ''                                  'session-hook permission'
    }
    # Rule 1: the database is the only memory. Claude Code's own file-based auto memory would compete.
    Set-Prop $settings 'autoMemoryEnabled' $false
    Write-Item 'set' 'autoMemoryEnabled = false'

    $json = Format-Json (ConvertTo-Json -InputObject $settings -Depth 32)
    $null = $json | ConvertFrom-Json   # never write a file Claude Code cannot parse
    Write-Item (Set-InstalledFile $settingsPath $json $ClaudeHome) 'settings.json'
}

# =============================================================================================
# 5. Scheduled consolidation and reflection (on by default)
# =============================================================================================
# Both run claude headless from Task Scheduler. That is also the one place a headless claude reliably
# signs in: started from inside a Claude Code session's shell it inherits that session's sandbox.
# Interactive principal: runs only while you are logged on, as you, with your profile and Claude login.
# StartWhenAvailable: a slot missed while the PC slept runs when it wakes, instead of being dropped.
# A refusal (Windows can deny a Claude session's shell the right to create or replace tasks) is
# reported with the fix rather than aborting an install whose other steps have already succeeded.
$taskProblems = @()
function Register-ClaudeTask([string] $Name, [string] $Runner, [int] $Minute, [string] $Description) {
    Write-Step "Registering scheduled task $Name"
    # conhost --headless keeps the 3-hourly run from flashing a console window.
    $action = New-ScheduledTaskAction -Execute 'conhost.exe' `
        -Argument "--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$Runner`""
    $trigger = New-ScheduledTaskTrigger -Once -At ((Get-Date).Date.AddMinutes($Minute)) -RepetitionInterval (New-TimeSpan -Hours 3)
    $taskSettings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -MultipleInstances IgnoreNew
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
    try {
        Register-ScheduledTask -TaskName $Name -Action $action -Trigger $trigger -Settings $taskSettings -Principal $principal `
            -Description $Description -Force -ErrorAction Stop | Out-Null
        Write-Item 'registered' "$Name -> $Runner (every 3 hours at :$('{0:D2}' -f $Minute))"
    } catch {
        $existing = Get-ScheduledTask -TaskName $Name -ErrorAction SilentlyContinue
        if ($existing) {
            Write-Item 'kept' "$Name (already registered; could not update it: $($_.Exception.Message.Trim()))"
        } else {
            Write-Item 'FAILED' "$Name ($($_.Exception.Message.Trim()))"
            $script:taskProblems += $Name
        }
    }
}

if ($registerTasks) {
    Register-ClaudeTask $TaskName (Join-Path $ConsolidatorRoot 'run-consolidation.ps1') 7 `
        'Claude memory consolidation (judgment tier) via the consolidate-memory-db skill, every 3 hours. Gated by consolidation_config in the claude_memory database.'
    # :37, offset from consolidation's :07. Opportunistic, because machines sleep at night: the skill's
    # one-pass-per-day guard makes the day's FIRST slot the one that reflects.
    Register-ClaudeTask $ReflectionTaskName (Join-Path $ReflectorRoot 'run-reflection.ps1') 37 `
        'Claude daily reflection via the reflect skill, every 3 hours with a one-pass-per-day guard. Gated by reflection_enabled in the claude_memory database.'
}

# =============================================================================================
Write-Step 'Done'
if (Test-Path -LiteralPath $backupRoot) { Write-Host "   Replaced files were backed up to $backupRoot" }
Write-Host @"

   Next:
   1. Start a NEW Claude Code session. Its context should open with '=== SESSION: <n> ==='.
   2. Register each project so boot can match it and the code index can be built:
        bash "$($map.CLAUDE_HOME_FWD)/claude_scanner.sh" onboard <slug> '<Name>' '<C:/path/to/project>'
"@
if ($SkipScheduledTasks) {
    Write-Host '   Consolidation and reflection tasks were left out (-SkipScheduledTasks).'
} elseif (-not $cliFound) {
    Write-Warning ('The consolidation and reflection tasks are NOT set up: no claude command-line program was found. ' +
        'In PowerShell run: irm https://claude.ai/install.ps1 | iex   then run "claude" once to sign in, then run this installer again.')
} elseif ($taskProblems.Count -gt 0) {
    Write-Warning ("Windows refused to create: $($taskProblems -join ', '). " +
        'Run this installer again from a normal PowerShell window (Start menu > PowerShell), not from inside Claude.')
} else {
    Write-Host "   Consolidation ($TaskName) and reflection ($ReflectionTaskName) run every 3 hours while you are logged on."
    Write-Host "   Their logs: $ConsolidatorRoot\logs and $ReflectorRoot\logs"
}
