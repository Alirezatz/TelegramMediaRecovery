using System.Buffers.Binary;
using System.Collections.Specialized;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Tests;
using TelegramMediaRecovery.Desktop.ViewModels;

namespace TelegramMediaRecovery.Desktop.Tests;

public sealed class LiveCatalogTests
{
    private static byte[] PdfHeader() => [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RecycledRowsCannotTakeOverThumbnailRequestsAfterARescan(bool alreadyLoaded) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(41));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var recycled = Assert.Single(vm.Items);
        await vm.ScanAsync();
        var current = Assert.Single(vm.Items);
        Assert.Equal(recycled.Item.Id, current.Item.Id);
        Assert.NotSame(recycled, current);

        if (alreadyLoaded) { await vm.EnsureThumbnailAsync(current); }
        var late = vm.EnsureThumbnailAsync(recycled);
        var active = vm.EnsureThumbnailAsync(current);
        await Task.WhenAll(late, active);

        Assert.NotNull(current.Thumbnail);
        Assert.Null(recycled.Thumbnail);
    });

    [Fact]
    public Task ADelayedSelectionFromThePreviousScanCannotReplaceTheRestoredPreview() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(41));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var previous = Assert.Single(vm.Items);
        vm.CurrentItem = previous;
        await vm.CurrentPreview;
        await vm.ScanAsync();
        await vm.CurrentPreview;
        var current = Assert.Single(vm.Items);
        Assert.Same(current, vm.CurrentItem);
        var image = Assert.IsAssignableFrom<BitmapSource>(vm.PreviewImage);

        vm.CurrentItem = previous;
        await vm.CurrentPreview;

        Assert.Same(current, vm.CurrentItem);
        Assert.Same(image, vm.PreviewImage);
        Assert.Empty(vm.PreviewMessage);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReopeningAnUnavailableVideoRechecksTheBodyWhileKeepingPlaybackDeferred(bool stream) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var key = stream ? new CacheKey(0x10000, 0x50000) : new CacheKey(0x104, 5);
        var bytes = Convert.FromHexString("000000106674797069736F6D00000000");
        fixture.Add(stream ? "media_cache" : "cache", key, bytes);
        fixture.Add("cache", new CacheKey(0x204, 5), RecoveryFixture.Bitmap(21));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var row = Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>());
        row.IsChecked = true;
        vm.CurrentItem = row;
        await vm.CurrentPreview;
        Assert.True(vm.HasCachedVideoThumbnail);
        using (File.Open(fixture.Place(key), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(await vm.PrepareMediaAsync());
            Assert.Equal(CacheState.Unavailable, row.StateKind);
            vm.RequestPreview(row);
            await vm.CurrentPreview;
            Assert.True(vm.HasCachedVideoThumbnail);
            Assert.True(vm.HasMediaPreview);
            Assert.NotEmpty(vm.PreviewMessage);
            Assert.Equal(CacheState.Unavailable, row.StateKind);
        }

        vm.RequestPreview(row);
        await vm.CurrentPreview;
        Assert.Equal(stream ? CacheState.CompletenessUnknown : CacheState.Verified, row.StateKind);
        Assert.True(vm.HasCachedVideoThumbnail);
        Assert.Null(vm.PreviewUri);
        Assert.Empty(vm.PreviewMessage);
        vm.StateFilter = stream ? CacheState.WithoutGaps : CacheState.Verified;
        Assert.Equal(1, vm.SelectedCount);
        Assert.Equal(bytes, File.ReadAllBytes(Assert.IsType<Uri>(await vm.PrepareMediaAsync()).LocalPath));
    });

    [Fact]
    public Task ReopeningACoveredVideoFromTheFilesTabRechecksGapsOnlyAfterTheFirstPreview() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var header = new CacheKey(0x10000, 0x50000);
        var body = header.WithLowDelta(1);
        var bytes = Convert.FromHexString("000000106674797069736F6D00000000000000106D6461740102030405060708");
        fixture.Add("media_cache", header, bytes[..16]);
        fixture.Add("media_cache", body, bytes);
        fixture.Add("cache", new CacheKey(0x204, 5), RecoveryFixture.Bitmap(21));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };

        // A new scan of the same source restores the selection but starts with a fresh preview history.
        for (var scan = 0; scan < 2; scan++)
        {
            vm.SetPreviewVisible(false);
            using (File.Open(fixture.Place(body), FileMode.Open, FileAccess.Read, FileShare.None)) { await vm.ScanAsync(); }
            var video = Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>());
            Assert.Equal(CacheState.Gaps, video.StateKind);
            await OpenPreviewTab(video);
            Assert.Equal(16, video.CachedBytes);

            vm.SetPreviewVisible(false);
            await OpenPreviewTab(video);
            Assert.Equal(bytes.Length, video.CachedBytes);
        }

        async Task OpenPreviewTab(MediaItemViewModel video)
        {
            vm.RequestPreview(video);
            vm.SetPreviewVisible(true);
            await vm.CurrentPreview;
            Assert.True(vm.HasCachedVideoThumbnail);
            Assert.True(vm.IsPreviewDeferred);
            Assert.Null(vm.PreviewUri);
        }
    });

    [Theory]
    [InlineData(CacheState.All, false)]
    [InlineData(CacheState.Verified, true)]
    public Task LosingOneValueRefreshesOnlyAViewThatFiltersOnIt(CacheState state, bool refreshes) => Wpf.Run(() =>
    {
        using var fixture = new RecoveryFixture();
        var first = new CacheKey(1, 512);
        fixture.Add("cache", first, RecoveryFixture.Bitmap(41));
        fixture.Add("cache", first.WithLowDelta(1), RecoveryFixture.Bitmap(42));
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var rows = new MediaList();
        rows.ReplaceItems(session.Scan().Items, UiText.English);
        var criteria = new MediaCriteria(MediaCategory.AllTypes, "", default, UsageChoice.All, state, "", "", "", null, null);
        rows.Apply(criteria, MediaSort.LargestSize);
        var row = rows.Items[0];
        row.IsChecked = true;
        var resets = 0;
        rows.View.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) { resets++; }
        };
        var changes = new List<RecoveryObservation>();
        session.Observed += changes.Add;
        File.Move(fixture.Place(first), Path.Combine(fixture.Root, "held-place"));
        Assert.Throws<InvalidDataException>(() => session.ReadPreviewBytes(row.Item));

        var needsRefresh = rows.ApplyObservations(changes, _ => { });
        if (needsRefresh) { rows.Apply(criteria, MediaSort.LargestSize); }

        Assert.Equal(refreshes, needsRefresh);
        Assert.Equal(refreshes ? 1 : 0, resets);
        Assert.Equal(refreshes ? 1 : 2, rows.VisibleCount);
        Assert.Equal(refreshes ? 0 : 1, rows.SelectedCount);
        Assert.Equal(refreshes ? 1 : 0, rows.ExcludedCheckedCount);
        Assert.True(row.IsChecked);
        Assert.Equal(CacheState.Unavailable, row.StateKind);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ReturningOpusHeaderUpdatesNameSearchFormatAndDateWithoutRescanning() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        // One valid Ogg BOS page, including its CRC, segment table and mono Opus identification packet.
        var page = Convert.FromHexString("4F6767530002000000000000000001000000000000001C9FF5D901134F707573486561640101380180BB0000000000");
        var prefix = page[..18];
        var pdf = PdfHeader();
        var head = new CacheKey(0x10000, 0x50000);
        var body = new CacheKey(0x10000, 0x50001);
        var other = new CacheKey(0x104, 77);
        var headPlace = new PlaceId([1, 2, 3, 4, 5, 6, 7]);
        var bodyPlace = new PlaceId([2, 2, 3, 4, 5, 6, 7]);
        var otherPlace = new PlaceId([3, 2, 3, 4, 5, 6, 7]);
        var first = new DateTimeOffset(2022, 5, 5, 12, 0, 0, TimeSpan.Zero);
        var newest = first.AddYears(2);
        fixture.WritePlace("cache", otherPlace, pdf);
        fixture.WritePlace("media_cache", headPlace, prefix);
        var returningPlace = fixture.WritePlace("media_cache", bodyPlace, page);
        fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(true), .. Store(other, pdf, otherPlace, first.AddYears(1))]);
        fixture.WriteBinlog("media_cache", [.. BinlogBuilder.Header(true), .. Store(head, prefix, headPlace, first),
            .. Store(body, page, bodyPlace, newest)]);
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        MediaItemViewModel audio;
        using (File.Open(returningPlace, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await vm.ScanAsync();
            Assert.Equal(["PDF", "OGG"], vm.ItemsView.Cast<MediaItemViewModel>().Select(row => row.Extension));
            audio = vm.Items.Single(row => row.Extension == "OGG");
            audio.IsChecked = true;
            vm.CurrentItem = audio;
            await vm.CurrentPreview;
        }
        await vm.ExportSelectedAsync(fixture.Output);
        Assert.Equal(["OPUS", "PDF"], vm.ItemsView.Cast<MediaItemViewModel>().Select(row => row.Extension));
        Assert.Equal(["", "opus", "pdf"], vm.FormatOptions.Select(option => option.Key));
        Assert.Equal(newest, audio.Date);
        Assert.EndsWith(".opus", vm.PreviewTitle);
        Assert.EndsWith(".opus", (await vm.PrepareMediaAsync())?.LocalPath);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(vm.LastOutput, "manifest.json")));
        var file = manifest.RootElement.GetProperty("Files")[0];
        Assert.Equal("opus", file.GetProperty("Extension").GetString());
        Assert.Equal(newest, DateTimeOffset.Parse(file.GetProperty("Date").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
        vm.Sort = MediaSort.OldestCacheDate;
        Assert.Same(audio, vm.ItemsView.Cast<MediaItemViewModel>().Last());
        vm.DateFrom = newest.LocalDateTime.Date;
        vm.Query = "opus";
        Assert.Same(audio, Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>()));
        vm.Query = "ogg";
        Assert.Empty(vm.ItemsView);
    });

    private static byte[] Store(CacheKey key, byte[] content, PlaceId place, DateTimeOffset date)
    {
        var record = BinlogBuilder.CompactStore(key, content.Length, XxHash32.Compute(content), place);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(40), (uint)date.ToUnixTimeSeconds());
        return record;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FirstOpenKeepsTheFileWhenARecoveredTrackIdentifiesAudio(bool external) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        // A neutral ftyp/isom prefix, followed by moov/trak/mdia/hdlr with a single sound track.
        var prefix = Convert.FromHexString("000000106674797069736F6D00000000");
        byte[] audio = [.. prefix, .. Convert.FromHexString(
            "000000386D6F6F76000000307472616B000000286D6469610000002068646C72" +
            "0000000000000000736F756E000000000000000000000000")];
        var header = new CacheKey(0x10000, 0x50000);
        var body = header.WithLowDelta(1);
        fixture.Add("media_cache", header, prefix);
        fixture.Add("media_cache", body, audio);
        fixture.Add("cache", new CacheKey(0x204, 5), RecoveryFixture.Bitmap(21));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        MediaItemViewModel row;
        using (File.Open(fixture.Place(body), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await vm.ScanAsync();
            row = Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>());
            await vm.EnsureThumbnailAsync(row);
            Assert.NotNull(row.Thumbnail);
            vm.CurrentItem = row;
            await vm.CurrentPreview;
            Assert.True(vm.HasCachedVideoThumbnail);
            Assert.Null(vm.PreviewUri);
        }

        var opened = new List<string>();
        vm.OpenRequested += opened.Add;
        var closes = 0;
        vm.PreviewChanging += () => closes++;
        try
        {
            var handoff = external ? vm.OpenPreviewExternallyAsync() : null;
            var playback = vm.PrepareMediaAsync();
            var repeated = vm.PrepareMediaAsync();
            var uri = Assert.IsType<Uri>(await playback);
            Assert.Equal(uri, await repeated);
            Assert.Equal(uri, vm.PreviewUri);
            if (handoff is not null)
            {
                await handoff;
                Assert.Equal(uri.LocalPath, Assert.Single(opened));
            }
            Assert.Equal(0, closes);
            Assert.Same(row, vm.CurrentItem);
            Assert.Equal("M4A", row.Extension);
            Assert.EndsWith(".m4a", uri.LocalPath);
            Assert.Equal(audio, File.ReadAllBytes(uri.LocalPath));
            Assert.Null(row.Thumbnail);
            Assert.Null(vm.PreviewImage);
            // Recycling this row must not ask the image decoder to read the audio as a thumbnail.
            using (File.Open(fixture.Place(body), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await vm.EnsureThumbnailAsync(row);
                Assert.Equal(uri, await vm.PrepareMediaAsync());
            }

            vm.CurrentItem = null;
            vm.CurrentItem = row;
            await vm.CurrentPreview;
            Assert.Null(vm.PreviewImage);
            Assert.NotNull(vm.PreviewUri);
        }
        finally
        {
            foreach (var path in opened) { File.Delete(path); }
        }
    });

    [Theory]
    [InlineData("cache", CacheState.Verified)]
    [InlineData("media_cache", CacheState.WithoutGaps)]
    public Task RetryingAnUnavailableDocumentRestoresItsCheckedStatus(string database, CacheState filter) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x50000);
        fixture.Add(database, key, PdfHeader());
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var row = Assert.Single(vm.Items);
        vm.StateFilter = filter;
        row.IsChecked = true;
        using (File.Open(fixture.Place(key), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await vm.ExportSelectedAsync(fixture.Output);
            Assert.Equal(CacheState.Unavailable, row.StateKind);
            Assert.Equal(0, vm.SelectedCount);
            vm.StateFilter = CacheState.All;
            vm.RequestPreview(row);
            await vm.CurrentPreview;
            Assert.Equal(CacheState.Unavailable, row.StateKind);
        }
        vm.RequestPreview(row);
        await vm.CurrentPreview;
        vm.StateFilter = filter;
        Assert.Same(row, Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>()));
        Assert.True(row.IsChecked);
        Assert.Equal(1, vm.SelectedCount);
        Assert.Equal(vm.Text["NoEmbeddedPreview"], vm.PreviewMessage);
        Assert.Null(vm.PreviewUri);
        Assert.Null(vm.PreviewImage);
        Assert.False(vm.HasMediaPreview);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LeavingADocumentRetryDoesNotPublishALatePreview(bool closing) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x104, 1);
        fixture.Add("cache", key, PdfHeader());
        fixture.Add("cache", key.WithLowDelta(1), RecoveryFixture.Bitmap(48));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var document = vm.Items.Single(row => row.Extension == "PDF");
        var image = vm.Items.Single(row => row.Extension == "BMP");
        document.IsChecked = true;
        using (File.Open(fixture.Place(key), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await vm.ExportSelectedAsync(fixture.Output);
        }
        Assert.Equal(CacheState.Unavailable, document.StateKind);
        vm.RequestPreview(document);
        var retry = vm.CurrentPreview;
        vm.RequestPreview(document);
        Assert.Same(retry, vm.CurrentPreview);
        if (closing) { await vm.PrepareToCloseAsync(); }
        else { vm.CurrentItem = image; }
        await retry;
        await vm.CurrentPreview;
        Assert.Empty(vm.PreviewMessage);
        Assert.Null(vm.PreviewUri);
        if (closing) { Assert.Null(vm.PreviewImage); }
        else
        {
            Assert.Same(image, vm.CurrentItem);
            Assert.NotNull(vm.PreviewImage);
        }
    });

    [Fact]
    public Task RecheckingASparseDocumentUpdatesCoverageBeyondTheImagePreviewLimit() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var header = new CacheKey(0x10000, 0x50000);
        var tail = header.WithLowDelta(10);
        fixture.Add("media_cache", header, PdfHeader());
        fixture.Add("media_cache", tail, [0x25, 0x25, 0x45, 0x4F, 0x46]);
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var row = Assert.Single(vm.Items);
        Assert.True(row.Bytes > 64 * 1024 * 1024);
        var original = row.KnownSpanCoverage;
        using (File.Open(fixture.Place(tail), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            vm.CurrentItem = row;
            await vm.CurrentPreview;
            Assert.True(row.KnownSpanCoverage < original);
            Assert.Equal(vm.Text["NoEmbeddedPreview"], vm.PreviewMessage);
        }
        vm.RequestPreview(row);
        var retry = vm.CurrentPreview;
        await retry;
        Assert.Same(retry, vm.CurrentPreview);
        Assert.True(row.HasGaps);
        Assert.Equal(original, row.KnownSpanCoverage);
        Assert.Equal(vm.Text["NoEmbeddedPreview"], vm.PreviewMessage);
        Assert.Null(vm.PreviewUri);
        Assert.Null(vm.PreviewImage);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExportingUnchangedAudioKeepsTheExistingPlayerFile(bool stream) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add(stream ? "media_cache" : "cache", new CacheKey(0x10000, 0x50000), RecoveryFixture.Wave(32));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var audio = Assert.Single(vm.Items);
        vm.CurrentItem = audio;
        await vm.CurrentPreview;
        var original = Assert.IsType<Uri>(vm.PreviewUri);
        var closes = 0;
        vm.PreviewChanging += () => closes++;
        audio.IsChecked = true;
        await vm.ExportSelectedAsync(fixture.Output);
        Assert.False(vm.RefreshPreparedMedia());
        Assert.Equal(original, await vm.PrepareMediaAsync());
        Assert.True(File.Exists(original.LocalPath));
        Assert.Equal(0, closes);
    });

    [Theory]
    [InlineData("cache")]
    [InlineData("media_cache")]
    public Task ANewerSuccessfulReadSupersedesAnOlderMediaPreviewFailure(string database) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x50000);
        var bytes = RecoveryFixture.Wave(32);
        fixture.Add(database, key, bytes);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        using var previews = new PreviewController(Dispatcher.CurrentDispatcher);
        var item = Assert.Single(session.Scan().Items);
        var unavailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var deadline = TimeSpan.FromSeconds(10);
        session.Observed += observation =>
        {
            if (observation.CachedBytes != 0) { return; }
            unavailable.TrySetResult();
            release.Wait(deadline);
        };

        var source = fixture.Place(key);
        var held = Path.Combine(fixture.Root, "temporarily-unavailable");
        try
        {
            File.Move(source, held);
            var pending = previews.ShowAsync(session, new MediaItemViewModel(item), default);
            await unavailable.Task.WaitAsync(deadline);
            File.Move(held, source);
            var export = await Task.Run(() => session.Export([item], fixture.Output)).WaitAsync(deadline);
            Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(export.Report.Items).OutputPath!));
            release.Set();

            await pending.WaitAsync(deadline);
            Assert.False(previews.Failed);
            var preview = Assert.IsType<Uri>(previews.Uri);
            Assert.Equal(bytes, File.ReadAllBytes(preview.LocalPath));
        }
        finally
        {
            release.Set();
            await previews.StopAsync();
        }
    });

    [Fact]
    public Task SkippingGapsKeepsCheckedSpansAndExcludesUnfinishedInspections() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var movie = new byte[8192];
        BinaryPrimitives.WriteUInt32BigEndian(movie, 16);
        "ftypisom"u8.CopyTo(movie.AsSpan(4));
        for (var offset = 16; offset < movie.Length; offset += 8)
        {
            BinaryPrimitives.WriteUInt32BigEndian(movie.AsSpan(offset), 8);
            "free"u8.CopyTo(movie.AsSpan(offset + 4));
        }
        fixture.Add("media_cache", new CacheKey(0x10000, 0x50000), movie);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x50200), RecoveryFixture.Wave(32));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();

        var limited = Assert.Single(vm.Items, row => row.InspectionLimited);
        Assert.Equal(vm.Text["StreamInspectionIncomplete"], limited.StreamLengthNote);
        Assert.Equal(2, vm.ItemsView.Cast<MediaItemViewModel>().Count());
        vm.StateFilter = CacheState.WithoutGaps;
        Assert.Equal("WAV", Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>()).Extension);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EqualCoverageFromAnAlternateMappingKeepsThePlayerOnlyForIdenticalBytes(bool identical) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var head = new CacheKey(0x10000, 0x50000);
        var body = new CacheKey(0x10000, 0x50001);
        var first = RecoveryFixture.Wave(3);
        var replacement = identical ? first : RecoveryFixture.Wave(91);
        // The header stores an explicit part table. The body stores raw bytes at the same position.
        var table = new byte[12 + first.Length];
        BinaryPrimitives.WriteInt32LittleEndian(table, 1);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(8), first.Length);
        first.CopyTo(table, 12);
        fixture.Add("media_cache", head, table);
        fixture.Add("media_cache", body, replacement);
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var audio = Assert.Single(vm.Items);
        audio.IsChecked = true;
        Uri original;
        double coverage;
        using (File.Open(fixture.Place(body), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            vm.CurrentItem = audio;
            await vm.CurrentPreview;
            original = Assert.IsType<Uri>(vm.PreviewUri);
            Assert.Equal(first, File.ReadAllBytes(original.LocalPath));
            coverage = audio.KnownSpanCoverage;
        }
        using var held = File.Open(fixture.Place(head), FileMode.Open, FileAccess.Read, FileShare.None);
        await vm.ExportSelectedAsync(fixture.Output);
        Assert.Equal(coverage, audio.KnownSpanCoverage);
        var current = Assert.IsType<Uri>(await vm.PrepareMediaAsync());
        Assert.Equal(identical, original == current);
        Assert.Equal(replacement, File.ReadAllBytes(current.LocalPath));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AlternateBitmapMappingsRefreshOnlyWhenRenderedBytesChange(bool identical) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var head = new CacheKey(0x10000, 0x50000);
        var body = new CacheKey(0x10000, 0x50001);
        var first = RecoveryFixture.Bitmap(3);
        var replacement = identical ? first : RecoveryFixture.Bitmap(91);
        var part = new byte[12 + first.Length];
        BinaryPrimitives.WriteInt32LittleEndian(part, 1);
        BinaryPrimitives.WriteInt32LittleEndian(part.AsSpan(8), first.Length);
        first.CopyTo(part, 12);
        fixture.Add("media_cache", head, part);
        fixture.Add("media_cache", body, replacement);
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        MediaItemViewModel row;
        using (File.Open(fixture.Place(body), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await vm.ScanAsync();
            row = Assert.Single(vm.Items);
            vm.CurrentItem = row;
            await vm.CurrentPreview;
            await vm.EnsureThumbnailAsync(row);
            Assert.Equal(Pixels(PreviewRenderer.Decode(first, "bmp", 1440)), Pixels(vm.PreviewImage!));
            Assert.Equal(Pixels(PreviewRenderer.Decode(first, "bmp", 104)), Pixels(row.Thumbnail!));
        }

        var cached = row.CachedBytes;
        var originalPreview = vm.PreviewImage;
        var originalThumbnail = row.Thumbnail;
        using var held = File.Open(fixture.Place(head), FileMode.Open, FileAccess.Read, FileShare.None);
        row.IsChecked = true;
        await vm.ExportSelectedAsync(fixture.Output);
        await vm.CurrentPreview;
        await vm.EnsureThumbnailAsync(row);

        Assert.Same(row, vm.CurrentItem);
        Assert.True(row.IsChecked);
        Assert.Equal(cached, row.CachedBytes);
        Assert.Equal(identical, ReferenceEquals(originalPreview, vm.PreviewImage));
        Assert.Equal(identical, ReferenceEquals(originalThumbnail, row.Thumbnail));
        Assert.Equal(replacement, File.ReadAllBytes(Assert.Single(Directory.GetFiles(vm.LastOutput, "*.bmp", SearchOption.AllDirectories))));
        Assert.Equal(Pixels(PreviewRenderer.Decode(replacement, "bmp", 1440)), Pixels(vm.PreviewImage!));
        Assert.Equal(Pixels(PreviewRenderer.Decode(replacement, "bmp", 104)), Pixels(row.Thumbnail!));

        static byte[] Pixels(BitmapSource image)
        {
            var stride = (image.PixelWidth * image.Format.BitsPerPixel + 7) / 8;
            var bytes = new byte[stride * image.PixelHeight];
            image.CopyPixels(bytes, stride, 0);
            return bytes;
        }
    });
}
