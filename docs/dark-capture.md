# Camera-only dark capture

Start Experiment stops preview and sends `StartLogging`. As in FIP, this
subscribes `Logging.bonsai` before background capture. Logging takes the
session root once, appends the Fib modality and samples one local timestamp
(`yyyy-MM-ddTHHmmss`). Its scoped `RecordingEpochPath` supplies both the
dark writer and the ordinary writers with the same epoch directory.

Like FIP's WaitBackgroundFrames and ArmFluorescenceLogging, the transitions are
visible in Bonsai. DisableAndVerifyLasers takes one snapshot of Lasers. For
each controller address it sends SetEmission(false), waits for its reply,
then issues GetState and requires emission=false. Concat serializes requests,
including lasers on the same port. SendHsfpLaserRequest matches the channel
and command object, so unrelated dashboard replies cannot release a phase.
The on phase uses the same request workflow with emission=true. A rejected
command or a mismatched readback fails the attempt. A phase with no successful
completion within 30 seconds times out.

WriteCameraOnlyFrames takes 200 frames from the combined paired HsfpFrames
stream. WriteDarkFrames owns only the two files. It writes one TIFF page and
one indexed CSV row from each frame, closes both files, opens them exclusively
and checks the TIFF directory count before emitting one success. FIP counts
arrivals while its background writers run separately. HSFP needs this extra
signal because its existing TIFF sink forwards frames before resource disposal.

StopDarkTriggers handles either writer success or failure. Only success proceeds
to RestoreAndVerifyLasers. Its successful final readback emits
`ArmExperimentLogging`, which subscribes the deferred `OrdinaryLogging` group and
enables the delayed restart of experimental triggers. The ordinary loggers
(including session events, frame metadata, and per-channel TIFFs) all sit
behind that gate. EndExperiment cancels preparation and requests trigger stop.

## Rig checks for the logging refactor

A local Bonsai 2.9 subscription probe used simulated hardware and file sinks.
The normal case reserved one epoch and opened ordinary logging once after
200 frames and restoration. Cancellation, missing-frame timeout, writer
error and restore failure each left the ordinary sink unopened.

**Windows rig validation complete at `7b48d3c`, December 29, 2026.**
The five passing attempts are under
`C:\output_data\refactor\pr2-rig-evidence\2026-12-29` on the rig.

| Check | Evidence folder | Result |
| --- | --- | --- |
| Production `src/main.bonsai` | `production-7b48d3c-20261229-131738-535396` | 200 decoded dark TIFF pages and 200 CSV rows, indices 0–199, 40 per channel, counters 2154–2353. Ordinary recording in the same epoch began at counter 2359 on channel 1, channel counter 0, and produced 1,490 rows. |
| Normal trace | `normal-trace-7b48d3c-20261229-131924-695671` | Counters 954–1153 matched one contiguous traced block. All five lasers reported off before dark acquisition. The writer confirmed closure before restoration. All five on-readbacks preceded `ArmExperimentLogging`, the last by 0.5248 ms. Ordinary recording began at counter 1159 on channel 1 and produced 1,944 rows. |
| Cancel during capture | `interrupted-7b48d3c-20261229-132028-708081` | 62 readable pages and 62 indexed rows, counters 1308–1369. Cancellation prevented restoration, arming and ordinary recording. |
| CSV writer failure | `writer-failure-7b48d3c-20261229-132113-536167` | The injected error at index 12 left 13 TIFF pages and 12 CSV rows. Both files reopened exclusively. The board reported PWM off and IO0 stayed quiet during continued observation. Ordinary recording stayed off. |
| Wrong restore readback | `restore-failure-7b48d3c-20261229-132202-352800` | The writer closed after 200 readable pages and 200 rows. The workflow rejected the injected channel 5 off-readback and blocked arming and ordinary recording. |

The final normal-trace receipt is `verification-matched-phase.txt`. The earlier
receipts in that folder record verifier failures on the same acquisition.
The final check uses the command-matched workflow phase and compares laser
readbacks with the arm marker on the same trace clock. Dashboard polling can
produce overlapping `GetState` requests. Each other folder has a passing
`verification.txt`. The Windows results in the sections below cover earlier revisions.

## Local writer test

A synthetic 200-frame block fed the HSFP TIFF writer and Bonsai 2.9.0
`CsvWriter`. The control produced 200 pages and 200 data rows. In a second
run, the test held the CSV worker while it serialized row 200. Both writer
observables reported completion while the CSV file was still locked. Injecting
a serialization error on that final row left **200 TIFF pages and 199 CSV data
rows** after closure. The subscriber received no error.

`CsvWriter` queues writes and closure on its worker. The paired writer in PR 2
writes each row synchronously so a write or close error prevents laser restoration
and experiment start. The Windows checks below verify this ordering on the rig.

## Windows rig results, December 29, 2026

Carrie ran production code `9ad88da` with the diagnostic workflow
`src/main.pr2-trace.bonsai` at `cc0e78e`. Inputs were the rig worktree's
`local/AindPhysioHsfpRig.json`, `local/AindPhysioHsfpTaskLogic.json` and
`local/Session.json`. Epochs are under
`C:\output_data\refactor\dark-capture-test_2025-01-03T120000Z\fib`.
Trace directory names below are relative to `local/pr2-trace`.

| Run | Epoch | Trace directory | Result |
| --- | --- | --- | --- |
| Preview | Preview only | `20261229-192405-6087808Z` | 8,178 IO0 rising edges and 8,177 paired frames. Both diagnostic streams were live. |
| Normal | `hsfp_2026-12-29T113107` | `20261229-193037-8202496Z` | 200 readable TIFF pages and 200 CSV rows indexed 0–199, 40 per scheduled channel. The saved metadata matched one contiguous block in the trace. |
| Cancel during capture | `hsfp_2026-12-29T113904` | `20261229-193826-6783232Z` | 56 readable pages and 56 consecutive indexed rows, counters 5046–5101. Only the dark files were created. The trace contains StopAcquisition and EndExperiment with no ReadyToLog, StartLogging or StartExperiment. |
| Recovery | `hsfp_2026-12-29T114257` | `20261229-194239-7448960Z` | Fresh 200-page TIFF and 200 indexed rows. Ordinary logging began at counter 1903 on channel 1, channel counter 0, and produced 1,498 rows. Both interrupted-file SHA-256 hashes were unchanged. |

All five lasers acknowledged emission off and reported off before normal dark
capture. Each reported off twice during capture and on after restoration before
StartLogging. Counters 3840–4039 matched 200 consecutive IO0 edges after the
configured 500 µs offset, with maximum absolute residual 20 µs. Camera
timestamps and Harp times increased. Another 26 frames preceded the saved
block and five followed it. Each had a corresponding IO0 edge. The final
four edge reports arrived after the software stop marker and before the first
restore command. Ordinary metadata began on channel 1 at counter 4045,
then channels 2–5, with 2,242 rows. The console reported a Harp parse warning
and unexpected register 37 events. No unmatched edge was found in the checked
normal transition. Host timestamps are observer receipt times.

At cancellation Carrie observed all five lasers off. Each controller reported
off again 2.73–2.82 s after the stop marker. The final recorded IO0 edge arrived
5.82 ms before that marker. Independent post-exit laser state and trigger
silence were unobserved. Reaching ordinary logging exercised the paired
writer's exclusive reopen and TIFF directory-count checks. Independent
Windows file-handle tracing was skipped.

## Rig acceptance at d3e4a13

The uninstrumented production entry point `src/main.bonsai` passed at
`d3e4a13625690d1acdfc7e5a1c6205a8b28f8b4c`. Epoch
`hsfp_2026-12-29T124356` had 200 decoded dark TIFF pages and 200 CSV rows
indexed 0–199, 40 per channel. Ordinary recording produced 1,361 rows.
Its first row was counter 3036 on channel 1 with channel frame counter 0.
The receipt is `production-main-20261229-124307/verification.txt` under
`C:\output_data\refactor\pr2-rig-evidence\2026-12-29` on the rig.

In the traced normal epoch, Carrie inspected the dark slices and saw no
visual anomalies. Frame means ranged from 103.31 to 103.50 ADU and the
maximum pixel was 219 ADU. Ordinary channel TIFFs decoded to 449, 449, 448,
448 and 448 pages respectively, matching each channel's CSV count. The
Harp session-start event fell between the last transition edge and the
first science frame. In the visualization simulator, preview and start
worked. Stop paused acquisition and left the UI at “Stopping…”, requiring
Stop in the editor. The simulator also lacks the production completion
path on the PR base.

### Failure injection on the Windows rig

| Case | Verified result | Evidence folder or run ID |
| --- | --- | --- |
| Missing frames | Timeout at 30.005 s with 12 readable pages/rows. Board PWM disabled, zero subsequent IO0 edges during 5.056 s of continued board observation. Ordinary logging stayed off. | `missing-frame/20261229-120011`, trace `20261229-200029-0776320Z` |
| Missing disable reply | Timeout at 30.017 s. No dark acquisition, ordinary logging or output. | `missing-reply-disable-120723` |
| Missing restore reply | Timeout at 30.008 s after a complete 200-frame dark block. No ordinary logging. | `missing-reply-restore-120917` |
| Unrelated reply on the same channel | Disable waited for the matching command reply. All five restoration readbacks preceded StartLogging, the last by 0.6528 ms. A 200-frame block and ordinary recording followed. A Harp parser warning was retained with the run. | `unrelated-reply-20261229-122441` |
| Wrong disable readback | On-readback rejected. No dark acquisition or ordinary output. | `wrong-disable-20261229-122621` |
| Wrong restore readback | Off-readback rejected after 200 readable pages/rows. Ordinary logging stayed off. | `wrong-restore-20261229-122753` |
| CSV write failure at index 12 | Both partial files reopened exclusively. The TIFF had 13 pages and the CSV 12 rows. PWM disabled, IO0 went quiet and ordinary logging stayed off. | `writer-failure-20261229-122927` |
| Existing epoch | Capture rejected the destination. The sentinel, dark files and directory tree were preserved. PWM disabled, IO0 went quiet and ordinary logging stayed off. | `epoch-collision-20261229-123047` |

Diagnostic acquisition revisions were `a5b14c5` for missing frames,
`aa7d8e0` for missing replies and `d517399` for the final five cases.
Verifier revisions `8182192` and `e354e9b` rechecked the saved restore and
unrelated-reply attempts respectively. All planned PR 2 rig checks are
complete for the production code tested above.
