using TelegramMediaRecovery.Cli;
using TelegramMediaRecovery.Core.Browsing;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class IndexCancellationTests
{
    [Fact]
    public void CancellingWhileWalkingGenerationDirectoriesStopsBeforeTheNextDirectory()
    {
        using var fixture = new RecoveryFixture();
        using var cancellation = new CancellationTokenSource();
        var first = Directory.CreateDirectory(Path.Combine(fixture.Source, "0")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(fixture.Source, "1")).FullName;
        var walked = 0;
        using var generations = CacheVersionStore.EnumerateGenerationDirectories(Directories(), cancellation.Token).GetEnumerator();

        Assert.True(generations.MoveNext());
        Assert.Equal(0, generations.Current.Number);
        var error = Assert.Throws<OperationCanceledException>(() => generations.MoveNext());
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(2, walked);

        IEnumerable<string> Directories()
        {
            walked++;
            yield return first;
            walked++;
            cancellation.Cancel();
            yield return second;
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(20_000)]
    public void TdefCancellationAfterAReadStopsBeforeAnotherReadOrDecryption(int records)
    {
        using var fixture = new RecoveryFixture();
        var payload = RepeatedStores(records);
        fixture.WriteBinlog("cache", payload);
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var binlog = CacheDatabaseLocator.Discover(fixture.Source).Single().Versions().Single().BinlogPath;
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelAfterReadStream(binlog, cancellation);
        using var file = TdefFile.Open(stream, key, binlog);
        Assert.Equal(payload, file.ReadAll(CancellationToken.None));
        stream.Armed = true;
        if (records > 4)
        {
            var error = Assert.Throws<OperationCanceledException>(() => file.ReadAll(cancellation.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.InRange(stream.RequestSize, 1, payload.Length - 1);
        }
        else
        {
            var destination = new byte[payload.Length];
            var encrypted = File.ReadAllBytes(binlog)[^payload.Length..];
            Assert.Throws<OperationCanceledException>(() => file.Read(0, destination.AsSpan(), cancellation.Token));
            Assert.Equal(encrypted, destination);
        }
        Assert.Equal(1, stream.Reads);
    }

    [Fact]
    public void TdefCancellationAfterReadingAnUnalignedHeadStopsBeforeDecryption()
    {
        using var fixture = new RecoveryFixture();
        var path = fixture.WritePlace("cache", PlaceId.FromHex("01020304050607"), RecoveryFixture.Bitmap(34));
        var key = LocalKeyLoader.Load(fixture.Source, "");
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelAfterReadStream(path, cancellation);
        using var file = TdefFile.Open(stream, key, path);
        var destination = new byte[32];
        stream.Armed = true;

        var error = Assert.Throws<OperationCanceledException>(() => file.Read(1, destination.AsSpan(), cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, stream.Reads);
        Assert.Equal(AesCtrCipher.BlockSize, stream.RequestSize);
        Assert.Equal(new byte[destination.Length], destination);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationIsCheckedDuringReplayAndBeforeMaterializingItsResults(bool afterReplay)
    {
        var payload = RepeatedStores(4);
        using var cancellation = new CancellationTokenSource();
        void Replay()
        {
            var header = CacheBasicHeader.Parse(payload);
            var scanner = new CacheBinlogReader.BinlogScanner(payload, header.TrackEstimatedTime, 0,
                CacheRecordLayout.MaxEntrySize, CacheRecordFormat.TelegramDesktop, cancellation.Token);
            if (!afterReplay) { cancellation.Cancel(); }
            scanner.Run();
            if (afterReplay)
            {
                cancellation.Cancel();
                scanner.BuildResult(header);
            }
        }

        var error = Assert.Throws<OperationCanceledException>(Replay);
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public void ScanningAndListingCanBeCancelledInsideTheirOnlyIndex()
    {
        using var fixture = new RecoveryFixture();
        fixture.WriteBinlog("cache", RepeatedStores(450_000));
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var database = Assert.Single(CacheDatabaseLocator.Discover(fixture.Source));
        var arguments = CommandLineArguments.Parse(["--tdata", fixture.Source, "--passcode", "", "--list"]);

        CheckCancellation(token => CacheIndexReader.Read(database, key, cancellationToken: token));
        CheckCancellation(token => Program.Run(arguments, new SystemConsole(), token));
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Fact]
    public void CancelledDiscoveryTakesPrecedenceOverMissingDatabases()
    {
        using var fixture = new RecoveryFixture();
        using var session = new RecoverySession(fixture.Source);
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var cancelled = new CancellationToken(canceled: true);
        var extraction = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            CancellationToken = cancelled,
        });

        Assert.Equal(cancelled, Assert.Throws<OperationCanceledException>(() => session.Scan(cancellationToken: cancelled)).CancellationToken);
        Assert.Equal(cancelled, Assert.Throws<OperationCanceledException>(() => extraction.Run(fixture.Source, key)).CancellationToken);
        Assert.False(Directory.Exists(fixture.Output));
    }

    private static void CheckCancellation(Action<CancellationToken> read)
    {
        using var cancellation = new CancellationTokenSource();
        using var ready = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var canceller = new Thread(() =>
        {
            ready.Set();
            started.Wait();
            cancellation.Cancel();
        });
        canceller.Start();
        try
        {
            // A timer tick on a busy runner can outlast the entire replay. Have a
            // dedicated thread ready to cancel as the single-index operation starts.
            ready.Wait();
            var error = Assert.Throws<OperationCanceledException>(() =>
            {
                started.Set();
                read(cancellation.Token);
            });
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        finally { canceller.Join(); }
    }

    private static byte[] RepeatedStores(int count)
    {
        var header = BinlogBuilder.Header(false);
        var store = BinlogBuilder.CompactStore(new CacheKey(1, 2), 44, 10, new PlaceId([1, 2, 3, 4, 5, 6, 7]), withTime: false);
        var bytes = new byte[header.Length + count * store.Length];
        header.CopyTo(bytes, 0);
        for (var offset = header.Length; offset < bytes.Length; offset += store.Length) { store.CopyTo(bytes, offset); }
        return bytes;
    }

    private sealed class CancelAfterReadStream(string path, CancellationTokenSource stop)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
    {
        public bool Armed { get; set; }
        public int Reads { get; private set; }
        public int RequestSize { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer);
            if (Armed)
            {
                Reads++;
                RequestSize = buffer.Length;
                stop.Cancel();
            }
            return count;
        }
    }
}
