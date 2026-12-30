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
[Description("Writes a bounded HSFP frame block as a TIFF and matching metadata CSV. Emits once both files have closed.")]
public class HsfpWriter
{
    public HsfpWriter()
    {
        FrameCount = 200;
    }

    [Description("Path to the TIFF file. The metadata CSV uses the same base name with a _metadata suffix.")]
    public string FileName { get; set; }

    [Description("Number of frames required before the writer signals success.")]
    public int FrameCount { get; set; }

    public IObservable<Unit> Process(IObservable<HsfpFrame> frames)
    {
        return Observable.Create<Unit>(observer =>
        {
            var frameCount = FrameCount;
            if (frameCount < 1) throw new ArgumentOutOfRangeException("FrameCount");
            var tiffPath = Path.GetFullPath(FileName);
            var directory = Path.GetDirectoryName(tiffPath);
            var csvPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(tiffPath) + "_metadata.csv");
            if (File.Exists(tiffPath)) throw new IOException("TIFF already exists: " + tiffPath);
            Directory.CreateDirectory(directory);
            var gate = new object();
            var subscription = Observable.Using(
                () => new StreamWriter(new FileStream(csvPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)),
                csv => Observable.Using(
                    () => new TiffWriter.TiffStackWriter(tiffPath, true, Compression.LZW, false, null),
                    tiff =>
                    {
                        csv.WriteLine("DarkFrameIndex,FrameCounter,Timestamp,Seconds,Channel");
                        return frames.Synchronize(gate).Take(frameCount).Aggregate(0, (index, frame) =>
                        {
                            tiff.WriteFrame(frame.Image, checkWrites: true);
                            csv.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:R},{3:R},{4}",
                                index, frame.FrameCounter, frame.Timestamp, frame.Seconds, frame.Channel));
                            return index + 1;
                        }).Select(count =>
                        {
                            if (count != frameCount) throw new InvalidDataException("Incomplete HSFP frame block.");
                            // Rx Using also releases these resources on cancellation or error.
                            // Explicit disposal here makes success observable only after close.
                            tiff.Dispose();
                            csv.Dispose();
                            using (File.Open(csvPath, FileMode.Open, FileAccess.Read, FileShare.None))
                            using (File.Open(tiffPath, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                            using (var stack = Tiff.Open(tiffPath, "r"))
                                if (stack == null || stack.NumberOfDirectories() != count)
                                    throw new InvalidDataException("Incomplete HSFP TIFF stack.");
                            return Unit.Default;
                        });
                    })).Subscribe(observer);
            // Cancellation can arrive on the UI thread while a camera callback is writing.
            return Disposable.Create(() => { lock (gate) subscription.Dispose(); });
        });
    }
}
