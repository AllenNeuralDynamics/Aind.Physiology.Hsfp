import pytest
from aind_physiology_hsfp.data_mappers._acquisition import _calibration


def instrument():
    return {"calibrations": [
        {"device_name": "OBIS 405 LX", "measured_at": f"patch cord {fiber} tip",
         "calibration_date": "2026-12-18T20:49:00Z", "input": [1, 5, 10],
         "output": outputs, "input_unit": "milliwatt", "output_unit": "microwatt",
         "fit": {"fit_type": "linear_interpolation"}}
        for fiber, outputs in [(0, [0.242, 1.44, 3.11]), (1, [0.01, 0.04, 0.071])]
    ]}


def test_uses_separate_fiber_curves_and_interpolates():
    zero, zero_power = _calibration(instrument(), "OBIS 405 LX", 0, 7.5)
    one, one_power = _calibration(instrument(), "OBIS 405 LX", 1, 7.5)
    assert zero["measured_at"] == "patch cord 0 tip"
    assert one["measured_at"] == "patch cord 1 tip"
    assert zero_power == pytest.approx(2.275)
    assert one_power != pytest.approx(zero_power)


def test_refuses_extrapolation():
    with pytest.raises(ValueError, match="outside calibration range"):
        _calibration(instrument(), "OBIS 405 LX", 0, 200)


def test_existing_fiber_tip_snapshot_remains_readable():
    old = instrument()
    for calibration in old["calibrations"]:
        calibration["measured_at"] = calibration["measured_at"].replace("patch cord", "fiber")
    calibration, power = _calibration(old, "OBIS 405 LX", 0, 10)
    assert calibration["measured_at"] == "fiber 0 tip"
    assert power == pytest.approx(3.11)
