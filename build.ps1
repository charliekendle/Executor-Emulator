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

.PARAMETER Release
    Produce the zips to attach to a GitHub release, with SHA-256 checksums: a
    self-contained build that needs nothing preinstalled, and the small
    framework-dependent one. Implies -Publish.

.EXAMPLE
    .\build.ps1 -Test
    .\build.ps1 -Publish
    .\build.ps1 -Release
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [switch]$SkipNative,
    [switch]$Test,
    [switch]$Publish,
    [switch]$Release
)

if ($Release) { $Publish = $true }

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

# The program is GPL-3.0-only and bundles MIT and BSD code, and every one of those
# licences requires its text to travel with the binaries. So every publish folder - and
# so every zip made from one - gets both files, and a missing one stops the build rather
# than shipping a package without them.
function Copy-LicenceFiles {
    param([string]$To)

    foreach ($name in 'LICENSE', 'THIRD-PARTY-NOTICES.txt') {
        $from = Join-Path $root $name
        if (-not (Test-Path $from)) { throw "$name is missing from the repository root." }
        Copy-Item $from (Join-Path $To $name) -Force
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

    Copy-LicenceFiles $output

    Write-Host ''
    Write-Host "Published to: $output" -ForegroundColor Green
    Write-Host "Run: $(Join-Path $output 'ExecutorEmulator.exe')" -ForegroundColor Green
    Write-Host ''
    Write-Host "Needs the .NET 10 Desktop Runtime (x64) on the target machine:" -ForegroundColor DarkGray
    Write-Host "  https://dotnet.microsoft.com/download/dotnet/10.0" -ForegroundColor DarkGray
}

# ---------------------------------------------------------------- release

if ($Release) {
    # The version comes from Directory.Build.props and nowhere else, so the zip name,
    # the About box and identifyexecutor() cannot disagree with each other.
    $props = [xml](Get-Content (Join-Path $root 'Directory.Build.props'))
    $version = $props.Project.PropertyGroup.Version
    if (-not $version) { throw 'Could not read <Version> from Directory.Build.props.' }

    $artifacts = Join-Path $root 'artifacts'
    $selfContained = Join-Path $artifacts 'self-contained'

    Invoke-Step "Publishing self-contained ($version)" {
        & dotnet publish (Join-Path $root 'src\Emulator.App\Emulator.App.csproj') `
            -c $Configuration -r win-x64 --self-contained true -o $selfContained --nologo
    }

    # Same reason as the framework-dependent publish: the app cannot start without it.
    $scDll = Join-Path $selfContained 'LuauHost.dll'
    if (-not (Test-Path $scDll)) { Copy-Item $nativeDll $scDll }

    Copy-LicenceFiles $selfContained

    Invoke-Step 'Packaging' {
        $zips = @(
            @{ From = Join-Path $artifacts 'ExecutorEmulator'; Name = "ExecutorEmulator-$version-win-x64-framework-dependent.zip" }
            @{ From = $selfContained;                          Name = "ExecutorEmulator-$version-win-x64-self-contained.zip" }
        )

        foreach ($zip in $zips) {
            $to = Join-Path $artifacts $zip.Name
            if (Test-Path $to) { Remove-Item $to -Force }
            Compress-Archive -Path (Join-Path $zip.From '*') -DestinationPath $to
        }

        $LASTEXITCODE = 0
    }

    Write-Host ''
    Write-Host "Release artifacts for v$version" -ForegroundColor Green

    Get-ChildItem (Join-Path $artifacts '*.zip') | ForEach-Object {
        $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Host ('  {0}' -f $_.Name) -ForegroundColor Green
        Write-Host ('    {0:N1} MB  sha256 {1}' -f ($_.Length / 1MB), $hash) -ForegroundColor DarkGray
    }

    Write-Host ''
    Write-Host 'Next:' -ForegroundColor DarkGray
    Write-Host "  git tag -a v$version -m 'Executor Emulator $version'" -ForegroundColor DarkGray
    Write-Host "  git push origin v$version" -ForegroundColor DarkGray
    Write-Host '  then attach the zips at .../releases/new' -ForegroundColor DarkGray
}

Write-Host ''
Write-Host 'Build complete.' -ForegroundColor Green
