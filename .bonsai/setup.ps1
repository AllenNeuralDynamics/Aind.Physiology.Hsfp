Push-Location $PSScriptRoot
$configPath = "./Bonsai.config"
$version = if (Test-Path $configPath) {
    [xml]$config = Get-Content $configPath
    $config.PackageConfiguration.Packages.Package.where{$_.id -eq 'Bonsai'}.version
}
$installed = Get-Item "./Bonsai.exe" -ErrorAction SilentlyContinue
if (!$installed -or ($version -and ($installed.VersionInfo.ProductVersion -split '\+', 2)[0] -ne $version)) {
    $release = if ($version) {
        "https://github.com/bonsai-rx/bonsai/releases/download/$version/Bonsai.zip"
    } else {
        "https://github.com/bonsai-rx/bonsai/releases/latest/download/Bonsai.zip"
    }
    Invoke-WebRequest $release -OutFile "temp.zip"
    Move-Item -Path "NuGet.config" "temp.config" -ErrorAction SilentlyContinue
    Expand-Archive "temp.zip" -DestinationPath "." -Force
    Move-Item -Path "temp.config" "NuGet.config" -Force -ErrorAction SilentlyContinue
    Remove-Item -Path "temp.zip"
}
& .\Bonsai.exe --no-editor
Pop-Location
