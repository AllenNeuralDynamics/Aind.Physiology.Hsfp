"""Data contract of one HSFP acquisition epoch (``<session>/fib/hsfp_<datetime>``)."""

import dataclasses
import functools
import os
from collections.abc import Sequence
from pathlib import Path
from typing import Any

import numpy as np
from aind_behavior_services.session import Session
from contraqctor.contract import (
    Collection,
    Dataset,
    DataStream,
    DynamicCollection,
    Metadata,
    MetadataFile,
    Reader,
    optional,
)
from contraqctor.contract.csv import Csv
from contraqctor.contract.harp import HarpDevice
from contraqctor.contract.json import Json, SoftwareEvents
from contraqctor.contract.render import to_html

from aind_physiology_hsfp import __semver__
from aind_physiology_hsfp.rig import AindPhysioHsfpRig
from aind_physiology_hsfp.task_logic import AindPhysioHsfpTaskLogic

CAMERA_SETTINGS = "camera_settings.json"
"""Camera properties applied by the DCAM driver, relative to the epoch directory."""

_DEFAULT_CHANNELS = (1, 2, 3, 4, 5)


@dataclasses.dataclass
class TiffStackReader:
    """Reads the chunked TIFF stack (``frame_0000.tiff``, ``frame_0001.tiff``, ...) of one channel."""

    files: list[Path]

    @functools.cached_property
    def _chunks(self) -> list[tuple[Path, int, int]]:
        """(file, index of its first frame, number of frames) of each chunk."""
        import tifffile

        chunks = []
        start = 0
        for file in self.files:
            with tifffile.TiffFile(file) as tif:
                count = len(tif.pages)
            chunks.append((file, start, count))
            start += count
        return chunks

    @property
    def number_of_frames(self) -> int:
        return sum(count for _, _, count in self._chunks)

    def get_frames(self, frame_indices: list[int]) -> list[np.ndarray]:
        import tifffile

        frames = []
        for index in frame_indices:
            for file, first, count in self._chunks:
                if first <= index < first + count:
                    frames.append(tifffile.imread(file, key=index - first))
                    break
            else:
                raise IndexError(f"Frame {index} is out of range ({self.number_of_frames} frames).")
        return frames


class TiffStack(Reader[TiffStackReader]):
    """Raw frames of one channel, stored as a directory of TIFF chunks."""

    def _read(self) -> TiffStackReader:
        directory = Path(self.resolved_path)
        if not directory.is_dir():
            raise FileNotFoundError(f"Directory {directory} does not exist.")
        files = sorted(directory.glob("*.tiff"))
        if not files:
            raise FileNotFoundError(f"No TIFF files found in {directory}.")
        return TiffStackReader(files=files)


class HsfpTiffStacks(DynamicCollection[TiffStack]):
    """One required TIFF stack per cuTTLefish channel configured in the epoch's rig."""

    channel_numbers: tuple[int, ...] | None = None

    def _read(self) -> list[TiffStack]:
        channels = self.channel_numbers
        if channels is None:
            epoch = self.parent
            if not isinstance(epoch, HsfpDataset):
                raise ValueError("Rig-based channel selection requires a parent HSFP dataset.")
            channels = _channels_from_rig(epoch.metadata.rig)
        return [
            TiffStack(
                f"channel_{channel}",
                name=f"channel_{channel}",
                description=f"Raw frames acquired while cuTTLefish channel {channel} is on.",
            )
            for channel in dict.fromkeys(channels)
        ]


class HsfpSoftwareEvents(Collection):
    """Workflow events with timestamps too imprecise to align to physiology data."""

    start_session_time = SoftwareEvents(
        "StartSessionTime.jsonl",
        name="StartSessionTime",
        description="An event emitted at the start of the session. Data contains a UTC timestamp "
        "of the session start time.",
    )
    end_session_time = SoftwareEvents(
        "EndSessionTime.jsonl",
        name="EndSessionTime",
        description="An event emitted at the end of the session. Data contains a UTC timestamp of the session end time.",
    )
    repository_status = SoftwareEvents(
        "RepositoryStatus.jsonl",
        name="RepositoryStatus",
        description="An event emitted at the start of the session. Data is true if the repository "
        "had no uncommitted changes.",
    )
    hardware_qa = optional(
        SoftwareEvents(
            "HardwareQA.jsonl",
            name="HardwareQA",
            description="An event emitted when a hardware check fails and the experimenter chooses to continue, "
            "e.g. starting while the cuTTLefish is not synchronized with the Harp clock.",
        )
    )
    lasers = SoftwareEvents(
        "Lasers.jsonl",
        name="Lasers",
        description="One event per reply of an OBIS laser (or of the laser box it is connected to), "
        "timestamped when the reply arrived. Each names the light source's cuTTLefish channel and the "
        "laser's serial number, model, wavelength, port and channel on that port, whether the laser "
        "or its box replied (device), the command (e.g. GetInfo, GetState, GetPower, SYST:INF:SNUM?) "
        "and its value, or the error if the command was rejected. When the session starts, every "
        "read-only command is sent; after that, GetPower (the measured output power, in W) every 10 s.",
    )
    annotations = optional(
        SoftwareEvents(
            "Annotations.jsonl",
            name="Annotations",
            description="An event emitted whenever an annotation is made during the session.",
        )
    )


class HsfpDataset(Dataset):
    """One HSFP acquisition epoch and its metadata, TIFF stacks and acquisition logs."""

    version = __semver__

    metadata = Metadata(
        "Logs",
        session=Session,
        rig=AindPhysioHsfpRig,
        task=AindPhysioHsfpTaskLogic,
        session_path="session_input.json",
        rig_path="rig_input.json",
        task_path="task_input.json",
    )
    metadata.rig.encoding = "utf-8-sig"

    frame_metadata = Csv(
        "frame_metadata.csv",
        delimiter=",",
        description="One row per frame, for all channels: camera frame counter (FrameCounter), camera "
        "timestamp (Timestamp), Harp time of the light source trigger (Seconds), cuTTLefish channel of the "
        "light source (Channel), and index of the frame among the frames of its channel, from 0 "
        "(ChannelFrameCounter), i.e. its index in the channel's TIFF stack.",
    )
    camera_settings = Json(
        CAMERA_SETTINGS,
        encoding="utf-8-sig",
        description="Everything the camera applied, read from the camera when the session starts: its device "
        "strings (vendor, model, camera id, firmware, driver and DCAM-API versions, bus), every DCAM property "
        "with its value, value text, unit, range, step, default and access, and the software settings "
        "(settings path, lookup table, regions and crop mode).",
    )
    cuttlefish = HarpDevice(
        "Cuttlefish.harp",
        name="Cuttlefish",
        description="Events of the cuTTLefish board that triggers the camera and the light sources.",
    )
    cuttlefish_commands = HarpDevice(
        "HarpCommands/Cuttlefish.harp",
        name="CuttlefishCommands",
        description="Commands sent to the cuTTLefish board, including the PWM settings of each channel.",
    )
    software_events = HsfpSoftwareEvents("SoftwareEvents", name="SoftwareEvents")
    channels = HsfpTiffStacks()

    def __getitem__(self, name: str) -> DataStream[Any]:
        """Look up a stream, including legacy top-level channel keys."""
        if name.startswith("channel_"):
            return self.channels[name]
        return super().__getitem__(name)


def _channels_from_rig(rig: MetadataFile[AindPhysioHsfpRig]) -> tuple[int, ...]:
    if rig.resolved_path.is_file():
        return tuple(rig.read().light_sources())
    return _DEFAULT_CHANNELS


def acquired_channels(root: str | os.PathLike[str]) -> list[int]:
    """Return the cuTTLefish channels with a light source in the epoch's rig.

    Fall back to channels 1 to 5 when the epoch has no rig input.
    """
    return list(_channels_from_rig(HsfpDataset(root).metadata.rig))


def dataset(root: str | os.PathLike[str], channels: Sequence[int] | None = None) -> HsfpDataset:
    """Open the data contract of one HSFP acquisition epoch.

    Args:
        root: Path to the epoch directory (``<session>/fib/hsfp_<datetime>``).
        channels: Acquired channels, i.e. the cuTTLefish channels with a light source. By default, they are read
            from the epoch's rig input (see :func:`acquired_channels`).
    """
    epoch = HsfpDataset(root, name="hsfp")
    if channels is not None:
        epoch.channels.channel_numbers = tuple(channels)
    return epoch


def render_dataset() -> str:
    """Render an example epoch contract without reading files."""
    epoch = HsfpDataset(name="hsfp")
    epoch.channels.channel_numbers = _DEFAULT_CHANNELS
    epoch.channels.load()
    return to_html(epoch.describe(check_presence=False))
