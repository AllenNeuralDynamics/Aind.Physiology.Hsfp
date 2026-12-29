using System;
using System.Globalization;
using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using Bonsai;

static class MissingReplyEvidence
{
    public static string SelectedPhase()
    {
        var phase = Environment.GetEnvironmentVariable("HSFP_MISSING_REPLY_PHASE");
        if (phase != "disable" && phase != "restore")
            throw new InvalidOperationException("Launch with scripts/missing-reply/bench.py.");
        return phase;
    }

    public static void Record(string phase, string signal)
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("HSFP_MISSING_REPLY_RUN"), "fault.tsv");
        File.AppendAllText(path, string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\n",
            DateTime.UtcNow.Ticks, phase, signal));
    }
}

[Combinator]
public class WithholdMatchedLaserReply
{
    public IObservable<Tuple<HsfpLaserReply, HsfpLaserCommand>> Process(
        IObservable<Tuple<HsfpLaserReply, HsfpLaserCommand>> matched)
    {
        return Observable.Defer(() =>
        {
            var phase = MissingReplyEvidence.SelectedPhase();
            return matched.Where(pair =>
            {
                var request = pair.Item2;
                var reply = pair.Item1;
                bool expected = phase == "restore";
                if (request.Channel != 5 || request.ExpectedEmission != expected ||
                    !reply.Reply.IsSuccess || reply.Emission != expected) return true;
                MissingReplyEvidence.Record(phase, "WithheldCh5GetState");
                return false;
            });
        });
    }
}

[Combinator]
public class ObserveLaserPhase
{
    public string Phase { get; set; }

    public IObservable<Unit> Process(IObservable<Unit> source)
    {
        return Observable.Defer(() =>
        {
            MissingReplyEvidence.SelectedPhase();
            MissingReplyEvidence.Record(Phase, "PhaseSubscribed");
            return source.Do(_ => MissingReplyEvidence.Record(Phase, "PhaseVerified"),
                error => MissingReplyEvidence.Record(Phase, error.GetType().FullName));
        });
    }
}
