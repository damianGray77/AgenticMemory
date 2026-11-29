<#
.SYNOPSIS
    Build describer.dll (the home-built voice describer for the listener: the NPU through DirectML, else the CPU)
    and describer.exe (its tools: FLAC decoding, feature preparation, training),
    with MSVC and, for the graphics card backend, the CUDA toolkit (nvcc, static runtime). Nothing else beyond
    Windows itself (bcrypt for the MD5 check, user32 to see which window is in front, DirectML/D3D12/DXCore for
    the NPU).
    Keep this file ASCII-only (Windows PowerShell 5.1 reads BOM-less scripts as ANSI).
.PARAMETER NoCuda
    Leave out the graphics card backend (CUDA). Without it, or without nvcc on the path, training runs on the CPU.
.PARAMETER DllOnly
    Build only describer.dll (what the listener loads); needs no CUDA toolkit.
.PARAMETER OutDir
    Where describer.exe goes. Default: .\bin beside this script.
#>
[CmdletBinding()]
param([string] $OutDir, [switch] $NoCuda, [switch] $DllOnly)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutDir) { $OutDir = Join-Path $here 'bin' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path

if (-not $env:VSCMD_VER) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) { throw 'vswhere.exe not found: install Visual Studio or the Build Tools with the C++ workload.' }
    $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vs) { throw 'No Visual Studio with the C++ build tools (cl.exe) found.' }
    $vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
    & cmd /c "call `"$vcvars`" >NUL 2>&1 && set" | ForEach-Object {
        if ($_ -match '^([^=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2]) }
    }
}

$obj = Join-Path $env:TEMP ("describer-build-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $obj | Out-Null
$cflags = @('/nologo', '/c', '/std:c++20', '/O2', '/arch:AVX2', '/fp:fast', '/W4', '/WX', '/permissive-', '/utf-8', '/EHsc', '/MT',
            '/openmp:llvm', '/DUNICODE', '/D_UNICODE', '/D_CRT_SECURE_NO_WARNINGS', '/DNOMINMAX', "/Fo$obj\")

function Invoke-Tool([string] $Exe, [string[]] $ToolArgs) {
    $out = & $Exe @ToolArgs 2>&1
    $code = $LASTEXITCODE
    $out | ForEach-Object { $line = "$_"; if ($line -and $line -notmatch '^\S+\.cpp$') { Write-Host $line } }
    if ($code -ne 0) { throw "$Exe failed (exit $code)" }
}

# The NPU (npu.cpp) goes through DirectML, which is part of Windows (with D3D12 and DXCore): delay-loaded, so the
# programs start without them and npu.cpp loads them from System32 only when the NPU is asked for.
$npuLibs = @('dxcore.lib', 'd3d12.lib', 'directml.lib', 'delayimp.lib', '/DELAYLOAD:dxcore.dll', '/DELAYLOAD:d3d12.dll', '/DELAYLOAD:DirectML.dll')

try {
    # describer.dll, for the listener: the network on the CPU, one thread (no OpenMP runtime to ship), no CUDA.
    $dllObj = Join-Path $obj 'dll'
    New-Item -ItemType Directory -Force -Path $dllObj | Out-Null
    $dllFlags = @($cflags | Where-Object { $_ -ne '/openmp:llvm' -and $_ -notlike '/Fo*' }) + "/Fo$dllObj\"
    $dllSources = @('api.cpp', 'net.cpp', 'cpu_backend.cpp', 'features.cpp', 'npu.cpp', 'cuda_stub.cpp') | ForEach-Object { Join-Path $here $_ }
    Invoke-Tool 'cl.exe' ($dllFlags + $dllSources)
    $dllObjs = Get-ChildItem -LiteralPath $dllObj -Filter *.obj | ForEach-Object { $_.FullName }
    Invoke-Tool 'link.exe' (@('/nologo', '/DLL', '/INCREMENTAL:NO', '/OPT:REF', '/OPT:ICF', "/OUT:$OutDir\describer.dll", "/IMPLIB:$dllObj\describer.lib") + $dllObjs + $npuLibs)
    Write-Host "built $OutDir\describer.dll"
    if ($DllOnly) { return }

    $sources = Get-ChildItem -LiteralPath $here -Filter *.cpp | Where-Object { $_.Name -ne 'api.cpp' } | ForEach-Object { $_.FullName }
    $libs = @('bcrypt.lib', 'user32.lib') + $npuLibs
    $useCuda = -not $NoCuda -and $env:CUDA_PATH -and (Get-Command nvcc.exe -ErrorAction SilentlyContinue)
    if ($useCuda) {
        # The graphics card backend: sm_120 is the RTX 50 series. Static CUDA runtime, so describer.exe needs only the driver.
        Invoke-Tool 'nvcc.exe' @('-c', '-O3', '-std=c++17', '-arch=sm_120', '-Xcompiler', '/MT,/O2,/utf-8', '-o', "$obj\cuda_backend.obj", (Join-Path $here 'cuda_backend.cu'))
        $cflags += '/DDESCRIBER_CUDA'
        $libs += @((Join-Path $env:CUDA_PATH 'lib\x64\cudart_static.lib'))
    } else { Write-Host 'building without the graphics card backend' }
    Invoke-Tool 'cl.exe' ($cflags + $sources)
    $objs = Get-ChildItem -LiteralPath $obj -Filter *.obj | ForEach-Object { $_.FullName }
    Invoke-Tool 'link.exe' (@('/nologo', '/INCREMENTAL:NO', '/OPT:REF', '/OPT:ICF', '/SUBSYSTEM:CONSOLE', "/OUT:$OutDir\describer.exe") + $objs + $libs)
    Write-Host "built $OutDir\describer.exe"
} finally {
    Remove-Item -LiteralPath $obj -Recurse -Force -ErrorAction SilentlyContinue
}
