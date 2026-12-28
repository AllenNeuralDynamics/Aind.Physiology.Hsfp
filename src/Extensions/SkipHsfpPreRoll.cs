using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reactive.Linq;
using System.Threading;
using System.Xml.Serialization;
using AllenNeuralDynamics.Cuttlefish;
using Bonsai;
using Bonsai.Harp;

[Combinator]
[Description("Starts frame saving at the verified first laser boundary after one complete cycle of pre-roll.")]
public class SkipHsfpPreRoll
{
    // Comparing two quantized timestamps allows up to two Harp ticks of tolerance.
    const double HarpTimingTolerance = 64.001e-6;

    [XmlIgnore]
    [Description("The rig whose timing and laser order determine the pre-roll cycle.")]
    public AindPhysiologyHsfp.AindPhysioHsfpRig Rig { get; set; }

    public IObservable<HsfpFrame> Process(IObservable<HsfpFrame> source, IObservable<HarpMessage> messages)
    {
        return Observable.Create<HsfpFrame>(observer =>
        {
            var channels = HsfpChannels.Get(Rig);
            var period = Rig.Timing.FramePeriodUs / 1e6;
            var laserDelay = Rig.Timing.LightSourceDelayUs / 1e6;
            var firstChannel = channels[0].Channel; // 405 nm on the HSFP rig.
            var firstLaserPin = (Pins)(1 << firstChannel);
            var boundary = channels.Count * HsfpTriggerSchedule.FramesPerLightSource;
            var pending = new List<HsfpFrame>();
            var cameraEdges = new List<double>(boundary + 1);
            var firstLaserEdges = new List<double>(2);
            var finished = false;
            var saving = false;

            Action<string> reject = reason =>
            {
                Volatile.Write(ref finished, true);
                pending.Clear();
                Console.Error.WriteLine("HSFP pre-roll could not verify the second cycle boundary. Frame saving did not start. " + reason);
            };

            var edges = messages
                .Where(message => !Volatile.Read(ref finished)
                    && message.Address == TimestampedRisingEdgeEvents.Address
                    && message.MessageType == MessageType.Event)
                .Select(TimestampedRisingEdgeEvents.GetPayload)
                .Where(edge => (edge.Value & (Pins.Pin0 | firstLaserPin)) != 0)
                .Select(edge => Tuple.Create((HsfpFrame)null, edge.Value, edge.Seconds));
            var samples = edges.Merge(source.Select(frame => Tuple.Create(frame, (Pins)0, 0.0)));

            // Merge serializes the camera and Harp callbacks. Keep the boundary frame if the laser event
            // arrives after it, so both writers can still start with slot 1.
            return samples.Subscribe(sample =>
            {
                var frame = sample.Item1;
                if (finished)
                {
                    if (saving && frame != null) observer.OnNext(frame);
                    return;
                }

                if (frame != null) pending.Add(frame);
                else
                {
                    if ((sample.Item2 & Pins.Pin0) != 0) cameraEdges.Add(sample.Item3);
                    if ((sample.Item2 & firstLaserPin) != 0 && firstLaserEdges.Count < 2)
                        firstLaserEdges.Add(sample.Item3);
                }

                if (pending.Count > 2 * boundary + 1 || cameraEdges.Count > 2 * boundary + 1)
                {
                    reject("The camera frames and trigger events did not arrive together during pre-roll.");
                    return;
                }
                if (pending.Count <= boundary || cameraEdges.Count <= boundary || firstLaserEdges.Count < 2)
                    return;

                if (Math.Abs(firstLaserEdges[0] - cameraEdges[0] - laserDelay) > HarpTimingTolerance
                    || Math.Abs(firstLaserEdges[1] - cameraEdges[boundary] - laserDelay) > HarpTimingTolerance
                    || pending[boundary].Channel != firstChannel || !pending[boundary].IsTransitionFrame)
                {
                    reject("The first laser edges did not line up with the first and second cycle starts.");
                    return;
                }

                var first = pending[0];
                for (var i = 0; i <= boundary; i++)
                {
                    var candidate = pending[i];
                    var harpElapsed = cameraEdges[i] - cameraEdges[0];
                    var cameraElapsed = candidate.Timestamp - first.Timestamp;
                    // The camera clock is independent. Reject matches approaching the midpoint
                    // between triggers, including a missed exposure without a counter gap.
                    if (candidate.FrameCounter - first.FrameCounter != i
                        || !(Math.Abs(harpElapsed - i * period) <= HarpTimingTolerance)
                        || !(Math.Abs(candidate.Seconds - cameraEdges[i]) <= HarpTimingTolerance)
                        || !(Math.Abs(cameraElapsed - harpElapsed) < period / 2)
                        || (i > 0 && candidate.Timestamp <= pending[i - 1].Timestamp))
                    {
                        reject("Camera counters or timestamps did not match the Harp triggers during pre-roll.");
                        return;
                    }
                }

                saving = true;
                Volatile.Write(ref finished, true);
                Console.WriteLine("HSFP pre-roll verified: saving from camera counter {0}, Harp trigger {1:F6} s.",
                    pending[boundary].FrameCounter, cameraEdges[boundary]);
                for (var i = boundary; i < pending.Count; i++) observer.OnNext(pending[i]);
                pending.Clear();
            }, observer.OnError, observer.OnCompleted);
        });
    }
}
