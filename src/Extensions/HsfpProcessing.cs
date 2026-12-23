using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reactive.Linq;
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

    /// <summary>Harp time (s) of the light source trigger in single-frame mode. In block mode, scheduled camera trigger time anchored to the first IO0 edge.</summary>
    public double Seconds { get; private set; }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Tags camera frames with the light source channel from rising edges or from the camera counter in block mode.")]
public class ToHsfpFrame
{
    [XmlIgnore]
    [Description("The rig, whose channels define the light sources. Set via PropertyMapping.")]
    public AindPhysiologyHsfp.AindPhysioHsfpRig Rig { get; set; }

    public IObservable<HsfpFrame> Process(IObservable<Frame> frames, IObservable<Tuple<Pins, double>> edges)
    {
        return Observable.Defer(() =>
        {
            var timing = Rig.Timing;
            if (timing.FramesPerLightSource == 1)
            {
                var laserEdges = edges.Where(edge => (edge.Item1 & ~Pins.Pin0) != 0);
                return frames.Zip(laserEdges, TagSingleFrame);
            }

            var channels = HsfpChannels.Get(Rig);
            long firstCounter = 0;
            long? lastCounter = null;
            // Only the first camera edge is needed for the time origin. Retain the full raw Harp log separately.
            // Pair with a finite series of anchors so camera frames can arrive before the first USB edge report.
            var anchors = edges.Where(edge => (edge.Item1 & Pins.Pin0) != 0).Take(1)
                .SelectMany(edge => Enumerable.Repeat(edge.Item2, timing.CameraTriggerCount).ToObservable());
            return frames.Zip(anchors, (frame, startSeconds) =>
            {
                var counter = (long)frame.FrameCounter;
                if (!lastCounter.HasValue) firstCounter = counter;
                else if (counter <= lastCounter.Value)
                    throw new InvalidOperationException("The camera counter did not advance during the cuTTLefish burst.");
                else if (counter > lastCounter.Value + 1)
                    Console.WriteLine("Option A camera counter gap between {0} and {1}.", lastCounter.Value, counter);
                lastCounter = counter;

                var offset = counter - firstCounter;
                var index = channels.Count == 0 ? 0 : (int)(offset / timing.FramesPerLightSource % channels.Count);
                var channel = channels.Count == 0 ? HsfpChannels.CameraChannel : channels[index].Channel;
                var seconds = startSeconds + offset * (timing.FramePeriodUs / 1e6);
                return new HsfpFrame(frame.Image, channel, index, counter, frame.Timestamp, seconds);
            });
        });
    }

    HsfpFrame TagSingleFrame(Frame frame, Tuple<Pins, double> edge)
    {
        var pins = (int)edge.Item1 & ~(1 << HsfpChannels.CameraChannel);
        if (pins == 0) throw new InvalidOperationException("Camera frame paired with an event that has no light source channel.");
        var channel = 1;
        while ((pins & (1 << channel)) == 0) channel++;
        var index = HsfpChannels.IndexOf(Rig, channel);
        if (index < 0)
        {
            throw new InvalidOperationException(string.Format("Camera frame paired with cuTTLefish channel {0}, which has no light source in the rig.", channel));
        }
        return new HsfpFrame(frame.Image, channel, index, (long)frame.FrameCounter, frame.Timestamp, edge.Item2);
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

    /// <summary>Frames of each light source, in firing order (see <see cref="HsfpFrame.Index"/>).</summary>
    public long[] FramesPerChannel { get; set; }

    /// <summary>Frame rate (Hz) of each light source, in firing order (see <see cref="HsfpFrame.Index"/>).</summary>
    public double[] ChannelRates { get; set; }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Computes running health statistics of the acquisition: frame rate and dropped frames.")]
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
            long frames = 0, dropped = 0;
            long? lastCounter = null;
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
                lastCounter = frame.FrameCounter;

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
                    FramesPerChannel = (long[])perChannel.Clone(),
                    ChannelRates = rates,
                };
            });
        });
    }
}
