using Bonsai;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using OpenCV.Net;
using BitMiracle.LibTiff.Classic;

[Combinator]
[Description("Writes a sequence of IplImage frames to a multi-page TIFF stack file.")]
[WorkflowElementCategory(ElementCategory.Sink)]
public class TiffWriter
{
    private string fileName = string.Empty;
    private bool useBigTiff = true;
    private Compression compression = Compression.LZW;
    private bool overwrite = false;
    private int? chunkSize = null;

    [Description("The path to the output file.")]
    public string FileName
    {
        get { return fileName; }
        set { fileName = value; }
    }

    [Description("Specifies whether to use BigTIFF format.")]
    public bool UseBigTiff
    {
        get { return useBigTiff; }
        set { useBigTiff = value; }
    }

    [Description("The compression algorithm to use.")]
    public Compression Compression
    {
        get { return compression; }
        set { compression = value; }
    }

    [Description("Specifies whether to overwrite the file if it already exists.")]
    public bool Overwrite
    {
        get { return overwrite; }
        set { overwrite = value; }
    }

    [Description("The number of frames per chunk file. When set, the writer operates in rolling mode, creating a new file after each chunk with '_####' suffix (e.g., 'output_0000.tiff'). Leave null to write all frames to a single file.")]
    public int? ChunkSize
    {
        get { return chunkSize; }
        set { chunkSize = value; }
    }

    public IObservable<IplImage> Process(IObservable<IplImage> source)
    {
        return Observable.Using(
            () => new TiffStackWriter(fileName, useBigTiff, compression, overwrite, chunkSize),
            writer =>
            {
                return source.Do(image => writer.WriteFrame(image));
            });
    }

    private class TiffStackWriter : IDisposable
    {
        private Tiff tiffStack;
        private int currentFrameIdx;
        private int currentChunkIdx;
        private byte[] rowBuffer; // reusable buffer
        private byte[] stripBuffer; // reusable buffer
        private readonly string diagnosticPath;
        private readonly Timer diagnosticTimer;
        private long completedFrames;
        private long totalFrameTicks;
        private long totalEncodeTicks;
        private long totalDirectoryTicks;
        private long maxFrameTicks;
        private long maxEncodeTicks;
        private long maxDirectoryTicks;
        private long encodeOverOneMillisecond;
        private long encodeOverTenMilliseconds;
        private long stripFailures;
        private long directoryFailures;
        private long activeFrameStartTicks;
        private int activeStage; // 0 idle, 1 setup or rollover, 2 copy, 3 encode, 4 directory
        private long lastReportedFrames;

        private readonly string fileNamePattern;
        private readonly bool useBigTiff;
        private readonly Compression compression;
        private readonly bool overwrite;
        private readonly int? chunkSize;

        public TiffStackWriter(string path, bool useBigTiff, Compression compression, bool overwrite, int? chunkSize)
        {
            this.useBigTiff = useBigTiff;
            this.compression = compression;
            this.overwrite = overwrite;
            this.chunkSize = chunkSize;

            // Determine the file name pattern for chunked mode
            if (chunkSize.HasValue)
            {
                var directory = Path.GetDirectoryName(path);
                var baseName = Path.GetFileNameWithoutExtension(path);
                var extension = Path.GetExtension(path);
                fileNamePattern = string.IsNullOrEmpty(directory)
                    ? string.Format("{0}_{{0:D4}}{1}", baseName, extension)
                    : Path.Combine(directory, string.Format("{0}_{{0:D4}}{1}", baseName, extension));
            }
            else
            {
                fileNamePattern = path;
            }

            currentFrameIdx = 0;
            currentChunkIdx = 0;
            rowBuffer = null;

            OpenNewFile();
            var outputDirectory = Path.GetDirectoryName(GetCurrentFilePath());
            diagnosticPath = string.IsNullOrEmpty(outputDirectory)
                ? "tiff_writer_diagnostics.log"
                : Path.Combine(outputDirectory, "tiff_writer_diagnostics.log");
            EmitDiagnostic(string.Format(CultureInfo.InvariantCulture,
                "TIFF diagnostic open: path={0} compression={1} chunk_size={2}",
                GetCurrentFilePath(), compression, chunkSize));
            diagnosticTimer = new Timer(ReportProgress, null, 2000, 2000);
        }

        private void EmitDiagnostic(string message)
        {
            try
            {
                File.AppendAllText(diagnosticPath, message + Environment.NewLine);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("TIFF diagnostic log write failed: {0}", error.Message);
            }
            Console.WriteLine(message);
        }

        private static double Milliseconds(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        private static string StageName(int stage)
        {
            switch (stage)
            {
                case 1: return "setup_or_rollover";
                case 2: return "copy";
                case 3: return "encode_and_write_strip";
                case 4: return "write_directory";
                default: return "idle";
            }
        }

        private static void UpdateMaximum(ref long maximum, long value)
        {
            long previous;
            do
            {
                previous = Interlocked.Read(ref maximum);
                if (value <= previous) return;
            }
            while (Interlocked.CompareExchange(ref maximum, value, previous) != previous);
        }

        private void ReportProgress(object state)
        {
            var completed = Interlocked.Read(ref completedFrames);
            var previous = Interlocked.Exchange(ref lastReportedFrames, completed);
            var start = Interlocked.Read(ref activeFrameStartTicks);
            var stage = Volatile.Read(ref activeStage);
            var activeMilliseconds = start == 0 ? 0 : Milliseconds(Stopwatch.GetTimestamp() - start);
            var averageFrame = completed == 0 ? 0 : Milliseconds(Interlocked.Read(ref totalFrameTicks)) / completed;
            var averageEncode = completed == 0 ? 0 : Milliseconds(Interlocked.Read(ref totalEncodeTicks)) / completed;
            var averageDirectory = completed == 0 ? 0 : Milliseconds(Interlocked.Read(ref totalDirectoryTicks)) / completed;
            EmitDiagnostic(string.Format(CultureInfo.InvariantCulture,
                "TIFF diagnostic {0:O}: path={1} frames={2} since_report={3} " +
                "avg_frame_ms={4:F3} max_frame_ms={5:F3} avg_encode_ms={6:F3} max_encode_ms={7:F3} " +
                "avg_directory_ms={8:F3} max_directory_ms={9:F3} " +
                "encode_over_1ms={10} encode_over_10ms={11} strip_failures={12} directory_failures={13} " +
                "active_stage={14} frame_active_ms={15:F1}",
                DateTime.UtcNow, GetCurrentFilePath(), completed, completed - previous,
                averageFrame, Milliseconds(Interlocked.Read(ref maxFrameTicks)),
                averageEncode, Milliseconds(Interlocked.Read(ref maxEncodeTicks)),
                averageDirectory, Milliseconds(Interlocked.Read(ref maxDirectoryTicks)),
                Interlocked.Read(ref encodeOverOneMillisecond), Interlocked.Read(ref encodeOverTenMilliseconds),
                Interlocked.Read(ref stripFailures), Interlocked.Read(ref directoryFailures),
                StageName(stage), activeMilliseconds));
        }

        private string GetCurrentFilePath()
        {
            if (chunkSize.HasValue)
            {
                return string.Format(fileNamePattern, currentChunkIdx);
            }
            return fileNamePattern;
        }

        private void OpenNewFile()
        {
            var path = GetCurrentFilePath();
            if (!overwrite && File.Exists(path))
            {
                throw new InvalidOperationException(string.Format("File already exists: {0}", path));
            }

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var mode = useBigTiff ? "w8" : "w";
            tiffStack = Tiff.Open(path, mode);
            if (tiffStack == null)
            {
                throw new InvalidOperationException(string.Format("Failed to create TIFF file: {0}", path));
            }
            currentFrameIdx = 0;
        }

        private void CloseCurrentFile()
        {
            if (tiffStack != null)
            {
                tiffStack.Dispose();
                tiffStack = null;
            }
        }

        public void WriteFrame(IplImage image)
        {
            var frameStart = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref activeFrameStartTicks, frameStart);
            Volatile.Write(ref activeStage, 1);
            try
            {
                if (chunkSize.HasValue && currentFrameIdx >= chunkSize.Value)
                {
                    CloseCurrentFile();
                    currentChunkIdx++;
                    OpenNewFile();
                }

                var width = image.Width;
                var height = image.Height;
                var channels = image.Channels;
                var depth = image.Depth;

                int bitsPerSample;
                SampleFormat sampleFormat;
                GetTiffSampleInfo(depth, out bitsPerSample, out sampleFormat);

                tiffStack.SetField(TiffTag.IMAGEWIDTH, width);
                tiffStack.SetField(TiffTag.IMAGELENGTH, height);
                tiffStack.SetField(TiffTag.SAMPLESPERPIXEL, channels);
                tiffStack.SetField(TiffTag.BITSPERSAMPLE, bitsPerSample);
                tiffStack.SetField(TiffTag.SAMPLEFORMAT, sampleFormat);
                tiffStack.SetField(TiffTag.ORIENTATION, Orientation.TOPLEFT);
                tiffStack.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
                tiffStack.SetField(TiffTag.COMPRESSION, compression);
                tiffStack.SetField(TiffTag.ROWSPERSTRIP, height);

                if (channels == 1)
                {
                    tiffStack.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK);
                }
                else if (channels == 3)
                {
                    tiffStack.SetField(TiffTag.PHOTOMETRIC, Photometric.RGB);
                }
                else if (channels == 4)
                {
                    tiffStack.SetField(TiffTag.PHOTOMETRIC, Photometric.RGB);
                    tiffStack.SetField(TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNASSALPHA });
                }
                else
                {
                    tiffStack.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK);
                }

                tiffStack.SetField(TiffTag.SUBFILETYPE, FileType.PAGE);
                tiffStack.SetField(TiffTag.PAGENUMBER, currentFrameIdx, 0);

                var bytesPerPixel = (bitsPerSample / 8) * channels;
                var rowBytes = width * bytesPerPixel;
                var widthStep = image.WidthStep;

                if (rowBuffer == null || rowBuffer.Length < rowBytes)
                {
                    rowBuffer = new byte[rowBytes];
                }

                var imageData = image.ImageData;
                Volatile.Write(ref activeStage, 2);
                var encodeStart = 0L;

                if (widthStep == rowBytes)
                {
                    var totalBytes = height * rowBytes;
                    if (stripBuffer == null || stripBuffer.Length < totalBytes)
                    {
                        stripBuffer = new byte[totalBytes];
                    }
                    Marshal.Copy(imageData, stripBuffer, 0, totalBytes);
                    Volatile.Write(ref activeStage, 3);
                    encodeStart = Stopwatch.GetTimestamp();
                    if (tiffStack.WriteEncodedStrip(0, stripBuffer, totalBytes) <= 0)
                        Interlocked.Increment(ref stripFailures);
                }
                else
                {
                    Volatile.Write(ref activeStage, 3);
                    encodeStart = Stopwatch.GetTimestamp();
                    for (int row = 0; row < height; row++)
                    {
                        var rowPtr = IntPtr.Add(imageData, row * widthStep);
                        Marshal.Copy(rowPtr, rowBuffer, 0, rowBytes);
                        if (!tiffStack.WriteScanline(rowBuffer, row))
                            Interlocked.Increment(ref stripFailures);
                    }
                }
                var encodeTicks = Stopwatch.GetTimestamp() - encodeStart;
                Interlocked.Add(ref totalEncodeTicks, encodeTicks);
                UpdateMaximum(ref maxEncodeTicks, encodeTicks);
                if (Milliseconds(encodeTicks) > 1) Interlocked.Increment(ref encodeOverOneMillisecond);
                if (Milliseconds(encodeTicks) > 10) Interlocked.Increment(ref encodeOverTenMilliseconds);

                Volatile.Write(ref activeStage, 4);
                var directoryStart = Stopwatch.GetTimestamp();
                if (!tiffStack.WriteDirectory())
                    Interlocked.Increment(ref directoryFailures);
                var directoryTicks = Stopwatch.GetTimestamp() - directoryStart;
                Interlocked.Add(ref totalDirectoryTicks, directoryTicks);
                UpdateMaximum(ref maxDirectoryTicks, directoryTicks);
                currentFrameIdx++;
                var frameTicks = Stopwatch.GetTimestamp() - frameStart;
                Interlocked.Add(ref totalFrameTicks, frameTicks);
                UpdateMaximum(ref maxFrameTicks, frameTicks);
                Interlocked.Increment(ref completedFrames);
            }
            catch (Exception error)
            {
                EmitDiagnostic(string.Format(CultureInfo.InvariantCulture,
                    "TIFF diagnostic exception: path={0} frame={1} stage={2} error={3}",
                    GetCurrentFilePath(), currentFrameIdx, StageName(Volatile.Read(ref activeStage)), error));
                throw;
            }
            finally
            {
                Volatile.Write(ref activeStage, 0);
                Interlocked.Exchange(ref activeFrameStartTicks, 0);
            }
        }

        public void Dispose()
        {
            diagnosticTimer.Dispose();
            ReportProgress(null);
            CloseCurrentFile();
        }

        private static void GetTiffSampleInfo(IplDepth depth, out int bitsPerSample, out SampleFormat sampleFormat)
        {
            switch (depth)
            {
                case IplDepth.U8:
                    bitsPerSample = 8;
                    sampleFormat = SampleFormat.UINT;
                    break;
                case IplDepth.S8:
                    bitsPerSample = 8;
                    sampleFormat = SampleFormat.INT;
                    break;
                case IplDepth.U16:
                    bitsPerSample = 16;
                    sampleFormat = SampleFormat.UINT;
                    break;
                case IplDepth.S16:
                    bitsPerSample = 16;
                    sampleFormat = SampleFormat.INT;
                    break;
                case IplDepth.S32:
                    bitsPerSample = 32;
                    sampleFormat = SampleFormat.INT;
                    break;
                case IplDepth.F32:
                    bitsPerSample = 32;
                    sampleFormat = SampleFormat.IEEEFP;
                    break;
                case IplDepth.F64:
                    bitsPerSample = 64;
                    sampleFormat = SampleFormat.IEEEFP;
                    break;
                default:
                    throw new NotSupportedException(string.Format("Unsupported image depth: {0}", depth));
            }
        }
    }
}
