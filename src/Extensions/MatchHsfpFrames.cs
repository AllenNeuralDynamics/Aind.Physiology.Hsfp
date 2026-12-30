using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Xml.Serialization;
using AllenNeuralDynamics.Cuttlefish;
using AllenNeuralDynamics.HamamatsuCamera.Models;
using Bonsai;
using Bonsai.Harp;

[Combinator]
public class MatchHsfpFrames
{
    [XmlIgnore]
    public AindPhysiologyHsfp.AindPhysioHsfpRig Rig { get; set; }

    public IObservable<HsfpFrame> Process(IObservable<Frame> frames, IObservable<HarpMessage> messages,
        IObservable<System.Reactive.Unit> stops)
    {
        return Observable.Defer(() =>
        {
            var state = new HsfpFrameAlignment(Rig);
            var edges = messages.Where(m => m.MessageType == MessageType.Event && m.Address == RisingEdgeEvents.Address)
                .Select(TimestampedRisingEdgeEvents.GetPayload)
                .Select(e => (Action)(() => state.Edge(e.Seconds, (int)e.Value)));
            bool stopped = false;
            var ack = messages.Where(m => m.MessageType == MessageType.Write && m.Address == PwmState.Address
                && PwmState.GetPayload(m) == EnableFlag.Disabled).Select(_ => (Action)(() => stopped = true));
            // StopAcquisition replays its previous value on subscription. Arm the
            // drain after the first new edge. Its deadline precedes StopLogging.
            var finish = stops.SkipUntil(edges).Take(1).Delay(TimeSpan.FromMilliseconds(350))
                .Select(_ => (Action)(() =>
                {
                    if (!stopped) throw new InvalidOperationException("HSFP stop: missing PWM-off acknowledgement before logger closure.");
                    state.Finish();
                }));
            var aligned = edges.Merge(frames.Select(f => (Action)(() => state.Camera(f)))).Merge(ack).Merge(finish)
                .SelectMany(update => { update(); return state.Drain(); });
            // An independent timer can report even when both input streams go quiet.
            return Observable.Using(
                () => Observable.Interval(TimeSpan.FromSeconds(1)).Take(3)
                    .Subscribe(t => state.ReportStartup(t + 1)),
                timer => aligned);
        });
    }
}

internal sealed class HsfpFrameAlignment
{
    // Harp reports whole 32 us ticks. Allow two ticks between independently reported edges.
    const double BoundaryTolerance = 64.001e-6;
    const int MaxPending = 512;
    readonly double period, delay, markerSpacing;
    readonly int length, markerCount;
    readonly Dictionary<int, int> channels;
    readonly List<Frame> frames = new List<Frame>();
    readonly Queue<double> triggers = new Queue<double>();
    readonly Queue<Tuple<double, int>> lasers = new Queue<Tuple<double, int>>();
    readonly List<Trigger> ready = new List<Trigger>();
    readonly Stopwatch startup = Stopwatch.StartNew();
    readonly List<double> markers = new List<double>();
    double lastEdge = double.NegativeInfinity, lastTrigger = double.NaN;
    double lastCamera = double.NegativeInfinity, offset, lastAnchor;
    bool calibrated, finished;
    int channel, slot;
    long triggerIndex;

    int periodicEdges, rawFrames, matchedFrames;

    public void ReportStartup(long second)
    {
        Console.WriteLine("HSFP startup +{0}s: periodic IO0={1}, raw camera frames (including markers)={2}, matched frames={3}",
            second, Volatile.Read(ref periodicEdges), Volatile.Read(ref rawFrames), Volatile.Read(ref matchedFrames));
    }

    struct Trigger
    {
        public double Seconds;
        public int Channel, Slot;
        public long Index;
    }

    public HsfpFrameAlignment(AindPhysiologyHsfp.AindPhysioHsfpRig rig)
    {
        period = rig.Timing.FramePeriodUs / 1e6;
        markerSpacing = StartHsfpSequence.MarkerSpacing(period).TotalSeconds;
        delay = rig.Timing.LightSourceDelayUs / 1e6;
        length = rig.Timing.FramesPerLightSource;
        markerCount = length == 1 ? 2 : 3;
        channels = HsfpChannels.Get(rig).ToDictionary(c => c.Channel, c => c.Index);
    }

    Exception Error(string reason)
    {
        return new InvalidOperationException(string.Format(
            "HSFP alignment at IO0 index {0}, Harp {1:R} s: {2}. Inspect Cuttlefish register 37 and camera metadata.",
            ready.Count == 0 ? triggerIndex : ready[0].Index, lastEdge, reason));
    }

    public void Camera(Frame f)
    {
        if (finished || !(f.Timestamp > lastCamera) || double.IsInfinity(f.Timestamp))
            throw Error("late, duplicate or non-monotone camera timestamp " + f.Timestamp);
        if (!calibrated && frames.Count < markerCount)
            Console.WriteLine("HSFP preview/calibration input: camera counter {0}, DCAM {1:R} s, arrival +{2:F1} ms",
                f.FrameCounter, f.Timestamp, startup.Elapsed.TotalMilliseconds);
        Interlocked.Increment(ref rawFrames);
        lastCamera = f.Timestamp;
        frames.Add(f);
    }

    public void Edge(double seconds, int pins)
    {
        if (finished || seconds < lastEdge) throw Error("late or out-of-order Harp edge");
        lastEdge = seconds;
        if (markers.Count < markerCount)
        {
            if (pins != 1) throw Error("missing isolated IO0 clock marker");
            markers.Add(seconds);
            Console.WriteLine("HSFP clock marker {0}: IO0 {1:R} s, arrival +{2:F1} ms",
                markers.Count, seconds, startup.Elapsed.TotalMilliseconds);
            return;
        }
        if ((pins & 1) != 0)
        {
            if (!double.IsNaN(lastTrigger) && Math.Abs(seconds - lastTrigger - period) > BoundaryTolerance)
                throw Error("missing or irregular IO0 edge");
            if (double.IsNaN(lastTrigger) && seconds - markers[markerCount - 1] < markerSpacing * (markerCount == 3 ? 3 : 1.5))
                throw Error("periodic train overlaps clock calibration");
            if (double.IsNaN(lastTrigger))
                Console.WriteLine("HSFP periodic IO0 start: {0:R} s, arrival +{1:F1} ms", seconds, startup.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref periodicEdges);
            lastTrigger = seconds;
            triggers.Enqueue(seconds);
        }
        var laser = pins & ~1;
        if (laser == 0) return;
        foreach (var pin in channels.Keys)
            if (laser == 1 << pin) { lasers.Enqueue(Tuple.Create(seconds - delay, pin)); return; }
        throw Error("ambiguous or unconfigured laser mask " + laser);
    }

    void ResolveBoundaries()
    {
        while (triggers.Count > 0)
        {
            var t = triggers.Peek();
            if (!finished && lastEdge <= t + delay + 2 * BoundaryTolerance) break;
            triggers.Dequeue();
            if (lasers.Count > 0 && lasers.Peek().Item1 < t - BoundaryTolerance)
                throw Error("laser edge without a corresponding IO0");
            if (lasers.Count > 0 && lasers.Peek().Item1 <= t + BoundaryTolerance)
            {
                var laser = lasers.Dequeue();
                if ((triggers.Count > 0 && Math.Abs(laser.Item1 - triggers.Peek()) <= BoundaryTolerance)
                    || (lasers.Count > 0 && lasers.Peek().Item1 <= t + BoundaryTolerance))
                    throw Error("ambiguous laser boundary");
                if (channel != 0 && slot != length) throw Error("laser block ended at slot count " + slot);
                channel = laser.Item2;
                slot = 0;
            }
            if (channel == 0 || slot == length) throw Error("expected laser boundary missing");
            ready.Add(new Trigger { Seconds = t, Channel = channel, Slot = slot++, Index = triggerIndex++ });
        }
        if (finished && lasers.Count != 0) throw Error("unmatched laser edge at stop");
    }

    void Calibrate()
    {
        if (markers.Count < markerCount || frames.Count < 2) return;
        var tolerance = Math.Min(0.001, period * 0.3);
        int frame = 0;
        double expectedInterval = markerSpacing;
        if (markerCount == 3)
        {
            double a = markers[1] - markers[0], b = markers[2] - markers[1];
            double cameraInterval = frames[1].Timestamp - frames[0].Timestamp;
            bool firstPair = Math.Abs(cameraInterval - a) < tolerance;
            bool lastPair = Math.Abs(cameraInterval - b) < tolerance;
            if (a < markerSpacing * 0.5 || a > markerSpacing * 1.8 || b <= a + 2 * tolerance ||
                firstPair == lastPair)
                throw Error(string.Format(CultureInfo.InvariantCulture,
                    "ambiguous clock calibration: IO0 intervals {0:F1}, {1:F1} us; DCAM {2:F1} us; limit {3:F1} us",
                    a * 1e6, b * 1e6, cameraInterval * 1e6, tolerance * 1e6));
            // In both cases the clock fit uses the final two laser-off edges.
            // Consume frame 0 as a priming exposure only when it matches the first pair.
            frame = firstPair ? 1 : 0;
            if (frames.Count < frame + 2) return;
            expectedInterval *= 2;
        }
        var interval = markers[markerCount - 1] - markers[markerCount - 2];
        var first = markers[markerCount - 2] - frames[frame].Timestamp;
        var second = markers[markerCount - 1] - frames[frame + 1].Timestamp;
        bool spacingValid = interval >= expectedInterval * 0.5 && interval <= expectedInterval * 1.8;
        if (!spacingValid || Math.Abs(first - second) >= tolerance)
        {
            string detail = string.Format(CultureInfo.InvariantCulture,
                "ambiguous clock calibration: {0}. IO0 interval {1:F1} us (allowed {2:F1} to {3:F1}); " +
                "DCAM interval {4:F1} us (counters {5}, {6}); DCAM minus IO0 {7:F1} us (limit < {8:F1} us). " +
                "First periodic IO0 received: {9}",
                spacingValid ? "camera/IO0 intervals disagree" : "IO0 marker spacing outside startup window",
                interval * 1e6, expectedInterval * 0.5e6, expectedInterval * 1.8e6,
                (frames[frame + 1].Timestamp - frames[frame].Timestamp) * 1e6, frames[frame].FrameCounter, frames[frame + 1].FrameCounter,
                (first - second) * 1e6, tolerance * 1e6, double.IsNaN(lastTrigger) ? "no" : "yes");
            Console.Error.WriteLine("HSFP " + detail);
            throw Error(detail);
        }
        offset = (first + second) / 2;
        lastAnchor = frames[frame + 1].Timestamp;
        frames.RemoveRange(0, frame + 2);
        calibrated = true;
        Console.WriteLine("HSFP camera + {0:R} s = Harp; marker residual {1:F1} us; {2} camera frames for {3} IO0 markers",
            offset, (first - second) * 1e6, frame + 2, markerCount);
    }

    double Residual(int frame, int edge)
    {
        return frames[frame].Timestamp + offset - ready[edge].Seconds;
    }

    bool Candidate(int frame, int edge)
    {
        double delta = Residual(frame, edge);
        if (Math.Abs(delta) <= period * 0.55) return true;
        // A late DCAM timestamp can land beyond the next trigger. In recording
        // 2 these samples are followed by a compressed inter-frame interval.
        return delta > 0 && delta < 1.5 * period && frame + 1 < frames.Count &&
            frames[frame + 1].Timestamp - frames[frame].Timestamp < 0.75 * period;
    }

    bool CanFollow(int edge, int lookahead)
    {
        // The earliest valid successor leaves every later option available.
        for (int frame = 1; frame < lookahead; frame++)
        {
            while (edge < ready.Count && !Candidate(frame, edge)) edge++;
            if (edge == ready.Count) return false;
            edge++;
        }
        return true;
    }

    void Match(List<HsfpFrame> output, bool track)
    {
        var f = frames[0];
        var e = ready[0];
        if (track)
        {
            // Follow slow relative drift only from a unique, tight match.
            offset -= Residual(0, 0) / 8;
            lastAnchor = f.Timestamp;
        }
        output.Add(new HsfpFrame(f.Image, e.Channel, channels[e.Channel], (long)f.FrameCounter,
            f.Timestamp, e.Seconds, e.Index, e.Slot, length));
        Interlocked.Increment(ref matchedFrames);
        ready.RemoveAt(0);
        frames.RemoveAt(0);
    }

    void Miss()
    {
        Console.Error.WriteLine("HSFP unmatched IO0 {0} at {1:R} s, channel {2} slot {3}",
            ready[0].Index, ready[0].Seconds, ready[0].Channel, ready[0].Slot);
        ready.RemoveAt(0);
    }

    public IList<HsfpFrame> Drain()
    {
        var output = new List<HsfpFrame>();
        if (!calibrated) Calibrate();
        ResolveBoundaries();
        while (calibrated && frames.Count > 0 && ready.Count > 0)
        {
            // Wait until both streams cover the candidate interval. Harp can lag DCAM.
            int lookahead = 0;
            while (lookahead < Math.Min(frames.Count, 8) && (finished ||
                (lookahead + 1 < frames.Count && ready[ready.Count - 1].Seconds >=
                    frames[lookahead].Timestamp + offset + period * 0.55))) lookahead++;
            if (lookahead == 0) break;
            if ((frames[0].Timestamp - lastAnchor) * 0.0002 >= period * 0.25)
                throw Error("clock uncertainty across the gap reaches a quarter period");
            int unique = -1;
            for (int edge = 0; edge < ready.Count; edge++)
            {
                if (Residual(0, edge) < -0.55 * period) break;
                if (!Candidate(0, edge) || !CanFollow(edge + 1, lookahead)) continue;
                if (unique >= 0) { unique = -2; break; }
                unique = edge;
            }
            if (unique == -2 && !finished && lookahead < 8) break;
            if (unique < 0) throw Error("ambiguous or absent IO0 match for camera counter " + frames[0].FrameCounter);
            for (int i = 0; i < unique; i++) Miss();
            Match(output, Math.Abs(Residual(0, 0)) < period * 0.30);
        }
        if (finished)
        {
            if (!calibrated && triggerIndex == 0 && frames.Count <= markerCount) frames.Clear(); // cancelled during markers
            if (!calibrated && triggerIndex != 0) throw Error("clock calibration incomplete at stop");
            if (frames.Count != 0) throw Error("unmatched camera frame at stop");
            while (ready.Count > 0) Miss();
        }
        if (frames.Count > MaxPending || ready.Count > MaxPending || triggers.Count > MaxPending || lasers.Count > MaxPending)
            throw Error("unresolved alignment exceeded pending buffer");
        return output;
    }

    public void Finish() { finished = true; }
}
