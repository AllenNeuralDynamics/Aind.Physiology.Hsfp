using BFC.ObisLaser;
using Bonsai;
using Newtonsoft.Json.Linq;
using ObisLaser.Net;
using BitMiracle.LibTiff.Classic;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;

public enum HsfpDarkCaptureActionKind
{
    StopAcquisition,
    StartAcquisition,
    LaserCommand,
    ReadyToLog,
}

public sealed class HsfpDarkCaptureAction
{
    public HsfpDarkCaptureAction(HsfpDarkCaptureActionKind kind, HsfpLaserCommand laserCommand = null)
    {
        Kind = kind;
        LaserCommand = laserCommand;
    }

    public HsfpDarkCaptureActionKind Kind { get; private set; }
    public HsfpLaserCommand LaserCommand { get; private set; }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Combinator)]
[Description("Before experiment logging, saves camera-only frames with their paired Harp times in fib/hsfp_<datetime>/dark_frames. Laser emission is disabled and verified before capture, then enabled and verified before logging. Source1 = reserved epoch suffix; Source2 = HsfpFrames; Source3 = Lasers; Source4 = LaserReplies; Source5 = fib path; Source6 = EndExperiment.")]
public class CaptureHsfpDarkFrames
{
    const int FrameCount = 200;

    public IObservable<HsfpDarkCaptureAction> Process(
        IObservable<string> start,
        IObservable<HsfpFrame> frames,
        IObservable<HsfpLaser[]> lasers,
        IObservable<HsfpLaserReply> laserReplies,
        IObservable<string> fibPath,
        IObservable<Unit> end)
    {
        return Observable.Create<HsfpDarkCaptureAction>(observer =>
        {
            var run = new CaptureRun(observer);
            return run.Subscribe(start, frames, lasers, laserReplies, fibPath, end);
        });
    }

    sealed class CaptureRun : IDisposable
    {
        enum Phase { Idle, TurningOff, VerifyingOff, Arming, Capturing, Draining, TurningOn, VerifyingOn, Done, Failed }

        readonly object gate = new object();
        readonly IObserver<HsfpDarkCaptureAction> observer;
        readonly CompositeDisposable subscriptions = new CompositeDisposable();
        readonly SerialDisposable timer = new SerialDisposable();
        readonly List<HsfpLaserCommand> pending = new List<HsfpLaserCommand>();
        Phase phase;
        HsfpLaser[] foundLasers;
        HsfpLaser[] captureLasers;
        string path;
        TiffWriter.TiffStackWriter tiff;
        StreamWriter metadata;
        int saved;
        DateTime emissionDeadline;
        bool stateMismatch;

        public CaptureRun(IObserver<HsfpDarkCaptureAction> observer)
        {
            this.observer = observer;
            subscriptions.Add(timer);
        }

        public IDisposable Subscribe(
            IObservable<string> start,
            IObservable<HsfpFrame> frames,
            IObservable<HsfpLaser[]> lasers,
            IObservable<HsfpLaserReply> laserReplies,
            IObservable<string> fibPath,
            IObservable<Unit> end)
        {
            Listen(lasers, value => foundLasers = value);
            Listen(fibPath.Take(1), value => path = value);
            Listen(end, _ => OnEnd());
            Listen(frames, OnFrame);
            Listen(laserReplies, OnReply);
            Listen(start, OnStart);
            return this;
        }

        void Listen<T>(IObservable<T> source, Action<T> next)
        {
            subscriptions.Add(source.Subscribe(value =>
            {
                lock (gate)
                {
                    if (phase == Phase.Done || phase == Phase.Failed) return;
                    try { next(value); }
                    catch (Exception error) { Fail(error); }
                }
            }, error => { lock (gate) Fail(error); }));
        }

        void Emit(HsfpDarkCaptureActionKind kind, HsfpLaserCommand command = null)
        {
            observer.OnNext(new HsfpDarkCaptureAction(kind, command));
        }

        void CloseFiles()
        {
            var stack = tiff;
            var csv = metadata;
            tiff = null;
            metadata = null;
            try { if (stack != null) stack.Dispose(); }
            finally { if (csv != null) csv.Dispose(); }
        }

        void Fail(Exception error)
        {
            if (phase == Phase.Done || phase == Phase.Failed) return;
            var wasRunning = phase == Phase.Arming || phase == Phase.Capturing || phase == Phase.Draining;
            phase = Phase.Failed;
            timer.Dispose();
            if (wasRunning) Emit(HsfpDarkCaptureActionKind.StopAcquisition);
            try { CloseFiles(); }
            catch (Exception closeError) { error = new AggregateException(error, closeError); }
            observer.OnError(error);
        }

        void After(TimeSpan delay, Action action)
        {
            // A cancelled timer may already be waiting for the gate.
            var scheduled = new SingleAssignmentDisposable();
            timer.Disposable = scheduled;
            scheduled.Disposable = Observable.Timer(delay).Subscribe(_ =>
            {
                lock (gate)
                {
                    if (phase == Phase.Done || phase == Phase.Failed) return;
                    if (scheduled.IsDisposed) return;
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
            var directory = Path.Combine(path, "dark_frames");
            if (Directory.Exists(directory)) throw new IOException("Dark-frame folder already exists: " + directory);
            Directory.CreateDirectory(directory);
            metadata = new StreamWriter(new FileStream(Path.Combine(directory, "dark_frame_metadata.csv"), FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            metadata.WriteLine("DarkFrameIndex,FrameCounter,Timestamp,Seconds,Channel");
            tiff = new TiffWriter.TiffStackWriter(Path.Combine(directory, "dark_frame.tiff"), true, Compression.LZW, false, null);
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
            var command = pending[0];
            if (command.Channel != reply.Channel || !ReferenceEquals(command.Command, reply.Reply.Command)) return;
            if (!reply.Reply.IsSuccess)
            {
                Fail(new InvalidOperationException(string.Format("OBIS laser channel {0} did not accept {1}: {2}",
                    reply.Channel, command.Command, reply.Reply.Error != null ? reply.Reply.Error.Message : "unknown error")));
                return;
            }
            if ((phase == Phase.VerifyingOff || phase == Phase.VerifyingOn) && !ReportsEmission(reply, phase == Phase.VerifyingOn)) stateMismatch = true;
            pending.RemoveAt(0);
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
                    phase = Phase.Done;
                    timer.Dispose();
                    Emit(HsfpDarkCaptureActionKind.ReadyToLog);
                    observer.OnCompleted();
                    break;
            }
        }

        void OnFrame(HsfpFrame frame)
        {
            if (phase != Phase.Capturing) return;
            if (frame == null) return;
            tiff.WriteFrame(frame.Image, checkWrites: true);
            metadata.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:R},{3:R},{4}", saved, frame.FrameCounter, frame.Timestamp, frame.Seconds, frame.Channel));
            saved++;
            if (saved != FrameCount) return;
            phase = Phase.Draining;
            After(TimeSpan.Zero, () =>
            {
                Emit(HsfpDarkCaptureActionKind.StopAcquisition);
                // WriteDirectory commits each page. LibTiff flushes on disposal.
                metadata.Flush();
                CloseFiles();
                // The delay below is trigger settling only. Both handles must already be closed.
                var directory = Path.Combine(path, "dark_frames");
                foreach (var name in new[] { "dark_frame.tiff", "dark_frame_metadata.csv" })
                {
                    using (File.Open(Path.Combine(directory, name), FileMode.Open, FileAccess.Read, FileShare.None)) { }
                }
                using (var stack = Tiff.Open(Path.Combine(directory, "dark_frame.tiff"), "r"))
                {
                    if (stack == null || stack.NumberOfDirectories() != FrameCount)
                        throw new IOException("Incomplete dark TIFF stack.");
                }
                After(TimeSpan.FromMilliseconds(500), () => SendEmission(true));
            });
        }

        void OnStart(string suffix)
        {
            if (phase != Phase.Idle) return;
            if (foundLasers == null || foundLasers.Length == 0) throw new InvalidOperationException("No OBIS lasers are ready for dark-frame capture.");
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("The fib output path is unavailable for dark-frame capture.");
            captureLasers = foundLasers.ToArray();
            path = Path.Combine(path, "hsfp_" + suffix);
            if (Directory.Exists(path)) throw new IOException("Epoch already exists: " + path);
            SendEmission(false);
        }

        void OnEnd()
        {
            // EndExperiment also stops acquisition in OperationLogic. Never resume on cancellation.
            timer.Dispose();
            CloseFiles();
            phase = Phase.Done;
            observer.OnCompleted();
        }

        public void Dispose()
        {
            lock (gate)
            {
                phase = Phase.Done;
                timer.Dispose();
            }
            try { CloseFiles(); }
            finally { subscriptions.Dispose(); }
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
