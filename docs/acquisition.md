# Acquisition

## Configure the workflow

On the acquisition PC, install the [shared prerequisites](https://allenneuraldynamics.github.io/Aind.Behavior.Services/articles/requirements.html) and the Hamamatsu DCAM-API camera driver. From the repository root, run:

```powershell
./scripts/deploy.ps1
uv run ./examples/example.py
```

The example script writes the three input files under `local/`:

| Input | Settings |
| --- | --- |
| `Session.json` | Set the subject, experimenters, and session date. |
| `AindPhysioHsfpRig.json` | Set the destination `data_directory`, `camera.settings_path`, and `cuttlefish.port_name`. Match each configured light source serial number to its cuTTLefish channel. |
| `AindPhysioHsfpTaskLogic.json` | Specify the fibers, patch cord assignments, and intended measurements. |

Start Bonsai with these inputs. The workflow resolves the settings paths relative to `src/`.

```powershell
& ./.bonsai/Bonsai.exe ./src/main.bonsai -p RigPath="../local/AindPhysioHsfpRig.json" -p SessionPath="../local/Session.json" -p TaskPath="../local/AindPhysioHsfpTaskLogic.json"
```

## Record an acquisition

Wait for a camera frame and position the regions of interest. Select **Start experiment** to save frames and the configuration for that acquisition. Select **Stop experiment** when the acquisition is complete. The [data contract](dataset.md) describes the output.

If the cuTTLefish heartbeat indicates that the device is unsynchronized with the Harp clock, the launcher asks for confirmation. Continuing records a `HardwareQA` software event. The `skip_hardware_validation` session setting bypasses that check.

## Trigger timing

The cuTTLefish sends one trigger per camera frame on channel 0. Configured light sources on channels 1–7 take turns firing in channel order, and their frames are saved under the corresponding channel number. A light source's sampling rate is the camera frame rate divided by the number of configured light sources. See [TriggerTiming](api/rig.md#aind_physiology_hsfp.rig.TriggerTiming) for timing fields and defaults.
