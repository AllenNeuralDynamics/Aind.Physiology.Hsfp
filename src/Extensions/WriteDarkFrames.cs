using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Disposables;
using BitMiracle.LibTiff.Classic;
using Bonsai;

[Combinator]
[Description("Writes one bounded dark block. Emits once after 200 paired frames and successful closure of both files.")]
public class WriteDarkFrames
{
    public IObservable<Unit> Process(IObservable<HsfpFrame> frames, IObservable<string> epochPaths)
    {
        return epochPaths.FirstAsync().SelectMany(epoch => Observable.Create<Unit>(observer =>
        {
            var directory = Path.Combine(epoch, "dark_frames");
            if (Directory.Exists(directory)) throw new IOException("Dark frames already exist: " + directory);
            Directory.CreateDirectory(directory);
            var csvPath = Path.Combine(directory, "dark_frame_metadata.csv");
            var tiffPath = Path.Combine(directory, "dark_frame.tiff");
            var gate = new object();
            var subscription = Observable.Using(
                () => new StreamWriter(new FileStream(csvPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)),
                csv => Observable.Using(
                    () => new TiffWriter.TiffStackWriter(tiffPath, true, Compression.LZW, false, null),
                    tiff =>
                    {
                        csv.WriteLine("DarkFrameIndex,FrameCounter,Timestamp,Seconds,Channel");
                        return frames.Synchronize(gate).Aggregate(0, (index, frame) =>
                        {
                            if (index >= 200) throw new InvalidDataException("Unexpected extra dark frame.");
                            tiff.WriteFrame(frame.Image, checkWrites: true);
                            csv.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:R},{3:R},{4}",
                                index, frame.FrameCounter, frame.Timestamp, frame.Seconds, frame.Channel));
                            return index + 1;
                        }).Select(count =>
                        {
                            if (count != 200) throw new InvalidDataException("Incomplete dark frame block.");
                            // Rx Using also releases these resources on cancellation or error.
                            // Explicit disposal here makes success observable only after close.
                            tiff.Dispose();
                            csv.Dispose();
                            using (File.Open(csvPath, FileMode.Open, FileAccess.Read, FileShare.None))
                            using (File.Open(tiffPath, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                            using (var stack = Tiff.Open(tiffPath, "r"))
                                if (stack == null || stack.NumberOfDirectories() != count)
                                    throw new InvalidDataException("Incomplete dark TIFF stack.");
                            return Unit.Default;
                        });
                    })).Subscribe(observer);
            // Cancellation can arrive on the UI thread while a camera callback is writing.
            return Disposable.Create(() => { lock (gate) subscription.Dispose(); });
        }));
    }
}
