using System.IO.Compression;
using System.Text;
using TelegramMediaRecovery.Core.Browsing;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class GzipIdentificationTests
{
    [Fact]
    public void OrdinaryGzipDetectionAllocatesABoundedSampleAtEitherSize()
    {
        var small = Compress("a regular gzip document"u8);
        var data = new byte[2 * 1024 * 1024];
        new Random(47).NextBytes(data);
        var large = Compress(data);
        Assert.True(large.Length > 1024 * 1024);
        _ = MediaSniffer.Detect(small);
        _ = MediaSniffer.Detect(large);

        foreach (var member in new[] { small, large })
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var format = MediaSniffer.Detect(member);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal("gz", format.Extension);
            Assert.InRange(allocated, 0, 32 * 1024);
        }
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("media_cache")]
    public void BrowsingAndExtractionRecognizeStickersAfterOptionalGzipFields(string database)
    {
        using var fixture = new RecoveryFixture();
        var random = new byte[650];
        new Random(91).NextBytes(random);
        var json = Encoding.UTF8.GetBytes("{\"padding\":\"" + Convert.ToBase64String(random)
            + "\",\"v\":\"5.7.4\",\"fr\":30,\"ip\":0,\"op\":60,\"w\":512,\"h\":512,\"layers\":[]}");
        var sticker = WithOptionalHeader(Compress(json));
        using (var verify = new GZipStream(new MemoryStream(sticker), CompressionMode.Decompress))
        using (var decoded = new MemoryStream())
        {
            verify.CopyTo(decoded);
            Assert.Equal(json, decoded.ToArray());
        }
        fixture.Add(database, new CacheKey(1, 512), sticker);
        fixture.Add(database, new CacheKey(1, 1024), WithOptionalHeader(Compress("a regular gzip document"u8)));
        fixture.Commit();
        fixture.WritePlace(database, PlaceId.FromHex("AABBCCDDEEFF01"), sticker);
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        var selected = Assert.Single(catalog.Items, item => item.Format.Extension == "tgs");
        Assert.Single(catalog.Items, item => item.Format.Extension == "gz");
        Assert.Equal(sticker, session.ReadPreviewBytes(selected));
        var saved = Assert.Single(session.Export([selected], fixture.Output).Report.Items);
        Assert.Equal(sticker, File.ReadAllBytes(saved.OutputPath!));

        var report = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ComputeHashes = false })
            .Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        Assert.Single(report.Items, item => item.Format.Extension == "gz");
        var indexed = Assert.Single(report.Items, item => item.Source == "binlog" && item.Format.Extension == "tgs");
        Assert.Equal(sticker, File.ReadAllBytes(indexed.OutputPath!));
        Assert.Single(report.Items, item => item.Source == "orphan" && item.Format.Extension == "tgs");
    }

    [Theory]
    [InlineData("""{"translations":{"en":"hello","fr":"bonjour"}}""")]
    [InlineData("""{"service":"map","layers":["roads","terrain"]}""")]
    [InlineData("""{"ip":"127.0.0.1","layers":[]}""")]
    [InlineData("""{"configuration":{"fr":30,"ip":0,"op":60,"layers":[]}}""")]
    [InlineData("""{"fr":"thirty","ip":0,"op":60,"layers":[]}""")]
    public void OrdinaryGzipKeepsItsDocumentFormatWhenItsTextMentionsAnimationProperties(string json)
    {
        var gzip = Compress(Encoding.UTF8.GetBytes(json));
        Assert.Equal("gz", MediaSniffer.Detect(gzip).Extension);
        Assert.Equal("gz", MediaSniffer.DetectPrefix(WithOptionalHeader(gzip)).Extension);
    }

    [Fact]
    public void StickerMetadataCanFollowLayersBeyondTheInitialDeflateSample()
    {
        var payload = new byte[7000];
        new Random(814).NextBytes(payload);
        var layer = "{\"ty\":4,\"nm\":\"" + Convert.ToBase64String(payload) + "\"}";
        const string metadata = "\"v\":\"5.7.4\",\"fr\":60,\"ip\":0,\"op\":60,\"w\":512,\"h\":512";
        foreach (var json in new[] { "{" + metadata + ",\"layers\":[" + layer + "]}", "{\"layers\":[" + layer + "]," + metadata + "}" })
        {
            var sticker = Compress(Encoding.UTF8.GetBytes(json));
            Assert.InRange(sticker.Length, 4097, 64 * 1024);
            Assert.Equal("tgs", MediaSniffer.Detect(sticker).Extension);
        }
    }

    private static byte[] Compress(ReadOnlySpan<byte> bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) { gzip.Write(bytes); }
        return output.ToArray();
    }

    private static byte[] WithOptionalHeader(byte[] gzip)
    {
        // RFC 1952 section 2.3.1. The extra field holds one application-defined subfield.
        using var member = new MemoryStream();
        using var writer = new BinaryWriter(member, Encoding.UTF8, leaveOpen: true);
        var header = gzip[..10];
        header[3] = 0x1E;
        writer.Write(header);
        const ushort extraBytes = 8000;
        writer.Write((ushort)(extraBytes + 4));
        writer.Write("XY"u8);
        writer.Write(extraBytes);
        writer.Write(new byte[extraBytes]);
        writer.Write(Encoding.ASCII.GetBytes(new string('a', 700) + ".json\0"));
        writer.Write("optional comment\0"u8);
        writer.Flush();
        var headerChecksum = Compress(member.ToArray());
        writer.Write(headerChecksum.AsSpan(headerChecksum.Length - 8, 2));
        writer.Write(gzip.AsSpan(10));
        writer.Flush();
        return member.ToArray();
    }
}
