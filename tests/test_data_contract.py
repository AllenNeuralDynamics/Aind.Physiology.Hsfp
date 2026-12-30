import json

import pytest
from aind_physiology_hsfp import __semver__
from aind_physiology_hsfp.data_contract import HsfpDataset, dataset, render_dataset
from aind_physiology_hsfp.rig import AindPhysioHsfpRig
from contraqctor.contract import UnsupportedVersionError


@pytest.mark.parametrize("recorded_version", [__semver__, "0.1.0"])
def test_dataset_reads_epoch(session_root, recorded_version):
    epoch = next((session_root / "fib").glob("hsfp_*"))
    for name in ("rig_input.json", "task_input.json"):
        snapshot = epoch / "Logs" / name
        payload = json.loads(snapshot.read_text(encoding="utf-8"))
        payload["version"] = recorded_version
        snapshot.write_text(json.dumps(payload), encoding="utf-8")

    contract = dataset(epoch)
    assert isinstance(contract.metadata.rig.data, AindPhysioHsfpRig)
    assert contract.metadata.rig.data.version == recorded_version
    assert contract.metadata.task.data.version == recorded_version
    assert contract.metadata.task.data.task_parameters.measurements[0].fiber_number == 0
    assert [stream.name for stream in contract.channels] == [f"channel_{n}" for n in range(1, 6)]
    metadata = contract.frame_metadata.data
    assert metadata.columns.tolist() == [
        "FrameCounter",
        "FrameIndex",
        "Timestamp",
        "Seconds",
        "Channel",
        "ChannelFrameCounter",
    ]
    assert metadata["FrameCounter"].tolist() == list(range(500, 550))
    assert metadata["FrameIndex"].tolist() == list(range(50))
    assert sorted(metadata["Channel"].unique()) == [1, 2, 3, 4, 5]
    start = contract.software_events.start_session_time.data
    assert start["name"].iloc[0] == "StartSessionTime"


def test_frame_metadata_without_frame_index(tmp_path):
    (tmp_path / "frame_metadata.csv").write_text(
        "FrameCounter,Timestamp,Seconds,Channel,ChannelFrameCounter\n512,1.0,2.0,1,0\n"
    )
    metadata = dataset(tmp_path).frame_metadata.data
    assert metadata["FrameCounter"].tolist() == [512]
    assert "FrameIndex" not in metadata


def test_software_events_are_jsonl(tmp_path):
    contract = dataset(tmp_path)
    for stream in contract.software_events:
        assert str(stream.resolved_path).endswith(".jsonl")


def test_dataset_selects_contract_by_task_version(session_root):
    epoch = next((session_root / "fib").glob("hsfp_*"))
    task_file = epoch / "Logs/task_input.json"
    task_input = json.loads(task_file.read_text(encoding="utf-8"))
    task_input["version"] = "99.0.0"
    task_file.write_text(json.dumps(task_input), encoding="utf-8")

    with pytest.raises(UnsupportedVersionError, match="99.0.0"):
        dataset(epoch)
    assert isinstance(dataset(epoch, version=__semver__), HsfpDataset)


def test_tiff_stack_reads_frames_across_chunks(session_root):
    import numpy as np
    import tifffile

    epoch = next((session_root / "fib").glob("hsfp_*"))
    (epoch / "channel_1").mkdir()
    for chunk in range(2):
        with tifffile.TiffWriter(epoch / "channel_1" / f"frame_{chunk:04d}.tiff", bigtiff=True) as writer:
            for i in range(3):  # one page per frame, as written by the Bonsai TiffWriter
                writer.write(np.full((4, 6), 10 * chunk + i, np.uint16), contiguous=False)
    reader = dataset(epoch).channels["channel_1"].read()
    assert reader.number_of_frames == 6
    assert [int(frame[0, 0]) for frame in reader.get_frames([0, 2, 3, 5])] == [0, 2, 10, 12]


def test_channels_come_from_the_epoch_rig(tmp_path, make_epoch, session_start):
    from aind_physiology_hsfp.rig import CuttlefishChannels, LightSource

    from examples import example

    rig = example.mock_rig()
    rig.channels = CuttlefishChannels(
        channel_1=None,
        channel_2=LightSource(serial_number="FS230321025"),
        channel_3=None,
        channel_4=None,
        channel_5=LightSource(serial_number="466789"),
    )
    epoch = make_epoch(tmp_path, session_start, rig=rig)
    epoch_channels = dataset(epoch).channels.load_all()
    assert [stream.name for stream in epoch_channels] == ["channel_2", "channel_5"]
    assert {error.data_stream.name for error in epoch_channels.collect_errors()} == {"channel_2", "channel_5"}


def test_channel_discovery_requires_rig_input(tmp_path):
    channels = dataset(tmp_path).channels.load()
    [error] = channels.collect_errors()
    assert isinstance(error.exception, FileNotFoundError)
    assert "rig_input.json" in str(error.exception)


def test_camera_settings(session_root):
    epoch = next((session_root / "fib").glob("hsfp_*"))
    assert dataset(epoch).camera_settings.data["source"] == "dcam_applied_readback"


def test_optional_software_events_are_absent(session_root):
    epoch = next((session_root / "fib").glob("hsfp_*"))
    contract = dataset(epoch)
    for stream in (contract.software_events.hardware_qa, contract.software_events.annotations):
        assert stream.load().is_absent
        assert not stream.has_error


def test_render_dataset_includes_channel_collection_and_metadata():
    rendered = render_dataset()
    assert "ds.channels" in rendered
    assert "rig_input.json" in rendered
    assert "StartSessionTime.jsonl" in rendered
