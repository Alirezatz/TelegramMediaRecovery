using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using SkiaSharp;
using SkiaSharp.Skottie;
using Svg;
using Svg.Model;
using Svg.Skia;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Desktop;

internal static class PreviewRenderer
{
    private const long MaximumImagePixels = 100_000_000;

    public static BitmapSource Decode(byte[] bytes, string extension, int maximum, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (extension == "tgs")
        {
            using var animation = new StickerPreview(bytes);
            return animation.Frame(0, maximum);
        }
        if (extension == "tiff") { return DecodeTiff(bytes, maximum, cancellationToken); }
        if (extension == "svg") { return DecodeSvg(bytes, maximum, cancellationToken); }

        using var stream = new SKManagedStream(new MemoryStream(bytes, writable: false));
        using var codec = SKCodec.Create(stream) ?? throw UiText.InvalidData("PreviewImageDecodeFailed");
        var original = codec.Info;
        var origin = codec.EncodedOrigin;
        ValidateImageSize(original.Width, original.Height);
        var scale = Math.Min(1f, (float)maximum / Math.Max(original.Width, original.Height));
        if (scale < 1 && codec.EncodedFormat is SKEncodedImageFormat.Png or SKEncodedImageFormat.Bmp)
        {
            // These Skia decoders allocate full frames. Ask WIC for the target dimensions.
            try
            {
                var image = DecodeScaledBitmap(bytes, GetPreviewSize(original.Width, original.Height, maximum), origin);
                cancellationToken.ThrowIfCancellationRequested();
                return image;
            }
            catch (InvalidDataException) when (codec.EncodedFormat == SKEncodedImageFormat.Bmp)
            {
                // Some older BMP encodings are supported only by Skia.
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        var dimensions = codec.GetScaledDimensions(scale);
        var info = new SKImageInfo(Math.Max(1, dimensions.Width), Math.Max(1, dimensions.Height), SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        cancellationToken.ThrowIfCancellationRequested();
        if (result != SKCodecResult.Success)
        {
            var error = UiText.InvalidData("PreviewImageIncomplete");
            error.Data[nameof(SKCodecResult)] = result;
            throw error;
        }
        if (bitmap.Width <= maximum && bitmap.Height <= maximum) { return ToImage(bitmap, origin); }
        var size = GetPreviewSize(bitmap.Width, bitmap.Height, maximum);
        using var resized = bitmap.Resize(new SKImageInfo(size.Width, size.Height,
            SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear))
            ?? throw UiText.InvalidData("PreviewImageResizeFailed");
        return ToImage(resized, origin);
    }

    private static BitmapSource ToImage(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        SKMatrix transform = origin switch
        {
            SKEncodedOrigin.TopRight => SKMatrix.CreateScaleTranslation(-1, 1, width, 0),
            SKEncodedOrigin.BottomRight => SKMatrix.CreateScaleTranslation(-1, -1, width, height),
            SKEncodedOrigin.BottomLeft => SKMatrix.CreateScaleTranslation(1, -1, 0, height),
            SKEncodedOrigin.LeftTop => new(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new(0, -1, height, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new(0, -1, height, -1, 0, width, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new(0, 1, 0, -1, 0, width, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        if (transform.IsIdentity) { return ToImage(bitmap); }
        // The orientations that transpose the stored pixels also swap the output dimensions.
        var transposed = transform.ScaleX == 0;
        using var oriented = new SKBitmap(transposed ? height : width, transposed ? width : height,
            SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(oriented);
        canvas.SetMatrix(in transform);
        canvas.DrawBitmap(bitmap, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        return ToImage(oriented);
    }

    private static BitmapSource DecodeSvg(byte[] bytes, int maximum, CancellationToken cancellationToken)
    {
        using var input = new MemoryStream(bytes, writable: false);
        using var svg = new SKSvg();
        svg.Settings.EnableBrokenImagePlaceholders = false;
        SKPicture picture;
        try
        {
            // Validate the XML before passing the stream to the loader that accepts resource policies.
            using (var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 4 * 1024 * 1024,
            }))
            {
                while (reader.Read()) { cancellationToken.ThrowIfCancellationRequested(); }
            }
            input.Position = 0;
            var parameters = new SvgParameters(null, null, null, new SvgDocumentLoadOptions
            {
                ProcessingMode = SvgProcessingMode.SecureStatic,
                ExternalResources = SvgExternalResourcePolicy.SameDocumentAndDataOnly,
            });
            picture = svg.Load(input, parameters) ?? throw UiText.InvalidData("PreviewImageDecodeFailed");
        }
        catch (SvgProcessingLimitException error) { throw UiText.InvalidData("PreviewImageTooLarge", error); }
        catch (Exception error) when (error is XmlException or FormatException or ArgumentException or NotSupportedException or OverflowException)
        {
            throw UiText.InvalidData("PreviewImageDecodeFailed", error);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var bounds = picture.CullRect;
        if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw UiText.InvalidData("PreviewImageDecodeFailed");
        }
        var scale = Math.Min(1d, (double)maximum / Math.Max(bounds.Width, bounds.Height));
        var width = Math.Clamp((int)Math.Ceiling(bounds.Width * scale), 1, maximum);
        var height = Math.Clamp((int)Math.Ceiling(bounds.Height * scale), 1, maximum);
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale((float)scale);
        canvas.Translate(-bounds.Left, -bounds.Top);
        canvas.DrawPicture(picture);
        cancellationToken.ThrowIfCancellationRequested();
        return ToImage(bitmap);
    }

    private static BitmapSource DecodeTiff(byte[] bytes, int maximum, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        int width;
        int height;
        SKEncodedOrigin origin;
        try
        {
            var decoder = new TiffBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0) { throw UiText.InvalidData("PreviewImageDecodeFailed"); }
            var frame = decoder.Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
            origin = ReadTiffOrientation(frame);
        }
        catch (Exception error) when (error is FormatException or COMException or NotSupportedException)
        {
            throw UiText.InvalidData("PreviewImageDecodeFailed", error);
        }
        ValidateImageSize(width, height);
        cancellationToken.ThrowIfCancellationRequested();
        var target = GetPreviewSize(width, height, Math.Min(maximum, Math.Max(width, height)));
        var image = DecodeScaledBitmap(bytes, target, origin);
        cancellationToken.ThrowIfCancellationRequested();
        return image;
    }

    private static SKEncodedOrigin ReadTiffOrientation(BitmapFrame frame)
    {
        try
        {
            // TIFF 6.0, section 8: IFD tag 274 is the SHORT orientation value (1 through 8).
            if (frame.Metadata is BitmapMetadata metadata && metadata.GetQuery("/ifd/{ushort=274}") is ushort orientation
                && orientation is >= 1 and <= 8)
            {
                return (SKEncodedOrigin)orientation;
            }
        }
        catch (Exception error) when (error is COMException or NotSupportedException or ArgumentException) { }
        return SKEncodedOrigin.TopLeft;
    }

    private static void ValidateImageSize(int width, int height)
    {
        if (width <= 0 || height <= 0) { throw UiText.InvalidData("PreviewImageDecodeFailed"); }
        if ((long)width * height > MaximumImagePixels) { throw UiText.InvalidData("PreviewImageTooLarge"); }
    }

    private static SKSizeI GetPreviewSize(int width, int height, int maximum)
    {
        var longestSide = Math.Max(width, height);
        return new SKSizeI(Math.Max(1, (int)((long)width * maximum / longestSide)),
            Math.Max(1, (int)((long)height * maximum / longestSide)));
    }

    private static BitmapSource DecodeScaledBitmap(byte[] bytes, SKSizeI size, SKEncodedOrigin origin)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.DecodePixelWidth = size.Width;
            image.DecodePixelHeight = size.Height;
            image.EndInit();
            // Detach the thumbnail from the decoder and its original compressed buffer.
            var converted = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
            using var bitmap = new SKBitmap(new SKImageInfo(image.PixelWidth, image.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
            converted.CopyPixels(default, bitmap.GetPixels(), bitmap.ByteCount, bitmap.RowBytes);
            return ToImage(bitmap, origin);
        }
        catch (Exception error) when (error is FormatException or COMException or NotSupportedException)
        {
            throw UiText.InvalidData("PreviewImageIncomplete", error);
        }
    }

    internal static BitmapSource ToImage(SKBitmap bitmap)
    {
        var source = BitmapSource.Create(bitmap.Width, bitmap.Height, 96, 96, PixelFormats.Pbgra32,
            null, bitmap.GetPixels(), bitmap.ByteCount, bitmap.RowBytes);
        source.Freeze();
        return source;
    }
}

internal sealed class StickerPreview : IDisposable
{
    private readonly Animation _animation;
    private SKBitmap? _bitmap;
    private SKCanvas? _canvas;
    public StickerPreview(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var json = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = gzip.Read(buffer)) > 0)
        {
            if (json.Length + read > 16 * 1024 * 1024) { throw UiText.InvalidData("PreviewStickerTooLarge"); }
            json.Write(buffer, 0, read);
        }
        using var data = SKData.CreateCopy(json.ToArray());
        _animation = Animation.Create(data) ?? throw UiText.InvalidData("PreviewStickerInvalid");
    }
    public double Duration => Math.Max(0.1, _animation.Duration.TotalSeconds);
    public BitmapSource Frame(double normalizedTime, int maximum)
    {
        return PreviewRenderer.ToImage(Render(normalizedTime, maximum));
    }
    public SKBitmap Render(double normalizedTime, int maximum)
    {
        if (_bitmap is null || _bitmap.Width != maximum)
        {
            _canvas?.Dispose(); _bitmap?.Dispose();
            _bitmap = new SKBitmap(maximum, maximum, SKColorType.Bgra8888, SKAlphaType.Premul);
            _canvas = new SKCanvas(_bitmap);
        }
        _canvas!.Clear(SKColors.Transparent);
        _animation.Seek(normalizedTime, null);
        _animation.Render(_canvas, new SKRect(0, 0, maximum, maximum));
        return _bitmap;
    }
    public void Dispose() { _canvas?.Dispose(); _bitmap?.Dispose(); _animation.Dispose(); }
}
