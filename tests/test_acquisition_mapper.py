from datetime import timedelta
from pathlib import Path

import pytest
from aind_data_schema.components.configs import LaserConfig, PatchCordConfig
from aind_physiology_hsfp_data_mappers import AindAcquisitionDataMapper

REPOSITORY = Path(__file__).parents[1]


def _map(session_root, instrument_path=None):
    return AindAcquisitionDataMapper(
        data_path=session_root, repository_path=REPOSITORY, instrument_path=instrument_path
    ).map()


def test_maps_one_stream_per_epoch(session_root, instrument_path, make_epoch, session_start):
    make_epoch(session_root, session_start + timedelta(minutes=5))
    acquisition = _map(session_root, instrument_path)
    assert acquisition.subject_id == "test"
    assert acquisition.instrument_id == "HSFP-1"
    assert len(acquisition.data_streams) == 2
    assert acquisition.acquisition_start_time == session_start
    assert acquisition.acquisition_end_time == session_start + timedelta(minutes=6)


def test_epoch_code_uses_saved_launch_revision(session_root, instrument_path, make_epoch, session_start):
    import json
    import shutil

    make_epoch(session_root, session_start + timedelta(minutes=5))
    for index, epoch in enumerate(sorted((session_root / "fib").glob("hsfp_*"))):
        source = session_root / f"fib/launcher_sources/run{index}"
        source.mkdir(parents=True)
        shutil.copyfile(REPOSITORY / ".bonsai/Bonsai.config", source / "Bonsai.config")
        (epoch / "Logs/launcher_source.json").write_text(json.dumps({
            "source_directory": source.relative_to(session_root).as_posix(),
            "acquisition_code": {"commit_hash": chr(ord("a") + index) * 40, "python_version": "3.12.4"},
        }))
    streams = _map(session_root, instrument_path).data_streams
    assert [stream.code[0].commit_hash for stream in streams] == ["a" * 40, "b" * 40]
    assert [stream.code[1].language_version for stream in streams] == ["3.12.4", "3.12.4"]


def test_stream_configuration(session_root, instrument_path):
    stream = _map(session_root, instrument_path).data_streams[0]
    lasers = [c for c in stream.configurations if isinstance(c, LaserConfig)]
    cords = [c for c in stream.configurations if isinstance(c, PatchCordConfig)]
    assert [laser.wavelength for laser in lasers] == [405, 445, 488, 514, 561]
    # Laser powers are not set in the example rig, so they come from the instrument calibrations.
    assert lasers[0].power == 10.0
    assert [cord.device_name for cord in cords] == ["Mono Fiber-optic Patch Cord 0", "Mono Fiber-optic Patch Cord 1"]
    assert [ch.channel_name for ch in cords[0].channels] == [f"Fiber_0_{w}" for w in (405, 445, 488, 514, 561)]
    detector = cords[0].channels[0].detector
    assert detector.exposure_time == pytest.approx(4.0)
    assert detector.crop_width == 1972
    parameters = stream.code[0].parameters["hsfp"]
    assert parameters["imaging"]["sampling_strategy"]["frame_rate"] == pytest.approx(150)
    assert parameters["intended_measurements_by_fiber"]["Fiber_0"]["green"] == "dopamine"
    assert parameters["configured_trigger_timing"]["camera_channel"] == 0
    assert parameters["configured_trigger_timing"]["timing"]["frame_period_us"] == 6667
    assert set(parameters["configured_trigger_timing"]["light_source_pwm_by_channel"]) == {
        "1", "2", "3", "4", "5"
    }


def test_local_timezone_and_fixed_mouse_platform(session_root, instrument_path):
    acquisition = AindAcquisitionDataMapper(
        data_path=session_root,
        repository_path=REPOSITORY,
        instrument_path=instrument_path,
        acquisition_type="HSFP",
        site_timezone="America/Los_Angeles",
    ).map()
    assert str(acquisition.acquisition_start_tz) == "America/Los_Angeles"
    assert acquisition.acquisition_start_time.utcoffset() == timedelta(hours=-7)
    assert acquisition.subject_details.mouse_platform_name == "mouse_tube_foraging"


def test_dark_capture_is_associated_with_epoch_stream(session_root, instrument_path):
    import numpy as np
    import tifffile

    epoch = next((session_root / "fib").glob("hsfp_*"))
    dark = epoch / "dark_frames"
    dark.mkdir()
    tifffile.imwrite(dark / "dark_frame.tiff", np.zeros((200, 4, 6), dtype=np.uint16), photometric="minisblack")
    rows = ["DarkFrameIndex,FrameCounter,Timestamp,Seconds,Channel"]
    rows.extend(f"{i},{1000+i},{i/150:.9f},{i/150:.9f},{i%5+1}" for i in range(200))
    (dark / "dark_frame_metadata.csv").write_text("\n".join(rows) + "\n")
    mapped = _map(session_root, instrument_path)
    assert len(mapped.data_streams) == 1
    captured = mapped.data_streams[0].code[0].parameters["hsfp"]["dark_capture"]
    assert captured["status"] == "current"
    assert captured["frame_count"] == 200
    assert captured["scheduled_channel_counts"] == {str(i): 40 for i in range(1, 6)}
    assert captured["image_path"].endswith("dark_frames/dark_frame.tiff")


def test_calibration_uses_only_confirmed_cords_and_targets(session_root, instrument_path):
    import json

    from aind_physiology_hsfp.task_logic import AindPhysioHsfpTaskLogic

    epoch = next((session_root / "fib").glob("hsfp_*"))
    session_path = epoch / "Logs/session_input.json"
    session = json.loads(session_path.read_text())
    session["subject"] = "calibration"
    session_path.write_text(json.dumps(session))
    (epoch / "Logs/task_input.json").write_text(AindPhysioHsfpTaskLogic().model_dump_json())
    with pytest.raises(ValueError, match="operator-confirmed patch cord targets"):
        _map(session_root, instrument_path)
    (epoch / "Logs/calibration_patch_cords.json").write_text(
        json.dumps({"cords": [{"patch_cord": 1, "target": "fluorescence reference slide"}]})
    )
    stream = _map(session_root, instrument_path).data_streams[0]
    cords = [config for config in stream.configurations if isinstance(config, PatchCordConfig)]
    assert [cord.device_name for cord in cords] == ["Mono Fiber-optic Patch Cord 1"]
    assert cords[0].channels[0].channel_name == "Calibration_Cord_1_405"
    assert stream.code[0].parameters["hsfp"]["calibration_patch_cords"] == [
        {"patch_cord": 1, "target": "fluorescence reference slide"}
    ]
    assert stream.code[0].parameters["hsfp"]["intended_measurements_by_fiber"] == {}


def test_without_instrument_power_is_unset(session_root):
    stream = _map(session_root).data_streams[0]
    lasers = [c for c in stream.configurations if isinstance(c, LaserConfig)]
    assert all(laser.power is None for laser in lasers)
    # Without the instrument, a laser is named after the model and serial number it reports.
    assert lasers[0].device_name == "OBIS 405nm LX 100mW S/N FS230411028"


def test_laser_settings_are_recorded(session_root, instrument_path):
    channels = _map(session_root, instrument_path).data_streams[0].code[0].parameters["hsfp"]["imaging"]["channels"]
    assert channels[0]["light_source"] == "OBIS 405 LX"
    assert channels[0]["serial_number"] == "FS230411028"
    assert channels[0]["power_setpoint_w"] == pytest.approx(0.01)
    assert channels[0]["emission"] is True
    assert channels[0]["operating_mode"] == "Digital"


def test_a_laser_missing_from_the_instrument_raises(session_root, instrument_path, tmp_path):
    import json

    instrument = json.loads(instrument_path.read_text(encoding="utf-8-sig"))
    for component in instrument["components"]:
        if component.get("serial_number") == "FS230411028":
            component["serial_number"] = None
    path = tmp_path / "instrument.json"
    path.write_text(json.dumps(instrument), encoding="utf-8")
    with pytest.raises(ValueError, match="No component with serial number FS230411028"):
        _map(session_root, path)


def test_the_lasers_must_match_the_rig(session_root):
    events = next(session_root.glob("fib/hsfp_*")) / "SoftwareEvents" / "Lasers.jsonl"
    events.write_text(events.read_text(encoding="utf-8").replace("FS230411028", "OTHER"), encoding="utf-8")
    with pytest.raises(ValueError, match="reports S/N OTHER"):
        _map(session_root)


def test_no_epoch_raises(tmp_path):
    with pytest.raises(ValueError, match="No HSFP epoch"):
        _map(tmp_path)


def _rig_with_gaps():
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
    return rig


def test_unused_channels_are_skipped(tmp_path, instrument_path, make_epoch, session_start):
    make_epoch(tmp_path, session_start, rig=_rig_with_gaps())
    stream = _map(tmp_path, instrument_path).data_streams[0]
    lasers = [c for c in stream.configurations if isinstance(c, LaserConfig)]
    # Each laser is named after the instrument component with its serial number; its wavelength is the one it reports.
    assert [(laser.device_name, laser.wavelength) for laser in lasers] == [("OBIS 445 LX", 445), ("OBIS 561 LS", 561)]
    ports = {c.target_device: c.source_port for c in stream.connections if c.source_port}
    assert ports["OBIS 445 LX"] == "IO2" and ports["OBIS 561 LS"] == "IO5"
    channels = stream.code[0].parameters["hsfp"]["imaging"]["channels"]
    assert [c["channel"] for c in channels] == [2, 5]
