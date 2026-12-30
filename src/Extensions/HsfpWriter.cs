using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reactive.Linq;
using System.Reactive.Disposables;
using BitMiracle.LibTiff.Classic;
using Bonsai;

[Combinator]
[WorkflowElementCategory(ElementCategory.Sink)]
[Description("Writes an HSFP frame block as a TIFF and matching metadata CSV. Emits the saved frame count after both files close.")]
public class HsfpWriter
{
    public IObservable<int> Process(IObservable<HsfpFrame> frames, IObservable<string> fileNames)
    {
        return fileNames.FirstAsync().SelectMany(fileName => Observable.Create<int>(observer =>
        {
            var tiffPath = Path.GetFullPath(fileName);
            var directory = Path.GetDirectoryName(tiffPath);
            var csvPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(tiffPath) + "_metadata.csv");
            if (File.Exists(tiffPath)) throw new IOException("TIFF already exists: " + tiffPath);
            if (File.Exists(csvPath)) throw new IOException("CSV already exists: " + csvPath);
            Directory.CreateDirectory(directory);

            var gate = new object();
            var subscription = frames.Synchronize(gate).Publish(sharedFrames =>
            {
                var tiff = WriteFrames(sharedFrames,
                    () => new TiffWriter.TiffStackWriter(tiffPath, true, Compression.LZW, false, null),
                    (writer, frame, _) => writer.WriteFrame(frame.Image));
                var csv = WriteFrames(sharedFrames,
                    () => new StreamWriter(new FileStream(csvPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)),
                    WriteCsvRow,
                    writer => writer.WriteLine("DarkFrameIndex,FrameCounter,Timestamp,Seconds,Channel"));
                return tiff.Zip(csv, (_, count) => count);
            }).Subscribe(observer);

            // Cancellation can arrive on the UI thread while a camera callback is writing.
            return Disposable.Create(() => { lock (gate) subscription.Dispose(); });
        }));
    }

    static IObservable<int> WriteFrames<TWriter>(IObservable<HsfpFrame> frames, Func<TWriter> open,
        Action<TWriter, HsfpFrame, int> write, Action<TWriter> initialize = null)
        where TWriter : IDisposable
    {
        return Observable.Using(open, writer =>
        {
            if (initialize != null) initialize(writer);
            return frames.Aggregate(0, (index, frame) =>
            {
                write(writer, frame, index);
                return index + 1;
            }).Select(count =>
            {
                // Report success only after close. Using handles cancellation and errors.
                writer.Dispose();
                return count;
            });
        });
    }

    static void WriteCsvRow(StreamWriter writer, HsfpFrame frame, int index)
    {
        writer.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:R},{3:R},{4}",
            index, frame.FrameCounter, frame.Timestamp, frame.Seconds, frame.Channel));
    }
}
