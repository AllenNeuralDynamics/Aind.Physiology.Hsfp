"""Read-only checks of a refactored HSFP epoch or every epoch in a session.

For an independent channel-label check, supply an epoch whose spectra have already
been verified on the same optical setup with --reference-epoch. Spectral similarity
cannot establish physical laser identity without that reference.
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import re
import sys
from collections import Counter, defaultdict
from contextlib import ExitStack
from dataclasses import dataclass, field
from datetime import datetime
from itertools import pairwise
from pathlib import Path

try:
    import numpy as np
    import tifffile
except ImportError as exc:
    raise SystemExit(
        f"Missing image dependency: {exc}. Install numpy and tifffile; LZW TIFFs also need imagecodecs."
    ) from exc


SCIENCE_COLUMNS = ("FrameCounter", "Timestamp", "Seconds", "Channel", "ChannelFrameCounter")
DARK_COLUMNS = ("DarkFrameIndex", "FrameCounter", "Timestamp", "Seconds", "Channel")
CHANNEL_NAME = re.compile(r"channel_([1-7])$")


@dataclass(frozen=True)
class FrameRow:
    counter: int
    camera: float
    harp: float
    channel: int
    index: int | None = None
    channel_index: int | None = None


@dataclass
class Report:
    epoch: str
    errors: list[str] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)
    metrics: dict = field(default_factory=dict)

    def error(self, message: str) -> None:
        self.errors.append(message)

    def warn(self, message: str) -> None:
        self.warnings.append(message)


def load_json(path: Path, report: Report) -> dict | None:
    try:
        value = json.loads(path.read_text(encoding="utf-8-sig"))
        if not isinstance(value, dict):
            raise TypeError("expected a JSON object")
        return value
    except (OSError, TypeError, ValueError) as exc:
        report.error(f"Cannot read {path}: {exc}")
        return None


def channels_and_period(epoch: Path, report: Report) -> tuple[list[int], int] | None:
    rig = load_json(epoch / "Logs/rig_input.json", report)
    if rig is None:
        return None
    channels = rig.get("channels")
    if not isinstance(channels, dict):
        report.error("Rig input has no channels object")
        return None
    active = sorted(
        int(match[1])
        for name, value in channels.items()
        if value is not None
        if (match := CHANNEL_NAME.fullmatch(name)) is not None
    )
    if not active:
        report.error("Rig input has no active light-source channels")
        return None
    try:
        period = int(rig["timing"]["frame_period_us"])
        if period <= 0:
            raise ValueError("frame_period_us must be positive")
    except (KeyError, TypeError, ValueError) as exc:
        report.error(f"Invalid rig timing.frame_period_us: {exc}")
        return None
    report.metrics["active_channels"] = active
    report.metrics["frame_period_us"] = period
    return active, period


def read_frame_rows(path: Path, dark: bool, require_frame_index: bool, report: Report) -> list[FrameRow]:
    required = DARK_COLUMNS if dark else SCIENCE_COLUMNS
    label = "dark" if dark else "experiment"
    try:
        with path.open(newline="", encoding="utf-8-sig") as stream:
            reader = csv.DictReader(stream)
            columns = reader.fieldnames or []
            missing = sorted(set(required) - set(columns))
            if missing:
                report.error(f"{label} CSV missing columns: {missing}")
                return []
            if not dark and "FrameIndex" not in columns:
                (report.error if require_frame_index else report.warn)(
                    "Experiment CSV has no FrameIndex (expected only for recordings made after that field was added)"
                )
            if not dark:
                report.metrics["frame_index_present"] = "FrameIndex" in columns
            rows = []
            for line, raw in enumerate(reader, start=2):
                try:
                    camera, harp = float(raw["Timestamp"]), float(raw["Seconds"])
                    if not math.isfinite(camera) or not math.isfinite(harp):
                        raise ValueError("camera/Harp timestamp is not finite")
                    rows.append(
                        FrameRow(
                            counter=int(raw["FrameCounter"]),
                            camera=camera,
                            harp=harp,
                            channel=int(raw["Channel"]),
                            index=int(raw["DarkFrameIndex"] if dark else raw["FrameIndex"])
                            if dark or "FrameIndex" in columns
                            else None,
                            channel_index=None if dark else int(raw["ChannelFrameCounter"]),
                        )
                    )
                except (TypeError, ValueError) as exc:
                    report.error(f"{label} CSV line {line} is invalid: {exc}")
            if not rows:
                report.error(f"{label} CSV has no usable frame rows: {path}")
            return rows
    except OSError as exc:
        report.error(f"Cannot read {label} CSV {path}: {exc}")
        return []


def check_intervals(
    rows: list[FrameRow],
    attr: str,
    name: str,
    period_us: int,
    tolerance_us: float,
    label: str,
    report: Report,
) -> None:
    intervals = [getattr(b, attr) - getattr(a, attr) for a, b in pairwise(rows)]
    if any(delta <= 0 for delta in intervals):
        report.error(f"{label} {name} is not strictly increasing")
    off_period = sum(abs(delta * 1e6 - period_us) > tolerance_us for delta in intervals)
    if off_period:
        report.error(f"{label} {name} has {off_period} intervals outside the rig period ±{tolerance_us:g} us")
    if intervals:
        report.metrics[f"{label}_{name}_interval_us"] = [round(min(intervals) * 1e6, 3), round(max(intervals) * 1e6, 3)]


def check_rows(
    rows: list[FrameRow],
    channels: list[int],
    period_us: int,
    tolerance_us: float,
    dark: bool,
    report: Report,
) -> None:
    if not rows:
        return
    label = "dark" if dark else "experiment"
    report.metrics[f"{label}_frames"] = len(rows)
    report.metrics[f"{label}_counter_range"] = [rows[0].counter, rows[-1].counter]
    counts = Counter(row.channel for row in rows)
    report.metrics[f"{label}_channel_counts"] = {str(ch): counts[ch] for ch in channels}
    unknown = sorted(set(counts) - set(channels))
    if unknown:
        report.error(f"{label} CSV has channels absent from the rig: {unknown}")
    if not dark and rows[0].channel != channels[0]:
        report.error(f"First experiment frame is channel {rows[0].channel}, expected {channels[0]}")
    first_position = channels.index(rows[0].channel) if rows[0].channel in channels else 0
    sequence_errors = sum(
        row.channel != channels[(first_position + index) % len(channels)] for index, row in enumerate(rows)
    )
    report.metrics[f"{label}_sequence_errors"] = sequence_errors
    if sequence_errors:
        report.error(f"{label} channel sequence has {sequence_errors} incorrect assignments")
    if dark and counts and max(counts.values()) - min(counts.values()) > 1:
        report.error(f"Dark frames are uneven across channels: {dict(counts)}")
    index_errors = sum(row.index != index for index, row in enumerate(rows) if row.index is not None)
    if index_errors:
        report.error(f"{label} frame index has {index_errors} missing/out-of-order values")
    if not dark:
        seen = Counter()
        channel_index_errors = 0
        for row in rows:
            channel_index_errors += row.channel_index != seen[row.channel]
            seen[row.channel] += 1
        if channel_index_errors:
            report.error(f"Experiment ChannelFrameCounter has {channel_index_errors} errors")

    counter_gaps = sum(right.counter != left.counter + 1 for left, right in pairwise(rows))
    report.metrics[f"{label}_counter_gaps"] = counter_gaps
    if counter_gaps:
        report.error(f"{label} camera FrameCounter has {counter_gaps} gaps/repeats within the stretch")
    for attr, name in (("camera", "Timestamp"), ("harp", "Seconds")):
        check_intervals(rows, attr, name, period_us, tolerance_us, label, report)


def read_software_event(epoch: Path, name: str, report: Report) -> dict | None:
    path = epoch / "SoftwareEvents" / f"{name}.jsonl"
    try:
        with path.open(encoding="utf-8-sig") as stream:
            events = [json.loads(line) for line in stream if line.strip()]
        if len(events) != 1 or not isinstance(events[0], dict) or events[0].get("name") != name:
            raise ValueError(f"expected one {name} event, found {len(events)}")
        return events[0]
    except (OSError, ValueError) as exc:
        report.error(f"Cannot validate {path}: {exc}")
        return None


def check_events(
    epoch: Path, channels: list[int], dark: list[FrameRow], science: list[FrameRow], report: Report
) -> None:
    start = read_software_event(epoch, "StartSessionTime", report)
    end = read_software_event(epoch, "EndSessionTime", report)
    if start and end:
        try:
            start_harp, end_harp = float(start["timestamp"]), float(end["timestamp"])
            start_utc = datetime.fromisoformat(start["data"])
            end_utc = datetime.fromisoformat(end["data"])
            if start_harp >= end_harp or start_utc >= end_utc:
                report.error("StartSessionTime is not before EndSessionTime")
            if dark and dark[-1].harp >= start_harp:
                report.error("Dark frames did not end before StartSessionTime")
            if science and (science[0].harp < start_harp or science[-1].harp > end_harp):
                report.error("Experiment Harp times fall outside StartSessionTime/EndSessionTime")
            report.metrics["session_utc"] = [start_utc.isoformat(), end_utc.isoformat()]
        except (KeyError, TypeError, ValueError) as exc:
            report.error(f"Invalid session start/end event: {exc}")

    path = epoch / "SoftwareEvents/Lasers.jsonl"
    try:
        with path.open(encoding="utf-8-sig") as stream:
            events = [json.loads(line) for line in stream if line.strip()]
        first_states = {}
        for event in events:
            data = event.get("data") if isinstance(event, dict) else None
            if isinstance(data, dict) and data.get("device") == "laser" and data.get("command") == "GetState":
                first_states.setdefault(int(data["channel"]), data.get("value"))
        emission = {
            ch: isinstance(first_states.get(ch), dict) and first_states[ch].get("Emission") is True for ch in channels
        }
        report.metrics["laser_emission_on"] = {str(ch): emission[ch] for ch in channels}
        for ch in channels:
            if not emission[ch]:
                report.error(f"Laser channel {ch} has no successful GetState with Emission=true")
    except (OSError, ValueError, KeyError, TypeError) as exc:
        report.error(f"Cannot validate {path}: {exc}")


def tiff_files(directory: Path) -> list[Path]:
    return sorted(directory.glob("*.tiff")) if directory.is_dir() else []


def normalized_spectrum(image: np.ndarray) -> np.ndarray | None:
    if image.ndim != 2:
        return None
    spectrum = image.mean(axis=0, dtype=np.float64)
    spectrum -= np.median(spectrum)
    length = np.linalg.norm(spectrum)
    return spectrum / length if length > 0 else None


def reference_templates(path: Path, channels: list[int], samples: int) -> tuple[np.ndarray, tuple[int, int]]:
    templates = []
    shape = None
    for channel in channels:
        files = tiff_files(path / f"channel_{channel}")
        if not files:
            raise ValueError(f"Reference has no channel_{channel} TIFFs: {path}")
        with ExitStack() as stack:
            stacks = [stack.enter_context(tifffile.TiffFile(file)) for file in files]
            lengths = [len(stack_.pages) for stack_ in stacks]
            total = sum(lengths)
            if not total:
                raise ValueError(f"Reference channel {channel} has no TIFF pages")
            positions = np.linspace(0, total - 1, min(samples, total), dtype=int)
            spectra = []
            for position in positions:
                remaining = int(position)
                for stack_, count in zip(stacks, lengths):
                    if remaining < count:
                        image = stack_.pages[remaining].asarray()
                        if shape is None:
                            shape = image.shape
                        elif image.shape != shape:
                            raise ValueError("Reference channels have different image shapes")
                        spectrum = normalized_spectrum(image)
                        if spectrum is None:
                            raise ValueError(f"Reference channel {channel} has a flat or non-2D image")
                        spectra.append(spectrum)
                        break
                    remaining -= count
            template = np.mean(spectra, axis=0)
            length = np.linalg.norm(template)
            if length == 0:
                raise ValueError(f"Reference channel {channel} has no stable spectral profile")
            templates.append(template / length)
    return np.stack(templates), shape


def check_dark_images(epoch: Path, rows: list[FrameRow], channels: list[int], args, report: Report) -> None:
    directory = epoch / "dark_frames"
    path = directory / "dark_frame.tiff"
    if not path.is_file():
        report.error(f"Missing current-layout dark TIFF: {path}")
        return
    by_channel = defaultdict(list)
    frame_means = []
    maximum = 0
    bright_pixels = 0
    shape = None
    try:
        with tifffile.TiffFile(path) as stack:
            report.metrics["dark_tiff_pages"] = len(stack.pages)
            if len(stack.pages) != len(rows):
                report.error(f"Dark TIFF has {len(stack.pages)} pages but CSV has {len(rows)} rows")
            for index, page in enumerate(stack.pages):
                image = page.asarray()
                if image.ndim != 2 or image.dtype != np.uint16:
                    report.error(f"Dark TIFF page {index} is not a 2D uint16 image")
                    continue
                if shape is None:
                    shape = image.shape
                elif image.shape != shape:
                    report.error(f"Dark TIFF page {index} has a different image shape")
                maximum = max(maximum, int(image.max()))
                bright_pixels += int(np.count_nonzero(image > args.dark_max_pixel))
                frame_means.append(float(image.mean()))
                if index < len(rows):
                    by_channel[rows[index].channel].append(frame_means[-1])
    except (OSError, ValueError, KeyError) as exc:
        report.error(f"Cannot read dark TIFF {path}: {exc}; LZW compression may require imagecodecs")
        return
    report.metrics["image_shape"] = list(shape) if shape else None
    report.metrics["dark_max_pixel"] = maximum
    report.metrics["dark_bright_pixels"] = bright_pixels
    if frame_means:
        report.metrics["dark_frame_mean_median_adu"] = round(float(np.median(frame_means)), 4)
        report.metrics["dark_frame_mean_range_adu"] = [round(min(frame_means), 4), round(max(frame_means), 4)]
    if bright_pixels:
        report.error(f"Dark TIFF contains {bright_pixels} pixels above {args.dark_max_pixel} ADU")
    means = {ch: float(np.mean(by_channel[ch])) for ch in channels if by_channel[ch]}
    report.metrics["dark_mean_by_channel_adu"] = {str(ch): round(value, 4) for ch, value in means.items()}
    if len(means) == len(channels):
        spread = max(means.values()) - min(means.values())
        report.metrics["dark_channel_mean_spread_adu"] = round(spread, 4)
        if spread > args.max_dark_channel_mean_spread:
            report.error(f"Dark channel mean spread {spread:.3f} ADU exceeds {args.max_dark_channel_mean_spread:g} ADU")


def classify_science_image(
    image: np.ndarray,
    channel: int,
    channels: list[int],
    templates: np.ndarray,
    reference_shape: tuple[int, int],
    margin_threshold: float,
    file: Path,
    page_index: int,
    report: Report,
) -> tuple[bool, bool, dict | None]:
    if image.shape != reference_shape:
        report.error(f"Science image shape differs from reference: {file}")
        return False, False, None
    spectrum = normalized_spectrum(image)
    if spectrum is None:
        report.error(f"Science image has no usable spectrum: {file}")
        return False, False, None
    scores = templates @ spectrum
    ranking = np.argsort(scores)
    predicted = channels[int(ranking[-1])]
    margin = float(scores[ranking[-1]] - scores[ranking[-2]]) if len(channels) > 1 else 1.0
    mismatch, ambiguous = predicted != channel, margin < margin_threshold
    example = (
        {"file": str(file), "page": page_index, "labeled": channel, "predicted": predicted, "margin": round(margin, 4)}
        if mismatch or ambiguous
        else None
    )
    return mismatch, ambiguous, example


def report_spectral_results(
    templates: np.ndarray | None,
    mismatches: int,
    ambiguous: int,
    examples: list[dict],
    margin_threshold: float,
    report: Report,
) -> None:
    if templates is None:
        report.warn("Spectral assignment skipped explicitly; image labels were checked only for sequence/counts")
        return
    report.metrics["spectral_mismatches"] = mismatches
    report.metrics["spectral_ambiguous"] = ambiguous
    report.metrics["spectral_examples"] = examples
    if mismatches:
        report.error(f"{mismatches} science images resemble a different reference channel")
    if ambiguous:
        report.error(f"{ambiguous} science images have spectral margin below {margin_threshold:g}")


def check_science_images(
    epoch: Path,
    rows: list[FrameRow],
    channels: list[int],
    templates: np.ndarray | None,
    reference_shape: tuple[int, int] | None,
    args,
    report: Report,
) -> None:
    counts = Counter(row.channel for row in rows)
    mismatches = 0
    ambiguous = 0
    examples = []
    page_counts = {}
    shape = None
    for channel in channels:
        files = tiff_files(epoch / f"channel_{channel}")
        if not files:
            report.error(f"No TIFF files for experiment channel {channel}")
            continue
        pages = 0
        try:
            for file in files:
                with tifffile.TiffFile(file) as stack:
                    pages += len(stack.pages)
                    for page in stack.pages:
                        image = page.asarray()
                        if image.ndim != 2 or image.dtype != np.uint16:
                            report.error(f"Science TIFF page in {file} is not a 2D uint16 image")
                            continue
                        if shape is None:
                            shape = image.shape
                        elif image.shape != shape:
                            report.error(f"Science TIFF page in {file} has a different image shape")
                        if templates is None:
                            continue
                        mismatch, uncertain, example = classify_science_image(
                            image,
                            channel,
                            channels,
                            templates,
                            reference_shape,
                            args.min_spectral_margin,
                            file,
                            pages - len(stack.pages) + page.index,
                            report,
                        )
                        mismatches += mismatch
                        ambiguous += uncertain
                        if example is not None and len(examples) < 5:
                            examples.append(example)
        except (OSError, ValueError, KeyError) as exc:
            report.error(f"Cannot read science TIFF {file}: {exc}; LZW compression may require imagecodecs")
        page_counts[str(channel)] = pages
        if pages != counts[channel]:
            report.error(f"Channel {channel} has {pages} TIFF pages but {counts[channel]} CSV rows")
    report.metrics["science_tiff_pages_by_channel"] = page_counts
    if shape is not None and report.metrics.get("image_shape") and list(shape) != report.metrics["image_shape"]:
        report.error("Dark and science TIFF image shapes differ")
    report_spectral_results(templates, mismatches, ambiguous, examples, args.min_spectral_margin, report)


def validate_epoch(epoch: Path, args) -> Report:
    report = Report(epoch=str(epoch))
    rig = channels_and_period(epoch, report)
    if rig is None:
        return report
    channels, period_us = rig
    dark_csv = epoch / "dark_frames/dark_frame_metadata.csv"
    dark = read_frame_rows(dark_csv, True, False, report)
    science = read_frame_rows(epoch / "frame_metadata.csv", False, args.require_frame_index, report)
    if len(dark) != args.expected_dark_frames:
        report.error(f"Expected {args.expected_dark_frames} dark CSV rows, found {len(dark)}")
    check_rows(dark, channels, period_us, args.period_tolerance_us, True, report)
    check_rows(science, channels, period_us, args.period_tolerance_us, False, report)
    if dark and science:
        transition = science[0].counter - dark[-1].counter - 1
        report.metrics["unsaved_transition_counters"] = transition
        if transition < 0:
            report.error("Dark and experiment camera counter ranges overlap or reverse")
    camera = load_json(epoch / "camera_settings.json", report)
    if camera is not None and camera.get("source") != "dcam_applied_readback":
        report.error("camera_settings.json does not contain a DCAM applied readback")
    check_events(epoch, channels, dark, science, report)
    check_dark_images(epoch, dark, channels, args, report)
    templates = None
    reference_shape = None
    if args.reference_epoch is not None:
        try:
            templates, reference_shape = reference_templates(args.reference_epoch, channels, args.template_samples)
        except (OSError, ValueError, KeyError) as exc:
            report.error(f"Cannot build spectral reference: {exc}")
    check_science_images(epoch, science, channels, templates, reference_shape, args, report)
    return report


def epoch_paths(path: Path) -> list[Path]:
    if (path / "fib").is_dir():
        return sorted(p for p in (path / "fib").glob("hsfp_*") if p.is_dir())
    if path.is_dir() and path.name.startswith("hsfp_"):
        return [path]
    return []


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("path", type=Path, help="Refactored HSFP session root or one fib/hsfp_* epoch")
    spectral = parser.add_mutually_exclusive_group(required=True)
    spectral.add_argument(
        "--reference-epoch", type=Path, help="Independently validated epoch on the same optical setup"
    )
    spectral.add_argument("--skip-spectral", action="store_true", help="Report spectral assignment as unchecked")
    parser.add_argument(
        "--require-frame-index", action="store_true", help="Fail if the new main CSV FrameIndex is absent"
    )
    parser.add_argument("--expected-dark-frames", type=int, default=200)
    parser.add_argument("--dark-max-pixel", type=int, default=500, help="Maximum permitted dark pixel value in ADU")
    parser.add_argument(
        "--max-dark-channel-mean-spread", type=float, default=1.0, help="ADU spread across channel means"
    )
    parser.add_argument(
        "--period-tolerance-us", type=float, default=100, help="Tolerance per camera/Harp frame interval"
    )
    parser.add_argument("--min-spectral-margin", type=float, default=0.05)
    parser.add_argument("--template-samples", type=int, default=12, help="Reference frames sampled per channel")
    parser.add_argument("--json", action="store_true", help="Print machine-readable report to stdout")
    args = parser.parse_args(argv)
    if (
        args.expected_dark_frames < 1
        or args.template_samples < 1
        or any(
            value < 0
            for value in (
                args.period_tolerance_us,
                args.dark_max_pixel,
                args.max_dark_channel_mean_spread,
                args.min_spectral_margin,
            )
        )
    ):
        parser.error("counts must be positive and thresholds must be nonnegative")
    paths = epoch_paths(args.path)
    if not paths:
        parser.error(f"No fib/hsfp_* epochs found at {args.path}")
    if args.reference_epoch is not None and (
        not args.reference_epoch.is_dir() or any(args.reference_epoch.resolve() == p.resolve() for p in paths)
    ):
        parser.error("reference-epoch must be a separate, existing epoch directory")
    reports = [validate_epoch(epoch, args) for epoch in paths]
    if args.json:
        print(json.dumps([report.__dict__ for report in reports], indent=2))
    else:
        for report in reports:
            status = "FAIL" if report.errors else "PASS"
            metrics = report.metrics
            print(f"{status} {report.epoch}")
            print(
                f"  dark {metrics.get('dark_frames', 0)} CSV / {metrics.get('dark_tiff_pages', 0)} TIFF; "
                f"experiment {metrics.get('experiment_frames', 0)} CSV; "
                f"channels {metrics.get('experiment_channel_counts', {})}"
            )
            print(
                f"  dark max {metrics.get('dark_max_pixel', '?')} ADU; "
                f"median frame mean {metrics.get('dark_frame_mean_median_adu', '?')} ADU; "
                f"dark mean spread {metrics.get('dark_channel_mean_spread_adu', '?')} ADU; "
                f"spectral mismatches {metrics.get('spectral_mismatches', 'unchecked')}"
            )
            print(
                f"  counters dark {metrics.get('dark_counter_range', '?')}, "
                f"experiment {metrics.get('experiment_counter_range', '?')}; "
                f"Harp intervals dark {metrics.get('dark_Seconds_interval_us', '?')} us, "
                f"experiment {metrics.get('experiment_Seconds_interval_us', '?')} us"
            )
            print(
                f"  frame index present {metrics.get('frame_index_present', False)}; "
                f"laser emission {metrics.get('laser_emission_on', {})}; "
                f"session UTC {metrics.get('session_utc', '?')}"
            )
            for warning in report.warnings:
                print(f"  WARNING: {warning}")
            for error in report.errors:
                print(f"  ERROR: {error}")
    return 1 if any(report.errors for report in reports) else 0


if __name__ == "__main__":
    sys.exit(main())
