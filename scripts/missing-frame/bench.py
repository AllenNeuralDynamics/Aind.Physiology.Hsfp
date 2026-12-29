"""Launch or check the PR 2 missing-frame bench workflow from its rig worktree."""
import csv
import json
import os
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
TRACE = ROOT / "local/pr2-trace"
TICKS = 10_000_000


def read_csv(path, delimiter=","):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream, delimiter=delimiter))


def require(condition, message):
    if not condition:
        raise ValueError(message)


def run(folder):
    local = ROOT / "local"
    rig = json.loads((local / "AindPhysioHsfpRig.json").read_text(encoding="utf-8-sig"))
    for path in (local / "Session.json", local / "AindPhysioHsfpTaskLogic.json",
                 ROOT / ".bonsai/Bonsai.exe"):
        require(path.is_file(), f"Missing {path}")
    folder.mkdir(parents=True, exist_ok=False)
    data = folder / "data"
    data.mkdir()
    rig["data_directory"] = str(data)
    rig_copy = folder / "rig.json"
    rig_copy.write_text(json.dumps(rig, indent=2), encoding="utf-8")
    (folder / "prior-traces.json").write_text(json.dumps(
        [p.name for p in TRACE.glob("*") if p.is_dir()]))
    (folder / "evidence.tsv").write_text("HostUtcTicks\tSignal\tHarpSeconds\tValue\n")
    print("Disposable run:", folder, flush=True)
    subprocess.run([str(ROOT / ".bonsai/Bonsai.exe"), str(ROOT / "src/main.pr2-missing-frame.bonsai"),
                    "-p", f"RigPath={rig_copy}", "-p", "TaskPath=../local/AindPhysioHsfpTaskLogic.json",
                    "-p", "SessionPath=../local/Session.json"], cwd=ROOT,
                   env=dict(os.environ, HSFP_MISSING_FRAME_RUN=str(folder)), check=True)


def one_time(rows, signal):
    hits = [int(r["HostUtcTicks"]) for r in rows if r["Signal"] == signal]
    require(len(hits) == 1, f"Expected one {signal}, found {len(hits)}")
    return hits[0]


def verify(folder):
    from PIL import Image

    evidence = read_csv(folder / "evidence.tsv", "\t")
    subscribed = one_time(evidence, "WriterSubscribed")
    timeout = one_time(evidence, "TimeoutException")
    end = one_time(evidence, "ObservationEnded")
    elapsed = (timeout - subscribed) / TICKS
    print(f"Writer subscription to TimeoutException: {elapsed:.3f} s")
    require(29 <= elapsed <= 32, "Timeout outside the expected 30 s window")
    require(end - timeout >= 5 * TICKS, "Post-timeout observation cut short")

    prior = json.loads((folder / "prior-traces.json").read_text())
    matches = []
    for trace in TRACE.iterdir():
        if trace.name in prior or not (trace / "markers.csv").is_file():
            continue
        markers = read_csv(trace / "markers.csv")
        if any(r["Signal"] == "StopAcquisition" and
               abs(int(r["HostUtcTicks"]) - timeout) < TICKS for r in markers):
            matches.append((trace, markers))
    require(len(matches) == 1, f"Expected one trace with a timeout stop, found {len(matches)}")
    trace, markers = matches[0]
    print("Bench trace:", trace)
    request = one_time(markers, "StartExperimentRequest")
    starts = [int(r["HostUtcTicks"]) for r in markers if r["Signal"] == "StartAcquisition"
              and int(r["HostUtcTicks"]) > request]
    require(len(starts) == 1 and starts[0] < subscribed, "Expected one dark acquisition start")
    stops = [int(r["HostUtcTicks"]) for r in markers if r["Signal"] == "StopAcquisition"
             and int(r["HostUtcTicks"]) > subscribed]
    require(len(stops) == 1 and abs(stops[0] - timeout) < TICKS,
            "Missing or ambiguous StopAcquisition at timeout")
    forbidden = {"ReadyToLog", "StartLogging", "StartExperiment", "EndExperiment"}
    require(not any(r["Signal"] in forbidden for r in markers),
            "Found a logging, experiment or manual cancellation marker")

    pwm = [r for r in evidence if r["Signal"] == "PwmState"]
    enabled = [r for r in pwm if int(r["Value"]) != 0 and
               starts[0] - TICKS // 10 <= int(r["HostUtcTicks"]) < timeout]
    off = [r for r in pwm if int(r["Value"]) == 0 and
           abs(int(r["HostUtcTicks"]) - stops[0]) < TICKS]
    require(enabled and off, "Missing board PWM enabled/disabled evidence")
    on_time = float(enabled[-1]["HarpSeconds"])
    off_time = float(off[0]["HarpSeconds"])
    alive = [float(r["HarpSeconds"]) for r in evidence if r["Signal"] == "BoardAlive"
             and int(r["HostUtcTicks"]) <= end]
    require(alive and max(alive) - off_time >= 3, "Less than 3 s of live board evidence after PWM off")
    require(not any(float(r["HarpSeconds"]) > off_time and int(r["Value"]) != 0 for r in pwm),
            "Board reported PWM enabled again")
    edges = [float(r["HarpSeconds"]) for r in read_csv(trace / "rising_edges.csv")
             if int(r["PinMask"]) & 1]
    dark_edges = [t for t in edges if on_time <= t <= off_time]
    require(len(dark_edges) > 200 and off_time - max(dark_edges) < 0.25,
            "Missing independent IO0 activity leading up to PWM off")
    require(not any(t > off_time for t in edges), "IO0 edge observed after board PWM off")
    print(f"PWM enabled then disabled. {len(dark_edges)} IO0 edges before disable, "
          f"0 afterward; board trace continued {max(alive) - off_time:.3f} s.")

    data = folder / "data"
    epochs = list(data.rglob("hsfp_*"))
    require(len(epochs) == 1, f"Expected one partial epoch, found {epochs}")
    epoch = epochs[0]
    dark = epoch / "dark_frames"
    expected = {dark / "dark_frame_metadata.csv", dark / "dark_frame.tiff"}
    require({p for p in data.rglob("*") if p.is_file()} == expected,
            "Unexpected files in disposable output or missing partial dark files")
    rows = read_csv(dark / "dark_frame_metadata.csv")
    require([int(r["DarkFrameIndex"]) for r in rows] == list(range(12)), "Expected 12 indexed rows")
    with Image.open(dark / "dark_frame.tiff") as image:
        require(image.n_frames == 12, f"Expected 12 TIFF pages, found {image.n_frames}")
        for i in range(12):
            image.seek(i)
            image.load()
    delivered = [r for r in read_csv(trace / "frames.csv")
                 if subscribed <= int(r["HostUtcTicks"]) <= timeout]
    require(len(delivered) > 200, "Camera trace did not continue independently of the writer")
    print(f"{len(delivered)} traced frames while the writer waited. 12 readable partial pages/rows.")
    print("PASS: timeout, stop request, board PWM off, silent IO0 and no ordinary logging.")
    print("Partial epoch:", epoch)


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[1] not in {"run", "verify"}:
        sys.exit("Usage: bench.py run|verify RUN_DIRECTORY")
    try:
        (run if sys.argv[1] == "run" else verify)(Path(sys.argv[2]).resolve())
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        sys.exit(f"CHECK FAILED: {error}")
