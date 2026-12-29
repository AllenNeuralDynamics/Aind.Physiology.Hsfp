# Camera-only dark capture

Start Experiment stops preview. After the existing 500 ms settling interval,
DarkCapture.bonsai takes one local FIP timestamp (`yyyy-MM-ddTHHmmss`).
LoggingRootPath still comes from the rig data directory and session name.
Both paths append Fib and use the same reserved suffix. FIP can sample the
clock when logging subscribes. Here the dark files need their destination
earlier, and sampling again would split the epoch.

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
to RestoreAndVerifyLasers and ReadyToLog. EndExperiment cancels the sequence
and OperationLogic requests trigger stop. The settling intervals accommodate
hardware transitions. File closure is checked directly.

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

## Remaining acceptance checks

1. Visualization smoke result at `cc0e78e`: simulated preview and Start
   experiment worked. Stop experiment changed the operation panel to paused
   and left the window at “Stopping…”. End this simulation with Stop in the
   Bonsai editor. The simulator has no top-level completion path from
   StopLogging, a limitation also present on the PR base. Production
   `main.bonsai` has that path. The simulator's 150 Hz software source
   displayed 142.9 Hz with zero reported drops. Use the normal-run IO0 trace
   for physical camera timing.
2. Use the existing normal epoch. Inspect the dark stack at a common display
   range across pages, including the first, last and brightest pages. Check
   for bright bands, flashes and channel-dependent structure. The trace
   contains frame metadata only. For ordinary frames, decode the channel
   TIFFs and compare page totals with CSV rows per channel. Inspect the
   first cycle and software event records against the traced experiment start.
   Record any discrepancy separately from the verified dark alignment.
3. In a disposable test workflow, exercise the production DarkCapture and
   SendHsfpLaserRequest graphs with controlled inputs. Use a fresh output
   root per case. First run a successful control through the same fixture.
   Log requests, replies, stop, ReadyToLog, StartLogging, StartExperiment
   and the first error with timestamps. Keep the Windows console output when
   an error terminates the workflow.

   | Injected condition | Expected evidence |
   | --- | --- |
   | Hold the frame source open without delivering 200 frames | Capture times out after 30 s, requests trigger stop, and leaves no ordinary recording. |
   | Withhold a matching reply during disable, then separately during restore | The corresponding emission phase times out after 30 s and ordinary logging never starts. |
   | Supply a dashboard reply for a different command object on the same channel, then the correct reply | Only the correct reply releases that request. |
   | Supply a matching GetState with emission on during disable or off during restore | Each mismatch fails its phase and suppresses ReadyToLog. Record which restore commands completed before failure. |
   | Fail a write after the writer opens a fresh disposable epoch | Record the write error, trigger stop, closed partial files and absence of ordinary logging. |
   | Direct the writer to an existing disposable epoch containing a sentinel file | Record the collision error, trigger stop, no ordinary logging and unchanged sentinel hash and directory contents. |

   For each failure verify that ReadyToLog, StartLogging and StartExperiment
   are absent. After a capture failure verify both files, when created, can
   be opened exclusively after the handler releases them. Use synthetic laser
   replies for these tests. The visualization smoke workflow alone does
   not implement the request/reply fixture.
4. Attach the run IDs, file checks, failure traces and review disposition to
   the PR. Keep trace instrumentation and disposable test inputs on the bench
   side. Recheck the diff and CI against the selected base before merge.
