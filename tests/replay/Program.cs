using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive.Subjects;
using System.Reactive.Linq;
using System.Threading;
using System.Runtime.InteropServices;
using AindPhysiologyHsfp;
using AllenNeuralDynamics.Cuttlefish;
using AllenNeuralDynamics.HamamatsuCamera.Models;
using BitMiracle.LibTiff.Classic;
using Bonsai.Harp;
using OpenCV.Net;

static class Program
{
    static void Require(bool ok, string failure) { if (!ok) throw new Exception(failure); }
    static AindPhysioHsfpRig Rig(int period, int block)
    {
        var rig = new AindPhysioHsfpRig();
        rig.Channels = new CuttlefishChannels { Channel1 = new LightSource(), Channel2 = new LightSource(),
            Channel3 = new LightSource(), Channel4 = new LightSource(), Channel5 = new LightSource() };
        rig.Timing = new TriggerTiming { FramePeriodUs = period, CameraTriggerDurationUs = 50,
            LightSourceOnDurationUs = period * block, LightSourceDelayUs = 15 };
        if (block != 1) rig.Timing.FramesPerLightSource = block;
        var messages = CreateCuttlefishConfiguration.CreateMessages(rig);
        var camera = PwmSettings0.GetPayload(messages.Single(m => m.Address == PwmSettings0.Address));
        var laser = PwmSettings2.GetPayload(messages.Single(m => m.Address == PwmSettings2.Address));
        Require(camera.OnDurationUs == 50 && camera.OnDurationUs + camera.OffDurationUs == period, "IO0 PWM");
        Require(camera.OffsetUs == (block == 1 ? 0 : period), "PWM startup offset");
        var firstLaser = PwmSettings1.GetPayload(messages.Single(m => m.Address == PwmSettings1.Address));
        Require(firstLaser.OffsetUs == camera.OffsetUs + 15, "first laser delay");
        Require(laser.OffsetUs == camera.OffsetUs + period * block + 15 && laser.OnDurationUs == period * block
            && laser.OnDurationUs + laser.OffDurationUs == 5 * period * block, "laser PWM");
        return rig;
    }

    // Read two independent output branches and reopen every TIFF directory.
    // Each one-pixel test image contains the input camera counter.
    static void VerifyFiles(List<HsfpFrame> matched, string directory)
    {
        Directory.CreateDirectory(directory);
        var pixel = Marshal.AllocHGlobal(4);
        try
        {
            foreach (var group in matched.GroupBy(f => f.Channel))
            using (var tiff = new TiffWriter.TiffStackWriter(Path.Combine(directory, "channel_" + group.Key, "frame_0000.tiff"),
                true, Compression.LZW, false, null))
                foreach (var frame in group)
                {
                    if (frame.Image != null) { tiff.WriteFrame(frame.Image, true); continue; }
                    Marshal.WriteInt32(pixel, checked((int)frame.FrameCounter));
                    tiff.WritePixels(2, 1, 1, IplDepth.U16, 4, pixel, true);
                }
        }
        finally { Marshal.FreeHGlobal(pixel); }
        var csv = Path.Combine(directory, "frame_metadata.csv");
        var frames = new Subject<HsfpFrame>();
        using (var writer = new StreamWriter(csv))
        using (new CreateHsfpFrameMetadata().Process(frames).Subscribe(r => writer.WriteLine(
            "{0},{1},{2:R},{3:R},{4},{5},{6},{7}", r.FrameCounter, r.FrameIndex, r.Timestamp, r.Seconds,
            r.Channel, r.ChannelFrameCounter, r.TriggerIndex, r.Slot)))
        {
            writer.WriteLine("FrameCounter,FrameIndex,Timestamp,Seconds,Channel,ChannelFrameCounter,TriggerIndex,Slot");
            foreach (var f in matched) frames.OnNext(f);
        }
        foreach (var group in File.ReadLines(csv).Skip(1).Select(l => l.Split(',')).GroupBy(r => r[4]))
        using (var tiff = Tiff.Open(Path.Combine(directory, "channel_" + group.Key, "frame_0000.tiff"), "r"))
        {
            var bytes = new byte[4];
            int page = 0;
            foreach (var row in group)
            {
                Require(int.Parse(row[5]) == page++, "CSV page index");
                Require(tiff.ReadScanline(bytes, 0) && BitConverter.ToInt32(bytes, 0) == int.Parse(row[0]), "TIFF pixels");
                Require(tiff.ReadDirectory() == (page < group.Count()), "TIFF page count");
            }
        }
    }

    static void Replay(AindPhysioHsfpRig rig, List<double> io, List<Tuple<double,int>> edges,
        List<Frame> frames, int hole, string output, bool ambiguous = false)
    {
        var state = new HsfpFrameAlignment(rig);
        var result = new List<HsfpFrame>();
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            foreach (var f in frames)
            {
                f.Image = new IplImage(new Size(2, 1), IplDepth.U16, 1);
                Marshal.WriteInt32(f.Image.ImageData, checked((int)f.FrameCounter));
            }
        var origin = io[0] - frames[0].Timestamp;
        // The legacy recording predates isolated markers. Its finite train spans
        // both endpoints, ruling out a leading or trailing one-period slip.
        Require(Math.Abs(io.Last() - frames.Last().Timestamp - origin) < rig.Timing.FramePeriodUs * 0.3e-6, "end anchors");
        foreach (double lead in rig.Timing.FramesPerLightSource == 1 ? new[] { 0.15, 0.10 } : new[] { 0.35, 0.30, 0.20 })
        {
            state.Edge(io[0] - lead, 1);
            state.Camera(new Frame { Timestamp = io[0] - lead - origin });
            result.AddRange(state.Drain());
        }
        int e = 0;
        foreach (var f in frames)
        {
            // Deliver the camera first, with register 37 delayed by three periods.
            state.Camera(f);
            result.AddRange(state.Drain());
            while (e < edges.Count && edges[e].Item1 <= f.Timestamp + origin - 3e-6 * rig.Timing.FramePeriodUs)
            {
                state.Edge(edges[e].Item1, edges[e].Item2);
                result.AddRange(state.Drain());
                e++;
            }
        }
        foreach (var edge in edges.Skip(e))
        {
            state.Edge(edge.Item1, edge.Item2);
            result.AddRange(state.Drain());
        }
        state.Finish();
        result.AddRange(state.Drain());
        Require(!ambiguous, "accepted ambiguous camera alignment");
        Require(result.Count == frames.Count, "frame count");
        for (int i = 0; i < result.Count; i++)
        {
            int k = i + (hole >= 0 && i >= hole ? 1 : 0);
            var r = result[i];
            Require(r.IsTransitionFrame == (rig.Timing.FramesPerLightSource > 1 && k % rig.Timing.FramesPerLightSource == 0), "preview transition flag at " + i);
            Require(r.FrameCounter == (long)frames[i].FrameCounter && r.Timestamp == frames[i].Timestamp, "camera fields");
            Require(r.Seconds == io[k] && r.TriggerIndex == k && r.Slot == k % rig.Timing.FramesPerLightSource
                && r.Channel == 1 + k / rig.Timing.FramesPerLightSource % 5, "incorrect match at " + i);
        }
        VerifyFiles(result, output);
        foreach (var f in frames) if (f.Image != null) f.Image.Dispose();
        Console.WriteLine("{0} IO0 edges, {1} matching CSV rows and TIFF pages, hole {2}", io.Count, result.Count, hole);
    }

    static void Synthetic(int period, int block, bool ambiguous, string output)
    {
        var rig = Rig(period, block);
        var io = new List<double>();
        var edges = new List<Tuple<double,int>>();
        var frames = new List<Frame>();
        for (int i = 0; i < 105; i++)
        {
            double t = 10 + i * period * 1e-6;
            double tick = Math.Floor(t * 31250) / 31250;
            io.Add(tick);
            edges.Add(Tuple.Create(tick, 1));
            if (i % block == 0) edges.Add(Tuple.Create(Math.Floor((t + 15e-6) * 31250) / 31250, 2 << (i / block % 5)));
            if (i != 8) frames.Add(new Frame { FrameCounter = (ulong)frames.Count,
                Timestamp = t - 8 - (ambiguous && i == 9 ? 0.5e-6 * period : 0) });
        }
        Replay(rig, io, edges, frames, 8, output, ambiguous);
    }

    static void Bench(string directory, string output)
    {
        var edges = new List<Tuple<double,int>>();
        using (var file = File.OpenRead(Path.Combine(directory, "Cuttlefish.harp", "Cuttlefish_37.bin")))
        using (var reader = new BinaryReader(file))
            while (file.Position < file.Length)
            {
                var msg = reader.ReadBytes(13);
                Require(msg.Length == 13 && msg[0] == 3 && msg[1] == 11 && msg[2] == 37, "register 37 format");
                edges.Add(Tuple.Create(BitConverter.ToUInt32(msg, 5) + BitConverter.ToUInt16(msg, 9) * 32e-6, (int)msg[11]));
            }
        var io = edges.Where(x => (x.Item2 & 1) != 0).Select(x => x.Item1).ToList();
        var frames = File.ReadLines(Path.Combine(directory, "frame_metadata.csv")).Skip(1).Select(l => l.Split(','))
            .Select(r => new Frame { FrameCounter = ulong.Parse(r[0]), Timestamp = double.Parse(r[1]) }).ToList();
        Require(io.Count == 12141 && frames.Count == 12140, "recording 2 counts");
        Replay(Rig(517, 7), io, edges, frames, 5606, output);
    }

    static void CheckCalibrationAndBoundary()
    {
        var badClock = new HsfpFrameAlignment(Rig(576, 1));
        badClock.Edge(10, 1);
        badClock.Edge(10.05, 1);
        badClock.Camera(new Frame { Timestamp = 0 });
        badClock.Camera(new Frame { Timestamp = 0.050576 });
        try { badClock.Drain(); throw new Exception("accepted inconsistent clock markers"); }
        catch (InvalidOperationException e) when (e.Message.Contains("camera/IO0 intervals disagree"))
        {
            Require(e.Message.Contains("DCAM minus IO0 576.0 us (limit < 172.8 us)"), "missing calibration evidence");
        }
        var badSpacing = new HsfpFrameAlignment(Rig(576, 1));
        badSpacing.Edge(10, 1);
        badSpacing.Edge(10.1, 1);
        badSpacing.Camera(new Frame { Timestamp = 0 });
        badSpacing.Camera(new Frame { Timestamp = 0.1 });
        try { badSpacing.Drain(); throw new Exception("accepted irregular IO0 marker spacing"); }
        catch (InvalidOperationException e) when (e.Message.Contains("IO0 marker spacing outside startup window")) { }
        var boundary = new HsfpFrameAlignment(Rig(576, 7));
        boundary.Edge(10, 1);
        boundary.Edge(10.05, 1);
        boundary.Edge(10.15, 1);
        boundary.Edge(10.35, 1 | 2);
        boundary.Edge(10.350032, 4);
        boundary.Edge(10.350576, 1);
        try { boundary.Drain(); throw new Exception("accepted conflicting laser boundaries"); }
        catch (InvalidOperationException e) when (e.Message.Contains("ambiguous laser boundary")) { }
    }

    static void CheckFastStartupCommands()
    {
        using (var starts = new Subject<System.Reactive.Unit>())
        using (var stops = new Subject<System.Reactive.Unit>())
        using (var counters = new Subject<ulong>())
        using (var third = new ManualResetEventSlim())
        using (var pwm = new ManualResetEventSlim())
        {
            int rises = 0;
            var generator = new StartHsfpSequence { Rig = Rig(576, 7) };
            using (generator.Process(starts, stops, counters).Subscribe(command =>
            {
                if (command.Address == PinSet.Address && Interlocked.Increment(ref rises) == 3) third.Set();
                if (command.Address == PwmState.Address && PwmState.GetPayload(command) == EnableFlag.Enabled) pwm.Set();
            }))
            {
                starts.OnNext(System.Reactive.Unit.Default);
                Require(third.Wait(2000), "missing third IO0 marker");
                counters.OnNext(0);
                Require(!pwm.Wait(300), "PWM started with only one camera timestamp");
                counters.OnNext(1);
                Require(pwm.Wait(1000) && rises == 3, "PWM did not start after clock markers");
            }
        }
    }

    static void CheckPrimedReadout()
    {
        // Rig observation: no frame on the first edge. Replay the measured
        // 59.040 and 115.104 ms intervals with the third edge now laser-off.
        var state = new HsfpFrameAlignment(Rig(576, 7));
        double prime = 2226146.700064, second = 2226146.759104, third = 2226146.874208;
        state.Edge(prime, 1);
        state.Edge(second, 1);
        state.Camera(new Frame { FrameCounter = 0, Timestamp = 0 });
        state.Camera(new Frame { FrameCounter = 1, Timestamp = 0.11510896682739258 });
        Require(state.Drain().Count == 0, "late marker leaked a frame");
        state.Edge(third, 1);
        Require(state.Drain().Count == 0, "priming frame routed to TIFF");
        double t = third + 0.2;
        state.Edge(t, 3);
        state.Camera(new Frame { FrameCounter = 2, Timestamp = t - second });
        state.Finish();
        var output = state.Drain().Single();
        Require(output.TriggerIndex == 0 && output.Slot == 0 && output.Seconds == t
            && output.FrameCounter == 2, "first periodic exposure lost after priming");

        var ambiguous = new HsfpFrameAlignment(Rig(576, 7));
        ambiguous.Edge(10, 1);
        ambiguous.Edge(10.05, 1);
        ambiguous.Edge(10.10, 1);
        ambiguous.Camera(new Frame { Timestamp = 0 });
        ambiguous.Camera(new Frame { Timestamp = 0.05 });
        try { ambiguous.Drain(); throw new Exception("accepted ambiguous marker pairs"); }
        catch (InvalidOperationException e) when (e.Message.Contains("ambiguous clock calibration")) { }
    }

    static void CheckLiveOperator()
    {
        using (var camera = new Subject<Frame>())
        using (var harp = new Subject<HarpMessage>())
        using (var stops = new Subject<System.Reactive.Unit>())
        using (var drained = new ManualResetEventSlim())
        {
            var result = new List<HsfpFrame>();
            Exception error = null;
            var matcher = new MatchHsfpFrames { Rig = Rig(576, 7) };
            using (matcher.Process(camera, harp, stops).Subscribe(result.Add, e => { error = e; drained.Set(); }, drained.Set))
            {
                Action<double,int> edge = (t, mask) => harp.OnNext(
                    RisingEdgeEvents.FromPayload(t, MessageType.Event, (Pins)mask));
                foreach (double t in new[] { 1.0, 1.05, 1.15 })
                {
                    camera.OnNext(new Frame { Timestamp = t });
                    edge(t + 8, 1);
                }
                // First periodic trigger has no exposure. Both clocks are anchored by the pilots.
                for (int i = 0; i < 7; i++)
                {
                    double t = 1.35 + i * 576e-6;
                    if (i != 0) camera.OnNext(new Frame { FrameCounter = (ulong)i, Timestamp = t });
                    edge(t + 8, i == 0 ? 3 : 1);
                }
                stops.OnNext(System.Reactive.Unit.Default);
                stops.OnCompleted();
                harp.OnNext(PwmState.FromPayload(9.4, MessageType.Write, EnableFlag.Disabled));
                harp.OnCompleted();
                camera.OnCompleted();
                Require(drained.Wait(3000), "stop drain timed out");
                if (error != null) throw error;
                Require(result.Select(r => r.Slot).SequenceEqual(Enumerable.Range(1, 6)), "leading hole or tail drain");
            }
        }
    }

    static void CheckCuttlefishPort()
    {
        var ports = new Subject<string>();
        var attempts = new List<string>();
        Exception reported = null;
        using (OpenHsfpCuttlefish.Connect(ports, port =>
        {
            attempts.Add(port);
            throw new ArgumentException("test serial error");
        }).Subscribe(_ => { }, error => reported = error))
        {
            Require(attempts.Count == 0, "device opened before rig port arrived");
            ports.OnNext("COM9");
            Require(attempts.SequenceEqual(new[] { "COM9" }), "wrong cuTTLefish port");
            Require(reported != null && reported.Message.Contains("cuTTLefish on COM9: test serial error")
                && reported.InnerException is ArgumentException, "missing port-specific exception");
        }
    }

    static void CheckCalibrationDropCount()
    {
        var counters = new Subject<ulong>();
        var matched = new Subject<HsfpFrame>();
        HsfpHealth latest = null;
        using (new ComputeAcquisitionHealth().Process(matched, counters).Subscribe(h => latest = h))
        {
            for (int start = 0; start < 4; start++)
            {
                int first = start * 3;
                counters.OnNext((ulong)first);
                counters.OnNext((ulong)(first + 1));
                counters.OnNext((ulong)(first + 2));
                matched.OnNext(new HsfpFrame(null, 1, 0, first + 2, 0, start, 0, 0));
            }
            Require(latest.Frames == 4 && latest.DroppedFrames == 0, "calibration counted as camera loss");
            counters.OnNext(13);
            matched.OnNext(new HsfpFrame(null, 1, 0, 13, 0, 4, 1, 0));
            Require(latest.DroppedFrames == 1, "raw camera counter gap missed");
        }
    }

    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string output = Path.Combine(Path.GetTempPath(), "hsfp-replay-" + Guid.NewGuid());
        CheckCalibrationDropCount();
        CheckCuttlefishPort();
        CheckCalibrationAndBoundary();
        CheckFastStartupCommands();
        CheckPrimedReadout();
        CheckLiveOperator();
        Synthetic(6667, 1, false, Path.Combine(output, "single"));
        Synthetic(576, 7, false, Path.Combine(output, "seven"));
        try { Synthetic(576, 7, true, output); }
        catch (InvalidOperationException e) when (e.Message.Contains("ambiguous or absent IO0")) { Console.WriteLine(e.Message); }
        var rig = Rig(576, 7);
        string diagnostic = null;
        var accepted = ValidateHsfpRigTiming.Check(Observable.Return(rig), m => diagnostic = m).Wait();
        Require(accepted == rig && diagnostic == null, "equal width must pass the startup gate");
        rig.Timing.LightSourceOnDurationUs++;
        bool published = false;
        Exception rejection = null;
        ValidateHsfpRigTiming.Check(Observable.Return(rig), m => diagnostic = m)
            .Subscribe(_ => published = true, e => rejection = e);
        Require(!published && rejection is ArgumentException &&
            diagnostic == "Requested laser width 4033 µs exceeds maximum 4032 µs.",
            "invalid rig must show both widths and stop before publication");
        try { CreateCuttlefishConfiguration.CreateMessages(rig); throw new Exception("accepted overlong pulse"); }
        catch (ArgumentException e) when (e.Message.Contains("4033 µs exceeds maximum 4032 µs")) { Console.WriteLine(e.Message); }
        if (args.Length == 1) Bench(args[0], Path.Combine(output, "recording2"));
        Console.WriteLine(output);
    }
}
