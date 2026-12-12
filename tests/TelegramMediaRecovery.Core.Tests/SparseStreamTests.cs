using System.Runtime.InteropServices;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class SparseStreamTests
{
    [Fact]
    public void NtfsPreviewAndWritersAllocateOnlyTheSurvivingRanges()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new RecoveryFixture();
        if (new DriveInfo(Path.GetPathRoot(fixture.Root)!).DriveFormat != "NTFS") { return; }

        var completeWave = RecoveryFixture.Wave(25);
        var first = new byte[StreamingLayout.PartSize];
        var last = new byte[StreamingLayout.PartSize];
        var random = new Random(5514);
        random.NextBytes(first);
        random.NextBytes(last);
        completeWave.AsSpan(0, 44).CopyTo(first);
        const int lastOffset = 2 * StreamingLayout.InSlice;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(first.AsSpan(4), lastOffset + last.Length - 8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(first.AsSpan(40), lastOffset + last.Length - 44);
        using var encoded = new MemoryStream();
        using (var writer = new BinaryWriter(encoded, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(2);
            writer.Write(0); writer.Write(first.Length); writer.Write(first);
            writer.Write(lastOffset); writer.Write(last.Length); writer.Write(last);
            writer.Write(0); // Folded first slice contains no extra parts.
        }
        var value = encoded.ToArray();
        var entry = new CacheEntry(new CacheKey(1, 0), PlaceId.Empty, value.Length, XxHash32.Compute(value), 0, default, default, 0);
        var plan = StreamedFilePlanner.BuildPlan([entry], _ => value);
        var fromPlan = Path.Combine(fixture.Root, "planned.wav");
        StreamedFileWriter.Write(plan, fromPlan, computeHash: false);

        fixture.Add("media_cache", entry.Key, value);
        fixture.Add("media_cache", new CacheKey(1, 512), completeWave);
        fixture.Commit();
        using var session = new Browsing.RecoverySession(fixture.Source);
        var catalog = session.Scan();
        var partial = Assert.Single(catalog.Items, item => item.HasGaps);
        var complete = Assert.Single(catalog.Items, item => !item.HasGaps);
        using var preview = session.CreatePreview(partial);
        var saved = Assert.Single(session.Export([partial], fixture.Output).Report.Items);
        foreach (var path in new[] { fromPlan, preview.Path, saved.OutputPath! })
        {
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.SparseFile));
            var allocated = GetCompressedFileSizeW(path, out var high);
            Assert.Equal(0u, high);
            Assert.InRange(allocated, 0u, 1024u * 1024);
            using var stream = File.OpenRead(path);
            Assert.Equal(lastOffset + last.Length, stream.Length);
            var actualPart = new byte[first.Length];
            stream.ReadExactly(actualPart);
            Assert.Equal(first, actualPart);
            Assert.Equal(0, stream.ReadByte());
            stream.Position = lastOffset;
            stream.ReadExactly(actualPart);
            Assert.Equal(last, actualPart);
        }
        using var contiguous = session.CreatePreview(complete);
        Assert.False(File.GetAttributes(contiguous.Path).HasFlag(FileAttributes.SparseFile));
        Assert.Equal(completeWave, File.ReadAllBytes(contiguous.Path));

        // A known tail can disappear after the scan. Extending from the last write must create a hole as well.
        var lostTail = Path.Combine(fixture.Root, "lost-tail.wav");
        var rawEntry = new CacheEntry(new CacheKey(1, 0), PlaceId.Empty, first.Length, 0, 0, default, default, 0);
        var actual = StreamedFileWriter.Recover([rawEntry], _ => new CacheValueLease(first), () => StagedFile.CreateNew(lostTail, FileAccess.ReadWrite),
            lastOffset, skipPartialFiles: false, computeHash: false, default);
        Assert.True(actual.Plan.HasGaps);
        Assert.Equal(lastOffset, new FileInfo(lostTail).Length);
        Assert.True(File.GetAttributes(lostTail).HasFlag(FileAttributes.SparseFile));
        Assert.InRange(GetCompressedFileSizeW(lostTail, out _), 0u, 1024u * 1024);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetCompressedFileSizeW(string fileName, out uint high);
}
