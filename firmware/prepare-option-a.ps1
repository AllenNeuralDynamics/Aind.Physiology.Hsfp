param(
    [Parameter(Mandatory = $true)]
    [string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$sketchName = 'HSFP_OptionA_Bonsai'
$relative = "firmware/$sketchName/$sketchName.ino"
$sha = git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $sha -notmatch '^[0-9a-f]{40}$') {
    throw 'Could not resolve the Option A commit.'
}
git -C $repo ls-files --error-unmatch -- $relative | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw 'Commit the reviewed Option A sketch before preparing firmware.'
}
$changes = git -C $repo status --porcelain --untracked-files=all -- $relative
if ($LASTEXITCODE -ne 0 -or $changes) {
    throw 'The Option A sketch must match the committed version.'
}
$output = Join-Path $OutputRoot $sketchName
if (Test-Path -LiteralPath $output) {
    throw "Use a new firmware output folder. Already exists: $output"
}
New-Item -ItemType Directory -Path $output | Out-Null
Copy-Item -LiteralPath (Join-Path $repo $relative) -Destination $output
$header = Join-Path $output 'HsfpOptionABuild.h'
Set-Content -LiteralPath $header -Encoding ASCII -Value @"
#pragma once
#define HSFP_OPTION_A_BUILD_ID "$sha"
"@
Write-Output "Open $(Join-Path $output "$sketchName.ino") in the Teensy 4.1 build environment."
Write-Output "Set the Bonsai FirmwareSha property to $sha."
