<#
.SYNOPSIS
    Fetches Luau and builds LuauHost.dll, the native bridge the emulator loads.

.DESCRIPTION
    The Luau source is not vendored in this repository: it is around 70 MB and is pinned
    by tag, so it is cloned on first build instead. Re-running this script is cheap once
    the clone and the CMake cache exist.

    Requires CMake 3.20+, Git, and the MSVC C++ toolchain (Visual Studio with
    "Desktop development with C++", or the standalone Build Tools).

.PARAMETER Configuration
    Release (default) or Debug.

.PARAMETER Clean
    Delete the build directory and configure from scratch.
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [switch]$Clean
)

$ErrorActionPreference = 'Stop'

# Keep in sync with LUAUHOST_LUAU_VERSION in LuauHost/CMakeLists.txt.
$LuauTag = '0.751'

$nativeRoot = $PSScriptRoot
$luauDir    = Join-Path $nativeRoot 'luau'
$buildDir   = Join-Path $nativeRoot 'build'

# vswhere always lives beside the VS *installer*, which stays under Program Files (x86)
# however the VS instances themselves were installed.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'

function Find-VcVars {
    if (-not (Test-Path $vswhere)) {
        throw "vswhere.exe was not found. Install Visual Studio or the Visual Studio Build Tools with the C++ workload."
    }

    $installPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $installPath) {
        throw "No Visual Studio installation with the C++ toolchain was found. Install the 'Desktop development with C++' workload."
    }

    $vcvars = Join-Path $installPath 'VC\Auxiliary\Build\vcvars64.bat'
    if (-not (Test-Path $vcvars)) {
        throw "vcvars64.bat was not found under '$installPath'."
    }

    return $vcvars
}

# ---------------------------------------------------------------- fetch Luau

if (-not (Test-Path (Join-Path $luauDir 'CMakeLists.txt'))) {
    Write-Host "Cloning Luau $LuauTag..." -ForegroundColor Cyan

    if (Test-Path $luauDir) { Remove-Item $luauDir -Recurse -Force }

    git clone --depth 1 --branch $LuauTag https://github.com/luau-lang/luau.git $luauDir
    if ($LASTEXITCODE -ne 0) { throw "git clone failed with exit code $LASTEXITCODE." }
}
else {
    Write-Host "Luau source already present." -ForegroundColor DarkGray
}

# -------------------------------------------------------------------- build

if ($Clean -and (Test-Path $buildDir)) {
    Write-Host "Removing the previous build directory..." -ForegroundColor DarkGray
    Remove-Item $buildDir -Recurse -Force
}

$vcvars = Find-VcVars
Write-Host "Using MSVC from: $vcvars" -ForegroundColor DarkGray

# CMake and the compiler both need the MSVC environment, which only vcvars64.bat can set
# up. Run the whole thing inside one cmd invocation so the environment carries over.
$sourceDir = Join-Path $nativeRoot 'LuauHost'

# vcvars64.bat shells out to vswhere.exe by bare name, so it needs the installer directory
# on PATH. It is there already when Visual Studio sits under its default root, and it is
# not when the instance was installed somewhere else - which fails with
# "'vswhere.exe' is not recognized" from inside vcvars, after this script has already found
# vswhere perfectly well.
$commands = @(
    "set `"PATH=$(Split-Path -Parent $vswhere);%PATH%`""
    "call `"$vcvars`""
    "cmake -S `"$sourceDir`" -B `"$buildDir`" -G Ninja -DCMAKE_BUILD_TYPE=$Configuration -DLUAUHOST_LUAU_VERSION=$LuauTag"
    "cmake --build `"$buildDir`" --config $Configuration"
) -join ' && '

Write-Host "Building LuauHost ($Configuration)..." -ForegroundColor Cyan
& cmd.exe /c $commands

if ($LASTEXITCODE -ne 0) {
    throw "The native build failed with exit code $LASTEXITCODE."
}

$dll = Join-Path $buildDir 'bin\LuauHost.dll'
if (-not (Test-Path $dll)) {
    throw "The build reported success but '$dll' is missing."
}

$size = [math]::Round((Get-Item $dll).Length / 1KB)
Write-Host "Built $dll ($size KB)" -ForegroundColor Green
