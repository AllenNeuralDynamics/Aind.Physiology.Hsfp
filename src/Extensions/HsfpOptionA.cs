using AllenNeuralDynamics.HamamatsuCamera.Models;
using Bonsai;
using Newtonsoft.Json.Linq;
using OpenCV.Net;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.RegularExpressions;

[Description("Archives Option A inputs and initializes the run before enabling the camera.")]
public class HsfpOptionASettings : Transform<string, string>
{
    public int FramesPerLightSource { get; set; }
    public int ChannelCount { get; set; }
    public int TriggerCount { get; set; }
    public bool DarkOnly { get; set; }
    public string FirmwareSha { get; set; }
    public string SettingsPath { get; set; }
    public string SessionMetadataPath { get; set; }

    public HsfpOptionASettings()
    {
        FramesPerLightSource = HsfpOptionARun.BundleSize;
        ChannelCount = HsfpOptionARun.ChannelCount;
        TriggerCount = 116061;
    }

    public override IObservable<string> Process(IObservable<string> source)
    {
        return source.Do(segment =>
        {
            var sessionFile = string.IsNullOrWhiteSpace(SessionMetadataPath) ? null : HsfpOptionARun.SessionFile;
            var run = new HsfpOptionARun(segment, FirmwareSha, sessionFile, TriggerCount, DarkOnly);
            HsfpOptionARun.Current = run;
            if (FramesPerLightSource != HsfpOptionARun.BundleSize || ChannelCount != HsfpOptionARun.ChannelCount)
                throw new InvalidOperationException("Option A requires FramesPerLightSource=7 and ChannelCount=5.");
            if (TriggerCount <= 1 || (TriggerCount - 1) % (FramesPerLightSource * ChannelCount) != 0)
                throw new InvalidOperationException("TriggerCount must be one greater than a positive multiple of 35.");
            if (!Regex.IsMatch(FirmwareSha ?? "", "\\A[0-9a-f]{40}\\z"))
                throw new InvalidOperationException("Supply the full commit SHA of the prepared and flashed Option A sketch.");
            if (!File.Exists(SettingsPath))
                throw new FileNotFoundException("Supply the Option A camera XML through SettingsPath.", SettingsPath);

            File.Copy(SettingsPath, Path.Combine(segment, HsfpOptionARun.CameraFile));
            if (sessionFile != null)
            {
                string text = File.ReadAllText(SessionMetadataPath);
                JObject.Parse(text);
                using (var output = new FileStream(Path.Combine(segment, sessionFile), FileMode.CreateNew))
                using (var writer = new StreamWriter(output))
                    writer.Write(text);
            }
            run.WriteRequested();
        });
    }
}

[Description("Verifies the firmware reports while preserving the original serial lines.")]
public class HsfpOptionASerial : Transform<string, string>
{
    public override IObservable<string> Process(IObservable<string> source)
    {
        return source.Do(line =>
        {
            var run = HsfpOptionARun.Current;
            if (run != null) run.ObserveSerial(line);
        });
    }
}

[Description("Enables Start only for the verified Option A firmware build and timing.")]
public class HsfpOptionAReady : Transform<string, bool>
{
    public override IObservable<bool> Process(IObservable<string> source)
    {
        return source.Select(line =>
        {
            var run = HsfpOptionARun.Current;
            return run != null && run.ControllerReady(line);
        });
    }
}

[Description("Assigns raw frames to seven-frame bundles using their original camera counters.")]
public class HsfpOptionARoute : Transform<Frame, Tuple<Frame, int>>
{
    public override IObservable<Tuple<Frame, int>> Process(IObservable<Frame> source)
    {
        return source.Select(frame =>
        {
            var run = HsfpOptionARun.Current;
            if (run == null) throw new InvalidOperationException("Option A recording settings are not initialized.");
            return Tuple.Create(frame, run.OnFrame(frame.FrameCounter));
        });
    }
}

[Combinator]
[Description("Starts the bounded Option A run and refreshes the Teensy watchdog until the run stops.")]
public class HsfpOptionAStart
{
    public IObservable<string> Process<T>(IObservable<T> source)
    {
        return source.SelectMany(_ =>
        {
            var run = HsfpOptionARun.Current;
            if (run == null) throw new InvalidOperationException("Option A recording settings are not initialized.");
            return Observable.Return(run.Begin()).Concat(
                Observable.Interval(TimeSpan.FromMilliseconds(250))
                          .Select(tick => run.NextHeartbeatCommand())
                          .TakeWhile(command => command != null));
        });
    }
}

[Description("Serializes startup, heartbeat and stop notifications before they reach the Teensy port.")]
public class HsfpOptionASerialWrites : Transform<string, string>
{
    public override IObservable<string> Process(IObservable<string> source)
    {
        return source.Synchronize();
    }
}

[Combinator]
[Description("Writes one channel's original CSV and TIFF and counts pages returned by the TIFF writer.")]
public class HsfpOptionAWriteChannel
{
    public int? ChunkSize { get; set; }

    public HsfpOptionAWriteChannel()
    {
        ChunkSize = 1000;
    }

    public IObservable<IplImage> Process(IObservable<IGroupedObservable<int, Frame>> source)
    {
        return source.SelectMany(group => Observable.Defer(() =>
        {
            var run = HsfpOptionARun.Current;
            if (run == null || !ChunkSize.HasValue || ChunkSize.Value <= 0)
                throw new InvalidOperationException("Option A requires an initialized run and a positive TIFF chunk size.");
            int channel = group.Key;
            var csvPath = Path.Combine(run.FrameDirectory, "metadata_ch" + channel + ".csv");
            var tiff = new TiffWriter
            {
                FileName = Path.Combine(run.FrameDirectory, "frame_ch" + channel, ".tiff"),
                ChunkSize = ChunkSize
            };
            return Observable.Using(
                () => new StreamWriter(new FileStream(csvPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)),
                csv =>
                {
                    csv.WriteLine("FrameCounter,Timestamp");
                    return tiff.WriteFrames(group, frame => frame.Image)
                        .Do(frame =>
                        {
                            csv.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1:R}",
                                                        frame.FrameCounter, frame.Timestamp));
                            run.OnWritten(channel);
                        })
                        .Select(frame => frame.Image);
                });
        }));
    }
}

[Description("Enables Start after DCAM capture and the verified Teensy are both ready.")]
public class HsfpOptionACanStart : Source<bool>
{
    public override IObservable<bool> Generate()
    {
        return Observable.Interval(TimeSpan.FromMilliseconds(100))
            .Select(_ =>
            {
                var run = HsfpOptionARun.Current;
                return run != null && run.CanStart;
            })
            .DistinctUntilChanged();
    }
}

[Description("Polls frame counts for the UI and completes automatically once the bounded recording has drained.")]
public class HsfpOptionAProgress : Source<string>
{
    public override IObservable<string> Generate()
    {
        return Observable.Interval(TimeSpan.FromMilliseconds(250))
            .Select(_ =>
            {
                var run = HsfpOptionARun.Current;
                return run == null ? "Option A waiting for setup" : run.Progress();
            })
            .DistinctUntilChanged();
    }
}

[Description("Finishes only after firmware DONE and every channel wrote its expected pages.")]
public class HsfpOptionAComplete : Transform<string, Unit>
{
    public override IObservable<Unit> Process(IObservable<string> source)
    {
        return source.Where(_ =>
        {
            var run = HsfpOptionARun.Current;
            return run != null && run.CanFinish;
        }).Take(1).Select(_ => Unit.Default);
    }
}

[Combinator]
[Description("Records termination and final counts for the entire Option A workflow subscription.")]
public class HsfpOptionASaveStatus
{
    public IObservable<T> Process<T>(IObservable<T> source)
    {
        return Observable.Defer(() =>
        {
            HsfpOptionARun.Current = null;
            string termination = "disposed";
            Exception error = null;
            return source
                .Do(_ => { }, ex => { error = ex; termination = "error"; }, () => termination = "completed")
                .Finally(() =>
                {
                    var run = HsfpOptionARun.Current;
                    HsfpOptionARun.Current = null;
                    if (run != null) run.WriteSummary(termination, error);
                });
        });
    }
}

[Description("Limits the single Option A image preview to ten updates per second.")]
public class HsfpOptionAPreview : Transform<IplImage, IplImage>
{
    public override IObservable<IplImage> Process(IObservable<IplImage> source)
    {
        return Observable.Defer(() =>
        {
            var clock = Stopwatch.StartNew();
            long next = 0;
            return source.Where(image =>
            {
                long now = clock.ElapsedMilliseconds;
                if (now < next) return false;
                next = now + 100;
                return true;
            });
        });
    }
}
