using AllenNeuralDynamics.Cuttlefish;
using System;
using System.Collections.Generic;

/// <summary>
/// Derives the cuTTLefish PWM outputs from the rig, in integer microseconds. Mirrors
/// <c>TriggerTiming.camera_schedule</c> and <c>TriggerTiming.light_source_schedule</c> in the Python package.
/// </summary>
public static class HsfpTriggerSchedule
{
    // With offset zero the board drives IO0 immediately, before it primes the alarm queue.
    // Delay the whole multi-frame train together so the first laser deadline has the same head start.
    static int StartupOffset(AindPhysiologyHsfp.TriggerTiming timing)
    {
        return timing.FramesPerLightSource > 1 ? timing.FramePeriodUs : 0;
    }

    /// <summary>PWM output of the camera trigger (channel 0).</summary>
    public static PwmSettingsPayload Camera(AindPhysiologyHsfp.AindPhysioHsfpRig rig)
    {
        var timing = Validate(rig);
        return Create(StartupOffset(timing), timing.CameraTriggerDurationUs, timing.FramePeriodUs);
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
        if (block > uint.MaxValue / count) throw new ArgumentException("Laser cycle exceeds the PWM register range.");
        return Create(StartupOffset(timing) + channel.Index * block + timing.LightSourceDelayUs, timing.LightSourceOnDurationUs, count * block);
    }

    /// <summary>Camera frame rate (Hz), or 0 if the rig does not define the timing.</summary>
    public static double FrameRate(AindPhysiologyHsfp.AindPhysioHsfpRig rig)
    {
        if (rig == null || rig.Timing == null || rig.Timing.FramePeriodUs <= 0) return 0;
        return 1e6 / rig.Timing.FramePeriodUs;
    }

    internal static AindPhysiologyHsfp.TriggerTiming Validate(AindPhysiologyHsfp.AindPhysioHsfpRig rig)
    {
        if (rig == null) throw new ArgumentNullException("rig");
        if (HsfpChannels.Get(rig).Count == 0)
        {
            throw new ArgumentException("At least one cuTTLefish channel must have a light source.", "rig");
        }
        var timing = rig.Timing;
        if (timing == null) throw new ArgumentException("The rig does not define the trigger timing.", "rig");
        if (timing.FramesPerLightSource < 1 || timing.FramePeriodUs <= 0 || timing.CameraTriggerDurationUs <= 0 || timing.LightSourceOnDurationUs <= 0 || timing.LightSourceDelayUs < 0)
        {
            throw new ArgumentException("The trigger timing must be positive.", "rig");
        }
        if (timing.CameraTriggerDurationUs >= timing.FramePeriodUs)
        {
            throw new ArgumentException("The camera trigger must be shorter than the frame period.", "rig");
        }
        var maximum = (long)timing.FramePeriodUs * timing.FramesPerLightSource;
        if (timing.LightSourceOnDurationUs > maximum)
        {
            throw new ArgumentException(string.Format("Requested laser width {0} µs exceeds maximum {1} µs.", timing.LightSourceOnDurationUs, maximum));
        }
        return timing;
    }

    static PwmSettingsPayload Create(long offsetUs, long onDurationUs, long periodUs)
    {
        if (offsetUs > uint.MaxValue || periodUs > uint.MaxValue)
        {
            throw new ArgumentException("The trigger timing exceeds the range of the cuTTLefish registers.");
        }
        return new PwmSettingsPayload((uint)offsetUs, (uint)onDurationUs, (uint)(periodUs - onDurationUs), 0, false);
    }
}
