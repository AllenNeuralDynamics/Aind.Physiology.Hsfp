# Fast capture on the Windows rig

The reference for these checks is the PR 18–21 rig-test integration at `f1e975088df25747f70d52444a6bdbf2d0b2788e`. The Option A comparison used `addf3840432eb29a9f4ec700dd5d417ee04f3a76`.

## What an acquisition records

Each start (preview, dark, experiment) calibrates with isolated IO0 edges while the laser trigger pins stay low. Let S be the greater of 50 ms and two configured frame periods. One-frame mode sends two markers separated by S, then waits 2S before periodic PWM. Multi-frame mode sends three markers with successive gaps of S and 2S, then waits at least 4S and requires two camera arrivals before enabling PWM. The first edge may prime synchronous readout without returning an exposure. The distinct measured gaps identify whether the camera returned two or three marker exposures. Both cases fit the offset using the final two laser-off IO0s. The measured DCAM and Harp intervals must agree within 0.30 frame periods and 1 ms. Ambiguous intervals abort startup. Marker images have no TIFF page. Periodic IO0 index zero still routes to slot zero if a frame matches it.

The matcher buffers the two streams independently and tests increasing assignments against measured IO0 times. Normal camera jitter can span 0.55 periods on either side. Recording 2 also contains isolated late camera stamps followed by compressed intervals. The extended late window is 1.5 periods when the next camera interval is under 0.75 periods. Up to eight frames of lookahead distinguish competing assignments. Unique tight matches track slow clock drift; a long gap at a 200 ppm relative drift budget invalidates the clock estimate. An unresolved match, nonmonotone source time, missing boundary, or backlog above 512 items fails acquisition with a diagnostic. These operating limits need confirmation on the rig.

Laser times are corrected for the configured delay and compared with IO0 using a two-tick (64 µs) window. The channel comes from the observed rising pin. Slot zero starts its block. Every subsequent IO0 advances the slot even when it has no camera exposure. A complete block must contain the configured number of triggers. A stop can end a partial block. At stop the matcher checks the PWM-off acknowledgement and drains inside the base logger's 500 ms grace period.

## Prepare the checkout and settings

1. Open PowerShell in a fresh checkout of this branch. For a local Git bundle, copy the bundle to the rig, open an existing clone, and run the following commands. Substitute the full path to the bundle. The new worktree keeps the rig's current checkout and local settings intact.

   ```powershell
   git fetch origin codex/rig-test-pr18-20-21
   git fetch C:\transfer\hsfp-fast-capture-io0.bundle refs/heads/feat/hsfp-fast-capture-io0
   git worktree add -b rig/fast-capture-check ..\hsfp-fast-capture-check FETCH_HEAD
   cd ..\hsfp-fast-capture-check
   .\scripts\deploy.ps1
   ```

2. Copy the rig's working session, task, camera XMLs and rig JSON to `local\` in this checkout. Use a fresh bench session and output directory. Retain the rig's actual COM port, laser serial numbers, camera device and ROI. Make three rig JSON copies named `single.json`, `seven.json` and `overlong.json`. Apply these settings inside their `timing` objects.

   | File | Camera XML and ROI | frame_period_us | camera_trigger_duration_us | frames_per_light_source | light_source_delay_us | light_source_on_duration_us |
   | --- | --- | ---: | ---: | ---: | ---: | ---: |
   | single.json | Existing external-trigger global-reset settings and matching ROI | 6667 | 100 | omit field | 0 | 1000 |
   | seven.json | Bench external synchronous-readout `HSFP-camlink-option-a-camera-config_V3.xml` and its 512 × 24 output ROI | 576 | 50 | 7 | 15 | 4032 |
   | overlong.json | Same as seven.json | 576 | 50 | 7 | 15 | 4033 |

3. Run the software replay from the checkout. The final argument is optional and must point at the archived recording 2 epoch containing `frame_metadata.csv` and `Cuttlefish.harp/Cuttlefish_37.bin`. Run from a rig environment with .NET SDK, .NET Framework 4.7.2 and the Bonsai OpenCV native runtime available. The replay prints a new temporary output directory.

   ```powershell
   $native = Resolve-Path ".\.bonsai\Packages\OpenCV.Net.3.4.2\runtimes\win-x64\native\vc14\bin"
   $env:PATH = "$native;$env:PATH"
   dotnet run --project .\tests\replay\AlignmentReplay.csproj -- "X:\rig-diagnostics\4c_camlink-bonsai\20261223\test_2026-12-23T120000Z\fib\hsfp_2026-12-23T123749"
   uv run pytest -q
   ```

   Both synthetic runs have 105 periodic IO0s and 104 saved rows/pages. They delay Harp delivery by three camera periods and omit exposure 8 with consecutive camera counters. Additional cases exercise a missing first exposure, the stop drain, incompatible clock markers, conflicting laser edges, and an ambiguous midpoint. The archived run must produce 12,140 rows/pages for 12,141 IO0s. The only hole is zero-based trigger 5606, channel 1 slot 6, at 1692153.722560 s. The archive predates the marker protocol. Replay supplies synthetic markers anchored to its finite train endpoints, and uses the original camera counters, camera timestamps and register 37 events throughout the train. Replay images encode counters for page-by-page verification.

## Run each hardware case

From the checkout root, launch each case separately. The launcher copies the local session settings into a per-run `Session.json` and stamps `date` and `session_name` with the same current UTC time. Each launch gets its own session folder under the rig output directory. Epochs remain under that session's `fib` directory. The launcher prints the full path to `bonsai-console.log` before opening Bonsai. It streams standard output and standard error to both PowerShell and this file at the session root, including preview calibration and Harp console warnings. All Start/Stop attempts in the same Bonsai instance share the log, even if no epoch starts. Close Bonsai to finish the launch.

```powershell
.\scripts\start-bench-run.ps1 -Case overlong
```

1. **Overlong.** Run the workflow. Expect the **HSFP rig timing** dialog to block startup with “Requested laser width 4033 µs exceeds maximum 4032 µs.” Confirm no camera triggering, preview train or recording epoch starts.
2. **One frame.** Run `.\scripts\start-bench-run.ps1 -Case single`. Verify the preview updates for every enabled channel. Use manual Start, wait for dark capture and laser restoration, record for 10 seconds, then use manual Stop. Verify one session epoch, 200 readable dark pages/rows, the original global-reset readback in `camera_settings.json`, slot zero on every ordinary row and one IO0 per laser rising edge.
3. **Seven frames.** Run `.\scripts\start-bench-run.ps1 -Case seven`. Record locally for 60 seconds, then Stop. Check the camera readback and ROI, three isolated calibration edges at ordinary startup, the clock calibration line, and first and last pages. For five lasers expect 576 µs camera cadence, 4,032 µs between successive blocks and 20,160 µs between rising edges on the same laser. Verify the 4,032 µs PWM width in the configuration readback. Register 37 measures rising edges only. Use the bench scope if verifying physical pulse width. Inspect slot 0 and interior slots on the optical target, particularly the first cycle. Retain all seven raw slots.
4. **Check the files.** Run the following for each fresh ordinary epoch. The verifier reads every register 37 IO0 and laser edge, checks every row's timestamp/channel/slot/page index and decodes every TIFF page. A reported hole is a real acquisition discrepancy to investigate. Save the console, raw Harp stream, camera readback and output of this check with the rig evidence.

   ```powershell
   uv run --with imagecodecs python tests/verify_fast_epoch.py "C:\output_data\<session>\fib\hsfp_<datetime>"
   ```

5. **Session transitions.** Repeat a clean launch/start/stop and an immediate cancellation during preparation. Verify preview, the dark-to-experiment transition, manual Stop, correct epoch boundaries, closed TIFFs and quiet IO0 after PWM-off. Check sustained write throughput and the final CSV/TIFF counts on the actual acquisition disk.

## Separate startup and downstream checks

The base starts the camera before preview, restarts the trigger sequence around dark capture, arms the experiment loggers, and delays PWM startup. Its ordinary writer subscribes before the first illuminated cycle. It has no equivalent of Option A's verified one-complete-laser-cycle discard. The IO0 markers establish timing; they do not exercise all optical channels. This branch saves the first verified periodic slot, including transition frames. Compare first-cycle spectra and counts with later cycles on repeated starts before treating the old optical startup issue as resolved.

`FrameIndex` counts saved rows in an epoch. `ChannelFrameCounter` addresses consecutive TIFF pages across that channel's chunks. Neither counts missing exposures. Group by observed `Channel`, `TriggerIndex` and `Slot`; use `TriggerIndex - Slot` for the block start. Deriving channel from a camera counter modulo the channel count, or reshaping compacted rows into groups of seven, shifts downstream data across holes. Consumers of `Seconds` must use its IO0 semantics for this format. Legacy outputs may use laser or synthetic timestamps. The live image and spectrum skip slot 0 in multi-frame blocks and display slot 0 in one-frame mode. Slot 0 is the transition candidate; optical reduction can select its own usable slots after raw capture. The acquisition mapper's nominal schedule repeats each laser index for its configured block length.

For multi-frame blocks, the PWM register offsets include one frame period of idle time after enable so the board can queue the initial edges. With the seven-frame bench settings, IO0 first rises at offset 576 µs and laser 1 at 591 µs. The remaining laser offsets are 4,623, 8,655, 12,687 and 16,719 µs. Pulse widths and periods are measured from their own outputs. Subtract the IO0 offset when interpreting the laser phase. One-frame schedules retain zero initial IO0 offset.
