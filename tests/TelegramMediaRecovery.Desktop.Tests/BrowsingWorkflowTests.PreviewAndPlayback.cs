using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkiaSharp;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;
using TelegramMediaRecovery.Core.Tests;
using TelegramMediaRecovery.Desktop.ViewModels;

namespace TelegramMediaRecovery.Desktop.Tests;

public sealed partial class BrowsingWorkflowTests
{
    [Fact]
    public Task CachedSvgUsesThePreviewAndThumbnailPathsAndExportsTheOriginal() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var svg = "<svg xmlns='http://www.w3.org/2000/svg' width='2000' height='1000'><rect width='2000' height='1000' fill='red'/></svg>"u8.ToArray();
        fixture.Add("cache", new CacheKey(0x780804, 1), svg);
        fixture.Commit();
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await viewModel.ScanAsync();

        var item = Assert.Single(viewModel.Items);
        Assert.Equal("SVG", item.Extension);
        await viewModel.EnsureThumbnailAsync(item);
        var thumbnail = Assert.IsAssignableFrom<BitmapSource>(item.Thumbnail);
        Assert.Equal((104, 52), (thumbnail.PixelWidth, thumbnail.PixelHeight));
        viewModel.CurrentItem = item;
        await viewModel.CurrentPreview;
        var preview = Assert.IsAssignableFrom<BitmapSource>(viewModel.PreviewImage);
        Assert.Equal((1440, 720), (preview.PixelWidth, preview.PixelHeight));

        item.IsChecked = true;
        await viewModel.ExportSelectedAsync(fixture.Output);
        var exported = Assert.Single(Directory.EnumerateFiles(viewModel.LastOutput, "*.svg", SearchOption.AllDirectories));
        Assert.Equal(svg, File.ReadAllBytes(exported));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVerificationFailureRemovesTheItemFromStrictFiltersAndAllowsRetry(bool inMemoryPreview)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var key = new CacheKey(0x780804, 1);
            fixture.Add("cache", key, RecoveryFixture.Bitmap(22));
            fixture.Commit();
            using var model = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await model.ScanAsync();
            var row = Assert.Single(model.Items);
            row.IsChecked = true;
            model.StateFilter = CacheState.Verified;
            var held = Path.Combine(fixture.Root, "held-image");
            File.Move(fixture.Place(key), held);
            if (inMemoryPreview)
            {
                model.CurrentItem = row;
                await model.CurrentPreview;
            }
            else { await model.ExportSelectedAsync(fixture.Output); }
            Assert.Equal(CacheState.Unavailable, row.StateKind);
            Assert.Equal(0, model.SelectedCount);
            Assert.Equal(0, model.VisibleCount);
            Assert.Null(model.CurrentItem);
            Assert.True(row.IsChecked);
            model.StateFilter = CacheState.WithoutGaps;
            Assert.Equal(0, model.SelectedCount);
            model.StateFilter = CacheState.Unavailable;
            Assert.Equal(row.State, model.CacheFilterLabel);
            Assert.Same(row, Assert.Single(model.ItemsView.Cast<MediaItemViewModel>()));
            File.Move(held, fixture.Place(key));
            model.StateFilter = CacheState.All;
            await model.ExportSelectedAsync(fixture.Output);
            model.StateFilter = CacheState.Verified;
            Assert.Equal(CacheState.Verified, row.StateKind);
            Assert.Equal(1, model.VisibleCount);
            Assert.Equal(1, model.SelectedCount);
            await model.CancelAndWaitAsync();
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task AnObservedRecoveryReplacesTheExternalFileInStrictCheckedReview(bool hasCover, bool retryPreview) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var body = Enumerable.Repeat((byte)0x67, StreamingLayout.MaxOnlyInHeader + StreamingLayout.PartSize).ToArray();
        new byte[] { 0, 0, 0, 16, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6f, 0x6d }.CopyTo(body, 0);
        var tailKey = new CacheKey(0x10000, 0x50002);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x50000), body[..512]);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x50001), body[..StreamingLayout.InSlice]);
        fixture.Add("media_cache", tailKey, body[StreamingLayout.InSlice..]);
        if (hasCover) { fixture.Add("cache", new CacheKey(0x204, 5), RecoveryFixture.Bitmap(12)); }
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        var opened = new List<string>();
        vm.OpenRequested += opened.Add;
        await vm.ScanAsync();
        var video = vm.Items.Single(row => row.Item.Format.Kind == MediaKind.Video);
        video.IsChecked = true;
        using (File.Open(fixture.Place(tailKey), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            vm.CurrentItem = video;
            await vm.CurrentPreview;
            await vm.OpenPreviewExternallyAsync();
            Assert.Equal(CacheState.Gaps, video.StateKind);
            var partial = File.ReadAllBytes(Assert.Single(opened));
            Assert.Equal(body.Length, partial.Length);
            Assert.Equal(0, partial[^1]);
        }

        if (retryPreview)
        {
            vm.RequestPreview(video);
            await vm.CurrentPreview;
            Assert.True(vm.HasCachedVideoThumbnail);
            Assert.Null(vm.PreviewUri);
        }
        else { await vm.ExportSelectedAsync(fixture.Output); }
        Assert.Equal(0, File.ReadAllBytes(opened[0])[^1]);
        Assert.Equal(CacheState.CompletenessUnknown, video.StateKind);
        vm.StateFilter = CacheState.WithoutGaps;
        vm.ReviewCheckedCommand.Execute(null);
        Assert.Same(video, vm.CurrentItem);
        await vm.OpenPreviewExternallyAsync();
        Assert.Equal(2, opened.Count);
        Assert.NotEqual(opened[0], opened[1]);
        Assert.Equal(body, File.ReadAllBytes(opened[1]));
        foreach (var path in opened) { File.Delete(path); }
    });

    [Fact]
    public Task EqualCoverageWithDifferentAvailableRangesReplacesTheTemporaryFile() => Wpf.Run(async () =>
    {
        var samples = Enumerable.Repeat((byte)61, StreamingLayout.InSlice).ToArray();
        RecoveryFixture.Wave(61).CopyTo(samples, 0);
        var quarter = samples.Length / 4;
        static byte[] Parts(byte[] data, int middle)
        {
            var length = data.Length / 4;
            using var output = new MemoryStream();
            using var writer = new BinaryWriter(output);
            writer.Write(3);
            foreach (var index in new[] { 0, middle, 3 })
            {
                writer.Write(index * length);
                writer.Write(length);
                writer.Write(data, index * length, length);
            }
            return output.ToArray();
        }
        using var fixture = new RecoveryFixture();
        var header = new CacheKey(0x10000, 0x50000);
        var body = new CacheKey(0x10000, 0x50001);
        var tail = new byte[StreamingLayout.InSlice / 2];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(samples.AsSpan(4), samples.Length + tail.Length - 8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(samples.AsSpan(40), samples.Length + tail.Length - 44);
        fixture.Add("media_cache", header, Parts(samples, 1));
        fixture.Add("media_cache", body, Parts(samples, 2));
        fixture.Add("media_cache", new CacheKey(0x10000, 0x50002), Parts(tail, 2));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        var opened = new List<string>();
        vm.OpenRequested += opened.Add;
        await vm.ScanAsync();
        var audio = Assert.Single(vm.Items);
        audio.IsChecked = true;
        using (File.Open(fixture.Place(body), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            vm.CurrentItem = audio;
            await vm.CurrentPreview;
            await vm.OpenPreviewExternallyAsync();
            await vm.OpenPreviewExternallyAsync();
            Assert.Equal(opened[0], opened[1]);
            var first = File.ReadAllBytes(opened[0]);
            Assert.Equal(61, first[quarter]);
            Assert.Equal(0, first[2 * quarter]);
            Assert.Equal(75, audio.KnownSpanCoverage);
        }
        using var held = File.Open(fixture.Place(header), FileMode.Open, FileAccess.Read, FileShare.None);
        await vm.ExportSelectedAsync(fixture.Output);
        Assert.Equal(75, audio.KnownSpanCoverage);
        await vm.OpenPreviewExternallyAsync();
        var second = File.ReadAllBytes(opened[2]);
        Assert.NotEqual(opened[0], opened[2]);
        Assert.Equal(0, second[quarter]);
        Assert.Equal(61, second[2 * quarter]);
        await vm.OpenPreviewExternallyAsync();
        Assert.Equal(opened[2], opened[3]);
        foreach (var path in opened.Distinct()) { File.Delete(path); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheSelectedImageRetriesAfterItsCacheReturns(bool recoverDuringExport) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x104, 8);
        fixture.Add("cache", key, RecoveryFixture.Bitmap(51));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var row = Assert.Single(vm.Items);
        row.IsChecked = true;
        vm.ReviewCheckedCommand.Execute(null);
        await ShowOffscreenAsync(vm, async window =>
        {
            SetOffscreenSize(window, 1280);
            window.UpdateLayout();
            await vm.EnsureThumbnailAsync(row);
            async Task ClickPreview()
            {
                window.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var button = Descendants<Button>((DataGrid)window.FindName("MediaGrid")).Single(b =>
                    ReferenceEquals(b.DataContext, row) && AutomationProperties.GetName(b) == row.OpenPreviewLabel);
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await vm.CurrentPreview;
            }
            using (File.Open(fixture.Place(key), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await ClickPreview();
                Assert.Null(vm.PreviewImage);
                Assert.Equal(CacheState.Unavailable, row.StateKind);
            }
            if (recoverDuringExport) { await vm.ExportSelectedAsync(fixture.Output); }
            else { await ClickPreview(); }
            await vm.CurrentPreview;
            Assert.NotNull(vm.PreviewImage);
            Assert.Empty(vm.PreviewMessage);
            Assert.Equal(CacheState.Verified, row.StateKind);
            Assert.Same(row, vm.CurrentItem);
            Assert.Equal(1, vm.SelectedCount);
            var ready = vm.CurrentPreview;
            await ClickPreview();
            Assert.Same(ready, vm.CurrentPreview);
        });
    });

    [Theory]
    [InlineData(UiLanguage.English, "did not pass cache verification")]
    [InlineData(UiLanguage.SimplifiedChinese, "未通过缓存完整性筛选")]
    public Task ConfirmedImageLossUpdatesBothThePreviewAndVerifiedFilterWarning(UiLanguage language, string verificationWarning) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x780804, 1);
        fixture.Add("cache", key, RecoveryFixture.Bitmap(57));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher, language) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var row = Assert.Single(vm.Items);
        await ShowOffscreenAsync(vm, async window =>
        {
            vm.CurrentItem = row;
            await vm.CurrentPreview;
            Assert.NotNull(vm.PreviewImage);
            row.IsChecked = true;
            var held = Path.Combine(fixture.Root, "held.bmp");
            File.Move(fixture.Place(key), held);
            await vm.ExportSelectedAsync(fixture.Output);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Assert.Equal(CacheState.Unavailable, row.StateKind);
            Assert.Same(row, vm.CurrentItem);
            Assert.True(row.IsChecked);
            Assert.Null(vm.PreviewImage);
            Assert.True(((TextBlock)window.FindName("PreviewMessageText")).IsVisible);

            vm.StateFilter = CacheState.Verified;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var warning = (TextBlock)window.FindName("SelectionWarningText");
            Assert.True(warning.IsVisible);
            Assert.Contains(verificationWarning, warning.Text);
            Assert.Equal(0, vm.SelectedCount);

            File.Move(held, fixture.Place(key));
            vm.StateFilter = CacheState.All;
            vm.RequestPreview(row);
            await vm.CurrentPreview;
            Assert.NotNull(vm.PreviewImage);
            Assert.Empty(vm.PreviewMessage);
        });
    });

    [Fact]
    public async Task StreamPreviewWarnsBeforeExportAndKeepsCoverageInDetails()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.WaveWithGap(22, 48));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 920, 560);
                await viewModel.ScanCommand.ExecuteAsync();
                ((RadioButton)window.FindName("PreviewTab")).IsChecked = true;
                viewModel.CurrentItem = Assert.Single(viewModel.Items);
                await viewModel.CurrentPreview;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                Assert.True(viewModel.HasMediaPreview);
                var warning = (TextBlock)window.FindName("PreviewCompletenessWarning");
                Assert.True(warning.IsVisible);
                Assert.Equal(viewModel.Text["StreamGapsWarning"], warning.Text);
                var percent = (TextBlock)window.FindName("CoveragePercentText");
                Assert.False(percent.IsVisible);
                Assert.Equal("检测到缺块", viewModel.CurrentItem.State);
                var seek = (Slider)window.FindName("Seek");
                Assert.True(seek.IsVisible);
                var check = (CheckBox)window.FindName("PreviewCheckBox");
                var selectionWarning = (TextBlock)window.FindName("SelectionWarningText");
                check.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                Assert.True(selectionWarning.IsVisible);
                Assert.Equal(viewModel.Text.Format("CheckedFilesWithGaps", 1), selectionWarning.Text);
                window.UpdateLayout();
                var footer = (Border)window.FindName("ExportPanel");
                var exportButton = (Button)window.FindName("ExportCheckedButton");
                var warningTop = selectionWarning.TranslatePoint(new Point(), footer).Y;
                var exportBottom = exportButton.TranslatePoint(new Point(0, exportButton.ActualHeight), footer).Y;
                Assert.True(warningTop > exportBottom);
                RenderSampleWindow(window, viewModel, "stream-warning-zh-CN.png");

                ((Expander)window.FindName("PreviewDetails")).IsExpanded = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.True(percent.IsVisible);
                Assert.Equal("99.7%", percent.Text);
                RenderSampleWindow(window, viewModel, "stream-coverage-zh-CN.png");
                check.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                Assert.False(selectionWarning.IsVisible);
            });
        });
    }

    [Fact]
    public async Task SelectingVideoPreparesPausedFramesAndResetsThePlayerForAnImage()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            // A recognizable container header with no video samples exercises the preview fallback.
            var header = new byte[32];
            "ftyp"u8.CopyTo(header.AsSpan(4));
            "isom"u8.CopyTo(header.AsSpan(8));
            fixture.Add("cache", new CacheKey(0x780804, 1), header);
            fixture.Add("cache", new CacheKey(0x780804, 2), Image(SKEncodedImageFormat.Png, false));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            await ShowOffscreenAsync(viewModel, async window =>
            {
                var player = (MediaElement)window.FindName("Player");
                viewModel.CurrentItem = viewModel.Items.Single(item => item.Item.Format.Kind == MediaKind.Video);
                await viewModel.CurrentPreview;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                Assert.NotNull(viewModel.PreviewUri);
                Assert.Equal(viewModel.PreviewUri, player.Source);
                Assert.True(player.ScrubbingEnabled);
                Assert.NotEmpty(viewModel.PreviewMessage);
                var status = (TextBlock)window.FindName("VideoPreviewStatus");
                Assert.True(status.IsVisible);
                Assert.Equal(viewModel.PreviewMessage, status.Text);
                Assert.False(((ToggleButton)window.FindName("PlayButton")).IsEnabled);
                var openExternally = (Button)window.FindName("OpenExternallyButton");
                Assert.True(openExternally.IsVisible && openExternally.IsEnabled);
                Assert.Equal(viewModel.Text["OpenExternally"], new ButtonAutomationPeer(openExternally).GetName());

                viewModel.CurrentItem = viewModel.Items.Single(item => item.Item.Format.Kind == MediaKind.Image);
                await viewModel.CurrentPreview;
                Assert.Null(player.Source);
                Assert.False(player.ScrubbingEnabled);
                Assert.Empty(viewModel.PreviewMessage);
                Assert.NotNull(viewModel.PreviewImage);
                Assert.False(status.IsVisible);
            });
        });
    }

    [Fact]
    public async Task VideoShowsItsCoverBeforePlaybackAndKeepsItWhenMaterializationFails()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var header = new byte[32];
            "ftyp"u8.CopyTo(header.AsSpan(4));
            "isom"u8.CopyTo(header.AsSpan(8));
            fixture.Add("cache", new CacheKey(0x104, 5), header);
            fixture.Add("cache", new CacheKey(0x204, 5), Image(SKEncodedImageFormat.Png, false));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            var video = Assert.IsType<MediaItemViewModel>(Assert.Single(viewModel.ItemsView.Cast<object>()));
            Assert.Equal(MediaKind.Video, video.Item.Format.Kind);
            await ShowOffscreenAsync(viewModel, async window =>
            {
                await viewModel.EnsureThumbnailAsync(video);
                Assert.NotNull(video.Thumbnail);
                var player = (MediaElement)window.FindName("Player");
                var play = (ToggleButton)window.FindName("PlayButton");
                var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(play).GetPattern(PatternInterface.Toggle);
                using (File.Open(fixture.Place(new CacheKey(0x104, 5)), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    viewModel.CurrentItem = video;
                    await viewModel.CurrentPreview;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();

                    Assert.True(viewModel.HasCachedVideoThumbnail);
                    Assert.Equal(640, viewModel.PreviewImage?.PixelWidth);
                    Assert.True(((TextBlock)window.FindName("CachedVideoThumbnailLabel")).IsVisible);
                    Assert.Empty(viewModel.PreviewMessage);
                    Assert.Null(viewModel.PreviewUri);
                    Assert.Null(player.Source);
                    Assert.True(play.IsVisible && play.IsEnabled);
                    Assert.False(((Slider)window.FindName("Seek")).IsEnabled);
                    Assert.True(((Button)window.FindName("OpenExternallyButton")).IsVisible);
                    RenderSampleWindow(window, viewModel, "cached-video-thumbnail-zh-CN.png");

                    toggle.Toggle();
                    Assert.Null(await viewModel.PrepareMediaAsync());
                    await WaitUntilAsync(() => play.IsChecked == false);
                    Assert.True(viewModel.HasCachedVideoThumbnail);
                    Assert.NotEmpty(viewModel.PreviewMessage);
                    Assert.True(((TextBlock)window.FindName("PreviewMessageText")).IsVisible);
                }
                var prepared = Assert.IsType<Uri>(await viewModel.PrepareMediaAsync());
                Assert.Null(player.Source);
                toggle.Toggle();
                await WaitUntilAsync(() => player.Source == prepared);
                Assert.True(viewModel.HasCachedVideoThumbnail);
            });
        });
    }

    [Fact]
    public async Task CoveredVideoSharesOneFileAndKeepsTheExternalHandoffWhenSelectionChanges()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var videoBytes = new byte[32];
            "ftypisom"u8.CopyTo(videoBytes.AsSpan(4));
            fixture.Add("cache", new CacheKey(0x104, 5), videoBytes);
            fixture.Add("cache", new CacheKey(0x204, 5), RecoveryFixture.Bitmap(16));
            fixture.Add("cache", new CacheKey(0x104, 6), videoBytes);
            fixture.Add("cache", new CacheKey(0x204, 6), RecoveryFixture.Bitmap(32));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            var opened = new List<string>();
            viewModel.OpenRequested += opened.Add;
            await viewModel.ScanAsync();
            var videos = viewModel.Items.Where(row => row.Item.Format.Kind == MediaKind.Video).ToArray();
            Assert.Equal(2, videos.Length);

            viewModel.CurrentItem = videos[0];
            await viewModel.CurrentPreview;
            Assert.Null(viewModel.PreviewUri);
            var external = viewModel.OpenPreviewExternallyAsync();
            var playback = viewModel.PrepareMediaAsync();
            var repeated = viewModel.PrepareMediaAsync();
            await external;
            var clip = Assert.Single(opened);
            Assert.Equal(clip, (await playback)?.LocalPath);
            Assert.Equal(clip, (await repeated)?.LocalPath);
            Assert.Equal(videoBytes, File.ReadAllBytes(clip));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(clip)!, "*.mp4"));

            viewModel.CurrentItem = videos[1];
            await viewModel.CurrentPreview;
            Assert.Equal(videoBytes, File.ReadAllBytes(clip));
            var stale = viewModel.PrepareMediaAsync();
            var staleOpen = viewModel.OpenPreviewExternallyAsync();
            viewModel.CurrentItem = videos[0];
            await viewModel.CurrentPreview;
            await staleOpen;
            Assert.Null(await stale);
            Assert.Single(opened);
            Assert.Null(viewModel.PreviewUri);
            Assert.Equal(clip, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(clip)!, "*.mp4")));
            await viewModel.ScanAsync();
            await viewModel.PrepareToCloseAsync();
            viewModel.Dispose();
            try { Assert.Equal(videoBytes, File.ReadAllBytes(clip)); }
            finally { File.Delete(clip); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BothVideoPreviewsTryTheNextCoverBeforeAssemblingTheVideo(bool damagedImage) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var primary = new CacheKey(0x780504, 5);
        var larger = RecoveryFixture.Bitmap(85, 4096);
        if (damagedImage) { Array.Clear(larger, 2, larger.Length - 2); }
        fixture.Add("cache", primary, larger);
        fixture.Add("cache", new CacheKey(0x204, 5), RecoveryFixture.Bitmap(51));
        fixture.Add("cache", new CacheKey(0x104, 5), [0, 0, 0, 16, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6f, 0x6d]);
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var video = vm.Items.Single(row => row.Item.Format.Kind == MediaKind.Video);
        Assert.Equal(2, video.Item.VideoThumbnails.Count);
        using var held = damagedImage ? null : File.Open(fixture.Place(primary), FileMode.Open, FileAccess.Read, FileShare.None);
        await vm.EnsureThumbnailAsync(video);
        vm.CurrentItem = video;
        await vm.CurrentPreview;
        Assert.True(vm.HasCachedVideoThumbnail);
        Assert.Null(vm.PreviewUri);
        Assert.Equal(51, CaptureFrame(Assert.IsAssignableFrom<BitmapSource>(video.Thumbnail))[0]);
        Assert.Equal(51, CaptureFrame(Assert.IsAssignableFrom<BitmapSource>(vm.PreviewImage))[0]);
    });

    [Fact]
    public async Task AnEvictedVideoCoverFallsBackToThePausedMediaFile()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var header = new byte[32];
            "ftypisom"u8.CopyTo(header.AsSpan(4));
            var cover = new CacheKey(0x204, 5);
            fixture.Add("cache", new CacheKey(0x104, 5), header);
            fixture.Add("cache", cover, RecoveryFixture.Bitmap(16));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            var video = viewModel.Items.Single(row => row.Item.Format.Kind == MediaKind.Video);
            Assert.NotNull(video.Item.VideoThumbnail);
            File.Delete(fixture.Place(cover));

            viewModel.CurrentItem = video;
            await viewModel.CurrentPreview;
            Assert.False(viewModel.HasCachedVideoThumbnail);
            Assert.Equal(header, File.ReadAllBytes(Assert.IsType<Uri>(viewModel.PreviewUri).LocalPath));
        });
    }

    [Theory]
    [InlineData(UiLanguage.English)]
    [InlineData(UiLanguage.SimplifiedChinese)]
    public Task LosingAnOpenVideoCoverKeepsPlaybackAvailableWithAVisibleStatus(UiLanguage language) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var bytes = new byte[32];
        "ftypisom"u8.CopyTo(bytes.AsSpan(4));
        var coverKey = new CacheKey(0x204, 5);
        fixture.Add("cache", new CacheKey(0x104, 5), bytes);
        fixture.Add("cache", coverKey, RecoveryFixture.Bitmap(16));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher, language)
        {
            SourcePath = fixture.Source,
            UsageFilter = UsageChoice.All,
        };
        await vm.ScanAsync();
        var video = vm.Items.Single(row => row.Format.Kind == MediaKind.Video);
        var cover = vm.Items.Single(row => row.Item == video.Item.VideoThumbnail);
        await ShowOffscreenAsync(vm, async window =>
        {
            vm.CurrentItem = video;
            await vm.CurrentPreview;
            Assert.True(vm.HasCachedVideoThumbnail);
            cover.IsChecked = true;
            File.Delete(fixture.Place(coverKey));
            await vm.ExportSelectedAsync(fixture.Output);
            await WaitUntilAsync(() => vm.PreviewImage is null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var status = (TextBlock)window.FindName("VideoPreviewStatus");
            var play = (ToggleButton)window.FindName("PlayButton");
            Assert.Same(video, vm.CurrentItem);
            Assert.Null(vm.PreviewUri);
            Assert.True(status.IsVisible);
            Assert.Equal(vm.Text["VideoWithoutCover"], status.Text);
            Assert.True(play.IsVisible && play.IsEnabled);
            play.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            play.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            await WaitUntilAsync(() => vm.PreviewUri is not null);
            var prepared = Assert.IsType<Uri>(vm.PreviewUri);
            Assert.Equal(bytes, File.ReadAllBytes(prepared.LocalPath));
            Assert.Null(((MediaElement)window.FindName("Player")).Source);
            Assert.True(status.IsVisible);
            Assert.Equal(vm.Text["VideoWithoutCover"], status.Text);
        });
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReopeningARestoredSelectedStickerRechecksItsBytesAndKeepsPlaybackIntent(bool playing) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x104, 110);
        fixture.Add("cache", key, Sticker(moving: true), tag: 2);
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var sticker = Assert.Single(vm.Items);
        vm.CurrentItem = sticker;
        sticker.IsChecked = true;
        await vm.CurrentPreview;
        if (playing) { vm.ToggleAnimationCommand.Execute(null); }
        var first = vm.PreviewImage;
        using (File.Open(fixture.Place(key), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await vm.ExportSelectedAsync(fixture.Output);
            Assert.Equal(CacheState.Unavailable, sticker.StateKind);
        }
        vm.RequestPreview(sticker);
        await vm.CurrentPreview;
        Assert.Equal(CacheState.Verified, sticker.StateKind);
        Assert.NotSame(first, vm.PreviewImage);
        Assert.True(vm.CanPlayAnimation);
        Assert.Equal(playing, vm.IsAnimationPlaying);
        vm.StateFilter = CacheState.Verified;
        Assert.Equal(1, vm.SelectedCount);
        Assert.Same(sticker, vm.CurrentItem);
        await vm.CancelAndWaitAsync();
    });

    [Fact]
    public Task AReturnedStickerHeaderRefreshesTheOpenPreviewThumbnailAndCategory() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var body = new CacheKey(0x10000, 0x50001);
        var sticker = Sticker();
        fixture.Add("cache", new CacheKey(0x104, 32), "%PDF-1.7"u8.ToArray());
        fixture.Add("media_cache", new CacheKey(0x10000, 0x50000), sticker[..10]);
        fixture.Add("media_cache", body, sticker);
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        MediaItemViewModel row;
        using (File.Open(fixture.Place(body), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await vm.ScanAsync();
            vm.Sort = MediaSort.FileType;
            Assert.Equal(["GZ", "PDF"], vm.ItemsView.Cast<MediaItemViewModel>().Select(item => item.Extension));
            row = vm.Items.Single(item => item.Extension == "GZ");
            vm.CurrentItem = row;
            row.IsChecked = true;
            await vm.CurrentPreview;
            Assert.Null(vm.PreviewImage);
        }
        await vm.ExportSelectedAsync(fixture.Output);
        await vm.CurrentPreview;
        Assert.True(vm.CanPlayAnimation);
        Assert.Equal("TGS", row.Extension);
        Assert.Equal(["PDF", "TGS"], vm.ItemsView.Cast<MediaItemViewModel>().Select(item => item.Extension));
        Assert.EndsWith(".tgs", vm.PreviewTitle);
        await vm.EnsureThumbnailAsync(row);
        Assert.NotNull(row.Thumbnail);
        vm.CategoryFilter = MediaCategory.Stickers;
        vm.UsageFilter = UsageChoice.Sticker;
        Assert.Same(row, Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>()));
        await vm.CancelAndWaitAsync();
    });

    [Fact]
    public async Task AnimationStartsPausedAndSourceReplacementDrainsPreviewWork()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            viewModel.CurrentItem = viewModel.Items.Single(i => i.Extension == "TGS");
            await viewModel.CurrentPreview;
            var surface = Assert.IsType<WriteableBitmap>(viewModel.PreviewImage);
            Assert.True(viewModel.CanPlayAnimation);
            Assert.False(viewModel.IsAnimationPlaying);
            Assert.Equal("Play animation", viewModel.AnimationActionLabel);
            viewModel.ToggleAnimationCommand.Execute(null);
            Assert.True(viewModel.IsAnimationPlaying);
            await Task.Delay(120);
            Assert.Same(surface, viewModel.PreviewImage);
            viewModel.ToggleAnimationCommand.Execute(null);
            Assert.False(viewModel.IsAnimationPlaying);
            var requests = new List<Task>();
            foreach (var item in viewModel.Items)
            {
                viewModel.CurrentItem = item;
                requests.Add(viewModel.CurrentPreview);
            }
            using var replacement = new RecoveryFixture();
            replacement.Add("cache", new CacheKey(1, 1), RecoveryFixture.Bitmap(6));
            replacement.Commit();
            viewModel.SourcePath = replacement.Source;
            await viewModel.ScanAsync();
            await Task.WhenAll(requests);
            await viewModel.CancelAndWaitAsync();
            Assert.Null(viewModel.PreviewImage);
            Assert.Null(viewModel.PreviewUri);
            Assert.Single(viewModel.Items);
        });
    }

    [Fact]
    public async Task MinimizedWindowSuspendsAnimationAndRestoresPlaybackIntent()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            fixture.Add("cache", new CacheKey(30, 1), Sticker(moving: true));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                await viewModel.ScanAsync();
                ((RadioButton)window.FindName("PreviewTab")).IsChecked = true;
                viewModel.CurrentItem = Assert.Single(viewModel.Items);
                await viewModel.CurrentPreview;
                var surface = Assert.IsType<WriteableBitmap>(viewModel.PreviewImage);
                var poster = CaptureFrame(surface);
                viewModel.ToggleAnimationCommand.Execute(null);
                await WaitUntilAsync(() => !poster.AsSpan().SequenceEqual(CaptureFrame(surface)));

                window.WindowState = WindowState.Minimized;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var suspended = CaptureFrame(surface);
                await Task.Delay(240);
                Assert.True(suspended.AsSpan().SequenceEqual(CaptureFrame(surface)));
                Assert.True(viewModel.IsAnimationPlaying);

                window.WindowState = WindowState.Normal;
                await WaitUntilAsync(() => !suspended.AsSpan().SequenceEqual(CaptureFrame(surface)));
                viewModel.ToggleAnimationCommand.Execute(null);
                var paused = CaptureFrame(surface);
                window.WindowState = WindowState.Minimized;
                window.WindowState = WindowState.Normal;
                await Task.Delay(180);
                Assert.True(paused.AsSpan().SequenceEqual(CaptureFrame(surface)));
                Assert.False(viewModel.IsAnimationPlaying);
            });
        });
    }

    [Fact]
    public async Task OffscreenThumbnailRequestsCanBeCancelledAndPngOutputIsBounded()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            var image = viewModel.Items.Single(i => i.Extension == "PNG");
            var discarded = viewModel.EnsureThumbnailAsync(image);
            viewModel.ReleaseThumbnail(image);
            await discarded;
            Assert.Null(image.Thumbnail);
            await viewModel.EnsureThumbnailAsync(image);
            Assert.NotNull(image.Thumbnail);
            Assert.InRange(image.Thumbnail.PixelWidth, 1, 104);
            Assert.InRange(image.Thumbnail.PixelHeight, 1, 104);
            await viewModel.CancelAndWaitAsync();
        });
    }

    [Fact]
    public async Task RapidScrollingKeepsTheThumbnailQueueBoundedAndFinishesAllWaiters()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var bytes = Image(SKEncodedImageFormat.Png, false);
            for (var n = 1; n <= 80; n++) { fixture.Add("cache", new CacheKey(0x780804, (ulong)n), bytes); }
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            var pending = viewModel.Items.Select(viewModel.EnsureThumbnailAsync).ToArray();
            await Task.WhenAll(pending);
            Assert.NotNull(viewModel.Items[^1].Thumbnail);
            Assert.InRange(viewModel.Items.Count(i => i.Thumbnail is not null), 1, 66);
            await viewModel.CancelAndWaitAsync();
        });
    }

    [Fact]
    public async Task ScrollingRealizesOnlyViewportRowsAndLoadsTheirThumbnails()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var image = Image(SKEncodedImageFormat.Png, false);
            for (var index = 1; index <= 160; index++)
            {
                fixture.Add("cache", new CacheKey(0x780804, (ulong)index), image);
            }
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                await viewModel.ScanAsync();
                var grid = (DataGrid)window.FindName("MediaGrid");
                var selected = Assert.IsType<MediaItemViewModel>(grid.Items[0]);
                selected.IsChecked = true;
                viewModel.CurrentItem = selected;
                window.UpdateLayout();

                var scroll = Descendants<ScrollViewer>(grid).First();
                const int targetIndex = 80;
                var targetOffset = grid.RowHeight * (targetIndex - 0.5);
                scroll.ScrollToVerticalOffset(targetOffset);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                var onePixel = 1 / VisualTreeHelper.GetDpi(grid).DpiScaleY;
                Assert.InRange(Math.Abs(scroll.VerticalOffset - targetOffset), 0, onePixel);
                var viewportRows = (int)Math.Ceiling(scroll.ViewportHeight / grid.RowHeight);
                var realizedRows = Descendants<DataGridRow>(grid).Count();
                Assert.True(realizedRows <= viewportRows + 3, $"A {viewportRows}-row viewport realized {realizedRows} rows.");
                var target = Assert.IsType<MediaItemViewModel>(grid.Items[targetIndex]);
                await WaitUntilAsync(() => target.Thumbnail is not null);
                Assert.Same(selected, viewModel.CurrentItem);
                Assert.True(selected.IsChecked);
                Assert.Equal(new VirtualizationCacheLength(0), VirtualizingPanel.GetCacheLength(grid));
            });
        });
    }

    [Fact]
    public async Task HidingFilesStopsPendingThumbnailWorkAndReturningRestartsIt()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            for (var n = 1; n <= 40; n++)
            {
                fixture.Add("cache", new CacheKey(0x780804, (ulong)n), RecoveryFixture.Bitmap((byte)n));
            }
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 630, 480);
                await viewModel.ScanAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var grid = (DataGrid)window.FindName("MediaGrid");
                var item = viewModel.ItemsView.Cast<MediaItemViewModel>().Last();
                Assert.Null(item.Thumbnail);

                var pending = viewModel.EnsureThumbnailAsync(item);
                ((RadioButton)window.FindName("PreviewTab")).IsChecked = true;
                await pending.WaitAsync(TimeSpan.FromSeconds(3));
                await viewModel.EnsureThumbnailAsync(item);
                Assert.False(grid.IsVisible);
                Assert.Null(item.Thumbnail);

                ((RadioButton)window.FindName("FilesTab")).IsChecked = true;
                grid.ScrollIntoView(item);
                await WaitUntilAsync(() => item.Thumbnail is not null);
                Assert.True(grid.IsVisible);
            });
        });
    }

    private static byte[] CaptureFrame(BitmapSource surface)
    {
        var stride = (surface.PixelWidth * surface.Format.BitsPerPixel + 7) / 8;
        var pixels = new byte[surface.PixelHeight * stride];
        surface.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}
