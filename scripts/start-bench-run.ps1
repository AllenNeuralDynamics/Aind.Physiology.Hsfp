param(
    [Parameter(Mandatory=$true)]
    [ValidateSet("single", "seven", "overlong")]
    [string]$Case
)

$ErrorActionPreference = "Stop"
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    if (!(Test-Path "local/$Case.json")) { throw "Missing local/$Case.json" }
    $sessionPath = @'
from datetime import datetime, timezone
import json
from pathlib import Path

local = Path("local")
session = json.loads((local / "Session.json").read_text(encoding="utf-8-sig"))
now = datetime.now(timezone.utc).replace(microsecond=0)
name = f"{session['subject']}_{now:%Y-%m-%dT%H%M%SZ}"
session.update(date=now.strftime("%Y-%m-%dT%H:%M:%SZ"), session_name=name)
directory = local / "bench-sessions" / name
directory.mkdir(parents=True, exist_ok=False)
path = directory / "Session.json"
path.write_text(json.dumps(session, indent=2) + "\n", encoding="utf-8")
print(path.as_posix())
'@ | & .\.venv\Scripts\python.exe -
    if ($LASTEXITCODE -ne 0) { throw "Could not create the timestamped session." }
    Write-Host "Launching $Case with $sessionPath"
    & .\.bonsai\Bonsai.exe .\src\main.bonsai -p "RigPath=../local/$Case.json" -p "SessionPath=../$sessionPath" -p "TaskPath=../local/AindPhysioHsfpTaskLogic.json"
}
finally {
    Pop-Location
}
