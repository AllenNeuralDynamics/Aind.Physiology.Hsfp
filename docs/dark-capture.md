# Camera-only dark capture

Start Experiment stops preview. After the existing 500 ms settling interval,
DarkCapture.bonsai takes one local FIP timestamp (`yyyy-MM-ddTHHmmss`).
LoggingRootPath still comes from the rig data directory and session name.
Both paths append Fib and use the same reserved suffix. FIP can sample the
clock when logging subscribes. Here the dark files need their destination
earlier, and sampling again would split the epoch.

The isolated writer experiment at 718a432 bounds the input with Take(200).
Its edges also need correction (node 9 is Unit, 10 is Merge and 11 is
WorkflowOutput). Even with corrected edges, merged notifications do not
acknowledge closure. TiffWriter.Process forwards each image via Do inside
Observable.Using. Completion can reach a downstream observer before disposal.
There is no paired post-disposal success event in that graph.

Bonsai handles preview, naming, routing and ordinary experiment start.
CaptureHsfpDarkFrames serializes commands on shared OBIS controllers,
matches the actual command and channel, and checks every GetState. It owns
both writers so one paired frame supplies one page and one indexed row.
After 200 saved frames it requests trigger stop, flushes and disposes both
writers, reopens each exclusively and checks the TIFF directory count.
Only then can emission be restored. Verified on replies release ReadyToLog.
OperationLogic retains the one-second logger lead and EndExperiment gate.
The visualization simulator bypasses hardware preparation because it has
no OBIS responder.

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
   A file error or existing epoch must fail without overwriting prior data.

Attach the trace, file checks and interruption outcome to the review.
