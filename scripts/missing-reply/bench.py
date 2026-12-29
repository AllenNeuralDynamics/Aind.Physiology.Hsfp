"""Run/verify disposable laser-reply tests and retain prior PR 2 evidence."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
LOCAL = ROOT / "local"
TRACE = LOCAL / "pr2-trace"
INPUTS = ("AindPhysioHsfpRig.json", "AindPhysioHsfpTaskLogic.json", "Session.json")
TICKS = 10_000_000


def require(ok, message):
    if not ok:
        raise ValueError(message)


def rows(path, delimiter=","):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream, delimiter=delimiter))


def digest(path):
    with path.open("rb") as stream:
        result = hashlib.sha256()
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            result.update(block)
        return result.hexdigest()


def retain(source, dest):
    require(source.exists(), f"Missing source: {source}")
    if source.is_dir():
        dest.mkdir(parents=True, exist_ok=True)
        for child in sorted(source.iterdir()):
            retain(child, dest / child.name)
    else:
        dest.parent.mkdir(parents=True, exist_ok=True)
        if not dest.exists():
            shutil.copy2(source, dest)
        require(digest(source) == digest(dest), f"Archive mismatch: {dest}")


def archive(folder):
    epochs = Path("C:/output_data/refactor/dark-capture-test_2025-01-03T120000Z/fib")
    runs = [
        ("preview", "192405-6087808", None),
        ("normal", "193037-8202496", "113107"),
        ("interrupted", "193826-6783232", "113904"),
        ("recovery", "194239-7448960", "114257"),
        ("missing-frame", "200029-0776320", None),
    ]
    for label, stamp, epoch in runs:
        dest = folder / label
        trace_name = f"20261229-{stamp}Z"
        retain(TRACE / trace_name, dest / "trace" / trace_name)
        if epoch:
            name = f"hsfp_2026-12-29T{epoch}"
            retain(epochs / name, dest / "epoch" / name)
        if label == "missing-frame":
            retain(LOCAL / "pr2-missing-frame/20261229-120011", dest / "20261229-120011")
        print("SHA-256 verified:", dest, flush=True)
    for name in INPUTS:
        retain(LOCAL / name, folder / "rig-inputs-at-archive" / name)


def run(folder, phase, *, final_cases=False):
    exe = ROOT / ".bonsai/Bonsai.exe"
    require(exe.is_file(), f"Missing Windows Bonsai executable: {exe}")
    rig = json.loads((LOCAL / INPUTS[0]).read_text(encoding="utf-8-sig"))
    require(rig["channels"].get("channel_5"), "This test requires rig channel 5.")
    folder.mkdir(parents=True, exist_ok=False)
    for name in INPUTS:
        retain(LOCAL / name, folder / "inputs" / name)
    data = folder / "data"
    data.mkdir()
    rig["data_directory"] = str(data)
    rig_copy = folder / "rig.json"
    rig_copy.write_text(json.dumps(rig, indent=2), encoding="utf-8")
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    (folder / "revision.txt").write_text(revision + "\n")
    if final_cases:
        workflow = "main.pr2-final-cases.bonsai"
        settings = {"HSFP_FINAL_RUN": str(folder), "HSFP_FINAL_CASE": phase}
        (folder / "case.txt").write_text(phase)
        (folder / "events.tsv").write_text("Ticks\tStage\tSignal\n")
    else:
        workflow = "main.pr2-missing-reply.bonsai"
        settings = {"HSFP_MISSING_REPLY_RUN": str(folder), "HSFP_MISSING_REPLY_PHASE": phase}
        (folder / "phase.txt").write_text(phase)
        (folder / "fault.tsv").write_text("Ticks\tPhase\tSignal\n")
    prior = {p.name for p in TRACE.glob("*") if p.is_dir()}
    print(f"{phase} test, output {folder}", flush=True)
    try:
        subprocess.run([str(exe), str(ROOT / "src" / workflow),
                        "-p", f"RigPath={rig_copy}", "-p", "TaskPath=../local/" + INPUTS[1],
                        "-p", "SessionPath=../local/" + INPUTS[2]], cwd=ROOT,
                       env=dict(os.environ, **settings), check=True)
    finally:
        new = [p for p in TRACE.glob("*") if p.is_dir() and p.name not in prior]
        require(len(new) == 1, f"Expected one new trace in {TRACE}, found {new}")
        retain(new[0], folder / "trace" / new[0].name)


def single(items, label):
    require(len(items) == 1, f"Expected one {label}, found {len(items)}")
    return items[0]


def verify(folder):
    phase = (folder / "phase.txt").read_text().strip()
    require(phase in {"disable", "restore"}, "Unknown phase")
    log = rows(folder / "fault.tsv", "\t")

    def tick(signal, stage=phase):
        return int(single([r for r in log if r["Phase"] == stage and r["Signal"] == signal],
                          f"{stage} {signal}")["Ticks"])

    begin = tick("PhaseSubscribed")
    withheld = tick("WithheldCh5GetState")
    timeout = tick("System.TimeoutException")
    elapsed = (timeout - begin) / TICKS
    require(29 <= elapsed <= 32 and begin <= withheld < timeout, "Invalid phase timing")
    require(not any(r["Signal"] == "PhaseVerified" and r["Phase"] == phase for r in log),
            "Withheld phase advanced")
    trace = single(list((folder / "trace").iterdir()), "trace")
    markers = rows(trace / "markers.csv")
    signals = [r["Signal"] for r in markers]
    request = int(single([r for r in markers if r["Signal"] == "StartExperimentRequest"],
                         "start request")["HostUtcTicks"])
    require(request <= begin and "StopAcquisition" in signals, "Missing preparation markers")
    require(not {"ReadyToLog", "StartLogging", "StartExperiment", "EndExperiment"}.intersection(signals),
            "Detected logging, experiment start or operator cancellation")
    starts = [int(r["HostUtcTicks"]) for r in markers if r["Signal"] == "StartAcquisition"
              and int(r["HostUtcTicks"]) > request]
    expected = phase == "restore"
    replies = rows(trace / "LaserReplies.tsv", "\t")
    require(any(r["Channel"] == "5" and r["CommandText"] == "GetState" and
                r["Success"].lower() == "true" and r["Emission"].lower() == str(expected).lower()
                and abs(int(r["HostUtcTicks"]) - withheld) <= TICKS // 5 for r in replies),
            "Independent trace lacks the selected successful readback near the injected fault")
    commands = rows(trace / "LaserCommands.tsv", "\t")
    require(any(r["Channel"] == "5" and r["CommandText"].lower() == f"setemission({expected})".lower()
                and begin <= int(r["HostUtcTicks"]) <= withheld for r in commands),
            "Expected emission command missing")
    data = folder / "data"
    files = {p for p in data.rglob("*") if p.is_file()}
    if phase == "disable":
        require(not starts and not files and not any(r["Phase"] == "restore" for r in log),
                "Disable failure advanced to dark capture or restore")
    else:
        from PIL import Image
        dark_start = single(starts, "dark acquisition start")
        verified = tick("PhaseVerified", "disable")
        require(tick("PhaseSubscribed", "disable") <= verified < begin,
                "Disable phase did not verify before restore subscription in fault.tsv")
        # The same graph transition is stamped by DateTime.UtcNow in fault.tsv
        # and Rx Timestamp in markers.csv. Compare these receipts to 1 ms.
        skew_ms = (verified - dark_start) * 1000 / TICKS
        require(skew_ms <= 1, f"Disable verification observed {skew_ms:.4f} ms after dark start")
        dark_stop = single([int(r["HostUtcTicks"]) for r in markers
                            if r["Signal"] == "StopAcquisition" and
                            dark_start < int(r["HostUtcTicks"]) <= begin],
                           "dark stop between dark start and restore")
        print(f"Disable verification minus dark start: {skew_ms:.4f} ms; "
              f"restore began {(begin - dark_stop) * 1000 / TICKS:.3f} ms after dark stop.")
        metadata = single(list(data.rglob("dark_frames/dark_frame_metadata.csv")), "dark CSV")
        stack = metadata.with_name("dark_frame.tiff")
        require(files == {metadata, stack}, "Unexpected ordinary output")
        require([int(r["DarkFrameIndex"]) for r in rows(metadata)] == list(range(200)),
                "Incomplete dark metadata")
        with Image.open(stack) as image:
            require(image.n_frames == 200, "Incomplete dark TIFF")
            for i in range(200):
                image.seek(i)
                image.load()
    summary = (f"PASS {phase}: channel 5 matching GetState withheld; phase timeout at {elapsed:.3f} s.\n"
               "No ReadyToLog, StartLogging, StartExperiment or ordinary output.\n"
               + ("200 readable dark pages/rows." if expected else "No dark acquisition or output."))
    (folder / "verification.txt").write_text(summary + "\n", encoding="utf-8")
    print(summary)
    print("Evidence:", folder)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    actions = parser.add_subparsers(dest="action", required=True)
    for name in ("archive", "run", "verify"):
        cmd = actions.add_parser(name)
        if name == "run":
            cmd.add_argument("phase", choices=("disable", "restore"))
        cmd.add_argument("folder", type=Path)
    args = parser.parse_args()
    try:
        folder = args.folder.resolve()
        if args.action == "run":
            run(folder, args.phase)
        elif args.action == "verify":
            verify(folder)
        else:
            archive(folder)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"CHECK FAILED: {error}")
