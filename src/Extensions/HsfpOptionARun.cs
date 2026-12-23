using AllenNeuralDynamics.HamamatsuCamera.API;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed class HsfpOptionARun
{
    internal const int BundleSize = 7;
    internal const int ChannelCount = 5;
    internal const int PeriodUs = 517;
    internal const int LaserOffsetUs = 15;
    internal const int PulseWidthUs = 50;
    private const int FirstFrameTimeoutMilliseconds = 1000;
    private const int FrameStallMilliseconds = 500;
    internal const string CameraFile = "option_a_camera_requested.xml";
    internal const string SessionFile = "option_a_session_metadata.json";

    internal static HsfpOptionARun Current { get; set; }

    private readonly object gate = new object();
    private readonly string segment;
    private readonly string firmwareSha;
    private readonly string sessionMetadata;
    private readonly bool dark;
    private readonly int triggerCount;
    private readonly int[] written = new int[ChannelCount];
    private readonly Stopwatch captureClock = new Stopwatch();
    private ulong? first;
    private ulong? last;
    private ulong skipped;
    private int received;
    private bool ready;
    private bool cameraArmed;
    private bool startRequested;
    private string startEvidence;
    private long startReportMs;
    private int? doneCount;
    private bool stopped;
    private string stopEvidence;
    private string hostStopReason;
    private long lastFrameMs;
    private double? appliedDelayUs;
    private double? internalFrameRateHz;
    private int? allocatedBufferFrames;
    private bool summaryWritten;
    private bool metadataWritten;

    internal HsfpOptionARun(string segment, string firmwareSha, string sessionMetadata, int triggerCount, bool dark)
    {
        this.segment = segment;
        this.firmwareSha = firmwareSha;
        this.sessionMetadata = sessionMetadata;
        this.triggerCount = triggerCount;
        this.dark = dark;
    }

    internal void WriteRequested()
    {
        WriteJson(Path.Combine(segment, "option_a_requested.json"), new
        {
            firmware_sha_expected = firmwareSha,
            firmware_start_command = StartCommand,
            trigger_period_us_expected = PeriodUs,
            frames_per_light_source_expected = BundleSize,
            laser_ttl_offset_us_expected = LaserOffsetUs,
            camera_trigger_pulse_us_expected = PulseWidthUs,
            camera_trigger_delay_us_expected = 0,
            camera_first_frame_timeout_ms = FirstFrameTimeoutMilliseconds,
            camera_frame_stall_ms = FrameStallMilliseconds
        });
    }

    internal string FrameDirectory { get { return Path.Combine(segment, "fib"); } }

    private string StartCommand
    {
        get { return string.Format(CultureInfo.InvariantCulture, "c,{0},{1}", triggerCount, dark ? 1 : 0); }
    }

    private string ExpectedControllerIdentity
    {
        get
        {
            return string.Format(CultureInfo.InvariantCulture, " build={0} p={1} n={2} r={3} w={4}",
                                 firmwareSha, PeriodUs, BundleSize, LaserOffsetUs, PulseWidthUs);
        }
    }

    internal bool ControllerReady(string line)
    {
        return string.Equals(line, "OPTION_A_READY_V2" + ExpectedControllerIdentity, StringComparison.Ordinal);
    }

    internal void MarkCameraArmed()
    {
        lock (gate) { cameraArmed = true; }
    }

    internal bool CanStart
    {
        get { lock (gate) { return ready && cameraArmed && !stopped && !startRequested; } }
    }

    internal string Begin()
    {
        lock (gate)
        {
            if (!CanStart)
                throw new InvalidOperationException("Option A requires both DCAM capture and verified Teensy firmware before Start.");
            startRequested = true;
            captureClock.Start();
            return StartCommand;
        }
    }

    internal string NextHeartbeatCommand()
    {
        lock (gate)
        {
            if (!startRequested || stopped || hostStopReason != null) return null;
            long elapsed = captureClock.ElapsedMilliseconds;
            // The clock starts with c. If the start reply is lost, the request still bounds the wait.
            if (received == 0 && elapsed - startReportMs >= FirstFrameTimeoutMilliseconds)
            {
                hostStopReason = "camera_first_frame_timeout";
                return "s";
            }
            if (received > 0 && received < triggerCount - 1 &&
                elapsed - lastFrameMs >= FrameStallMilliseconds)
            {
                hostStopReason = "camera_frame_stall";
                return "s";
            }
            return "k";
        }
    }

    internal void ObserveSerial(string line)
    {
        lock (gate)
        {
            if (line.StartsWith("OPTION_A_READY_V2", StringComparison.Ordinal))
            {
                if (!ControllerReady(line))
                    throw new InvalidOperationException("Option A firmware SHA or timing mismatch: " + line);
                ready = true;
            }
            else if (line.StartsWith("OPTION_A_START", StringComparison.Ordinal))
            {
                string expected = string.Format(CultureInfo.InvariantCulture,
                    "OPTION_A_START{0} triggers={1} dark={2}", ExpectedControllerIdentity, triggerCount, dark ? 1 : 0);
                if (!startRequested || startEvidence != null || line != expected)
                    throw new InvalidOperationException("Unexpected Option A firmware start: " + line);
                startEvidence = line;
                startReportMs = captureClock.ElapsedMilliseconds;
                SaveVerifiedMetadata();
            }
            else if (line.StartsWith("DONE triggers=", StringComparison.Ordinal))
            {
                int count;
                if (startEvidence == null || stopped ||
                    !int.TryParse(line.Substring("DONE triggers=".Length), NumberStyles.None,
                                  CultureInfo.InvariantCulture, out count))
                    throw new InvalidOperationException("Unexpected Option A firmware completion: " + line);
                doneCount = count;
                stopEvidence = line;
                stopped = true;
            }
            else if (line.StartsWith("STOPPED ", StringComparison.Ordinal) ||
                     line.StartsWith("FAILED:", StringComparison.Ordinal) ||
                     line.StartsWith("REJECTED:", StringComparison.Ordinal))
            {
                if (startRequested && !stopped)
                {
                    stopped = true;
                    stopEvidence = line;
                }
            }
        }
    }

    internal int OnFrame(ulong counter)
    {
        lock (gate)
        {
            if (!startRequested)
                throw new InvalidOperationException("Option A received a camera frame before the verified start command.");
            if (last.HasValue)
            {
                if (counter <= last.Value)
                    throw new InvalidOperationException("Option A camera counter restarted or ran backwards.");
                ulong gap = counter - last.Value - 1;
                if (gap > 0)
                    Console.WriteLine("Option A missing {0} camera counters between {1} and {2}.", gap, last, counter);
                skipped += gap;
            }
            else
            {
                first = counter;
                var snapshot = JObject.Parse(File.ReadAllText(Path.Combine(segment, "camera_applied.json")));
                var delaySeconds = ReadCameraProperty(snapshot, DCAMIDPROP.TRIGGERDELAY);
                if (!delaySeconds.HasValue)
                    throw new InvalidOperationException("Option A DCAM trigger delay readback is missing.");
                appliedDelayUs = delaySeconds.Value * 1e6;
                if (appliedDelayUs != 0)
                    throw new InvalidOperationException("Option A requires camera trigger delay readback of 0 us.");
                internalFrameRateHz = ReadCameraProperty(snapshot, DCAMIDPROP.INTERNALFRAMERATE);
                allocatedBufferFrames = (int?)snapshot["dcam_buffer_frames_allocated"];
                SaveVerifiedMetadata();
            }
            last = counter;
            received++;
            lastFrameMs = captureClock.ElapsedMilliseconds;
            return (int)(((counter - first.Value) / BundleSize) % ChannelCount);
        }
    }

    private static double? ReadCameraProperty(JObject snapshot, DCAMIDPROP id)
    {
        var property = snapshot["properties"].SingleOrDefault(item => (int)item["id"] == id.getidprop());
        double? value = property == null ? null : (double?)property["value"];
        return value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value) ? value : null;
    }

    internal void OnWritten(int channel)
    {
        lock (gate) { written[channel]++; }
    }

    internal bool CanFinish
    {
        get
        {
            lock (gate)
            {
                int expected = triggerCount - 1;
                return metadataWritten && doneCount == triggerCount && received == expected && skipped == 0
                       && written.All(count => count == expected / ChannelCount);
            }
        }
    }

    internal string Progress()
    {
        lock (gate)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "Option A received {0}/{1}, wrote {2}/{1} (ch0–4: {3}), missing counters {4}{5}{6}",
                received, triggerCount - 1, written.Sum(), string.Join(", ", written), skipped,
                hostStopReason == null ? "" : ", " + hostStopReason,
                stopEvidence == null ? "" : ", " + stopEvidence);
        }
    }

    private void SaveVerifiedMetadata()
    {
        if (metadataWritten || startEvidence == null || !appliedDelayUs.HasValue) return;
        WriteJson(Path.Combine(segment, "option_a_acquisition.json"), new
        {
            acquisition_mode = "option_a_synchronous_readout",
            data_class = "raw_bundled_frames",
            camera_requested_xml = CameraFile,
            operator_session_metadata = sessionMetadata,
            camera_applied_readback = "camera_applied.json",
            firmware_sha = firmwareSha,
            firmware_start_report = startEvidence,
            firmware_start_command = StartCommand,
            trigger_period_us = PeriodUs,
            camera_trigger_pulse_us = PulseWidthUs,
            camera_trigger_delay_us = appliedDelayUs.Value,
            camera_internal_frame_rate_hz_readback = internalFrameRateHz,
            dcam_buffer_frames_allocated = allocatedBufferFrames,
            laser_ttl_offset_us = LaserOffsetUs,
            camera_first_frame_timeout_ms = FirstFrameTimeoutMilliseconds,
            camera_frame_stall_ms = FrameStallMilliseconds,
            frames_per_light_source = BundleSize,
            channel_count = ChannelCount,
            channel_order_nm = new[] { 405, 445, 488, 514, 561 },
            dark_only = dark,
            trigger_count_requested = triggerCount,
            expected_source_frames = triggerCount - 1,
            frame_origin = "channel assignment is provisional until original register 37 and spectra verify trigger-zero phase",
            discard_offsets = new[] { 6 },
            alternate_discard_offsets = new[] { 0, 6 },
            discard_stage = "post_acquisition"
        });
        metadataWritten = true;
    }

    internal void WriteSummary(string termination, Exception error)
    {
        lock (gate)
        {
            if (summaryWritten) return;
            summaryWritten = true;
            const string filename = "option_a_run_status.json";
            var status = new
            {
                workflow_termination = termination,
                exception_type = error == null ? null : error.GetType().FullName,
                exception_message = error == null ? null : error.Message,
                segment_directory = segment,
                counts_verified = termination == "completed" && error == null && CanFinish,
                expected_triggers = triggerCount,
                done_triggers = doneCount,
                expected_frames = triggerCount - 1,
                frames_received = received,
                tiff_pages_written_by_channel = written,
                first_camera_counter = first,
                last_camera_counter = last,
                missing_camera_counters = skipped,
                camera_trigger_delay_us_observed = appliedDelayUs,
                firmware_start_report = startEvidence,
                host_stop_reason = hostStopReason,
                firmware_stop_report = stopEvidence
            };
            try
            {
                WriteJson(Path.Combine(segment, filename), status);
            }
            catch (IOException writeError)
            {
                WriteFallback(status, writeError);
            }
            catch (UnauthorizedAccessException writeError)
            {
                WriteFallback(status, writeError);
            }
        }
    }

    private void WriteFallback(object status, Exception writeError)
    {
        // Keep the original workflow error if the recording disk is unavailable.
        Console.Error.WriteLine("Could not save Option A run status in {0}: {1}", segment, writeError.Message);
        try
        {
            string backup = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "-option_a_run_status.json");
            WriteJson(backup, status);
            Console.Error.WriteLine("Option A run status saved to {0}", backup);
        }
        catch (IOException backupError)
        {
            Console.Error.WriteLine("Could not save fallback Option A run status: {0}", backupError.Message);
        }
        catch (UnauthorizedAccessException backupError)
        {
            Console.Error.WriteLine("Could not save fallback Option A run status: {0}", backupError.Message);
        }
    }

    private static void WriteJson(string path, object value)
    {
        string temporaryPath = path + ".incomplete";
        using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
        using (var writer = new StreamWriter(file))
            writer.Write(JsonConvert.SerializeObject(value, Formatting.Indented));
        File.Move(temporaryPath, path);
    }
}
