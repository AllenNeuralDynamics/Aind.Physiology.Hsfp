# Hyperspectral Fiber Photometry (HSFP)

![CI](https://github.com/AllenNeuralDynamics/Aind.Physiology.Hsfp/actions/workflows/aind-physiology-hsfp.yml/badge.svg)
[![License](https://img.shields.io/badge/license-MIT-brightgreen)](LICENSE)
[![ruff](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/astral-sh/ruff/main/assets/badge/v2.json)](https://github.com/astral-sh/ruff)
[![uv](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/astral-sh/uv/main/assets/badge/v0.json)](https://github.com/astral-sh/uv)

For HSFP data acquisition and hardware control.

> [!Note]
> During the early development phase, this repository is intended for internal use only.

## Overview

The output of each fiber is dispersed by a slit and a prism onto a Hamamatsu camera, so that each recorded frame holds the emission spectrum of every fiber. Fibers are excited by a sequence of light sources, one at a time, so that each frame is acquired under a single excitation wavelength.

---

## 📋 General instructions

This repository follows the project structure laid out in the [Aind.Behavior.Services repository](https://github.com/AllenNeuralDynamics/Aind.Behavior.Services).

---

## 🔧 Prerequisites

[Pre-requisites for running the project can be found here](https://allenneuraldynamics.github.io/Aind.Behavior.Services/articles/requirements.html), plus the Hamamatsu DCAM-API (camera driver).

---

## 🚀 Deployment

```powershell
./scripts/deploy.ps1
```

## ⚙️ Generating settings files

The workflow takes three settings files: `AindPhysioHsfpRig.json`, `AindPhysioHsfpTaskLogic.json` and `Session.json`. `uv run ./examples/example.py` writes examples to `./local/`; set `camera.settings_path` and `cuttlefish.port_name` for each PC.

```powershell
"./.bonsai/bonsai.exe" "./src/main.bonsai" -p RigPath="../local/AindPhysioHsfpRig.json" -p SessionPath="../local/Session.json" -p TaskPath="../local/AindPhysioHsfpTaskLogic.json"
```

Paths are relative to `./src/`. Place the ROIs, then click `Start experiment`; nothing is saved before that.

> [!Important]
> `Start experiment` asks for confirmation if the cuTTLefish is not synchronized with the Harp clock (`R_HEARTBEAT`), and saves an override as a `HardwareQA` software event. `Session.skip_hardware_validation` skips the check.

## 💡 Temporal multiplexing

The cuTTLefish triggers the camera on channel 0. Channels 1-7 each hold a `LightSource` or `None`; light sources fire one per frame, in channel order, and each defines the acquisition channel with the same number (`channel_3/`, ...).

Timing is shared by all light sources, in integer microseconds, so the schedule is exact and never drifts:

| `timing` field | Default | |
| -------------- | ------: | - |
| `frame_period_us` | 6667 | Camera period (149.99 Hz) |
| `camera_trigger_duration_us` | 100 | Camera trigger width |
| `light_source_on_duration_us` | 1000 | Light source pulse width |
| `light_source_delay_us` | 0 | Delay from the camera trigger |

> [!Note]
> The cuTTLefish cannot remove a configured PWM output. If a channel used in a previous session is now unused, power-cycle the board.

## 📁 Data

Before each acquisition, 200 camera-only frames are saved to `<data_directory>/<session_name>/fib/hsfp_<datetime>/dark_frames/`. The workflow verifies that every OBIS laser reports emission off before capturing them, then verifies emission on before starting the experiment loggers. The dark-frame folder contains `dark_frame.tiff` and `dark_frame_metadata.csv` (`DarkFrameIndex`, the original camera `FrameCounter` and `Timestamp`, and `Seconds` and `Channel` from the paired cuTTLefish rising-edge event). `Channel` identifies the laser scheduled for that exposure even though its emission is off.

Each acquisition is saved to `<data_directory>/<session_name>/fib/hsfp_<datetime>/`:

| Path | Content |
| ---- | ------- |
| `channel_<N>/*.tiff` | Raw frames of channel N |
| `frame_metadata.csv` | Zero-based `FrameIndex` across the epoch, camera `FrameCounter` and `Timestamp`, Harp `Seconds`, `Channel`, and zero-based `ChannelFrameCounter` within each channel |
| `camera_*` | Applied camera properties, settings and parameters |
| `Cuttlefish.harp/`, `HarpCommands/` | cuTTLefish events and commands |
| `regions.json` | ROIs at the start of the acquisition |
| `Logs/` | Session, rig and task logic |
| `SoftwareEvents/*.jsonl` | Software events |

The layout is formalized as a [contraqctor](https://github.com/AllenNeuralDynamics/contraqctor) dataset:

```python
from aind_physiology_hsfp.data_contract import dataset

frames = dataset("path/to/hsfp_<datetime>")["channel_1"].read().get_frames([0, 1, 2])
dark = dataset("path/to/hsfp_<datetime>")["dark_frames"]["dark_frame"].read().get_frames([0, 1])
```

The Acquisition mapper associates dark TIFF/CSV paths, original counters and timestamps with the epoch's FIB
data stream under `code[0].parameters["hsfp"]["dark_capture"]`; dark capture is not a separate Acquisition stream.
The mapper records configured PWM timing from `Rig.timing` and channel-to-laser serial identity from `Rig.channels`.
When a Rig light-source power is unset, `LaserConfig.power` comes from the latest calibration of that serial-matched
laser in the saved Instrument; live `GetPower` laser-output readbacks remain in `SoftwareEvents/Lasers.jsonl`.
When launched by clabe, `acquisition_start_tz` is the acquisition computer's IANA timezone captured at launch.
Standalone mapping can supply `--site-timezone`; leaving it unset retains UTC event times. For calibration, the
launcher saves operator-selected active patch cords and their target descriptions in
`Logs/calibration_patch_cords.json` within each epoch. The mapper requires this file and does not infer a fiber implant.

### Check a recording

From the repository root, run the read-only checker on one epoch or a session root:

```powershell
python scripts/check_recording.py "path/to/session/fib/hsfp_<datetime>" --reference-epoch "path/to/known-good/hsfp_<datetime>" --require-frame-index
```

The reference must be an independently verified epoch from the same optical setup; the checker uses its image spectra to detect channel-label shifts. Use `--skip-spectral` explicitly when no reference is available; the report then marks spectral assignment unchecked. For recordings made before `FrameIndex` was added, omit `--require-frame-index`. The checker needs NumPy and tifffile, plus imagecodecs when the TIFFs use LZW compression. It checks the saved rig timing, camera counters, Harp times, channel order, TIFF/CSV counts, dark-frame pixel levels and channel means, applied camera readback, start/end events, laser emission readbacks, and (with a reference) every experiment image's spectral assignment. The default dark checks expect 200 frames, pixels no brighter than 500 ADU, and no more than 1 ADU spread among channel means; the CLI exposes these thresholds for other configurations.

## 🔄 Regenerating schemas

```powershell
uv run hsfp regenerate
```

## 🧪 Tests

```powershell
uv run pytest
uv run ruff check .
```

## [> ] CLI tools

```powershell
uv run hsfp -h
```

## 🌉 Mapping to aind-data-schema

```powershell
uv run hsfp-data-mapper --data-path "path/to/session" --instrument-path "path/to/instrument_fib.json"
```

Writes `acquisition_fib.json` into the session directory. The instrument metadata is optional: when given, each laser is named after the instrument component with its serial number, and laser powers missing from the rig come from its calibrations. Wavelengths and laser settings come from the `Lasers` software event. See the [data mapper README](./src/packages/aind_physiology_hsfp_data_mappers/README.md).
