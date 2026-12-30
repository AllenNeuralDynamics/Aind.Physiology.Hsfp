"""Verify one newly acquired ordinary epoch against register 37 and its TIFF stacks."""

import csv
import json
import struct
import sys
from bisect import bisect_left, bisect_right
from collections import Counter
from pathlib import Path

import tifffile


def verify(epoch: Path):
    timing = json.loads((epoch / "Logs/rig_input.json").read_text(encoding="utf-8-sig"))["timing"]
    length = timing.get("frames_per_light_source", 1)
    events = []
    with (epoch / "Cuttlefish.harp/Cuttlefish_37.bin").open("rb") as stream:
        while header := stream.read(2):
            kind, size = header
            body = stream.read(size)
            assert len(body) == size and body[0] == 37
            if kind != 3:
                continue
            seconds, tick, mask = struct.unpack_from("<IHB", body, 3)
            events.append((seconds * 1_000_000 + tick * 32, mask))
    triggers = [t for t, mask in events if mask & 1]
    spacing = max(50_000, 2 * timing["frame_period_us"])
    assert len(triggers) >= 3 and spacing * 0.5 <= triggers[1] - triggers[0] <= spacing * 1.8
    # Locate the periodic train independently using its observed first laser.
    # Earlier multi-frame captures used two startup edges, newer ones use three.
    first_laser = next(t for t, mask in events if mask & ~1) - timing["light_source_delay_us"]
    first = bisect_left(triggers, first_laser - 64)
    assert first in ((2,) if length == 1 else (2, 3)) and abs(triggers[first] - first_laser) <= 64
    if first == 2:
        assert triggers[2] - triggers[1] >= spacing * 1.5
    if first == 3:
        a, b = triggers[1] - triggers[0], triggers[2] - triggers[1]
        assert spacing <= b <= 3.6 * spacing and b > a
        assert triggers[3] - triggers[2] >= 3 * spacing
    triggers = triggers[first:]
    boundaries = {}
    for t, mask in events:
        laser = mask & ~1
        if not laser:
            continue
        assert laser.bit_count() == 1, (t, mask)
        target = t - timing["light_source_delay_us"]
        lo, hi = bisect_left(triggers, target - 64), bisect_right(triggers, target + 64)
        assert hi == lo + 1 and lo not in boundaries, ("ambiguous laser", t, mask)
        boundaries[lo] = laser.bit_length() - 1
    starts = sorted(boundaries)
    assert starts == list(range(0, len(triggers), length)), "laser boundaries or IO0 train incomplete"
    counts = Counter()
    previous = -1
    with (epoch / "frame_metadata.csv").open(encoding="utf-8-sig") as stream:
        for index, row in enumerate(csv.DictReader(stream)):
            k, ch, slot = (int(row[key]) for key in ("TriggerIndex", "Channel", "Slot"))
            assert previous < k < len(triggers) and int(row["FrameIndex"]) == index
            assert round(float(row["Seconds"]) * 1_000_000) == triggers[k]
            start = starts[bisect_right(starts, k) - 1]
            assert (ch, slot) == (boundaries[start], k - start)
            assert int(row["ChannelFrameCounter"]) == counts[ch]
            counts[ch] += 1
            if k != previous + 1:
                print("Unmatched IO0 indices", previous + 1, "through", k - 1)
            previous = k
    assert counts, "empty frame_metadata.csv"
    if previous < len(triggers) - 1:
        print("Trailing unmatched IO0 indices", previous + 1, "through", len(triggers) - 1)
    pages = Counter()
    for stack in sorted(epoch.glob("channel_*/*.tiff")):
        channel = int(stack.parent.name.removeprefix("channel_"))
        with tifffile.TiffFile(stack) as tif:
            for page in tif.pages:
                page.asarray()
                pages[channel] += 1
    assert pages == counts, (pages, counts)
    print(len(triggers), "periodic IO0 edges;", sum(counts.values()), "CSV rows and decoded TIFF pages;", dict(counts))


if __name__ == "__main__":
    verify(Path(sys.argv[1]))
