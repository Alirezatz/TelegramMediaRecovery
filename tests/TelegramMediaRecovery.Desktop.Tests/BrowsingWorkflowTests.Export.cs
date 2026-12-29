using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using SkiaSharp;
using TelegramMediaRecovery.Core.Media;
using TelegramMediaRecovery.Core.Tests;
using TelegramMediaRecovery.Desktop.ViewModels;

namespace TelegramMediaRecovery.Desktop.Tests;

public sealed partial class BrowsingWorkflowTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExportRefreshesCheckedReviewAndCoverageAfterEviction(bool skipGaps)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var first = new byte[StreamingLayout.InSlice];
            var tail = new byte[StreamingLayout.MaxOnlyInHeader - StreamingLayout.InSlice + StreamingLayout.PartSize];
            RecoveryFixture.Wave(11).CopyTo(first, 0);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(first.AsSpan(4), first.Length + tail.Length - 8);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(first.AsSpan(40), first.Length + tail.Length - 44);
            fixture.Add("media_cache", new CacheKey(0x10000, 0x10001), first);
            fixture.Add("media_cache", new CacheKey(0x10000, 0x10002), tail);
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            var stream = Assert.Single(viewModel.Items);
            stream.IsChecked = true;
            viewModel.StateFilter = skipGaps ? CacheState.WithoutGaps : CacheState.All;
            viewModel.ReviewCheckedCommand.Execute(null);
            viewModel.CurrentItem = stream;
            await viewModel.CurrentPreview;

            var tailPlace = fixture.Place(new CacheKey(0x10000, 0x10002));
            var held = Path.Combine(fixture.Root, "held-tail");
            File.Move(tailPlace, held);
            await viewModel.ExportSelectedAsync(fixture.Output);

            Assert.Equal(CacheState.Gaps, stream.StateKind);
            Assert.Equal(100d * first.Length / (first.Length + tail.Length), stream.KnownSpanCoverage, 5);
            Assert.Equal(skipGaps ? 0 : 1, viewModel.SelectedCount);
            Assert.Equal(skipGaps ? 0 : 1, viewModel.VisibleCount);
            Assert.Equal(skipGaps, viewModel.HasSkippedReport);
            if (skipGaps) { Assert.Null(viewModel.CurrentItem); }
            else { Assert.Same(stream, viewModel.CurrentItem); }
            Assert.True(stream.IsChecked);
            viewModel.StateFilter = CacheState.All;
            Assert.Same(stream, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()));
            File.Move(held, tailPlace);
            await viewModel.ExportSelectedAsync(fixture.Output);
            viewModel.StateFilter = CacheState.WithoutGaps;
            Assert.Equal(CacheState.CompletenessUnknown, stream.StateKind);
            Assert.Equal(100, stream.KnownSpanCoverage);
            Assert.Equal(1, viewModel.SelectedCount);
            Assert.Same(stream, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()));
            await viewModel.CancelAndWaitAsync();
        });
    }

    [Fact]
    public async Task BatchEvictionUpdatesEveryRowAndBoundsCollectionRefreshes()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var keys = Enumerable.Range(1, 128).Select(i => new CacheKey(0x780804, (ulong)i)).ToArray();
            foreach (var key in keys) { fixture.Add("cache", key, RecoveryFixture.Bitmap((byte)key.Low)); }
            fixture.Commit();
            using var model = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await model.ScanAsync();
            model.StateFilter = CacheState.Verified;
            model.VisibleSelection = true;
            foreach (var key in keys) { File.Delete(fixture.Place(key)); }
            var refreshes = 0;
            model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(model.VisibleCount)) { refreshes++; } };
            var elapsed = Stopwatch.StartNew();

            await model.ExportSelectedAsync(fixture.Output);

            Assert.Equal(0, model.VisibleCount);
            Assert.Equal(0, model.SelectedCount);
            Assert.All(model.Items, item => Assert.Equal(CacheState.Unavailable, item.StateKind));
            Assert.InRange(refreshes, 1, 2 + (int)Math.Ceiling(elapsed.Elapsed.TotalMilliseconds / 100));
        });
    }

    [Fact]
    public async Task ExportLocksSelectionAndSwitchingMediaResetsPlaybackControls()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            viewModel.Items[0].IsChecked = true;
            var export = viewModel.ExportSelectedAsync(fixture.Output);
            Assert.True(viewModel.IsBusy);
            Assert.False(viewModel.CanEditSource);
            Assert.False(viewModel.CanToggleVisibleSelection);
            viewModel.VisibleSelection = true;
            Assert.Equal(1, viewModel.SelectedCount);
            await export;
            Assert.True(viewModel.CanToggleVisibleSelection);
            var window = CreateOffscreenWindow(viewModel);
            try
            {
                window.Show();
                ((RadioButton)window.FindName("PreviewTab")).IsChecked = true;
                viewModel.CurrentItem = viewModel.Items.First(i => i.Extension == "WAV");
                await viewModel.CurrentPreview;
                var slider = (Slider)window.FindName("Seek");
                var play = (ToggleButton)window.FindName("PlayButton");
                var playPeer = new ToggleButtonAutomationPeer(play);
                var playToggle = (IToggleProvider)playPeer.GetPattern(PatternInterface.Toggle);
                Assert.True(play.IsEnabled);
                Assert.Equal(viewModel.Text["Play"], playPeer.GetName());
                playToggle.Toggle();
                Assert.True(play.IsChecked);
                Assert.Equal(viewModel.Text["Pause"], playPeer.GetName());
                slider.Maximum = 100; slider.Value = 1;
                viewModel.CurrentItem = viewModel.Items.Single(i => i.Extension == "PNG");
                await viewModel.CurrentPreview;
                Assert.Equal(0, slider.Value);
                Assert.Equal(1, slider.Maximum);
                Assert.False(play.IsEnabled);
                Assert.False(play.IsChecked);
                Assert.Null(((MediaElement)window.FindName("Player")).Source);
            }
            finally { await CloseWindowAsync(window); }
        });
    }

    [Fact]
    public async Task AValidSavedFolderClearsAnEarlierRejectedChoice()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            Directory.CreateDirectory(fixture.Output);
            var preference = new ExportFolderPreference(Path.Combine(fixture.Root, "prefs", "folder.txt"));
            preference.Save(fixture.Output);
            using var model = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.InvariantCulture,
                exportFolderPreference: preference)
            { SourcePath = fixture.Source };
            await model.ScanAsync();
            model.Items[0].IsChecked = true;
            model.ChooseExportFolder = () => fixture.Source;
            await model.ChoosePreferredExportFolderAsync();
            Assert.NotEmpty(model.ExportFolderWarning);
            await model.ExportCommand.ExecuteAsync();
            Assert.Equal(fixture.Output, Path.GetDirectoryName(model.LastOutput));
            Assert.Empty(model.ExportFolderWarning);
        });
    }

    [Fact]
    public async Task ExportSummaryReportsSkippedFilesAndLinksToTheirReport()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            foreach (var item in viewModel.Items.Where(item => item.Item.Format.Kind == MediaKind.Image)) { item.IsChecked = true; }
            File.Delete(fixture.Place(new CacheKey(0x780804, 1)));

            await viewModel.ExportSelectedAsync(fixture.Output);

            Assert.Equal("Saved 1 of 2 files · 1 skipped", viewModel.LastExportSummary);
            Assert.True(viewModel.HasSkippedReport);
            string? opened = null;
            viewModel.OpenRequested += path => opened = path;
            Assert.True(viewModel.OpenSkippedCommand.CanExecute(null));
            viewModel.OpenSkippedCommand.Execute(null);
            Assert.Equal(Path.Combine(viewModel.LastOutput, "skipped.csv"), opened);
            Assert.True(File.Exists(opened));
        });
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(1, 3)]
    public async Task SkipGapsStillExcludesAStreamWhenPartsDisappearAfterScanning(int firstLostSlice, int lastLostSlice)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            fixture.Add("cache", new CacheKey(0x780804, 1), Image(SKEncodedImageFormat.Png, false));
            for (var n = 1; n <= 3; n++)
            {
                var slice = new byte[StreamingLayout.InSlice];
                slice.AsSpan().Fill((byte)n);
                if (n == 1) { RecoveryFixture.Wave(11).CopyTo(slice, 0); }
                fixture.Add("media_cache", new CacheKey(0x10000, 0x10000UL + (ulong)n), slice);
            }
            fixture.Commit();

            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            viewModel.StateFilter = CacheState.WithoutGaps;
            viewModel.VisibleSelection = true;
            Assert.Equal(2, viewModel.SelectedCount);

            for (var n = firstLostSlice; n <= lastLostSlice; n++)
            {
                File.Delete(fixture.Place(new CacheKey(0x10000, 0x10000UL + (ulong)n)));
            }
            viewModel.ChooseExportFolder = () => fixture.Output;
            await viewModel.ExportCommand.ExecuteAsync();

            Assert.Equal("Saved 1 of 2 files · 1 skipped", viewModel.LastExportSummary);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(viewModel.LastOutput, "manifest.json")));
            var written = Assert.Single(manifest.RootElement.GetProperty("Files").EnumerateArray());
            Assert.Equal("png", written.GetProperty("Extension").GetString());
            Assert.Contains("MissingFragments", File.ReadAllText(Path.Combine(viewModel.LastOutput, "skipped.csv")));
            Assert.Empty(Directory.EnumerateFiles(viewModel.LastOutput, "*.partial.*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(viewModel.LastOutput, "*.tmp-*", SearchOption.AllDirectories));
        });
    }

    [Fact]
    public async Task ExportFolderPersistsAcrossWindowsAndCanBeChangedFromOptions()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            var settings = new ExportFolderPreference(Path.Combine(fixture.Root, "settings", "export-folder.txt"));
            var newFolder = Directory.CreateDirectory(Path.Combine(fixture.Root, "new exports")).FullName;
            using var first = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.SimplifiedChinese, CultureInfo.GetCultureInfo("zh-CN"),
                exportFolderPreference: settings)
            {
                SourcePath = fixture.Source,
            };
            await ShowOffscreenAsync(first, async window =>
            {
                var button = (Button)window.FindName("ExportCheckedButton");
                await first.ScanAsync();
                first.Items.First().IsChecked = true;
                Assert.Equal("导出已勾选项…", button.Content);

                first.ChooseExportFolder = () => fixture.Source;
                await first.ExportCommand.ExecuteAsync();
                Assert.Equal(first.Text["OutputOverlapsSource"], first.Status);
                Assert.Empty(settings.Load());

                var picks = 0;
                first.ChooseExportFolder = () => { picks++; return fixture.Output; };
                await first.ExportCommand.ExecuteAsync();
                var firstRun = first.LastOutput;
                Assert.Equal(fixture.Output, Path.GetDirectoryName(firstRun));
                Assert.Equal(fixture.Output, settings.Load());
                Assert.Equal("导出已勾选项", button.Content);
                Assert.Equal($"导出到 {fixture.Output}", button.ToolTip);

                await first.ExportCommand.ExecuteAsync();
                Assert.NotEqual(firstRun, first.LastOutput);
                Assert.Equal(fixture.Output, Path.GetDirectoryName(first.LastOutput));
                Assert.Equal(1, picks);
            });

            using var reopened = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.SimplifiedChinese, CultureInfo.GetCultureInfo("zh-CN"),
                exportFolderPreference: settings)
            {
                SourcePath = fixture.Source,
            };
            await ShowOffscreenAsync(reopened, async window =>
            {
                await reopened.ScanAsync();
                reopened.Items.First().IsChecked = true;
                var picks = 0;
                reopened.ChooseExportFolder = () => { picks++; return newFolder; };
                await reopened.ExportCommand.ExecuteAsync();
                Assert.Equal(fixture.Output, Path.GetDirectoryName(reopened.LastOutput));
                Assert.Equal(0, picks);

                var options = (Popup)window.FindName("OptionsPopup");
                var folderText = (TextBlock)window.FindName("ExportFolderText");
                ((Button)window.FindName("OptionsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(options.IsOpen);
                Assert.Equal(fixture.Output, folderText.Text);
                reopened.ChooseExportFolderWithInitialDirectory = initialDirectory =>
                {
                    Assert.Equal(fixture.Output, initialDirectory);
                    return fixture.Source;
                };
                ((Button)window.FindName("ChangeExportFolderButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitUntilAsync(() => options.IsOpen && !reopened.IsBusy);
                Assert.Equal(fixture.Output, settings.Load());
                Assert.Equal(reopened.Text["OutputOverlapsSource"], reopened.ExportFolderWarning);
                reopened.ChooseExportFolder = () => { picks++; return newFolder; };
                ((Button)window.FindName("ChangeExportFolderButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitUntilAsync(() => options.IsOpen && !reopened.IsBusy);
                Assert.Equal(newFolder, folderText.Text);
                Assert.Equal(newFolder, settings.Load());
                Assert.Empty(reopened.ExportFolderWarning);
                Assert.Equal(1, picks);
                if (ScreenshotDirectory is { } output && options.Child is FrameworkElement settingsPanel)
                {
                    try
                    {
                        folderText.SetCurrentValue(TextBlock.TextProperty, @"D:\媒体备份\Telegram");
                        settingsPanel.UpdateLayout();
                        RenderBitmap(settingsPanel, (int)Math.Ceiling(settingsPanel.ActualWidth), (int)Math.Ceiling(settingsPanel.ActualHeight),
                            Path.Combine(output, "export-folder-settings-zh-CN.png"));
                    }
                    finally { folderText.GetBindingExpression(TextBlock.TextProperty)!.UpdateTarget(); }
                }

                options.IsOpen = false;
                await reopened.ExportCommand.ExecuteAsync();
                Assert.Equal(newFolder, Path.GetDirectoryName(reopened.LastOutput));
                Assert.Equal(1, picks);

                var destination = (Button)window.FindName("ExportDestinationButton");
                Assert.True(destination.IsVisible);
                Assert.Equal("导出到 new exports", ((TextBlock)destination.Content).Text);
                Assert.Equal($"导出到 {newFolder}", destination.ToolTip);
                reopened.ChooseExportFolderWithInitialDirectory = initial =>
                {
                    Assert.Equal(newFolder, initial);
                    return fixture.Output;
                };
                destination.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitUntilAsync(() => !reopened.IsBusy && reopened.ExportFolder == fixture.Output);
                Assert.False(options.IsOpen);
                Assert.Equal($"导出到 {fixture.Output}", destination.ToolTip);
                Assert.Equal(newFolder, Path.GetDirectoryName(reopened.LastOutput));

                ((Button)window.FindName("OptionsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                ((Button)window.FindName("ClearExportFolderButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitUntilAsync(() => !reopened.IsBusy);
                Assert.Empty(settings.Load());
                Assert.Equal("首次导出时选择", folderText.Text);
                Assert.False(destination.IsVisible);
            });
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnusableSavedFolderPromptsDuringTheExportOperationAndKeepsTheChoiceOnCancel(bool overlapsSource)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            var unavailable = overlapsSource ? fixture.Source : Path.Combine(fixture.Root, "unavailable");
            var settings = new ExportFolderPreference(Path.Combine(fixture.Root, "export-folder.txt"));
            settings.Save(unavailable);
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.GetCultureInfo("en-US"),
                exportFolderPreference: settings)
            {
                SourcePath = fixture.Source,
            };
            await viewModel.ScanAsync();
            viewModel.Items.First().IsChecked = true;
            var status = viewModel.Status;
            viewModel.ChooseExportFolderWithInitialDirectory = initialDirectory =>
            {
                Assert.True(viewModel.IsBusy);
                Assert.Null(initialDirectory);
                return null;
            };
            await viewModel.ExportCommand.ExecuteAsync();
            Assert.Empty(viewModel.LastOutput);
            Assert.Equal(status, viewModel.Status);
            Assert.Equal(unavailable, settings.Load());
            Assert.Equal(overlapsSource, Directory.Exists(unavailable));
            Assert.Equal(overlapsSource ? viewModel.Text["OutputOverlapsSource"] : string.Empty, viewModel.ExportFolderWarning);

            viewModel.ChooseExportFolder = () => fixture.Output;
            await viewModel.ExportCommand.ExecuteAsync();
            Assert.Equal(fixture.Output, settings.Load());
            Assert.Equal(fixture.Output, Path.GetDirectoryName(viewModel.LastOutput));
        });
    }

    [Fact]
    public Task UnwritablePreferredFolderPromptsForReplacement() => Wpf.Run(async () =>
    {
        using var fixture = Media();
        var unavailable = Directory.CreateDirectory(Path.Combine(fixture.Root, "unavailable"));
        var settings = new ExportFolderPreference(Path.Combine(fixture.Root, "export-folder.txt"));
        settings.Save(unavailable.FullName);
        var acl = unavailable.GetAccessControl();
        var deny = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.CreateDirectories, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        unavailable.SetAccessControl(acl);
        try
        {
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.GetCultureInfo("en-US"),
                exportFolderPreference: settings)
            { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            viewModel.Items.First().IsChecked = true;
            var picks = 0;
            viewModel.ChooseExportFolder = () => { picks++; return fixture.Output; };

            await viewModel.ExportCommand.ExecuteAsync();
            Assert.Equal(1, picks);
            Assert.Equal(fixture.Output, settings.Load());
            Assert.Equal(fixture.Output, Path.GetDirectoryName(viewModel.LastOutput));
            Assert.Empty(unavailable.GetFileSystemInfos());
        }
        finally
        {
            acl.RemoveAccessRuleSpecific(deny);
            unavailable.SetAccessControl(acl);
        }
    });

    [Fact]
    public Task UnreadableSourceLayoutStopsExportWithoutAskingForAnotherFolder() => Wpf.Run(async () =>
    {
        using var fixture = Media();
        var output = Directory.CreateDirectory(fixture.Output);
        var settings = new ExportFolderPreference(Path.Combine(fixture.Root, "export-folder.txt"));
        settings.Save(output.FullName);
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.GetCultureInfo("en-US"),
            exportFolderPreference: settings)
        { SourcePath = fixture.Source };
        await viewModel.ScanAsync();
        viewModel.Items.First().IsChecked = true;
        var picks = 0;
        viewModel.ChooseExportFolder = () => { picks++; return fixture.Output; };

        var generation = new DirectoryInfo(Path.Combine(fixture.Source, "user_data", "cache", "0"));
        var acl = generation.GetAccessControl();
        var deny = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ListDirectory, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        generation.SetAccessControl(acl);
        try
        {
            await viewModel.ExportCommand.ExecuteAsync();
            Assert.Equal(viewModel.Text["SourceLayoutUnverified"], viewModel.Status);
            Assert.Equal(0, picks);
            Assert.Equal(fixture.Output, settings.Load());
            Assert.Empty(output.GetFileSystemInfos());
        }
        finally
        {
            acl.RemoveAccessRuleSpecific(deny);
            generation.SetAccessControl(acl);
        }
    });
}
