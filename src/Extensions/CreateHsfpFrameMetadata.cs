using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reactive.Linq;
using Bonsai;

/// <summary>One row of frame_metadata.csv: the timing and channel of one frame.</summary>
public class HsfpFrameMetadata
{
    public HsfpFrameMetadata(long frameIndex, long frameCounter, double timestamp, double seconds, int channel, long channelFrameCounter, long triggerIndex, int slot)
    {
        TriggerIndex = triggerIndex;
        Slot = slot;
        FrameIndex = frameIndex;
        FrameCounter = frameCounter;
        Timestamp = timestamp;
        Seconds = seconds;
        Channel = channel;
        ChannelFrameCounter = channelFrameCounter;
    }

    public long TriggerIndex { get; private set; }
    public int Slot { get; private set; }

    /// <summary>Zero-based index of the frame among all channels in this logged epoch.</summary>
    public long FrameIndex { get; private set; }

    /// <summary>Frame counter of the camera.</summary>
    public long FrameCounter { get; private set; }

    /// <summary>Timestamp of the camera.</summary>
    public double Timestamp { get; private set; }

    /// <summary>Harp time (s) of the measured IO0 camera trigger.</summary>
    public double Seconds { get; private set; }

    /// <summary>Acquisition channel: the cuTTLefish channel (1-7) of the light source.</summary>
    public int Channel { get; private set; }

    /// <summary>
    /// Index of the frame among the frames of its channel, from 0 at the first frame logged: its index in the TIFF
    /// stack of the channel.
    /// </summary>
    public long ChannelFrameCounter { get; private set; }
}

[Combinator]
[WorkflowElementCategory(ElementCategory.Transform)]
[Description("Creates the frame_metadata.csv row of each frame, numbering all frames from 0 (FrameIndex) and each channel's frames from 0 (ChannelFrameCounter) within each logged epoch.")]
public class CreateHsfpFrameMetadata
{
    public IObservable<HsfpFrameMetadata> Process(IObservable<HsfpFrame> source)
    {
        return Observable.Defer(() =>
        {
            long frameIndex = 0;
            var counters = new Dictionary<int, long>();
            return source.Select(frame =>
            {
                long count;
                counters.TryGetValue(frame.Channel, out count);
                counters[frame.Channel] = count + 1;
                return new HsfpFrameMetadata(frameIndex++, frame.FrameCounter, frame.Timestamp, frame.Seconds, frame.Channel, count, frame.TriggerIndex, frame.Slot);
            });
        });
    }
}
