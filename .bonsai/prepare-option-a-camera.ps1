$ErrorActionPreference = "Stop"

[xml]$config = Get-Content -LiteralPath (Join-Path $PSScriptRoot "Bonsai.config") -Raw
$packageId = "AllenNeuralDynamics.HamamatsuCamera"
$version = ($config.PackageConfiguration.Packages.Package | Where-Object id -eq $packageId).version
$packageSource = Join-Path (Split-Path $PSScriptRoot -Parent) ".temp"
$package = Join-Path $packageSource "$packageId.$version.nupkg"
if (Test-Path -LiteralPath $package -PathType Leaf) {
    return
}

$driverCommit = "b5240ecfae41cb7f57c0939d7dd16340a3446a58"
$driverSource = Join-Path ([IO.Path]::GetTempPath()) ("hsfp-option-a-camera-" + [Guid]::NewGuid().ToString("N"))
$patch = Join-Path $PSScriptRoot "option-a-camera-buffer.patch"

try {
    Write-Host "Building $packageId $version for this Option A checkout."
    git -c core.autocrlf=false -c core.eol=lf -c advice.detachedHead=false clone --quiet --branch 0.5.2 --depth 1 --single-branch https://github.com/AllenNeuralDynamics/AllenNeuralDynamics.HamamatsuCamera.git $driverSource
    if ($LASTEXITCODE -ne 0) { throw "Could not fetch the pinned camera driver." }

    $actualCommit = git -C $driverSource rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $actualCommit -ne $driverCommit) {
        throw "Camera driver source did not match $driverCommit."
    }

    # Use LF for both the source checkout and the patch passed to Git.
    $lfPatch = Join-Path $driverSource "option-a-camera-buffer.patch"
    $patchText = [IO.File]::ReadAllText($patch).Replace("`r`n", "`n")
    [IO.File]::WriteAllText($lfPatch, $patchText, [Text.UTF8Encoding]::new($false))
    git -C $driverSource -c core.autocrlf=false -c core.eol=lf apply $lfPatch
    if ($LASTEXITCODE -ne 0) { throw "Could not apply the Option A camera patch." }

    $project = Join-Path $driverSource "src/AllenNeuralDynamics.HamamatsuCamera/AllenNeuralDynamics.HamamatsuCamera.csproj"
    dotnet pack $project --configuration Release --output $packageSource "-p:Version=$version" -p:GeneratePackageOnBuild=false -p:IncludeSymbols=false -p:NoWarn=1591
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $package -PathType Leaf)) {
        throw "Could not build the Option A camera package."
    }
}
finally {
    if (Test-Path -LiteralPath $driverSource) {
        Remove-Item -LiteralPath $driverSource -Recurse -Force
    }
}
