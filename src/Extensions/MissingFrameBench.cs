using System;
using System.Globalization;
using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using Bonsai;
using Bonsai.Harp;

static class MissingFrameEvidence
{
    static readonly object Gate = new object();

    public static void Record(string signal, double seconds, int value)
    {
        var root = Environment.GetEnvironmentVariable("HSFP_MISSING_FRAME_RUN");
        if (string.IsNullOrEmpty(root))
            throw new InvalidOperationException("Launch with scripts/missing-frame/bench.py run.");
        lock (Gate)
        {
            File.AppendAllText(Path.Combine(root, "evidence.tsv"), string.Format(
                CultureInfo.InvariantCulture, "{0}\t{1}\t{2:R}\t{3}\n",
                DateTime.UtcNow.Ticks, signal, seconds, value));
        }
    }
}

[Combinator]
public class WithholdDarkFrames
{
    public IObservable<HsfpFrame> Process(IObservable<HsfpFrame> frames)
    {
        return Observable.Defer(() =>
        {
            MissingFrameEvidence.Record("WriterSubscribed", 0, 0);
            return frames.Where((frame, index) => index < 12);
        });
    }
}

[Combinator]
public class ObserveMissingFrameTimeout
{
    public IObservable<Unit> Process(IObservable<Unit> results)
    {
        return results.Catch<Unit, TimeoutException>(error =>
        {
            MissingFrameEvidence.Record("TimeoutException", 0, 0);
            // The production stop handler already ran. Keep the board reader alive
            // briefly, then propagate the original error without emitting success.
            return Observable.Timer(TimeSpan.FromSeconds(6)).SelectMany(_ =>
            {
                MissingFrameEvidence.Record("ObservationEnded", 0, 0);
                return Observable.Throw<Unit>(error);
            });
        });
    }
}

[Combinator]
public class MissingFrameBoardTrace
{
    public IObservable<HarpMessage> Process(IObservable<HarpMessage> messages)
    {
        return Observable.Defer(() =>
        {
            double nextSample = 0;
            return messages.Do(message =>
            {
                if (message.Error || !message.IsTimestamped) return;
                var seconds = message.GetTimestamp();
                if (message.Address == 40)
                    MissingFrameEvidence.Record("PwmState", seconds, message.GetPayloadByte());
                if (seconds >= nextSample)
                {
                    MissingFrameEvidence.Record("BoardAlive", seconds, message.Address);
                    nextSample = seconds + 0.5;
                }
            });
        });
    }
}
