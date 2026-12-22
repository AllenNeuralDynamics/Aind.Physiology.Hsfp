# HSFP Option A standalone acquisition

Use a separate Windows checkout of this branch. Install its Bonsai 2.9 environment with `.bonsai/setup.cmd`, then build with `dotnet build src/Extensions.csproj --configuration Release` and the .NET Framework 4.7.2 targeting pack. Use the HSFP-1 Camera Link driver and open `src/option-a.bonsai` from the separate checkout.

## Prepare the Teensy firmware

After committing the reviewed sketch, prepare a clean build folder from the same checkout:

```powershell
.\firmware\prepare-option-a.ps1 -OutputRoot "$env:TEMP\hsfp-option-a-firmware"
```

This copies the committed sketch and generates a header containing its Git SHA. Open the prepared `HSFP_OptionA_Bonsai.ino` in the Teensy build environment, choose Teensy 4.1 and USB Serial, and flash the test board. Copy the SHA printed by the script into the workflow's **FirmwareSha** property.

Use the operational Teensy separately where possible. If you use the same board, record the exact operational firmware before flashing and restore it before reopening the operational launcher.

## Run in Bonsai

1. Set **SettingsPath** to the reviewed synchronous-readout XML. Bonsai saves one archived copy in the new segment and opens that copy. The first received exposure produces the independent DCAM snapshot. A missing or nonzero trigger-delay readback fails the run.
2. Set **Subject**, **TeensyPort**, **CuttlefishPort** and **FirmwareSha**. Leave **AcquisitionRoot** and **SegmentId** empty. Launch Bonsai with `HSFP_MANUAL_OUTPUT_DIRECTORY` set to the fast local output disk. Use **SessionMetadataPath** for the reviewed operator JSON with targets, cord mapping, powers and run identity.
3. Use **FramesPerLightSource = 7**, **ChannelCount = 5** and **ChunkSize = 1000**. **TriggerCount** is 35 × the number of cycles plus one closing edge. Set **DarkOnly** for the paired camera-only run.
4. Start the Bonsai workflow. Start becomes available only after the Teensy reports `OPTION_A_READY_V2` with the expected build SHA and P/n/r/w. Press **Start** once. Bonsai waits one second for camera and logger setup, sends the bounded `c,<TriggerCount>,<0 or 1>` command and sends a heartbeat every 250 ms. The `OPTION_A_START` report must match the requested trigger count, dark flag, SHA and timing. The firmware drives all outputs low on DTR loss or after 1.5 seconds without a heartbeat. Bonsai sends `s` and stops the heartbeat if no frame arrives within about one second of the verified start report, or of the start command if the report is missing. Once frames arrive, the same stop applies after a 500 ms delivery stall. Startup, heartbeat and stop commands share one serialized writer. Bare `c` is rejected. The finite diagnostic `g` and `x` paths use their own adjustable settings and still stop on DTR loss.
5. Use the control window to monitor received frames, written pages by channel and camera counter gaps. There is one preview sampled at 10 Hz. The workflow closes normally after a matching `DONE triggers=…` and all five writers reach the expected counts with consecutive camera counters. **Abort** sends `s` and closes the run for diagnostics. If counts are short after DONE, the status remains visible for review and the automatic finish stays pending.

For each received exposure, channel = `((FrameCounter - first FrameCounter) / 7) % 5` using integer division. This is a provisional label until the original Harp edges and spectral evidence verify trigger-zero phase. Each stack and CSV keep the original counters, timestamps, and all seven slots. The offline keep-five policy drops offsets 0 and 6 from the same verified phase.

Look in the segment for `option_a_requested.json`, the archived XML, the applied `camera_applied.json`, the original Teensy and Cuttlefish logs, and any supplied session JSON. `option_a_acquisition.json` is created after the firmware start report and observed delay agree. `option_a_run_status.json` records completion, workflow errors or disposal with the observed controller, camera and writer totals. If the recording directory fails, Bonsai tries the system temporary directory and reports the path in its error output. An OS-level process kill or power loss can interrupt status writing. The CSV row is emitted after its TIFF page write returns. Reopen the TIFFs and CSVs for the independent on-disk check. The existing launcher remains on the operational workflow. Formal Acquisition, Subject and Procedures metadata still require the reviewed session inputs and an Option A metadata import.

The converter is `option_a/sum_option_a.py` in the sibling **fip-to-hsfp-preprocess workspace**, outside this repository. Pass the finalized `--bonsai-segment`, original register 37 log via `--harp`, and a spectral profile verified for the actual binned geometry and targets. The converter uses finalized metadata and flags a required JSON file left only as `.incomplete`.

## Windows bench checks before a full run

- Start with a short camera-only run and verify the board identity, DCAM readback, observed writer completion, TIFF/CSV readback and Harp count. Cross-check early Abort, workflow error/disposal status, the first-frame timeout, a later frame stall, and the firmware's stop on host loss with illumination disabled. Use a bounded test longer than the first-frame timeout for that check. Verify `camera_first_frame_timeout` in the saved status. Confirm that pin levels go low and that the raw recording is identified as incomplete.
- Run the same short five-laser 4×4 acquisition once with the control/preview window open and once with it closed after Start. Compare DCAM counters, page and CSV counts, register 37, throughput and peak memory. Verify that a normal run closes automatically and that the same raw data path passes in both cases. TIFF and CSV writes are synchronous for this trial. Before interpreting gaps in the first run, inspect `camera_internal_frame_rate_hz_readback` and the estimated DCAM frame count in `option_a_acquisition.json`. The pinned driver's allocation is `max(10, ceil(internal rate / 10))`. At a 1,934 Hz external trigger rate, 194 frames represent about 100 ms of DCAM capacity and the 10-frame floor represents about 5 ms. If the internal readback is well below the external rate or the bench shows writer-related gaps, verify the actual allocation and prioritize an explicit buffer setting or bounded per-channel queues.
- Then run the paired 60-second science and six-second camera-only dry run. The mouse gate requires reviewed calibrated v3 fiber-0 spectra at 4×4.

## Workstation firmware smoke test

```sh
c++ -std=c++17 -Wall -Wextra -Werror tests/option_a_firmware_smoke.cpp -o /tmp/option-a-smoke
/tmp/option-a-smoke
```

The harness requires assertions and rejects `-DNDEBUG`. It exercises the actual sketch with a simulated clock, serial port and pin edges. Check the physical edge timing, serial behavior and Bonsai writers on the Windows bench. [Teensy USB Serial](https://www.pjrc.com/teensy/td_serial.html)
