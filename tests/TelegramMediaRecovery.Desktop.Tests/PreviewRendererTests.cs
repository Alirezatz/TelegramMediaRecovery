using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;
using TelegramMediaRecovery.Core.Tests;

namespace TelegramMediaRecovery.Desktop.Tests;

public sealed class PreviewRendererTests
{
    [Theory]
    [InlineData(1600, 1000, 104, false, 104, 65)]
    [InlineData(1000, 1600, 104, false, 65, 104)]
    [InlineData(1600, 1000, 1440, true, 1440, 900)]
    public void SvgUsesItsViewBoxAndPreservesTransparency(int width, int height, int maximum, bool utf16,
        int expectedWidth, int expectedHeight)
    {
        var document = $"""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="-10 -20 {width} {height}">
              <defs><rect id="panel" x="-10" y="-20" width="{width / 2}" height="{height}" fill="#f0783c" opacity="0.5"/></defs>
              <use href="#panel"/>
            </svg>
            """;
        var encoding = utf16 ? Encoding.Unicode : new UTF8Encoding(false);
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(document)];

        var preview = PreviewRenderer.Decode(bytes, "svg", maximum);

        Assert.True(preview.IsFrozen);
        Assert.Equal(PixelFormats.Pbgra32, preview.Format);
        Assert.Equal((expectedWidth, expectedHeight), (preview.PixelWidth, preview.PixelHeight));
        var pixel = new byte[4];
        preview.CopyPixels(new Int32Rect(2, 2, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 30, 60, 120, 128 }, pixel);
        preview.CopyPixels(new Int32Rect(expectedWidth - 2, 2, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[4], pixel);
    }

    [Theory]
    [InlineData("href")]
    [InlineData("xlink:href")]
    public void SvgRendersEmbeddedImagesWithoutReadingAnExternalImage(string reference)
    {
        using var fixture = new RecoveryFixture();
        var image = Path.Combine(fixture.Root, "sample.png");
        using var bitmap = new SKBitmap(10, 10, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.Erase(SKColors.Red);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var raster = png.ToArray();
        File.WriteAllBytes(image, raster);
        var document = $"""
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="30" height="10">
              <rect width="10" height="10" fill="blue"/>
              <image x="10" width="10" height="10" {reference}="data:image/png;base64,{Convert.ToBase64String(raster)}"/>
              <image x="20" width="10" height="10" xlink:href="{new Uri(image).AbsoluteUri}"/>
            </svg>
            """;

        var preview = PreviewRenderer.Decode(Encoding.UTF8.GetBytes(document), "svg", 104);

        var pixel = new byte[4];
        preview.CopyPixels(new Int32Rect(5, 5, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, pixel);
        preview.CopyPixels(new Int32Rect(15, 5, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, pixel);
        preview.CopyPixels(new Int32Rect(25, 5, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[4], pixel);
    }

    [Theory]
    [InlineData(1, 104, 0, 1, 2, 3)]
    [InlineData(2, 104, 1, 0, 3, 2)]
    [InlineData(3, 104, 3, 2, 1, 0)]
    [InlineData(4, 104, 2, 3, 0, 1)]
    [InlineData(5, 104, 0, 2, 1, 3)]
    [InlineData(6, 16, 2, 0, 3, 1)]
    [InlineData(6, 1440, 2, 0, 3, 1)]
    [InlineData(7, 104, 3, 1, 2, 0)]
    [InlineData(8, 104, 1, 3, 0, 2)]
    public void JpegAppliesExifOrientationToPreviewPixels(int orientation, int maximum, int topLeft,
        int topRight, int bottomLeft, int bottomRight)
    {
        using var image = new SKBitmap(40, 20, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(image);
        using var paint = new SKPaint();
        SKColor[] colors = [SKColors.Red, SKColors.Green, SKColors.Blue, SKColors.White];
        for (var corner = 0; corner < colors.Length; corner++)
        {
            paint.Color = colors[corner];
            canvas.DrawRect(corner % 2 * 20, corner / 2 * 10, 20, 10, paint);
        }
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 100);
        var original = encoded.ToArray();
        byte[] app1 =
        [
            0xff, 0xe1, 0x00, 0x22, .. "Exif\0\0"u8,
            0x49, 0x49, 0x2a, 0x00, 0x08, 0x00, 0x00, 0x00, // Little-endian TIFF header.
            0x01, 0x00, // One IFD entry.
            0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, (byte)orientation, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
        ];
        byte[] tagged = [.. original.AsSpan(0, 2), .. app1, .. original.AsSpan(2)];
        var unrotated = PreviewRenderer.Decode(original, "jpg", maximum);

        var preview = PreviewRenderer.Decode(tagged, "jpg", maximum);

        Assert.True(preview.IsFrozen);
        var size = orientation >= 5 ? (unrotated.PixelHeight, unrotated.PixelWidth) : (unrotated.PixelWidth, unrotated.PixelHeight);
        Assert.Equal(size, (preview.PixelWidth, preview.PixelHeight));
        int[] expectedCorners = [topLeft, topRight, bottomLeft, bottomRight];
        for (var corner = 0; corner < expectedCorners.Length; corner++)
        {
            Assert.Equal(CornerPixel(unrotated, expectedCorners[corner]), CornerPixel(preview, corner));
        }

        static byte[] CornerPixel(BitmapSource source, int corner)
        {
            var pixel = new byte[4];
            source.CopyPixels(new Int32Rect(corner % 2 * (source.PixelWidth - 1), corner / 2 * (source.PixelHeight - 1), 1, 1), pixel, 4, 0);
            return pixel;
        }
    }

    [Theory]
    [InlineData("webp", 16, 8, 16)]
    [InlineData("webp", 1440, 20, 40)]
    [InlineData("tiff", 16, 8, 16)]
    [InlineData("tiff", 1440, 20, 40)]
    public void WebpAndTiffApplyOrientationAtBothPreviewSizes(string extension, int maximum, int width, int height)
    {
        using var image = new SKBitmap(40, 20, SKColorType.Bgra8888, SKAlphaType.Opaque);
        image.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(image))
        using (var paint = new SKPaint { Color = SKColors.Blue })
        {
            canvas.DrawRect(0, 10, 40, 10, paint);
        }

        var bytes = extension == "webp" ? OrientedWebp(image) : OrientedTiff(image);
        var preview = PreviewRenderer.Decode(bytes, extension, maximum);

        Assert.True(preview.IsFrozen);
        Assert.Equal((width, height), (preview.PixelWidth, preview.PixelHeight));
        var pixel = new byte[4];
        preview.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        Assert.True(pixel[0] > pixel[2]); // The bottom-left blue corner moves to the top left.
    }

    private static byte[] OrientedWebp(SKBitmap image)
    {
        using var encoded = image.Encode(SKEncodedImageFormat.Webp, 100);
        var original = encoded.ToArray();
        // Use the extended WebP header with the EXIF flag and a little-endian IFD for orientation 6.
        byte[] exif = [0x49, 0x49, 0x2a, 0, 8, 0, 0, 0, 1, 0,
            0x12, 0x01, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        byte[] webp = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBPVP8X"u8, 10, 0, 0, 0,
            8, 0, 0, 0, (byte)(image.Width - 1), 0, 0, (byte)(image.Height - 1), 0, 0,
            .. original.AsSpan(12), .. "EXIF"u8, (byte)exif.Length, 0, 0, 0, .. exif];
        BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(4), webp.Length - 8);
        return webp;
    }

    private static byte[] OrientedTiff(SKBitmap image)
    {
        var pixels = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Bgra32,
            null, image.GetPixels(), image.ByteCount, image.RowBytes);
        var metadata = new BitmapMetadata("tiff");
        metadata.SetQuery("/ifd/{ushort=274}", (ushort)6);
        var encoder = new TiffBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(pixels, null, metadata, null));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    [Theory]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'><rect")]
    [InlineData("<!DOCTYPE svg><svg xmlns='http://www.w3.org/2000/svg'/>")]
    public void SvgPreviewReportsInvalidXmlAsADecodeFailure(string document)
    {
        Assert.Throws<InvalidDataException>(() => PreviewRenderer.Decode(Encoding.UTF8.GetBytes(document), "svg", 104));
    }

    [Theory]
    [InlineData(104, 104, 52)]
    [InlineData(1440, 200, 100)]
    public void TiffCanBeDecodedAtBothPreviewSizes(int maximum, int expectedWidth, int expectedHeight)
    {
        const int width = 200;
        const int height = 100;
        var gray = Enumerable.Repeat((byte)128, width * height).ToArray();
        var pixels = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, gray, width);
        var encoder = new TiffBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(pixels));
        using var compressed = new MemoryStream();
        encoder.Save(compressed);

        var preview = PreviewRenderer.Decode(compressed.ToArray(), "tiff", maximum);

        Assert.True(preview.IsFrozen);
        Assert.Equal(PixelFormats.Pbgra32, preview.Format);
        Assert.Equal(expectedWidth, preview.PixelWidth);
        Assert.Equal(expectedHeight, preview.PixelHeight);
        var pixel = new byte[4];
        preview.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 128, 128, 128, 255 }, pixel);
    }

    [Theory]
    [InlineData(1600, 1000, 104, 104, 65)]
    [InlineData(1000, 1600, 104, 65, 104)]
    [InlineData(1600, 1000, 1440, 1440, 900)]
    public void ScaledPngPreservesAspectRatioAndPremultipliedTransparency(int width, int height, int maximum,
        int expectedWidth, int expectedHeight)
    {
        using var source = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(source);
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { Color = new SKColor(240, 120, 60, 128) };
        canvas.DrawRect(0, 0, width / 2, height, paint);
        using var encoded = source.Encode(SKEncodedImageFormat.Png, 100);

        var preview = PreviewRenderer.Decode(encoded.ToArray(), "png", maximum);

        Assert.True(preview.IsFrozen);
        Assert.Equal(PixelFormats.Pbgra32, preview.Format);
        Assert.Equal(expectedWidth, preview.PixelWidth);
        Assert.Equal(expectedHeight, preview.PixelHeight);
        var pixel = new byte[4];
        preview.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 30, 60, 120, 128 }, pixel);
        preview.CopyPixels(new Int32Rect(expectedWidth - 1, 0, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[4], pixel);
    }

    [Fact]
    public void ScaledBmpReadsEmbeddedAlphaAndTopDownRows()
    {
        const int width = 32, height = 16;
        const int pixelOffset = 14 + 124;
        var bytes = new byte[pixelOffset + width * height * 4];
        "BM"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), pixelOffset);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 124); // BITMAPV5HEADER
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), -height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28), 32);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(30), 3); // BI_BITFIELDS
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(54), 0x00ff0000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(58), 0x0000ff00);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(62), 0x000000ff);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(66), 0xff000000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(70), 0x73524742); // sRGB
        for (var pixel = 0; pixel < width * height / 2; pixel++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(pixelOffset + pixel * 4), 0x80f0783c);
        }

        var image = PreviewRenderer.Decode(bytes, "bmp", 8);

        Assert.True(image.IsFrozen);
        Assert.Equal(PixelFormats.Pbgra32, image.Format);
        Assert.Equal((8, 4), (image.PixelWidth, image.PixelHeight));
        var sample = new byte[4];
        image.CopyPixels(new Int32Rect(0, 0, 1, 1), sample, 4, 0);
        Assert.Equal(new byte[] { 30, 60, 120, 128 }, sample);
        image.CopyPixels(new Int32Rect(7, 3, 1, 1), sample, 4, 0);
        Assert.Equal(new byte[4], sample);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScaledBmpPreservesIndexedAndTrueColorPixels(bool indexed)
    {
        const int width = 32, height = 16;
        var stride = width * (indexed ? 1 : 3);
        var pixels = new byte[stride * height];
        var palette = indexed ? new BitmapPalette([Colors.Red, Colors.Blue]) : null;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (indexed) { pixels[y * stride + x] = (byte)(y < height / 2 ? 0 : 1); }
                else { pixels[y * stride + x * 3 + (y < height / 2 ? 2 : 0)] = 255; }
            }
        }
        var source = BitmapSource.Create(width, height, 96, 96, indexed ? PixelFormats.Indexed8 : PixelFormats.Bgr24, palette, pixels, stride);
        var encoder = new BmpBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);

        var image = PreviewRenderer.Decode(encoded.ToArray(), "bmp", 8);

        Assert.True(image.IsFrozen);
        Assert.Equal(PixelFormats.Pbgra32, image.Format);
        Assert.Equal((8, 4), (image.PixelWidth, image.PixelHeight));
        var sample = new byte[4];
        image.CopyPixels(new Int32Rect(0, 0, 1, 1), sample, 4, 0);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, sample);
        image.CopyPixels(new Int32Rect(7, 3, 1, 1), sample, 4, 0);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, sample);
    }

    [Fact]
    public void CancelledPreviewDoesNotStartDecoding()
    {
        Assert.Throws<OperationCanceledException>(() => PreviewRenderer.Decode([], "png", 104, new CancellationToken(canceled: true)));
    }
}
