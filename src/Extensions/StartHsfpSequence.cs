using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Xml.Serialization;
using AllenNeuralDynamics.Cuttlefish;
using Bonsai;
using Bonsai.Harp;

[Combinator]
public class StartHsfpSequence
{
    [XmlIgnore]
    public AindPhysiologyHsfp.AindPhysioHsfpRig Rig { get; set; }

    // Leave at least two frame periods between markers even for slower camera profiles.
    internal static TimeSpan MarkerSpacing(double periodSeconds)
    {
        return TimeSpan.FromSeconds(Math.Max(0.05, 2 * periodSeconds));
    }

    // Two isolated IO0 exposures identify the camera clock origin even if the
    // camera misses the first exposure of the periodic train. No laser is fired.
    static IObservable<HarpMessage> Marker(TimeSpan wait)
    {
        return Observable.Timer(wait).SelectMany(_ =>
            new[] { PinSet.FromPayload(MessageType.Write, Pins.Pin0),
                    PinClear.FromPayload(MessageType.Write, Pins.Pin0) }.ToObservable());
    }

    public IObservable<HarpMessage> Process(IObservable<Unit> starts, IObservable<Unit> stops)
    {
        var start = starts.Select(_ =>
        {
            var spacing = MarkerSpacing(Rig.Timing.FramePeriodUs / 1e6);
            return Marker(TimeSpan.FromMilliseconds(100)).Concat(Marker(spacing)).Concat(
                Observable.Timer(spacing + spacing).Select(t =>
                    PwmState.FromPayload(MessageType.Write, EnableFlag.Enabled)));
        });
        var stop = stops.Select(_ => new[] {
            PwmState.FromPayload(MessageType.Write, EnableFlag.Disabled),
            PinClear.FromPayload(MessageType.Write, Pins.Pin0)
        }.ToObservable());
        return start.Merge(stop).Switch();
    }
}
