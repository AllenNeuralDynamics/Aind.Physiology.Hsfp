"""Data contract of one HSFP acquisition epoch (``<session>/fib/hsfp_<datetime>``).

``dataset(root, version=None)`` opens the contract selected by the epoch's task version.
"""

import dataclasses
import functools
import os
from pathlib import Path
from typing import Annotated

import numpy as np
from aind_behavior_services.session import Session
from contraqctor.contract import (
    Collection,
    ContractVersions,
    Dataset,
    DynamicCollection,
    Metadata,
    Reader,
    VersionRange,
    optional,
)
from contraqctor.contract.csv import Csv
from contraqctor.contract.harp import HarpDevice
from contraqctor.contract.json import Json, SoftwareEvents
from contraqctor.contract.render import to_html
from contraqctor.contract.versions import release_version
from pydantic import AfterValidator

from aind_physiology_hsfp import __semver__
from aind_physiology_hsfp.rig import AindPhysioHsfpRig
from aind_physiology_hsfp.task_logic import AindPhysioHsfpTaskLogic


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

    def _read(self) -> list[TiffStack]:
        epoch = self.parent
        if not isinstance(epoch, HsfpDataset):
            raise TypeError("Rig-based channel selection requires a parent HSFP dataset.")
        return [
            TiffStack(
                f"channel_{channel}",
                name=f"channel_{channel}",
                description=f"Raw frames acquired while cuTTLefish channel {channel} is on.",
            )
            for channel in epoch.metadata.rig.read().light_sources()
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


def _validate_v01_version(version: str) -> str:
    if not _V01_CONTRACT.contains(release_version(version)):
        raise ValueError(f"Version {version!r} is outside the HSFP 0.1 contract range.")
    return version


_V01Version = Annotated[str, AfterValidator(_validate_v01_version)]


class HsfpV01Rig(AindPhysioHsfpRig):
    """Rig snapshots from the HSFP 0.1 data format."""

    version: _V01Version = __semver__


class HsfpV01TaskLogic(AindPhysioHsfpTaskLogic):
    """Task logic snapshots from the HSFP 0.1 data format."""

    version: _V01Version = __semver__


class HsfpDataset(Dataset):
    """One HSFP acquisition epoch and its metadata, TIFF stacks and acquisition logs."""

    version = __semver__

    metadata = Metadata(
        "Logs",
        session=Session,
        rig=HsfpV01Rig,
        task=HsfpV01TaskLogic,
        session_path="session_input.json",
        rig_path="rig_input.json",
        task_path="task_input.json",
        description="Session, rig, and task configuration saved with the epoch.",
    )

    frame_metadata = Csv(
        "frame_metadata.csv",
        delimiter=",",
        description="One row per frame, for all channels: camera frame counter (FrameCounter), camera "
        "timestamp (Timestamp), Harp time of the light source trigger (Seconds), cuTTLefish channel of the "
        "light source (Channel), zero-based index in the channel's TIFF stack (ChannelFrameCounter), "
        "and zero-based index across all frames in this epoch (FrameIndex, present in newer recordings).",
    )
    camera_settings = Json(
        "camera_settings.json",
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


_V01_CONTRACT = VersionRange(">=0.1,<0.2", HsfpDataset)
versions = ContractVersions(_V01_CONTRACT, prerelease="warn")
dataset = versions.open


def acquired_channels(root: str | os.PathLike[str]) -> list[int]:
    """Return the cuTTLefish channels with a light source in the epoch's rig."""
    return list(dataset(root).metadata.rig.read().light_sources())


def render_dataset() -> str:
    """Render the epoch contract without reading files."""
    return to_html(versions.describe(versions.latest.version))
