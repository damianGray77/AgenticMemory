<#
.SYNOPSIS
    Build the voice identification pieces of the listener with MSVC: voiceid.dll (the arithmetic, for
    Listener.exe's P/Invoke), VoiceLabeller.exe (the labelling window) and voiceid_test.exe.

.DESCRIPTION
    Needs Visual Studio or the Visual Studio Build Tools with the "Desktop development with C++"
    workload (MSVC and the Windows SDK); found through vswhere, as nova's verify loop finds it. Nothing
    else: SQLite is Windows' own winsqlite3.dll (the engine memdb drives), through the SDK's header and
    import library, and the window is plain Win32 (user32, gdi32, comctl32, winmm for playback).
    Keep this file ASCII-only (Windows PowerShell 5.1 reads BOM-less scripts as ANSI).

.PARAMETER OutDir
    Where the three files go. Default: .\bin beside this script. install.ps1 passes <ListenerRoot>\bin,
    beside Listener.exe, which loads voiceid.dll from its own folder.

.PARAMETER Test
    Also run "voiceid_test.exe math" and fail the build if a check fails.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File listener\voiceid\build.ps1 -Test
#>
[CmdletBinding()]
param(
    [string] $OutDir,
    [switch] $Test
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutDir) { $OutDir = Join-Path $here 'bin' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path

# --- the MSVC environment (vswhere -> vcvars64), unless this shell already has it ---
if (-not $env:VSCMD_VER) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) { throw 'vswhere.exe not found: install Visual Studio or the Build Tools with the C++ workload.' }
    $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vs) { throw 'No Visual Studio with the C++ build tools (cl.exe) found.' }
    $vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
    if (-not (Test-Path -LiteralPath $vcvars)) { throw "vcvars64.bat not found at $vcvars" }
    & cmd /c "call `"$vcvars`" >NUL 2>&1 && set" | ForEach-Object {
        if ($_ -match '^([^=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2]) }
    }
}

$obj = Join-Path $env:TEMP ("voiceid-build-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $obj | Out-Null

# Warnings are errors (/WX), so a build that succeeds has none. Static runtime (/MT): no VC++ redistributable.
$cflags = @('/nologo', '/c', '/std:c++20', '/O2', '/W4', '/WX', '/permissive-', '/utf-8', '/EHs-c-', '/GR-', '/MT',
            '/DUNICODE', '/D_UNICODE', '/D_CRT_SECURE_NO_WARNINGS', "/Fo$obj\")

function Invoke-Tool([string] $Exe, [string[]] $ToolArgs) {
    $out = & $Exe @ToolArgs 2>&1
    $code = $LASTEXITCODE
    $out | ForEach-Object { $line = "$_"; if ($line -and $line -notmatch '^\S+\.cpp$') { Write-Host $line } }
    if ($code -ne 0) { throw "$Exe failed (exit $code)" }
}

try {
    $sources = @('voiceid.cpp', 'labels_store.cpp', 'labeller.cpp', 'voiceid_test.cpp') | ForEach-Object { Join-Path $here $_ }
    Invoke-Tool 'cl.exe' ($cflags + $sources)

    $lflags = @('/nologo', '/INCREMENTAL:NO', '/OPT:REF', '/OPT:ICF')
    Invoke-Tool 'link.exe' ($lflags + @('/DLL', "/DEF:$(Join-Path $here 'voiceid.def')", "/OUT:$OutDir\voiceid.dll",
        "/IMPLIB:$obj\voiceid.lib", "$obj\voiceid.obj"))
    # The window links the same object, not the DLL: an open window never locks the file a listener
    # install has to replace.
    Invoke-Tool 'link.exe' ($lflags + @('/SUBSYSTEM:WINDOWS', '/MANIFEST:EMBED', "/OUT:$OutDir\VoiceLabeller.exe", "$obj\labeller.obj",
        "$obj\labels_store.obj", "$obj\voiceid.obj", 'winsqlite3.lib', 'user32.lib', 'gdi32.lib', 'comctl32.lib',
        'winmm.lib', 'shell32.lib'))
    Invoke-Tool 'link.exe' ($lflags + @('/SUBSYSTEM:CONSOLE', "/OUT:$OutDir\voiceid_test.exe", "$obj\voiceid_test.obj",
        "$obj\labels_store.obj", "$obj\voiceid.obj", 'winsqlite3.lib'))
    foreach ($f in @('voiceid.exp', 'voiceid.lib')) { Remove-Item -LiteralPath (Join-Path $OutDir $f) -ErrorAction SilentlyContinue }
    Write-Host "built $OutDir\voiceid.dll, VoiceLabeller.exe, voiceid_test.exe"

    if ($Test) {
        & (Join-Path $OutDir 'voiceid_test.exe') math
        if ($LASTEXITCODE -ne 0) { throw 'voiceid_test math failed' }
    }
} finally {
    Remove-Item -LiteralPath $obj -Recurse -Force -ErrorAction SilentlyContinue
}
