using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reactive.Linq;
using System.Reactive.Disposables;
using BitMiracle.LibTiff.Classic;
using Bonsai;

[Combinator]
[Description("Writes an HSFP frame block as a TIFF and matching metadata CSV. Emits the saved frame count after both files close.")]
public class HsfpWriter
{
    [Description("Path to the TIFF file. The metadata CSV uses the same base name with a _metadata suffix.")]
    public string FileName { get; set; }

    public IObservable<int> Process(IObservable<HsfpFrame> frames)
    {
        return Observable.Create<int>(observer =>
        {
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
                        return frames.Synchronize(gate).Aggregate(0, (index, frame) =>
                        {
                            tiff.WriteFrame(frame.Image);
                            csv.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:R},{3:R},{4}",
                                index, frame.FrameCounter, frame.Timestamp, frame.Seconds, frame.Channel));
                            return index + 1;
                        }).Select(count =>
                        {
                            // Rx Using also releases these resources on cancellation or error.
                            // Explicit disposal here makes success observable only after close.
                            tiff.Dispose();
                            csv.Dispose();
                            return count;
                        });
                    })).Subscribe(observer);
            // Cancellation can arrive on the UI thread while a camera callback is writing.
            return Disposable.Create(() => { lock (gate) subscription.Dispose(); });
        });
    }
}
