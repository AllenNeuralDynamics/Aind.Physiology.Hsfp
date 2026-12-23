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
    public HsfpFrame(IplImage image, int channel, int index, long frameCounter, double timestamp, double seconds,
        bool isTransitionFrame = false)
    {
        Image = image;
        Channel = channel;
        Index = index;
        FrameCounter = frameCounter;
        Timestamp = timestamp;
        Seconds = seconds;
        IsTransitionFrame = isTransitionFrame;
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

    /// <summary>Scheduled camera trigger time (Harp seconds) anchored to the first IO0 edge.</summary>
    public double Seconds { get; private set; }

    /// <summary>Whether this is the first exposure in an Option A seven-frame block.</summary>
    public bool IsTransitionFrame { get; private set; }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Routes seven-frame blocks to light sources using the camera frame counter.")]
public class ToHsfpFrame
{
    [XmlIgnore]
    [Description("The rig, whose channels define the light sources. Set via PropertyMapping.")]
    public AindPhysiologyHsfp.AindPhysioHsfpRig Rig { get; set; }

    public IObservable<HsfpFrame> Process(IObservable<Frame> frames, IObservable<Tuple<Pins, double>> edges)
    {
        return Observable.Create<HsfpFrame>(observer =>
        {
            var rig = Rig;
            var channels = HsfpChannels.Get(rig);
            var framePeriodSeconds = rig.Timing.FramePeriodUs / 1e6;
            var pending = new Queue<Frame>();
            var pendingLimit = (int)Math.Ceiling(1 / framePeriodSeconds);
            double? startSeconds = null;
            long firstCounter = 0;
            long? lastCounter = null;
            var routingLost = false;

            Action<Frame> publishFrame = frame =>
            {
                if (routingLost) return;
                var counter = (long)frame.FrameCounter;
                if (!lastCounter.HasValue) firstCounter = counter;
                else if (counter <= lastCounter.Value)
                {
                    routingLost = true;
                    Console.WriteLine("Option A camera counter did not advance. Frame routing paused until the next acquisition.");
                    return;
                }
                else if (counter > lastCounter.Value + 1)
                    Console.WriteLine("Option A camera counter gap between {0} and {1}.", lastCounter.Value, counter);
                lastCounter = counter;

                var offset = counter - firstCounter;
                var index = (int)(offset / HsfpTriggerSchedule.FramesPerLightSource % channels.Count);
                var isTransitionFrame = offset % HsfpTriggerSchedule.FramesPerLightSource == 0;
                var seconds = startSeconds.Value + offset * framePeriodSeconds;
                observer.OnNext(new HsfpFrame(frame.Image, channels[index].Channel, index, counter, frame.Timestamp, seconds,
                    isTransitionFrame));
            };

            // Only the first IO0 report anchors Harp time. Merge serializes the camera and Harp callbacks.
            var cameraStart = edges.Where(edge => (edge.Item1 & Pins.Pin0) != 0).Take(1)
                .Select(edge => Tuple.Create((Frame)null, edge.Item2));
            var input = cameraStart.Merge(frames.Select(frame => Tuple.Create(frame, 0.0)));
            return input.Subscribe(sample =>
            {
                if (routingLost) return;
                var frame = sample.Item1;
                if (frame == null)
                {
                    startSeconds = sample.Item2;
                    while (pending.Count > 0) publishFrame(pending.Dequeue());
                }
                else if (startSeconds.HasValue)
                {
                    publishFrame(frame);
                }
                else if (pending.Count >= pendingLimit)
                {
                    pending.Clear();
                    routingLost = true;
                    Console.WriteLine("Option A received camera frames with no cuTTLefish IO0 rising-edge report. Frame routing paused until the next acquisition.");
                }
                else
                {
                    pending.Enqueue(frame);
                }
            }, observer.OnError, observer.OnCompleted);
        });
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
