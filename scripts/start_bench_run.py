"""Launch Bonsai and tee its console into the bench session's output directory."""

import json
import subprocess
import sys
from datetime import UTC, datetime
from pathlib import Path


def run(case):
    local = Path("local")
    rig_path = local / f"{case}.json"
    rig = json.loads(rig_path.read_text(encoding="utf-8-sig"))
    session = json.loads((local / "Session.json").read_text(encoding="utf-8-sig"))
    now = datetime.now(UTC).replace(microsecond=0)
    name = f"{session['subject']}_{now:%Y-%m-%dT%H%M%SZ}"
    session.update(date=now.strftime("%Y-%m-%dT%H:%M:%SZ"), session_name=name)
    config_dir = local / "bench-sessions" / name
    config_dir.mkdir(parents=True, exist_ok=False)
    session_path = config_dir / "Session.json"
    session_path.write_text(json.dumps(session, indent=2) + "\n", encoding="utf-8")

    output = Path(rig["data_directory"])
    if not output.is_absolute():
        output = Path("src") / output
    log_path = output / name / "bonsai-console.log"
    log_path.parent.mkdir(parents=True, exist_ok=True)
    command = [
        str(Path(".bonsai") / "Bonsai.exe"),
        "./src/main.bonsai",
        "-p",
        f"RigPath=../{rig_path.as_posix()}",
        "-p",
        f"SessionPath=../{session_path.as_posix()}",
        "-p",
        "TaskPath=../local/AindPhysioHsfpTaskLogic.json",
    ]
    with log_path.open("xb", buffering=0) as log:
        print(f"Launching {case} with {session_path}\nBonsai console log: {log_path.resolve()}", flush=True)
        with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as process:
            with process.stdout as stream:
                while chunk := stream.read1(65536):
                    log.write(chunk)
                    sys.stdout.buffer.write(chunk)
                    sys.stdout.buffer.flush()
            return process.wait()


if __name__ == "__main__":
    sys.exit(run(sys.argv[1]))
