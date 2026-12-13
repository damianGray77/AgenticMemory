<#
.SYNOPSIS
    Refresh this repo from a live claude_memory installation - the reverse of install.ps1.

.DESCRIPTION
    Copies every file listed in manifest.psd1 from the live machine into the repo, replacing the
    machine-specific values with {{TOKENS}} so the result installs anywhere:

        paths       C:\Users\you\.claude, bin\memdb.exe, the database file, C:\Tools\consolidator,
                    the claude CLI
        your name   as the skills and SQL comments use it ("ask Alex" -> "ask {{USER_NAME}}")

    It regenerates db\seed.sql from the live seed tables listed in the manifest -- configuration
    only, never sessions, notes, memories, observations or transcripts.

    Then it scans every exported file for anything still machine- or work-specific and exits 1 if
    it finds one, so a missed pattern cannot reach a commit unnoticed. Besides your Windows user
    name, your name and the paths, it checks every term listed in tools\leak-terms.local.txt (one
    per line; the file is git-ignored) -- put client names, project names and ticket prefixes there.

    memdb's source (memdb\src) lives only in the repo, so it is not exported.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\export-from-live.ps1 -UserName Alex
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $UserName,
    [string] $ClaudeHome = (Join-Path $env:USERPROFILE '.claude'),
    [string] $DbPath,
    [string] $ConsolidatorRoot = 'C:\Tools\consolidator',
    [string] $ListenerRoot = 'C:\Tools\listener',
    [string] $ReflectorRoot = 'C:\Tools\reflector',
    [string] $ClaudeCli = 'C:\Tools\npm\claude.cmd',
    [string] $RepoRoot
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 leaves $PSScriptRoot empty inside param() defaults, so resolve it here.
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $here }
. (Join-Path $here 'common.ps1')

$manifest = Import-PowerShellDataFile (Join-Path $RepoRoot 'manifest.psd1')
$memdb = Join-Path $ClaudeHome 'bin\memdb.exe'
if (-not $DbPath) { $DbPath = (Invoke-MemdbCapture -Memdb $memdb -Arguments @('--path')).Trim() }
$map = Get-TokenMap -UserName $UserName -ClaudeHome $ClaudeHome -DbPath $DbPath `
    -ConsolidatorRoot $ConsolidatorRoot -ClaudeCli $ClaudeCli -ListenerRoot $ListenerRoot -ReflectorRoot $ReflectorRoot

# ---------------------------------------------------------------------------------------------
# Reverse substitution: paths (literal, case-insensitive, longest first so no path is half-replaced
# by a shorter one), then the user's name.
# ---------------------------------------------------------------------------------------------
$rules = New-Object System.Collections.Generic.List[object]
# The name tokens get their own case-SENSITIVE, word-bounded rules below: a path rule for them
# (case-insensitive, unbounded) would swallow the other spelling and match inside larger words.
$pathTokens = @($map.Keys | Where-Object { $_ -notin 'USER_NAME', 'USER_NAME_LOWER' })
$pathTokens | Sort-Object { $map[$_].Length } -Descending | ForEach-Object {
    $rules.Add(@{ Pattern = [regex]::Escape($map[$_]); Replacement = "{{$_}}"; Options = 'IgnoreCase' })
}
$rules.Add(@{ Pattern = "\b$([regex]::Escape($UserName))\b"; Replacement = '{{USER_NAME}}'; Options = 'None' })
# The listener's voice tag is the lowercase spelling (percepts tagged
# [damian]); both rules are case-sensitive so each spelling keeps its own token.
$rules.Add(@{ Pattern = "\b$([regex]::Escape($UserName.ToLowerInvariant()))\b"; Replacement = '{{USER_NAME_LOWER}}'; Options = 'None' })

function ConvertTo-Template([string] $Text) {
    foreach ($r in $rules) {
        $opts = [System.Text.RegularExpressions.RegexOptions]::$($r.Options)
        $Text = [regex]::Replace($Text, $r.Pattern, $r.Replacement, $opts)
    }
    # LF in the repo; .gitattributes decides what each platform checks out.
    return $Text.Replace("`r`n", "`n")
}

# ---------------------------------------------------------------------------------------------
# Files
# ---------------------------------------------------------------------------------------------
$exported = New-Object System.Collections.Generic.List[string]
$sets = @(
    @{ Source = $ClaudeHome;       Dest = 'home';                Files = $manifest.Home }
    @{ Source = $ConsolidatorRoot; Dest = 'consolidator-runner'; Files = $manifest.Runner }
    @{ Source = $ListenerRoot;     Dest = 'listener';            Files = $manifest.Listener }
    @{ Source = $ReflectorRoot;    Dest = 'reflector-runner';    Files = $manifest.Reflector }
)
foreach ($set in $sets) {
    foreach ($rel in $set.Files) {
        $src = Join-Path $set.Source $rel
        if (-not (Test-Path -LiteralPath $src)) { throw "Listed in manifest.psd1 but missing on this machine: $src" }
        $dst = Join-Path (Join-Path $RepoRoot $set.Dest) $rel
        Write-Utf8 $dst (ConvertTo-Template (Read-Utf8 $src))
        $exported.Add($dst)
        Write-Host ("  {0,-22} {1}" -f $set.Dest, $rel)
    }
}

# ---------------------------------------------------------------------------------------------
# db\seed.sql from the live seed tables (configuration only)
# ---------------------------------------------------------------------------------------------
$seed = New-Object System.Text.StringBuilder
[void]$seed.AppendLine('-- Seed rows for a new claude_memory database: the minimum the system needs to run, and nothing')
[void]$seed.AppendLine('-- else. No sessions, notes, memories, observations or transcripts. GENERATED by')
[void]$seed.AppendLine('-- tools/export-from-live.ps1 from a live database: change the live rows and re-export.')
[void]$seed.AppendLine('-- reference_queries are refreshed on every install; config rows and the evidence scale are only')
[void]$seed.AppendLine('-- inserted when missing, so re-installing never resets values tuned on the target machine.')
foreach ($t in $manifest.Seed) {
    $cols   = $t.Columns -join ', '
    $quoted = ($t.Columns | ForEach-Object { "quote($_)" }) -join " || ', ' || "
    if ($t.Mode -eq 'Ignore') { $head = "INSERT OR IGNORE INTO $($t.Table) ($cols) VALUES ("; $tail = ');' }
    else {
        $upd  = ($t.Columns | Where-Object { $_ -ne $t.Key } | ForEach-Object { "$_ = excluded.$_" }) -join ', '
        $head = "INSERT INTO $($t.Table) ($cols) VALUES ("
        $tail = ")`n  ON CONFLICT ($($t.Key)) DO UPDATE SET $upd;"
    }
    $sql = "SELECT '" + $head.Replace("'", "''") + "' || " + $quoted + " || '" + $tail.Replace("'", "''") + "' FROM $($t.Table) ORDER BY $($t.Key);"
    $rows = Invoke-MemdbCapture -Memdb $memdb -Arguments @('--db', $DbPath, '-N', '-r', '-e', $sql)
    [void]$seed.AppendLine('')
    [void]$seed.AppendLine("-- $($t.Table)")
    [void]$seed.Append($rows.Replace("`r`n", "`n"))
    Write-Host ("  {0,-22} {1}" -f 'db\seed.sql', $t.Table)
}
$seedPath = Join-Path $RepoRoot 'db\seed.sql'
Write-Utf8 $seedPath (ConvertTo-Template $seed.ToString())
$exported.Add($seedPath)

# ---------------------------------------------------------------------------------------------
# Leak scan: anything machine- or work-specific that survived the rules above.
# ---------------------------------------------------------------------------------------------
$leakPatterns = New-Object System.Collections.Generic.List[string]
if ($env:USERNAME) { $leakPatterns.Add('\b' + [regex]::Escape($env:USERNAME) + '\b') }
$leakPatterns.Add("\b$([regex]::Escape($UserName))\b")
# The profile folder too, in either slash form: its name need not be the account name, and a path
# under it that no token covers (a CLI installed in ~\.local\bin, say) would otherwise pass.
if ($env:USERPROFILE) {
    $profileDir = $env:USERPROFILE.TrimEnd('\')
    $leakPatterns.Add([regex]::Escape($profileDir) + '(\\|\b)')
    $leakPatterns.Add([regex]::Escape($profileDir.Replace('\', '/')) + '(/|\b)')
    $leakPatterns.Add('/[a-z]/Users/' + [regex]::Escape((Split-Path -Leaf $profileDir)) + '\b')
}
foreach ($k in $pathTokens) { $leakPatterns.Add([regex]::Escape($map[$k])) }
$termsFile = Join-Path $here 'leak-terms.local.txt'
if (Test-Path -LiteralPath $termsFile) {
    foreach ($term in [System.IO.File]::ReadAllLines($termsFile)) {
        $t = $term.Trim()
        if ($t -and -not $t.StartsWith('#')) { $leakPatterns.Add('\b' + [regex]::Escape($t) + '\b') }
    }
}

$leaks = 0
foreach ($f in $exported) {
    $n = 0
    foreach ($line in [System.IO.File]::ReadAllLines($f, $script:Utf8NoBom)) {
        $n++
        foreach ($p in $leakPatterns) {
            if ([regex]::IsMatch($line, $p, 'IgnoreCase')) {
                $leaks++
                Write-Warning ("possible leak  {0}:{1}  [{2}]  {3}" -f $f.Substring($RepoRoot.Length + 1), $n, $p, $line.Trim())
            }
        }
    }
}
if ($leaks -gt 0) {
    Write-Warning "$leaks possible leak(s): extend the rules in this script, reword the live file, or confirm each line is safe, before committing."
    exit 1
}
Write-Host "Exported $($exported.Count) files; leak scan clean."
