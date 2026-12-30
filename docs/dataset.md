# Data contract

An acquisition epoch is stored in `<data_directory>/<session_name>/fib/hsfp_<datetime>/`. Open the epoch directory with the Python data contract to read its TIFF stacks and metadata.

```powershell
uv sync
```

```python
from aind_physiology_hsfp.data_contract import dataset

epoch = dataset("path/to/hsfp_<datetime>")
frames = epoch.channels["channel_1"].data.get_frames([0, 1, 2])
rig = epoch.metadata.rig.data
start = epoch.software_events.start_session_time.data
```

`dataset()` selects the contract from the version in that epoch's `Logs/task_input.json`. The registered HSFP contract covers the 0.1.x format. Pass `version=` to select a registered contract explicitly.

Expand a stream in the tree to see its Python access expression and relative path. The channel collection reads the epoch's `Logs/rig_input.json` to find the required TIFF stacks. The stacks are grouped under `epoch.channels` in Python and live in `channel_<N>/` directories directly under the epoch directory. `ChannelFrameCounter` in `frame_metadata.csv` gives the zero-based position of a frame in its channel's TIFF stack.

<iframe class="dataset-tree" title="HSFP dataset streams" src="assets/dataset.html" loading="lazy"></iframe>

[Open the data contract in a separate page](assets/dataset.html).

## Map acquisition metadata

Run the data mapper on the session directory that contains `fib/`. It writes `acquisition_fib.json` in that session directory.

```powershell
uv run hsfp-data-mapper --data-path "path/to/session" --instrument-path "path/to/instrument_fib.json"
```

The instrument file is optional. When supplied, it matches laser serial numbers to instrument components and provides calibration data for laser powers absent from the rig configuration.
