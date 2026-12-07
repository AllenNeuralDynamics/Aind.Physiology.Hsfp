using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Disposables;
using System.Xml.Serialization;
using AllenNeuralDynamics.Cuttlefish;
using AllenNeuralDynamics.HamamatsuCamera.Models;
using Bonsai;
using OpenCV.Net;

/// <summary>A camera frame, tagged with the acquisition channel (light source) it was acquired under.</summary>
public class HsfpFrame
{
    public HsfpFrame(IplImage image, int channel, int index, long frameCounter, double timestamp, double seconds)
    {
        Image = image;
        Channel = channel;
        Index = index;
        FrameCounter = frameCounter;
        Timestamp = timestamp;
        Seconds = seconds;
    }

    /// <summary>Raw camera image.</summary>
    public IplImage Image { get; private set; }

    /// <summary>Acquisition channel: the cuTTLefish channel (1-7) of the light source.</summary>
    public int Channel { get; private set; }

    /// <summary>Position of the light source in the firing order (0 to L - 1), skipping unused channels.</summary>
    public int Index { get; private set; }

    /// <summary>Frame counter of the camera.</summary>
    public long FrameCounter { get; private set; }

    /// <summary>Timestamp of the camera.</summary>
    public double Timestamp { get; private set; }

    /// <summary>Harp time (s) of the light source trigger that the frame was acquired under.</summary>
    public double Seconds { get; private set; }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Tags each camera frame with its acquisition channel: the cuTTLefish channel of the light source in the rising-edge event paired with it.")]
public class ToHsfpFrame
{
    [XmlIgnore]
    [Description("The rig, whose channels define the light sources. Set via PropertyMapping.")]
    public AindPhysiologyHsfp.AindPhysioHsfpRig Rig { get; set; }

    public IObservable<HsfpFrame> Process(IObservable<Tuple<Frame, Tuple<Pins, double>>> source)
    {
        return source.Select(value =>
        {
            var frame = value.Item1;
            var pins = (int)value.Item2.Item1 & ~(1 << HsfpChannels.CameraChannel);
            if (pins == 0) throw new InvalidOperationException("Camera frame paired with an event that has no light source channel.");
            var channel = 1;
            while ((pins & (1 << channel)) == 0) channel++;
            var index = HsfpChannels.IndexOf(Rig, channel);
            if (index < 0)
            {
                throw new InvalidOperationException(string.Format("Camera frame paired with cuTTLefish channel {0}, which has no light source in the rig.", channel));
            }
            return new HsfpFrame(frame.Image, channel, index, (long)frame.FrameCounter, frame.Timestamp, value.Item2.Item2);
        });
    }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Aligns the first laser event of each trigger run with its camera frame. If the first laser event was missed, leading camera frames are discarded instead of being assigned the next channel.")]
public class AlignHsfpFrames
{
    public IObservable<Tuple<Frame, Tuple<Pins, double>>> Process(
        IObservable<Frame> frames,
        IObservable<Tuple<Pins, double>> events,
        IObservable<AindPhysiologyHsfp.AindPhysioHsfpRig> rigs)
    {
        return rigs.Select(rig => Observable.Create<Tuple<Frame, Tuple<Pins, double>>>(observer =>
        {
            var gate = new object();
            var pendingFrames = new Queue<Frame>();
            var pendingEvents = new Queue<Tuple<Pins, double>>();
            var channels = HsfpChannels.Get(rig);
            int? leadingFrames = null;
            Action drain = () =>
            {
                if (!leadingFrames.HasValue || pendingEvents.Count == 0) return;
                while (leadingFrames.Value > 0 && pendingFrames.Count > 0)
                {
                    pendingFrames.Dequeue();
                    leadingFrames--;
                }
                while (leadingFrames.Value == 0 && pendingFrames.Count > 0 && pendingEvents.Count > 0)
                    observer.OnNext(Tuple.Create(pendingFrames.Dequeue(), pendingEvents.Dequeue()));
            };
            var eventSub = events.Subscribe(value =>
            {
                lock (gate)
                {
                    if (!leadingFrames.HasValue)
                    {
                        var pins = (int)value.Item1;
                        var first = channels.FirstOrDefault(channel => (pins & (1 << channel.Channel)) != 0);
                        if (first == null)
                        {
                            observer.OnError(new InvalidOperationException("First laser event has no configured channel."));
                            return;
                        }
                        leadingFrames = first.Index;
                    }
                    pendingEvents.Enqueue(value);
                    drain();
                }
            }, observer.OnError);
            var frameSub = frames.Subscribe(frame =>
            {
                lock (gate)
                {
                    pendingFrames.Enqueue(frame);
                    drain();
                }
            }, observer.OnError);
            return new CompositeDisposable(eventSub, frameSub);
        })).Switch();
    }
}

/// <summary>Mean fluorescence of each ROI in one frame.</summary>
public class HsfpActivity
{
    public HsfpActivity(int channel, double seconds, int[] fiberNumbers, double[] values)
    {
        Channel = channel;
        Seconds = seconds;
        FiberNumbers = fiberNumbers;
        Values = values;
    }

    public int Channel { get; private set; }

    public double Seconds { get; private set; }

    /// <summary>Fiber number of each value.</summary>
    public int[] FiberNumbers { get; private set; }

    /// <summary>Mean pixel value inside each fiber's region, for this frame's channel.</summary>
    public double[] Values { get; private set; }
}

/// <summary>Helpers to read ROI regions from images.</summary>
static class HsfpRoi
{
    /// <summary>Region of a fiber for the light source at <paramref name="index"/> in the firing order, clipped to the image. Returns false if empty.</summary>
    public static bool TryGetRect(AindPhysiologyHsfp.FiberRoi roi, int index, Size imageSize, out Rect rect)
    {
        rect = default(Rect);
        if (roi == null || roi.Regions == null || roi.Regions.Count == 0) return false;
        var region = roi.Regions[Math.Max(0, Math.Min(index, roi.Regions.Count - 1))];
        var x0 = Math.Max(0, Math.Min(region.X, imageSize.Width));
        var y0 = Math.Max(0, Math.Min(region.Y, imageSize.Height));
        var x1 = Math.Max(x0, Math.Min(region.X + region.Width, imageSize.Width));
        var y1 = Math.Max(y0, Math.Min(region.Y + region.Height, imageSize.Height));
        rect = new Rect(x0, y0, x1 - x0, y1 - y0);
        return rect.Width > 0 && rect.Height > 0;
    }

    public static double Mean(IplImage image, Rect rect)
    {
        using (var sub = image.GetSubRect(rect))
        {
            return CV.Avg(sub).Val0;
        }
    }

    /// <summary>Mean of each column of the region, i.e. the emission spectrum along the sensor x axis.</summary>
    public static double[] ColumnMeans(IplImage image, Rect rect)
    {
        using (var sub = image.GetSubRect(rect))
        using (var reduced = new Mat(1, rect.Width, Depth.F64, 1))
        {
            CV.Reduce(sub, reduced, 0, ReduceOperation.Avg);
            var values = new double[rect.Width];
            for (int i = 0; i < values.Length; i++) values[i] = reduced.GetReal(i);
            return values;
        }
    }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Computes the mean fluorescence inside each enabled ROI of each frame, using the region of the frame's channel.")]
public class ComputeRoiActivity
{
    [XmlIgnore]
    [Description("The regions of interest. Set via PropertyMapping.")]
    public AindPhysiologyHsfp.RoiSettings RoiSettings { get; set; }

    public IObservable<HsfpActivity> Process(IObservable<HsfpFrame> source)
    {
        return source.Select(frame =>
        {
            var settings = RoiSettings;
            var rois = settings == null || settings.Rois == null
                ? new List<AindPhysiologyHsfp.FiberRoi>()
                : settings.Rois.Where(roi => roi.Enabled).ToList();
            var fibers = new int[rois.Count];
            var values = new double[rois.Count];
            for (int i = 0; i < rois.Count; i++)
            {
                Rect rect;
                fibers[i] = rois[i].FiberNumber;
                values[i] = HsfpRoi.TryGetRect(rois[i], frame.Index, frame.Image.Size, out rect)
                    ? HsfpRoi.Mean(frame.Image, rect)
                    : double.NaN;
            }
            return new HsfpActivity(frame.Channel, frame.Seconds, fibers, values);
        });
    }
}

/// <summary>Running health statistics of the acquisition.</summary>
public class HsfpHealth
{
    public double FrameRate { get; set; }

    public long Frames { get; set; }

    /// <summary>Frames missing from the camera frame counter.</summary>
    public long DroppedFrames { get; set; }

    /// <summary>Frames whose channel does not follow the previous one, i.e. frames assigned to the wrong light source.</summary>
    public long SequenceErrors { get; set; }

    /// <summary>Frames of each light source, in firing order (see <see cref="HsfpFrame.Index"/>).</summary>
    public long[] FramesPerChannel { get; set; }

    /// <summary>Frame rate (Hz) of each light source, in firing order (see <see cref="HsfpFrame.Index"/>).</summary>
    public double[] ChannelRates { get; set; }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Computes running health statistics of the acquisition: frame rate, dropped frames and channel sequence errors.")]
public class ComputeAcquisitionHealth
{
    public ComputeAcquisitionHealth()
    {
        Window = TimeSpan.FromSeconds(1);
    }

    [Description("Number of acquisition channels (light sources). Set via PropertyMapping from the rig.")]
    public int ChannelCount { get; set; }

    [XmlIgnore]
    [Description("Time window over which rates are computed.")]
    public TimeSpan Window { get; set; }

    [Browsable(false)]
    [XmlElement("Window")]
    public string WindowXml
    {
        get { return System.Xml.XmlConvert.ToString(Window); }
        set { Window = System.Xml.XmlConvert.ToTimeSpan(value); }
    }

    public IObservable<HsfpHealth> Process(IObservable<HsfpFrame> source)
    {
        return Observable.Defer(() =>
        {
            long frames = 0, dropped = 0, sequenceErrors = 0;
            long? lastCounter = null;
            int? lastChannel = null;
            var perChannel = new long[0];
            var recent = new Queue<Tuple<double, int>>();
            return source.Select(frame =>
            {
                var channelCount = Math.Max(ChannelCount, frame.Index + 1);
                if (perChannel.Length < channelCount) Array.Resize(ref perChannel, channelCount);
                frames++;
                perChannel[frame.Index]++;
                if (lastCounter.HasValue && frame.FrameCounter > lastCounter.Value + 1)
                {
                    dropped += frame.FrameCounter - lastCounter.Value - 1;
                }
                if (lastChannel.HasValue && frame.Index != (lastChannel.Value + 1) % channelCount)
                {
                    sequenceErrors++;
                }
                lastCounter = frame.FrameCounter;
                lastChannel = frame.Index;

                recent.Enqueue(Tuple.Create(frame.Seconds, frame.Index));
                var window = Window.TotalSeconds;
                while (recent.Count > 0 && recent.Peek().Item1 < frame.Seconds - window) recent.Dequeue();
                var span = recent.Count > 1 ? frame.Seconds - recent.Peek().Item1 : 0;
                var rates = new double[channelCount];
                if (span > 0)
                {
                    foreach (var item in recent) rates[item.Item2] += 1;
                    for (int i = 0; i < rates.Length; i++) rates[i] = (rates[i] - (i == recent.Peek().Item2 ? 1 : 0)) / span;
                }
                return new HsfpHealth
                {
                    FrameRate = span > 0 ? (recent.Count - 1) / span : 0,
                    Frames = frames,
                    DroppedFrames = dropped,
                    SequenceErrors = sequenceErrors,
                    FramesPerChannel = (long[])perChannel.Clone(),
                    ChannelRates = rates,
                };
            });
        });
    }
}
