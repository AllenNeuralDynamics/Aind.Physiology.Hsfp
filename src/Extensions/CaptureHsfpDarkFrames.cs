using AllenNeuralDynamics.HamamatsuCamera.Models;
using BFC.ObisLaser;
using Bonsai;
using Newtonsoft.Json.Linq;
using ObisLaser.Net;
using OpenCV.Net;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;

public enum HsfpDarkCaptureActionKind
{
    SegmentSuffix,
    StopAcquisition,
    StartAcquisition,
    LaserCommand,
    StartLogging,
    StartExperiment,
}

public sealed class HsfpDarkCaptureAction
{
    public HsfpDarkCaptureAction(HsfpDarkCaptureActionKind kind, HsfpLaserCommand laserCommand = null, string segmentSuffix = null)
    {
        Kind = kind;
        LaserCommand = laserCommand;
        SegmentSuffix = segmentSuffix;
    }

    public HsfpDarkCaptureActionKind Kind { get; private set; }
    public HsfpLaserCommand LaserCommand { get; private set; }
    public string SegmentSuffix { get; private set; }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Combinator)]
[Description("Before experiment logging, saves camera-only frames in fib/hsfp_<datetime>/dark-frames. Laser emission is disabled and verified before capture, then enabled and verified before logging. Source1 = StartExperimentRequest; Source2 = CameraFrames; Source3 = Lasers; Source4 = LaserReplies; Source5 = fib path; Source6 = EndExperiment.")]
public class CaptureHsfpDarkFrames
{
    public CaptureHsfpDarkFrames()
    {
        FrameCount = 200;
    }

    [Description("Number of camera-only frames to save before starting the experiment.")]
    public int FrameCount { get; set; }

    public IObservable<HsfpDarkCaptureAction> Process(
        IObservable<Unit> start,
        IObservable<IFrameContainer> cameraFrames,
        IObservable<HsfpLaser[]> lasers,
        IObservable<HsfpLaserReply> laserReplies,
        IObservable<string> fibPath,
        IObservable<Unit> end)
    {
        return Observable.Create<HsfpDarkCaptureAction>(observer =>
        {
            var run = new CaptureRun(observer, FrameCount);
            return run.Subscribe(start, cameraFrames, lasers, laserReplies, fibPath, end);
        });
    }

    sealed class CaptureRun : IDisposable
    {
        enum Phase { Idle, Stopping, TurningOff, VerifyingOff, Arming, Capturing, Draining, TurningOn, VerifyingOn, Logging, Done, Failed }

        readonly object gate = new object();
        readonly IObserver<HsfpDarkCaptureAction> observer;
        readonly int frameCount;
        readonly CompositeDisposable subscriptions = new CompositeDisposable();
        readonly SerialDisposable timer = new SerialDisposable();
        readonly List<HsfpLaserCommand> pending = new List<HsfpLaserCommand>();
        Phase phase;
        HsfpLaser[] foundLasers;
        HsfpLaser[] captureLasers;
        string path;
        Subject<IplImage> tiffFrames;
        IDisposable tiffSubscription;
        StreamWriter metadata;
        Exception writerError;
        int saved;
        DateTime emissionDeadline;
        bool stateMismatch;

        public CaptureRun(IObserver<HsfpDarkCaptureAction> observer, int frameCount)
        {
            this.observer = observer;
            this.frameCount = frameCount;
            subscriptions.Add(timer);
        }

        public IDisposable Subscribe(
            IObservable<Unit> start,
            IObservable<IFrameContainer> cameraFrames,
            IObservable<HsfpLaser[]> lasers,
            IObservable<HsfpLaserReply> laserReplies,
            IObservable<string> fibPath,
            IObservable<Unit> end)
        {
            subscriptions.Add(lasers.Subscribe(value => { lock (gate) foundLasers = value; }, error => { lock (gate) Fail(error); }));
            subscriptions.Add(fibPath.Subscribe(value => { lock (gate) path = value; }, error => { lock (gate) Fail(error); }));
            subscriptions.Add(cameraFrames.Subscribe(container =>
            {
                lock (gate)
                {
                    try { OnFrame(container); }
                    catch (Exception error) { Fail(error); }
                }
            }, error => { lock (gate) Fail(error); }));
            subscriptions.Add(laserReplies.Subscribe(reply =>
            {
                lock (gate)
                {
                    try { OnReply(reply); }
                    catch (Exception error) { Fail(error); }
                }
            }, error => { lock (gate) Fail(error); }));
            subscriptions.Add(end.Subscribe(_ =>
            {
                lock (gate)
                {
                    try { OnEnd(); }
                    catch (Exception error) { Fail(error); }
                }
            }, error => { lock (gate) Fail(error); }));
            subscriptions.Add(start.Take(1).Subscribe(_ =>
            {
                lock (gate)
                {
                    try { OnStart(); }
                    catch (Exception error) { Fail(error); }
                }
            }, error => { lock (gate) Fail(error); }));
            return this;
        }

        void Emit(HsfpDarkCaptureActionKind kind, HsfpLaserCommand command = null)
        {
            observer.OnNext(new HsfpDarkCaptureAction(kind, command));
        }

        void CloseFiles()
        {
            var frames = tiffFrames;
            tiffFrames = null;
            if (frames != null) frames.OnCompleted();
            if (tiffSubscription != null) tiffSubscription.Dispose();
            tiffSubscription = null;
            if (metadata != null) metadata.Dispose();
            metadata = null;
            if (writerError != null) throw writerError;
        }

        void Fail(Exception error)
        {
            if (phase == Phase.Done || phase == Phase.Failed) return;
            var wasRunning = phase == Phase.Arming || phase == Phase.Capturing || phase == Phase.Draining;
            phase = Phase.Failed;
            timer.Disposable = Disposable.Empty;
            try { CloseFiles(); } catch (Exception) { }
            if (wasRunning) Emit(HsfpDarkCaptureActionKind.StopAcquisition);
            observer.OnError(error);
        }

        void After(TimeSpan delay, Action action)
        {
            timer.Disposable = Observable.Timer(delay).Subscribe(_ =>
            {
                lock (gate)
                {
                    if (phase == Phase.Done || phase == Phase.Failed) return;
                    try { action(); }
                    catch (Exception error) { Fail(error); }
                }
            }, error => { lock (gate) Fail(error); });
        }

        static bool ReportsEmission(HsfpLaserReply reply, bool expected)
        {
            if (!reply.Reply.IsSuccess || reply.Reply.Value == null) return false;
            var state = JToken.FromObject(reply.Reply.Value) as JObject;
            var emission = state != null ? state.Property("Emission", StringComparison.OrdinalIgnoreCase) : null;
            return emission != null && emission.Value.Type == JTokenType.Boolean && emission.Value.Value<bool>() == expected;
        }

        void SendStateQueries(bool expected)
        {
            var remaining = emissionDeadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                Fail(new TimeoutException("Timed out verifying OBIS laser emission state."));
                return;
            }
            phase = expected ? Phase.VerifyingOn : Phase.VerifyingOff;
            pending.Clear();
            stateMismatch = false;
            foreach (var laser in captureLasers)
            {
                pending.Add(new HsfpLaserCommand(laser.Channel, new GetState().CreateCommand(laser.LaserChannel)));
            }
            After(remaining, () => Fail(new TimeoutException("Timed out verifying OBIS laser emission state.")));
            // Several lasers can share a controller port; wait for each reply before sending the next command.
            Emit(HsfpDarkCaptureActionKind.LaserCommand, pending[0]);
        }

        void SendEmission(bool enabled)
        {
            phase = enabled ? Phase.TurningOn : Phase.TurningOff;
            emissionDeadline = DateTime.UtcNow.AddSeconds(30);
            pending.Clear();
            foreach (var laser in captureLasers)
            {
                pending.Add(new HsfpLaserCommand(laser.Channel, new SetEmission { Enabled = enabled }.CreateCommand(laser.LaserChannel)));
            }
            After(TimeSpan.FromSeconds(30), () => Fail(new TimeoutException("Timed out changing OBIS laser emission.")));
            Emit(HsfpDarkCaptureActionKind.LaserCommand, pending[0]);
        }

        void StartDarkCapture()
        {
            var directory = Path.Combine(path, "dark-frames");
            if (Directory.Exists(directory)) throw new IOException("Dark-frame folder already exists: " + directory);
            Directory.CreateDirectory(directory);
            metadata = new StreamWriter(new FileStream(Path.Combine(directory, "frame_metadata.csv"), FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            metadata.WriteLine("DarkFrameIndex,FrameCounter,Timestamp");
            tiffFrames = new Subject<IplImage>();
            tiffSubscription = new TiffWriter { FileName = Path.Combine(directory, "frame.tiff"), Overwrite = false }
                .Process(tiffFrames).Subscribe(_ => { }, error => writerError = error);
            saved = 0;
            phase = Phase.Arming;
            Emit(HsfpDarkCaptureActionKind.StartAcquisition);
            // Allow the new trigger run to begin and any frame from the stopped preview to drain.
            After(TimeSpan.FromMilliseconds(250), () =>
            {
                phase = Phase.Capturing;
                After(TimeSpan.FromSeconds(30), () => Fail(new TimeoutException("Timed out waiting for camera-only frames.")));
            });
        }

        void OnReply(HsfpLaserReply reply)
        {
            if (reply == null || reply.Reply == null || pending.Count == 0) return;
            if (phase != Phase.TurningOff && phase != Phase.VerifyingOff &&
                phase != Phase.TurningOn && phase != Phase.VerifyingOn) return;
            var command = pending.FirstOrDefault(item => item.Channel == reply.Channel && ReferenceEquals(item.Command, reply.Reply.Command));
            if (command == null) return;
            if (!reply.Reply.IsSuccess)
            {
                Fail(new InvalidOperationException(string.Format("OBIS laser channel {0} did not accept {1}: {2}",
                    reply.Channel, command.Command, reply.Reply.Error != null ? reply.Reply.Error.Message : "unknown error")));
                return;
            }
            if ((phase == Phase.VerifyingOff || phase == Phase.VerifyingOn) && !ReportsEmission(reply, phase == Phase.VerifyingOn)) stateMismatch = true;
            pending.Remove(command);
            if (pending.Count != 0)
            {
                Emit(HsfpDarkCaptureActionKind.LaserCommand, pending[0]);
                return;
            }
            if (stateMismatch)
            {
                var expected = phase == Phase.VerifyingOn;
                After(TimeSpan.FromMilliseconds(500), () => SendStateQueries(expected));
                return;
            }
            switch (phase)
            {
                case Phase.TurningOff: SendStateQueries(false); break;
                case Phase.VerifyingOff: StartDarkCapture(); break;
                case Phase.TurningOn: SendStateQueries(true); break;
                case Phase.VerifyingOn:
                    phase = Phase.Logging;
                    Emit(HsfpDarkCaptureActionKind.StartLogging);
                    After(TimeSpan.FromSeconds(1), () =>
                    {
                        phase = Phase.Done;
                        Emit(HsfpDarkCaptureActionKind.StartAcquisition);
                        Emit(HsfpDarkCaptureActionKind.StartExperiment);
                        observer.OnCompleted();
                    });
                    break;
            }
        }

        void OnFrame(IFrameContainer container)
        {
            if (phase != Phase.Capturing) return;
            var frame = container as Frame;
            if (frame == null) return;
            tiffFrames.OnNext(frame.Image);
            if (writerError != null) throw writerError;
            metadata.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:R}", saved, frame.FrameCounter, frame.Timestamp));
            saved++;
            if (saved != frameCount) return;
            phase = Phase.Draining;
            After(TimeSpan.Zero, () =>
            {
                CloseFiles();
                Emit(HsfpDarkCaptureActionKind.StopAcquisition);
                After(TimeSpan.FromMilliseconds(500), () => SendEmission(true));
            });
        }

        void OnStart()
        {
            if (frameCount <= 0) throw new ArgumentOutOfRangeException("FrameCount");
            if (foundLasers == null || foundLasers.Length == 0) throw new InvalidOperationException("No OBIS lasers are ready for dark-frame capture.");
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("The fib output path is unavailable for dark-frame capture.");
            captureLasers = foundLasers.ToArray();
            var suffix = DateTime.Now.ToString("yyyy-MM-ddTHHmmss", CultureInfo.InvariantCulture);
            path = Path.Combine(path, "hsfp_" + suffix);
            observer.OnNext(new HsfpDarkCaptureAction(HsfpDarkCaptureActionKind.SegmentSuffix, null, suffix));
            phase = Phase.Stopping;
            Emit(HsfpDarkCaptureActionKind.StopAcquisition);
            After(TimeSpan.FromMilliseconds(500), () => SendEmission(false));
        }

        void OnEnd()
        {
            if (phase == Phase.Idle || phase == Phase.Done || phase == Phase.Failed) return;
            phase = Phase.Done;
            timer.Disposable = Disposable.Empty;
            try { CloseFiles(); } catch (Exception) { }
            Emit(HsfpDarkCaptureActionKind.StopAcquisition);
            observer.OnCompleted();
        }

        public void Dispose()
        {
            lock (gate)
            {
                phase = Phase.Done;
                timer.Dispose();
                try { CloseFiles(); } catch (Exception) { }
            }
            subscriptions.Dispose();
        }
    }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Combinator)]
[Description("Keeps only dark-capture actions of the selected kind.")]
public class HsfpDarkCaptureActionOfKind
{
    public HsfpDarkCaptureActionKind Kind { get; set; }

    public IObservable<HsfpDarkCaptureAction> Process(IObservable<HsfpDarkCaptureAction> source)
    {
        return source.Where(action => action.Kind == Kind);
    }
}
