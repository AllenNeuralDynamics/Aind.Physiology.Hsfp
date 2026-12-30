---
hide:
  - navigation
  - toc
---

# Data contract

Expand a stream to see its description, Python access expression, and path relative to the epoch.

--8<-- "docs/assets/dataset.html"

## Open an epoch

Pass the epoch directory at `<data_directory>/<session_name>/fib/hsfp_<datetime>/` to `dataset()`.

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

The channel collection reads the epoch's `Logs/rig_input.json` to find the required TIFF stacks. The stacks are grouped under `epoch.channels` in Python and live in `channel_<N>/` directories directly under the epoch directory. `ChannelFrameCounter` in `frame_metadata.csv` gives the zero-based position of a frame in its channel's TIFF stack.
