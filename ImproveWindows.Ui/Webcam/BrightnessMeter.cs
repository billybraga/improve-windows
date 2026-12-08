using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.FaceAnalysis;
using Windows.Media.MediaProperties;

namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// A face found in the frame, in fractions (0-1) of the frame size.
/// </summary>
internal sealed record FaceBox(double X, double Y, double Width, double Height);

/// <summary>
/// Average color of the parts of the image that are nearly grey (walls, white sheets, ...), which should come out grey.
/// </summary>
/// <param name="Share">Fraction (0-1) of the image they cover: too little and the color isn't reliable.</param>
internal sealed record NeutralColor(double Red, double Green, double Blue, double Share)
{
    /// <summary>
    /// Above 1, the image is too blue; below, too orange.
    /// </summary>
    public double BlueToRed => Blue / Red;
}

/// <param name="Brightness">Average luma (0-255) of the face, or of the whole frame when there's no face.</param>
/// <param name="Highlights">Luma that only the brightest 5% of the face goes above (shiny forehead, ...).</param>
/// <param name="Sharpness">Contrast between neighboring pixels of the face, relative to its brightness: higher is sharper. Null without a face.</param>
/// <param name="Tones">Black and white points of the whole frame.</param>
internal sealed record Measurement(double Brightness, double Highlights, FaceBox? Face, NeutralColor? Neutral, double? Sharpness, FrameTones Tones);

/// <param name="Shadows">Luma (0-255) that only the darkest 2% of the frame stays below: well above 0 and blacks look washed out grey.</param>
/// <param name="Highlights">Luma that only the brightest 2% of the frame goes above: at 255 and highlights are clipped.</param>
/// <param name="Mean">Average luma of the whole frame, which says how much light the scene sends (face or not).</param>
internal sealed record FrameTones(double Shadows, double Highlights, double Mean);

/// <summary>
/// Measures the brightness of the face from the stream another app (Teams) already has open, in shared read-only mode,
/// so it doesn't change the format or take the camera from that app.
/// Faces are found with the face detector built into Windows.
/// </summary>
internal sealed class BrightnessMeter : IAsyncDisposable
{
    // Focus needs the full detail: at 640x360 the face looks about as sharp at every lens position.
    // In shared mode the frames can only be converted from the format the other app picked, so this is only a request.
    private const uint PreferredWidth = 1920;
    private const uint PreferredHeight = 1080;

    // The whole-frame loops only need every other pixel of every other row
    private const int SampleStep = 2;

    // Only the middle of the face box: its edges catch hair and background
    public const double FaceInnerShare = 0.6;

    private const double HighlightsPercentile = 0.95;
    private const double FrameShadowsPercentile = 0.02;
    private const double FrameHighlightsPercentile = 0.98;

    // Nearly grey: the channels differ by less than this share of the brightest one
    private const double NeutralMaxChroma = 0.2;

    // Too dark is noise, too bright may be clipped in a channel
    private const int NeutralMinLuma = 50;
    private const int NeutralMaxChannel = 245;

    // Skin and hair around the face box aren't neutral
    private const double FaceMargin = 0.3;

    private readonly MediaCapture _mediaCapture;
    private readonly MediaFrameReader _frameReader;
    private readonly FaceDetector _faceDetector;

    // The size of the latest frame, which depends on the format the other app streams in
    private int Width { get; set; }
    private int Height { get; set; }
    private byte[] _pixels = [];
    private byte[] _colorPixels = [];

    private BrightnessMeter(MediaCapture mediaCapture, MediaFrameReader frameReader, FaceDetector faceDetector, string format)
    {
        _mediaCapture = mediaCapture;
        _frameReader = frameReader;
        _faceDetector = faceDetector;
        Format = format;
    }

    /// <summary>
    /// What the frames are read as, for the log.
    /// </summary>
    public string Format { get; }

    /// <summary>
    /// Returns null if no camera's name contains <paramref name="nameMatch"/>.
    /// </summary>
    public static async Task<BrightnessMeter?> StartAsync(string nameMatch)
    {
        if (!FaceDetector.IsSupported)
        {
            throw new PlatformNotSupportedException("The Windows face detector isn't available");
        }

        var groups = await MediaFrameSourceGroup.FindAllAsync();
        var group = groups.FirstOrDefault(
            x => x.DisplayName.Contains(nameMatch, StringComparison.OrdinalIgnoreCase)
                && x.SourceInfos.Any(s => s.SourceKind == MediaFrameSourceKind.Color)
        );

        if (group is null)
        {
            return null;
        }

        var faceDetector = await FaceDetector.CreateAsync();

        var mediaCapture = new MediaCapture();
        try
        {
            await mediaCapture.InitializeAsync(
                new MediaCaptureInitializationSettings
                {
                    SourceGroup = group,
                    SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                    // Converting and scaling on the GPU, like the preview
                    MemoryPreference = MediaCaptureMemoryPreference.Auto,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                }
            );

            var source = mediaCapture.FrameSources.Values.First(x => x.Info.SourceKind == MediaFrameSourceKind.Color);
            var current = source.CurrentFormat;
            var currentDescription = $"{current.Subtype} {current.VideoFormat.Width}x{current.VideoFormat.Height}";

            // From best to most likely to work: what the reader converts may not be supported from the format the
            // other app streams in (OutputFormatNotSupported), and then each frame is converted here
            (string Subtype, BitmapSize? Size)[] attempts =
            [
                (MediaEncodingSubtypes.Bgra8, new BitmapSize { Width = PreferredWidth, Height = PreferredHeight }),
                (MediaEncodingSubtypes.Bgra8, new BitmapSize { Width = current.VideoFormat.Width, Height = current.VideoFormat.Height }),
                (MediaEncodingSubtypes.Bgra8, null),
                (current.Subtype, null),
            ];

            var failures = new List<string>();
            foreach (var (subtype, size) in attempts)
            {
                var frameReader = size is { } requested
                    ? await mediaCapture.CreateFrameReaderAsync(source, subtype, requested)
                    : await mediaCapture.CreateFrameReaderAsync(source, subtype);
                frameReader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;

                var description = size is { } s ? $"{subtype} {s.Width}x{s.Height}" : $"{subtype} native size";
                var status = await frameReader.StartAsync();
                if (status == MediaFrameReaderStartStatus.Success)
                {
                    return new BrightnessMeter(mediaCapture, frameReader, faceDetector, $"{description} from {currentDescription}");
                }

                frameReader.Dispose();
                failures.Add($"{description}: {status}");
                if (status != MediaFrameReaderStartStatus.OutputFormatNotSupported)
                {
                    break;
                }
            }

            throw new InvalidOperationException(
                $"Brightness meter failed to start from {currentDescription} ({string.Join(", ", failures)})"
            );
        }
        catch
        {
            mediaCapture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Why the last <see cref="MeasureAsync"/> returned null, for the status.
    /// </summary>
    public string? WaitingReason { get; private set; }

    /// <summary>
    /// Measures the biggest face of the latest frame; without a face, the whole frame with the center counting 3 times as much.
    /// Null when there's no frame to measure yet, see <see cref="WaitingReason"/>.
    /// </summary>
    public async Task<Measurement?> MeasureAsync()
    {
        using var frame = _frameReader.TryAcquireLatestFrame();
        if (frame is null)
        {
            WaitingReason = "no frame yet";
            return null;
        }

        var videoFrame = frame.VideoMediaFrame;
        using var copiedBitmap = videoFrame is { SoftwareBitmap: null, Direct3DSurface: { } surface }
            ? await SoftwareBitmap.CreateCopyFromSurfaceAsync(surface)
            : null;

        // Compressed (MJPG) frames, when the other app streams in that format, come as a plain buffer
        using var decodedBitmap = copiedBitmap is null && videoFrame?.SoftwareBitmap is null && frame.BufferMediaFrame?.Buffer is { Length: > 0 } buffer
            ? await MjpegDecoder.DecodeAsync(buffer.ToArray())
            : null;
        var frameBitmap = copiedBitmap ?? decodedBitmap ?? videoFrame?.SoftwareBitmap;

        if (frameBitmap is null)
        {
            WaitingReason = $"{frame.Format.Subtype} frames without an image";
            return null;
        }

        WaitingReason = null;

        using var convertedBitmap = frameBitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8
            ? null
            : SoftwareBitmap.Convert(frameBitmap, BitmapPixelFormat.Bgra8);
        var bitmap = convertedBitmap ?? frameBitmap;

        if (bitmap.PixelWidth != Width || bitmap.PixelHeight != Height)
        {
            Width = bitmap.PixelWidth;
            Height = bitmap.PixelHeight;
            _pixels = new byte[Width * Height];
            _colorPixels = new byte[Width * Height * 4];
        }

        bitmap.CopyToBuffer(_colorPixels.AsBuffer());

        // Gray8 is luma, and what the face detector works on
        using var gray = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Gray8);
        gray.CopyToBuffer(_pixels.AsBuffer());

        var faces = await _faceDetector.DetectFacesAsync(gray);
        var face = faces.Count == 0 ? (BitmapBounds?) null : faces.MaxBy(x => x.FaceBox.Width * x.FaceBox.Height)!.FaceBox;

        var histogram = new double[256];
        double? sharpness = null;
        if (face is { } box)
        {
            var insetX = box.Width * (1 - FaceInnerShare) / 2;
            var insetY = box.Height * (1 - FaceInnerShare) / 2;
            var left = (int) (box.X + insetX);
            var top = (int) (box.Y + insetY);
            var right = Math.Min(Width, (int) (box.X + box.Width - insetX));
            var bottom = Math.Min(Height, (int) (box.Y + box.Height - insetY));
            sharpness = MeasureSharpness(left, top, right, bottom);

            for (var y = top; y < bottom; y++)
            {
                for (var x = left; x < right; x++)
                {
                    histogram[_pixels[(y * Width) + x]]++;
                }
            }
        }
        else
        {
            for (var y = 0; y < Height; y += SampleStep)
            {
                var isCenterRow = y >= Height / 4 && y < Height * 3 / 4;
                for (var x = 0; x < Width; x += SampleStep)
                {
                    histogram[_pixels[(y * Width) + x]] += isCenterRow && x >= Width / 4 && x < Width * 3 / 4 ? 3 : 1;
                }
            }
        }

        var (brightness, highlights) = Summarize(histogram);
        var faceBox = face is not { } found
            ? null
            : new FaceBox((double) found.X / Width, (double) found.Y / Height, (double) found.Width / Width, (double) found.Height / Height);

        return new Measurement(brightness, highlights, faceBox, MeasureNeutral(face), sharpness, MeasureTones());
    }

    /// <summary>
    /// Average squared difference between neighboring pixels (edges of glasses, eyes, beard), divided by the squared
    /// average brightness so a brighter image doesn't look sharper.
    /// </summary>
    private double? MeasureSharpness(int left, int top, int right, int bottom)
    {
        double sum = 0, brightness = 0;
        var count = 0;
        for (var y = top; y < bottom - 1; y++)
        {
            for (var x = left; x < right - 1; x++)
            {
                var i = (int) ((y * Width) + x);
                int pixel = _pixels[i];
                var dx = _pixels[i + 1] - pixel;
                var dy = _pixels[i + Width] - pixel;
                sum += (dx * dx) + (dy * dy);
                brightness += pixel;
                count++;
            }
        }

        if (count == 0)
        {
            return null;
        }

        var mean = brightness / count;
        return sum / count / Math.Max(1, mean * mean) * 1000;
    }

    private FrameTones MeasureTones()
    {
        var histogram = new double[256];
        for (var y = 0; y < Height; y += SampleStep)
        {
            for (var x = 0; x < Width; x += SampleStep)
            {
                histogram[_pixels[(y * Width) + x]]++;
            }
        }

        var (mean, _) = Summarize(histogram);
        return new FrameTones(Percentile(histogram, FrameShadowsPercentile), Percentile(histogram, FrameHighlightsPercentile), mean);
    }

    private NeutralColor? MeasureNeutral(BitmapBounds? face)
    {
        // The face box grown by the margin on each side
        var (faceLeft, faceTop, faceRight, faceBottom) = face is { } box
            ? (box.X - (box.Width * FaceMargin), box.Y - (box.Height * FaceMargin),
                box.X + (box.Width * (1 + FaceMargin)), box.Y + (box.Height * (1 + FaceMargin)))
            : (0.0, 0.0, 0.0, 0.0);

        double red = 0, green = 0, blue = 0;
        var count = 0;
        for (var y = 0; y < Height; y += SampleStep)
        {
            for (var x = 0; x < Width; x += SampleStep)
            {
                if (x >= faceLeft && x < faceRight && y >= faceTop && y < faceBottom)
                {
                    continue;
                }

                var i = (int) ((y * Width) + x) * 4;
                int b = _colorPixels[i], g = _colorPixels[i + 1], r = _colorPixels[i + 2];
                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));

                if (max > NeutralMaxChannel || _pixels[(y * Width) + x] < NeutralMinLuma || max - min > max * NeutralMaxChroma)
                {
                    continue;
                }

                red += r;
                green += g;
                blue += b;
                count++;
            }
        }

        return count == 0 ? null : new NeutralColor(red / count, green / count, blue / count, (double) count * SampleStep * SampleStep / (Width * Height));
    }

    private static (double Mean, double Highlights) Summarize(double[] histogram)
    {
        var total = histogram.Sum();
        if (total == 0)
        {
            return (0, 0);
        }

        var mean = histogram.Select((count, luma) => count * luma).Sum() / total;
        return (mean, Percentile(histogram, HighlightsPercentile));
    }

    /// <summary>
    /// The luma that this share of the pixels stays at or below.
    /// </summary>
    private static int Percentile(double[] histogram, double share)
    {
        var total = histogram.Sum();
        var below = 0.0;
        for (var luma = 0; luma < histogram.Length; luma++)
        {
            below += histogram[luma];
            if (below >= total * share)
            {
                return luma;
            }
        }

        return histogram.Length - 1;
    }

    public async ValueTask DisposeAsync()
    {
        await _frameReader.StopAsync();
        _frameReader.Dispose();
        _mediaCapture.Dispose();
    }
}
