using System.Security.Cryptography;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class StreamPublicationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(4096)]
    public void APlanWithoutVerifiedBytesCannotPublishAFile(int priorSize)
    {
        using var fixture = new RecoveryFixture();
        var plan = StreamedFilePlanner.BuildPlan([Entry(RecoveryFixture.Bitmap(1))], _ => null).WithMinimumSize(priorSize);
        var destination = Path.Combine(fixture.Root, "missing.bmp");

        Assert.Throws<InvalidDataException>(() => StreamedFileWriter.Write(plan, destination));
        Assert.Empty(Directory.EnumerateFiles(fixture.Root));
    }

    [Fact]
    public void CancellationTakesPrecedenceEvenWhenNoFragmentsSurvive()
    {
        using var fixture = new RecoveryFixture();
        var plan = StreamedFilePlanner.BuildPlan([Entry(RecoveryFixture.Bitmap(1))], _ => null);
        var cancelled = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() =>
            StreamedFileWriter.Write(plan, Path.Combine(fixture.Root, "cancelled.bmp"), cancelled));

        Assert.Equal(cancelled, error.CancellationToken);
        Assert.Empty(Directory.EnumerateFiles(fixture.Root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheDestinationAppearsOnlyAfterRecheckingThePlan(bool computeHash)
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(1);
        var destination = Path.Combine(fixture.Root, "recovered.bmp");
        var reads = 0;
        var plan = StreamedFilePlanner.BuildPlan([Entry(bytes)], _ =>
        {
            reads++;
            Assert.False(File.Exists(destination));
            return bytes;
        });

        var digest = StreamedFileWriter.Write(plan, destination, computeHash: computeHash);
        Assert.Equal(2, reads);
        Assert.Equal(computeHash ? Convert.ToHexStringLower(SHA256.HashData(bytes)) : string.Empty, digest);
        Assert.Equal(destination, Assert.Single(Directory.EnumerateFiles(fixture.Root)));
        Assert.Equal(bytes, File.ReadAllBytes(destination));
    }

    [Fact]
    public void ACompetingPublishDuringVerificationKeepsTheWinningFileAndRemovesStaging()
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(1);
        var destination = Path.Combine(fixture.Root, "recovered.bmp");
        var reads = 0;
        var plan = StreamedFilePlanner.BuildPlan([Entry(bytes)], _ =>
        {
            if (++reads == 2) { File.WriteAllBytes(destination, [7, 8, 9]); }
            return bytes;
        });

        Assert.Throws<IOException>(() => StreamedFileWriter.Write(plan, destination));
        Assert.Equal(destination, Assert.Single(Directory.EnumerateFiles(fixture.Root)));
        Assert.Equal<byte>([7, 8, 9], File.ReadAllBytes(destination));
    }

    private static CacheEntry Entry(byte[] bytes) =>
        new(new CacheKey(1, 0), PlaceId.Empty, bytes.Length, XxHash32.Compute(bytes), 0, default, default, 0);
}
