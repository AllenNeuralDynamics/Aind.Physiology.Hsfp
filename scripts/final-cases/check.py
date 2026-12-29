"""Run one independent final-case rig attempt or recheck an existing attempt."""
import argparse
from datetime import datetime
import json
from pathlib import Path
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "missing-reply"))
from bench import require, rows, run, single, TICKS

CASES = ("unrelated-reply", "wrong-disable", "wrong-restore", "writer-failure", "epoch-collision")


def check_dark(dark, pages, count):
    from PIL import Image
    csv = dark / "dark_frame_metadata.csv"
    tif = dark / "dark_frame.tiff"
    require([int(r["DarkFrameIndex"]) for r in rows(csv)] == list(range(count)), "Dark CSV index/count mismatch")
    with Image.open(tif) as im:
        require(im.n_frames == pages, f"Expected {pages} TIFF pages, got {im.n_frames}")
        for page in range(pages):
            im.seek(page)
            im.load()
    return {csv, tif}


def verify(folder):
    case = (folder / "case.txt").read_text().strip()
    require(case in CASES, "Unknown case")
    trace = single(list((folder / "trace").iterdir()), "trace")
    events = rows(folder / "events.tsv", "\t")
    markers = rows(trace / "markers.csv")

    def ticks(stage, signal):
        return [int(r["Ticks"]) for r in events if r["Stage"] == stage and r["Signal"] == signal]

    def event(stage, signal):
        return single(ticks(stage, signal), stage + " " + signal)

    def marker(name):
        return [int(r["HostUtcTicks"]) for r in markers if r["Signal"] == name]

    request = single(marker("StartExperimentRequest"), "start request")
    starts = [t for t in marker("StartAcquisition") if t > request]
    stops = marker("StopAcquisition")
    success = case == "unrelated-reply"
    require(bool(stops), "Missing stop marker")
    if not success:
        for signal in ("StartLogging", "ReadyToLog", "StartExperiment", "EndExperiment"):
            require(not marker(signal), f"Unexpected {signal}")
    paired = rows(trace / "LaserReplies.tsv", "\t")

    def real_readback(when, expected):
        require(any(r["Channel"] == "5" and r["CommandText"] == "GetState" and
                    r["Success"] == "True" and r["Emission"] == str(expected) and
                    abs(int(r["HostUtcTicks"]) - when) < TICKS // 4 for r in paired),
                "Independent trace lacks real channel 5 readback near injection")

    data = folder / "data"
    files = {p for p in data.rglob("*") if p.is_file()}
    if case.startswith("wrong-"):
        phase = case.split("-")[1]
        injection = event(phase, "WrongGetState:" + str(phase == "disable"))
        real_readback(injection, phase == "restore")
        failed = event(phase, "System.InvalidOperationException")
        require(event(phase, "Subscribed") <= injection <= failed and not ticks(phase, "Verified"),
                "Missing readback rejection")
    if case == "wrong-disable":
        require(not starts and not files and not ticks("restore", "Subscribed"),
                "Wrong disable readback advanced to capture or restore")
        return "Wrong on-readback rejected. No dark capture or ordinary logging."

    dark = single(list(data.rglob("dark_frames")), "dark directory")
    disable = event("disable", "Verified")
    require(len(starts) == (2 if success else 1) and disable <= starts[0] + TICKS // 1000,
            "Missing verified disable or unexpected acquisition start")
    dark_stop = single([t for t in stops if starts[0] < t and (not success or t < starts[1])],
                       "dark stop")
    if success or case == "wrong-restore":
        expected_files = check_dark(dark, 200, 200)
        require(dark_stop <= event("restore", "Subscribed"), "Missing dark stop before restore")
        if not success:
            require(files == expected_files, "Ordinary output present")
            return "Wrong off-readback rejected after 200 dark pages/rows. No ordinary logging."
        first = event("disable", "UnrelatedGetState")
        release = event("disable", "ReleaseMatchingGetState")
        real_readback(first, False)
        require(release - first >= 0.9 * TICKS and release <= disable,
                "Disable advanced before the delayed matching reply")
        logging = single(marker("StartLogging"), "StartLogging")
        ready = single(marker("ReadyToLog"), "ReadyToLog")
        experiment = single(marker("StartExperiment"), "StartExperiment")
        end = single(marker("EndExperiment"), "EndExperiment")
        verified = event("restore", "Verified")
        require(dark_stop < logging <= experiment < end and dark_stop < ready <= experiment and
                event("restore", "Subscribed") <= verified <= experiment,
                "Incomplete restore or unexpected ordinary recording sequence")
        # Use the board-controller trace to check what was reported before logging.
        # The separate fixture observer also records Verified, on its own UTC clock.
        commands = rows(trace / "LaserCommands.tsv", "\t")
        rig = json.loads((folder / "rig.json").read_text(encoding="utf-8-sig"))
        channels = [name.split("_")[1] for name, config in rig["channels"].items() if config]
        require("5" in channels, "Missing injection channel in saved rig configuration")
        last_on = 0
        for channel in channels:
            command = single([r for r in commands if r["Channel"] == channel and
                              r["CommandText"] == "SetEmission(True)" and
                              dark_stop < int(r["HostUtcTicks"]) < logging], f"channel {channel} restore command")
            states = sorted((r for r in paired if r["Channel"] == channel and
                             r["ControllerChannel"] == command["ControllerChannel"] and
                             r["CommandText"] == "GetState" and
                             int(command["HostUtcTicks"]) < int(r["HostUtcTicks"]) < logging),
                            key=lambda r: int(r["HostUtcTicks"]))
            require(states and all(r["Success"] == "True" and r["Emission"] == "True" for r in states),
                    f"Missing or unsuccessful channel {channel} on-readback before StartLogging")
            last_on = max(last_on, int(states[-1]["HostUtcTicks"]))
        print(f"Last confirmed on-readback preceded StartLogging by {(logging-last_on)*1000/TICKS:.4f} ms.")
        science = rows(dark.parent / "frame_metadata.csv")
        require(science and int(science[0]["Channel"]) == 1, "Missing ordinary recording on channel 1")
        return "Unrelated reply rejected. Matching reply released disable; 200 dark frames and ordinary recording."

    require(not ticks("restore", "Subscribed"), "Writer failure advanced to restore")
    if case == "writer-failure":
        event("writer", "CsvWriteFailedAt12")
        error = event("writer", "Injected CSV stream write failure at DarkFrameIndex 12.")
        event("writer", "BothClosed")
        require(files == check_dark(dark, 13, 12), "Unexpected files after failed write")
        detail = "Injected CSV write failed. Both files reopened exclusively; 13 TIFF pages and 12 CSV rows."
    else:
        event("writer", "CollisionSeeded")
        prefix = "Epoch already exists: "
        error = single([int(r["Ticks"]) for r in events if r["Stage"] == "writer"
                        and r["Signal"].startswith(prefix)
                        and Path(r["Signal"][len(prefix):]).resolve() == dark.parent.resolve()],
                       "collision error for the seeded epoch")
        expected = {dark.parent / "sentinel.txt": b"existing epoch"}
        for name in ("dark_frame.tiff", "dark_frame_metadata.csv"):
            expected[dark / name] = ("preserve-" + name).encode("ascii")
        require(files == set(expected) and all(p.read_bytes() == content for p, content in expected.items()),
                "Existing epoch contents changed")
        require(set(dark.parent.rglob("*")) == set(expected) | {dark}, "Existing epoch directory tree changed")
        detail = "Collision rejected. Existing sentinel, dark-file bytes and directory tree preserved."
    end = event("writer", "ObservationEnded")
    require(abs(error - dark_stop) < TICKS and end - error >= 5 * TICKS, "Missing stop at write error or short trace")
    on = [float(r["Signal"]) for r in events if r["Stage"] == "PwmOn" and
          starts[0] - TICKS // 10 <= int(r["Ticks"]) < dark_stop]
    require(on, "Missing PWM on before fault")
    off_reports = [float(r["Signal"]) for r in events if r["Stage"] == "PwmOff"
                   and abs(int(r["Ticks"]) - dark_stop) < TICKS and float(r["Signal"]) > on[-1]]
    require(off_reports, "Missing board PWM off after dark acquisition")
    off = min(off_reports)
    require(not any(r["Stage"] == "PwmOn" and float(r["Signal"]) > off for r in events),
            "PWM restarted")
    edges = [float(r["HarpSeconds"]) for r in rows(trace / "rising_edges.csv") if int(r["PinMask"]) & 1]
    alive = [float(r["Signal"]) for r in events if r["Stage"] == "BoardAlive" and int(r["Ticks"]) <= end]
    require(any(on[-1] <= s <= off for s in edges) and not any(s > off for s in edges)
            and alive and max(alive) - off >= 3, "Missing IO0 stop evidence")
    return detail + " Board confirmed PWM off, IO0 quiet and ordinary logging blocked."


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    cmds = parser.add_subparsers(dest="action", required=True)
    start = cmds.add_parser("run")
    start.add_argument("case", choices=CASES)
    start.add_argument("archive", type=Path)
    cmds.add_parser("verify").add_argument("folder", type=Path)
    args = parser.parse_args()
    folder = (args.archive.resolve() / (args.case + "-" + datetime.now().strftime("%Y%m%d-%H%M%S"))
              if args.action == "run" else args.folder.resolve())
    if args.action == "run" and folder.exists():
        sys.exit(f"Run directory already exists: {folder}")
    try:
        if args.action == "run":
            run(folder, args.case, final_cases=True)
        result = "PASS: " + verify(folder)
        (folder / "verification.txt").write_text(result + "\n", encoding="utf-8")
        print(result)
        print("Evidence:", folder)
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        result = f"CHECK FAILED: {exc}"
        if (folder / "case.txt").is_file():
            (folder / "verification.txt").write_text(result + "\n", encoding="utf-8")
        sys.exit(f"{result}\nEvidence: {folder}")
