using AllenNeuralDynamics.Cuttlefish;
using System;

/// <summary>
/// Derives cuTTLefish PWM outputs in integer microseconds. Mirrors the Python rig timing model.
/// The camera is triggered once per frame and light sources fire in channel order, one per block of frames.
/// </summary>
public static class HsfpTriggerSchedule
{
    /// <summary>PWM output of the camera trigger (channel 0).</summary>
    public static PwmSettingsPayload Camera(AindPhysiologyHsfp.AindPhysioHsfpRig rig)
    {
        var timing = Validate(rig);
        return Create(0, timing.CameraTriggerDurationUs, timing.FramePeriodUs, timing.CameraTriggerCount);
    }

    /// <summary>PWM output of the light source on a used cuTTLefish channel.</summary>
    public static PwmSettingsPayload LightSource(AindPhysiologyHsfp.AindPhysioHsfpRig rig, HsfpChannel channel)
    {
        var timing = Validate(rig);
        var count = HsfpChannels.Get(rig).Count;
        if (channel == null || channel.Index < 0 || channel.Index >= count)
        {
            throw new ArgumentOutOfRangeException("channel", "The channel has no light source in the rig.");
        }
        var block = (long)timing.FramePeriodUs * timing.FramesPerLightSource;
        var pulses = timing.CameraTriggerCount == 0 ? 0 :
            (timing.CameraTriggerCount - 1) / ((long)count * timing.FramesPerLightSource);
        return Create(checked(channel.Index * block + timing.LightSourceDelayUs), timing.LightSourceOnDurationUs,
            checked(count * block), pulses);
    }

    /// <summary>Camera frame rate (Hz), or 0 if the rig does not define the timing.</summary>
    public static double FrameRate(AindPhysiologyHsfp.AindPhysioHsfpRig rig)
    {
        if (rig == null || rig.Timing == null || rig.Timing.FramePeriodUs <= 0) return 0;
        return 1e6 / rig.Timing.FramePeriodUs;
    }

    static AindPhysiologyHsfp.TriggerTiming Validate(AindPhysiologyHsfp.AindPhysioHsfpRig rig)
    {
        if (rig == null) throw new ArgumentNullException("rig");
        var timing = rig.Timing;
        if (timing == null) throw new ArgumentException("The rig does not define the trigger timing.", "rig");
        if (timing.FramePeriodUs <= 0 || timing.CameraTriggerDurationUs <= 0 || timing.LightSourceOnDurationUs <= 0 ||
            timing.LightSourceDelayUs < 0 || timing.FramesPerLightSource <= 0 || timing.CameraTriggerCount < 0)
        {
            throw new ArgumentException("The trigger timing must be positive.");
        }
        if (timing.CameraTriggerDurationUs >= timing.FramePeriodUs)
        {
            throw new ArgumentException("The camera trigger must be shorter than the frame period.");
        }

        var channelCount = HsfpChannels.Get(rig).Count;
        var available = (long)timing.FramePeriodUs * timing.FramesPerLightSource;
        if (timing.FramesPerLightSource == 1)
        {
            if (channelCount == 0) throw new ArgumentException("At least one cuTTLefish channel must have a light source.", "rig");
            if (timing.CameraTriggerCount != 0) throw new ArgumentException("A finite camera trigger count requires block mode.");
            available -= timing.LightSourceDelayUs;
        }
        else
        {
            if (timing.LightSourceDelayUs >= timing.FramePeriodUs || timing.CameraTriggerCount < 2)
                throw new ArgumentException("Block mode requires a delay shorter than one frame and a finite camera trigger count.");
            var framesPerCycle = (long)timing.FramesPerLightSource * Math.Max(1, channelCount);
            if ((timing.CameraTriggerCount - 1) % framesPerCycle != 0)
                throw new ArgumentException("The trigger count must be one more than a whole number of light source cycles.");
            if (channelCount == 1 && timing.LightSourceOnDurationUs == available)
                throw new ArgumentException("A single light source needs time to turn off between pulses.");
        }
        if (timing.LightSourceOnDurationUs > available)
        {
            throw new ArgumentException("The light source pulse would overlap the next light source.");
        }
        return timing;
    }

    static PwmSettingsPayload Create(long offsetUs, long onDurationUs, long periodUs, long pulses)
    {
        if (offsetUs > uint.MaxValue || periodUs > uint.MaxValue)
        {
            throw new ArgumentException("The trigger timing exceeds the range of the cuTTLefish registers.");
        }
        return new PwmSettingsPayload((uint)offsetUs, (uint)onDurationUs, (uint)(periodUs - onDurationUs), (uint)pulses, false);
    }
}
