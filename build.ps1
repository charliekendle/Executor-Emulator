<#
.SYNOPSIS
    Builds the Executor Emulator: the native Luau bridge, then the .NET solution.

.PARAMETER Configuration
    Release (default) or Debug.

.PARAMETER SkipNative
    Skip the native step. Only valid when native/build/bin/LuauHost.dll already exists.

.PARAMETER Test
    Run the test suite after building.

.PARAMETER Publish
    Produce a distributable folder in artifacts/.

.EXAMPLE
    .\build.ps1 -Test
    .\build.ps1 -Publish
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [switch]$SkipNative,
    [switch]$Test,
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

function Invoke-Step {
    param([string]$Name, [scriptblock]$Action)

    Write-Host ''
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Action

    if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) {
        throw "$Name failed with exit code $LASTEXITCODE."
    }
}

# ------------------------------------------------------------------ native

$nativeDll = Join-Path $root 'native\build\bin\LuauHost.dll'

if ($SkipNative) {
    if (-not (Test-Path $nativeDll)) {
        throw "-SkipNative was passed but '$nativeDll' does not exist. Run without -SkipNative first."
    }

    Write-Host "Skipping the native build; using the existing LuauHost.dll." -ForegroundColor DarkGray
}
else {
    Invoke-Step 'Building the native Luau bridge' {
        & (Join-Path $root 'native\build-native.ps1') -Configuration $Configuration
    }
}

# ------------------------------------------------------------------- .NET

Invoke-Step 'Restoring packages' {
    dotnet restore (Join-Path $root 'ExecutorEmulator.sln')
}

Invoke-Step "Building the solution ($Configuration)" {
    dotnet build (Join-Path $root 'ExecutorEmulator.sln') -c $Configuration --no-restore --nologo
}

if ($Test) {
    Invoke-Step 'Running tests' {
        dotnet test (Join-Path $root 'tests\Emulator.Tests\Emulator.Tests.csproj') -c $Configuration --no-build --nologo
    }
}

# ---------------------------------------------------------------- publish

if ($Publish) {
    $output = Join-Path $root 'artifacts\ExecutorEmulator'

    Invoke-Step 'Publishing' {
        dotnet publish (Join-Path $root 'src\Emulator.App\Emulator.App.csproj') `
            -c $Configuration -r win-x64 --self-contained false -o $output --nologo
    }

    # The csproj copies LuauHost.dll on build; confirm it survived into the publish
    # folder, because the app cannot start without it.
    $publishedDll = Join-Path $output 'LuauHost.dll'
    if (-not (Test-Path $publishedDll)) {
        Copy-Item $nativeDll $publishedDll
    }

    Write-Host ''
    Write-Host "Published to: $output" -ForegroundColor Green
    Write-Host "Run: $(Join-Path $output 'ExecutorEmulator.exe')" -ForegroundColor Green
    Write-Host ''
    Write-Host "Needs the .NET 10 Desktop Runtime (x64) on the target machine:" -ForegroundColor DarkGray
    Write-Host "  https://dotnet.microsoft.com/download/dotnet/10.0" -ForegroundColor DarkGray
}

Write-Host ''
Write-Host 'Build complete.' -ForegroundColor Green
