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

## Windows acceptance run

1. Record the commit, rig/task/session inputs and output disk. Use a fresh
   bench session. Load src/main.bonsai with the pinned packages and check
   bindings. Confirm live preview frames before clicking Start Experiment.
   Also smoke-test src/test_visualization.bonsai separately.
2. Save a timestamped trace of StopAcquisition, StartAcquisition, LaserCommands,
   LaserReplies, HsfpFrames, ReadyToLog, StartLogging and StartExperiment.
   Use an independent cuTTLefish IO0 trace covering prelogging. Capture the
   physical trigger stop and successful SetEmission(false) and GetState
   emission=false on every configured channel before the dark run. Check
   that emission stays off. Experiment laser logs alone cannot show this.
3. Under one session/fib/hsfp_<timestamp>/dark_frames, decode every page of
   dark_frame.tiff and read dark_frame_metadata.csv. Require 200 readable
   pages total and 200 complete rows, DarkFrameIndex 0–199. Compare page
   order and pixels to the paired stream, original FrameCounter and Timestamp,
   increasing Harp Seconds and scheduled Channel to the trace. Check for
   gaps, repeats, bright frames and phase shifts. For five equally interleaved
   channels expect 40 each. Reconcile original IO0 edges independently,
   accounting for the 250 ms arming interval and transition edges outside
   the saved window. Matching files and consecutive counters cannot exclude
   missed exposures.
4. In Process Monitor filter to both dark paths. Verify final writes and
   CloseFile, followed by successful exclusive opens and closes before any
   emission-on command. Confirm dark triggers stopped, all on readbacks
   precede StartLogging, then the experiment begins at the first scheduled
   source. Check the ordinary CSV, channel TIFFs and events share the same
   epoch and contain no preview or dark records. Stop and repeat in a new epoch.
5. Cancel start midway through capture. Verify trigger stop, closed partial
   files, no automatic restart or experiment logging, and check actual laser
   states before reuse. Stop the workflow and confirm OBIS shutdown. Retain
   the partial epoch. Restart into a fresh path. Also withhold frames or
   a laser reply on a test source and require a timeout with no ReadyToLog
   (30 seconds for capture and per emission transition). A failed restore
   may leave mixed laser states. Verify each independently after teardown.
   Inject an unrelated dashboard reply before the expected reply, then test
   a wrong emission readback and a failed write. Confirm the unrelated reply
   cannot advance the phase, each failure suppresses ReadyToLog, and a capture
   failure issues StopAcquisition. Repeat with the epoch directory already
   present and verify its files remain intact.

Attach the trace, file checks and interruption outcome to the review.
