using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using System.Text;
using Bonsai;
using Bonsai.Harp;
using BFC.ObisLaser;
using Newtonsoft.Json.Linq;
using ObisLaser.Net;

static class FinalCases
{
    static readonly object Gate = new object();
    public static string Root { get { return Environment.GetEnvironmentVariable("HSFP_FINAL_RUN"); } }
    public static string Case { get { return Environment.GetEnvironmentVariable("HSFP_FINAL_CASE"); } }
    public static string Epoch;

    public static void Record(string stage, string signal)
    {
        lock (Gate)
            File.AppendAllText(Path.Combine(Root, "events.tsv"), string.Format(
                CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\n", DateTime.UtcNow.Ticks, stage, signal));
    }

    public static void PrepareEpoch(string epoch)
    {
        Epoch = Path.GetFullPath(epoch);
        string prefix = Path.GetFullPath(Path.Combine(Root, "data")) + Path.DirectorySeparatorChar;
        if (!Epoch.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Epoch outside disposable output root.");
        if (Case != "epoch-collision") return;
        if (Directory.Exists(epoch)) throw new InvalidOperationException("Fixture requires a fresh path.");
        var dark = Directory.CreateDirectory(Path.Combine(epoch, "dark_frames")).FullName;
        foreach (var name in new[] { "dark_frame.tiff", "dark_frame_metadata.csv" })
            File.WriteAllBytes(Path.Combine(dark, name), Encoding.ASCII.GetBytes("preserve-" + name));
        File.WriteAllBytes(Path.Combine(epoch, "sentinel.txt"), Encoding.ASCII.GetBytes("existing epoch"));
        Record("writer", "CollisionSeeded");
    }

    public static StreamWriter CreateCsv(string path)
    {
        if (Case != "writer-failure")
            return new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        return new StreamWriter(new FaultStream(path)) { AutoFlush = true };
    }

    sealed class FaultStream : FileStream
    {
        public FaultStream(string path) : base(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read) { }
        public override void Write(byte[] bytes, int offset, int count)
        {
            // AutoFlush sends one CSV line at a time. Fail the actual stream write
            // for index 12 after its corresponding TIFF page was submitted.
            if (count >= 3 && bytes[offset] == '1' && bytes[offset+1] == '2' && bytes[offset+2] == ',')
            {
                Record("writer", "CsvWriteFailedAt12");
                throw new IOException("Injected CSV stream write failure at DarkFrameIndex 12.");
            }
            base.Write(bytes, offset, count);
        }
    }
}

[Combinator]
public class InjectFinalCaseReply
{
    public IObservable<Tuple<HsfpLaserReply, HsfpLaserCommand>> Process(
        IObservable<Tuple<HsfpLaserReply, HsfpLaserCommand>> pairs)
    {
        return pairs.SelectMany(pair =>
        {
            var request = pair.Item2;
            var real = pair.Item1;
            if (request.Channel != 5 || real.Channel != request.Channel ||
                !object.ReferenceEquals(real.Reply.Command, request.Command) || !request.ExpectedEmission.HasValue ||
                !real.Reply.IsSuccess || real.Emission != request.ExpectedEmission)
                return Observable.Return(pair);

            bool expected = request.ExpectedEmission.Value;
            var stage = expected ? "restore" : "disable";
            if (FinalCases.Case == "unrelated-reply" && !expected)
            {
                var other = new GetState().CreateCommand(request.Command.Channel);
                var dashboard = new HsfpLaserReply(real.Channel,
                    new ObisReply(other, real.Reply.Value, null, TimeSpan.Zero), true);
                FinalCases.Record(stage, "UnrelatedGetState");
                return Observable.Return(Tuple.Create(dashboard, request)).Concat(
                    Observable.Timer(TimeSpan.FromSeconds(1)).Select(_ =>
                    {
                        FinalCases.Record(stage, "ReleaseMatchingGetState");
                        return pair;
                    }));
            }
            if (FinalCases.Case == "wrong-" + stage)
            {
                var state = JObject.FromObject(real.Reply.Value);
                state["Emission"] = !expected;
                var altered = new HsfpLaserReply(real.Channel,
                    new ObisReply(request.Command, state.ToObject<LaserState>(), null, TimeSpan.Zero));
                if (altered.Emission != !expected) throw new InvalidOperationException("Invalid fixture reply.");
                FinalCases.Record(stage, "WrongGetState:" + altered.Emission);
                return Observable.Return(Tuple.Create(altered, request));
            }
            return Observable.Return(pair);
        });
    }
}

[Combinator]
public class FinalCasePhase
{
    public string Phase { get; set; }
    public IObservable<Unit> Process(IObservable<Unit> source)
    {
        return Observable.Defer(() =>
        {
            FinalCases.Record(Phase, "Subscribed");
            var observed = source.Do(_ => FinalCases.Record(Phase, "Verified"),
                error => FinalCases.Record(Phase, error.GetType().FullName));
            if (FinalCases.Case != "wrong-" + Phase) return observed;
            // Let the real controller reply reach the independent trace subscribers
            // before error teardown. Never signal phase completion on this path.
            return observed.Catch<Unit, InvalidOperationException>(error =>
                Observable.Timer(TimeSpan.FromMilliseconds(500)).SelectMany(_ => Observable.Throw<Unit>(error)));
        });
    }
}

[Combinator]
public class ObserveFinalCaseWriteError
{
    public IObservable<Unit> Process(IObservable<Unit> source)
    {
        return source.Catch<Unit, IOException>(error =>
        {
            FinalCases.Record("writer", error.Message);
            return Observable.Timer(TimeSpan.FromSeconds(6)).SelectMany(_ =>
            {
                if (FinalCases.Case == "writer-failure")
                {
                    foreach (var name in new[] { "dark_frame.tiff", "dark_frame_metadata.csv" })
                        using (File.Open(Path.Combine(FinalCases.Epoch, "dark_frames", name),
                            FileMode.Open, FileAccess.Read, FileShare.None)) { }
                    FinalCases.Record("writer", "BothClosed");
                }
                FinalCases.Record("writer", "ObservationEnded");
                return Observable.Throw<Unit>(error);
            });
        });
    }
}

[Combinator]
public class FinalCaseBoardTrace
{
    public IObservable<HarpMessage> Process(IObservable<HarpMessage> source)
    {
        return Observable.Defer(() =>
        {
            double next = 0;
            return source.Do(message =>
            {
                if (message.Error || !message.IsTimestamped) return;
                double seconds = message.GetTimestamp();
                var stamp = seconds.ToString("R", CultureInfo.InvariantCulture);
                if (message.Address == 40)
                    FinalCases.Record(message.GetPayloadByte() == 0 ? "PwmOff" : "PwmOn", stamp);
                if (seconds >= next)
                {
                    FinalCases.Record("BoardAlive", stamp);
                    next = seconds + 0.5;
                }
            });
        });
    }
}
