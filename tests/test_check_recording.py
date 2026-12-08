"""End-to-end checks for the read-only recording validator using tiny TIFF recordings."""

import contextlib
import csv
import io
import json
import tempfile
import unittest
from pathlib import Path

import numpy as np
import tifffile

from scripts.check_recording import main


def write_tiff(path: Path, images: list[np.ndarray]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with tifffile.TiffWriter(path, bigtiff=True) as writer:
        for image in images:
            writer.write(image, contiguous=False)


def write_rows(path: Path, header: list[str], rows: list[list]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(header)
        writer.writerows(rows)


def image(channel: int, bright: bool = True) -> np.ndarray:
    result = np.full((4, 8), 100, dtype=np.uint16)
    if bright:
        result[:, 2 if channel == 1 else 6] = 1000
    return result


def write_epoch(path: Path, *, leak: bool = False, swap_images: bool = False) -> None:
    (path / "Logs").mkdir(parents=True)
    (path / "SoftwareEvents").mkdir()
    rig = {
        "channels": {"channel_1": {"serial_number": "one"}, "channel_2": {"serial_number": "two"}},
        "timing": {"frame_period_us": 10000},
    }
    (path / "Logs/rig_input.json").write_text(json.dumps(rig))
    (path / "Logs/session_input.json").write_text("{}")
    (path / "Logs/task_input.json").write_text("{}")
    (path / "camera_settings.json").write_text(json.dumps({"source": "dcam_applied_readback"}))
    write_rows(
        path / "dark_frames/dark_frame_metadata.csv",
        ["DarkFrameIndex", "FrameCounter", "Timestamp", "Seconds", "Channel"],
        [[i, 10 + i, 10 + i / 100, 110 + i / 100, i % 2 + 1] for i in range(4)],
    )
    dark_images = [image(i % 2 + 1, bright=False) for i in range(4)]
    if leak:
        dark_images[1] = np.full((4, 8), 200, dtype=np.uint16)
    write_tiff(path / "dark_frames/dark_frame.tiff", dark_images)
    write_rows(
        path / "frame_metadata.csv",
        ["FrameIndex", "FrameCounter", "Timestamp", "Seconds", "Channel", "ChannelFrameCounter"],
        [[i, 16 + i, 10.05 + i / 100, 110.05 + i / 100, i % 2 + 1, i // 2] for i in range(4)],
    )
    for channel in (1, 2):
        source = 3 - channel if swap_images else channel
        write_tiff(path / f"channel_{channel}/frame_0000.tiff", [image(source) for _ in range(2)])
    for name, timestamp, data in (
        ("StartSessionTime", 110.04, "2026-12-08T00:00:00Z"),
        ("EndSessionTime", 110.09, "2026-12-08T00:00:01Z"),
    ):
        (path / f"SoftwareEvents/{name}.jsonl").write_text(
            json.dumps({"name": name, "timestamp": timestamp, "data": data}) + "\n"
        )
    with (path / "SoftwareEvents/Lasers.jsonl").open("w") as stream:
        for channel in (1, 2):
            event = {
                "data": {"device": "laser", "command": "GetState", "channel": channel, "value": {"Emission": True}}
            }
            stream.write(json.dumps(event) + "\n")


class CheckRecordingTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        self.reference = root / "reference"
        self.epoch = root / "hsfp_2026-12-07T164951"
        write_epoch(self.reference)
        write_epoch(self.epoch)

    def check(self) -> dict:
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            code = main(
                [
                    str(self.epoch),
                    "--reference-epoch",
                    str(self.reference),
                    "--require-frame-index",
                    "--expected-dark-frames",
                    "4",
                    "--json",
                ]
            )
        return code, json.loads(output.getvalue())[0]

    def test_complete_recording_passes(self):
        code, report = self.check()
        self.assertEqual(code, 0, report["errors"])
        self.assertEqual(report["metrics"]["spectral_mismatches"], 0)
        self.assertEqual(report["metrics"]["dark_tiff_pages"], 4)

    def test_channel_swap_is_detected_from_images(self):
        for channel in (1, 2):
            write_tiff(
                self.epoch / f"channel_{channel}/frame_0000.tiff",
                [image(3 - channel) for _ in range(2)],
            )
        code, report = self.check()
        self.assertEqual(code, 1)
        self.assertEqual(report["metrics"]["spectral_mismatches"], 4)

    def test_dark_leak_is_detected_below_absolute_pixel_limit(self):
        images = [image(i % 2 + 1, bright=False) for i in range(4)]
        images[1] = np.full((4, 8), 200, dtype=np.uint16)
        write_tiff(self.epoch / "dark_frames/dark_frame.tiff", images)
        code, report = self.check()
        self.assertEqual(code, 1)
        self.assertEqual(report["metrics"]["dark_max_pixel"], 200)
        self.assertTrue(any("Dark channel mean spread" in error for error in report["errors"]))

    def test_missing_frame_index_is_rejected_when_required(self):
        path = self.epoch / "frame_metadata.csv"
        with path.open(newline="") as stream:
            rows = list(csv.DictReader(stream))
        columns = [key for key in rows[0] if key != "FrameIndex"]
        write_rows(path, columns, [[row[key] for key in columns] for row in rows])
        code, report = self.check()
        self.assertEqual(code, 1)
        self.assertTrue(any("no FrameIndex" in error for error in report["errors"]))

    def test_camera_counter_gap_is_rejected(self):
        path = self.epoch / "frame_metadata.csv"
        with path.open(newline="") as stream:
            rows = list(csv.DictReader(stream))
        rows[2]["FrameCounter"] = "50"
        columns = list(rows[0])
        write_rows(path, columns, [[row[key] for key in columns] for row in rows])
        code, report = self.check()
        self.assertEqual(code, 1)
        self.assertTrue(any("FrameCounter" in error for error in report["errors"]))


if __name__ == "__main__":
    unittest.main()
