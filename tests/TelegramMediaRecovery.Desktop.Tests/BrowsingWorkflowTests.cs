using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkiaSharp;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;
using TelegramMediaRecovery.Core.Tests;
using TelegramMediaRecovery.Desktop.ViewModels;
using TelegramMediaRecovery.Desktop.Views;

namespace TelegramMediaRecovery.Desktop.Tests;

public sealed class BrowsingWorkflowTests
{
    [Theory]
    [InlineData(LanguageSelection.English)]
    [InlineData(LanguageSelection.SimplifiedChinese)]
    public Task DateLabelsUseTheSameCalendarAsTheDateFilter(LanguageSelection language) => Wpf.Run(async () =>
    {
        var previous = CultureInfo.CurrentCulture;
        var systemCulture = CultureInfo.GetCultureInfo("th-TH");
        CultureInfo.CurrentCulture = systemCulture;
        try
        {
            using var fixture = new RecoveryFixture();
            fixture.Add("cache", new CacheKey(0x101, 7), RecoveryFixture.Bitmap(41));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, language, systemCulture) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();

            var item = Assert.Single(viewModel.Items);
            var date = Assert.IsType<DateTime>(item.LocalDate);
            var displayedDate = date.ToString("yyyy-MM-dd", viewModel.WindowLanguage.GetSpecificCulture());
            Assert.StartsWith(displayedDate, item.DateLabel, StringComparison.Ordinal);
            viewModel.DateFrom = date;
            viewModel.DateTo = date;
            Assert.Same(item, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    });

    [Fact]
    public Task MissingTailIsFilteredAndAnUnconfirmedEndShowsNoFullProgressBar() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.Wave(20)[..8192]);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x20000), RecoveryFixture.Wave(21));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
        await ShowOffscreenAsync(vm, async window =>
        {
            await vm.ScanAsync();
            var partial = Assert.Single(vm.Items, row => row.StateKind == CacheState.Gaps);
            Assert.Equal("50%", partial.KnownSpanPercent);
            Assert.Contains("至少", partial.KnownSpanText);
            vm.StateFilter = CacheState.WithoutGaps;
            var continuous = Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>());
            vm.CurrentItem = continuous;
            await vm.CurrentPreview;
            ((Expander)window.FindName("PreviewDetails")).IsExpanded = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.Equal(CacheState.CompletenessUnknown, continuous.StateKind);
            Assert.Contains("结尾未确认", ((TextBlock)window.FindName("PreviewCompletenessWarning")).Text);
            Assert.False(((TextBlock)window.FindName("CoveragePercentText")).IsVisible);
            Assert.Empty(continuous.KnownSpanPercent);
            vm.StateFilter = CacheState.Verified;
            Assert.Empty(vm.ItemsView.Cast<MediaItemViewModel>());
        });
    });

    [Theory]
    [InlineData("idle")]
    [InlineData("double_close")]
    [InlineData("discovery")]
    [InlineData("late_scan")]
    [InlineData("scan")]
    [InlineData("export")]
    [InlineData("preview")]
    public async Task WindowClosingDrainsWorkWithoutReenteringTheClosingEvent(string scenario)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = scenario is "late_scan" or "scan" or "export" or "preview" ? Media() : null;
            var discoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.GetCultureInfo("en-US"), token =>
            {
                discoveryStarted.SetResult();
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                token.ThrowIfCancellationRequested();
                return [];
            })
            {
                SourcePath = fixture?.Source ?? string.Empty,
            };
            if (scenario != "discovery" && fixture is null) { viewModel.SetSourceEditorVisible(true); }
            var errors = new List<Exception>();
            DispatcherUnhandledExceptionEventHandler handler = (_, e) => { errors.Add(e.Exception); e.Handled = true; };
            Dispatcher.CurrentDispatcher.UnhandledException += handler;
            var window = new MainWindow(viewModel)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeCount = 0;
            var busyOnClose = false;
            Task? lateOperation = null;
            window.Closed += (_, _) =>
            {
                busyOnClose = viewModel.IsBusy;
                closeCount++;
                closed.TrySetResult(true);
            };
            try
            {
                window.Show();
                var operation = Task.CompletedTask;
                if (scenario == "discovery")
                {
                    await discoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(viewModel.IsBusy);
                }
                if (scenario == "scan") { operation = viewModel.ScanCommand.ExecuteAsync(); }
                if (scenario == "export")
                {
                    await viewModel.ScanAsync();
                    viewModel.Items[0].IsChecked = true;
                    viewModel.ChooseExportFolder = () => fixture!.Output;
                    operation = viewModel.ExportCommand.ExecuteAsync();
                    Assert.True(viewModel.IsBusy);
                }
                if (scenario == "preview")
                {
                    await viewModel.ScanAsync();
                    viewModel.CurrentItem = viewModel.Items.Single(i => i.Extension == "TGS");
                    await viewModel.CurrentPreview;
                }
                if (scenario == "late_scan")
                {
                    viewModel.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(MainViewModel.CanEditSource) && viewModel.CanEditSource)
                        {
                            lateOperation ??= viewModel.ScanAsync();
                        }
                    };
                }
                window.Close();
                if (scenario == "double_close") { window.Close(); }
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await operation;
                if (lateOperation is not null) { await lateOperation; }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Empty(errors);
                Assert.False(window.IsVisible);
                Assert.Equal(1, closeCount);
                Assert.False(busyOnClose);
                Assert.Null(lateOperation);
                Assert.False(viewModel.CanEditSource);
                Assert.Null(viewModel.PreviewImage);
                Assert.Null(viewModel.PreviewUri);
            }
            finally
            {
                if (window.IsVisible) { window.Close(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                Dispatcher.CurrentDispatcher.UnhandledException -= handler;
            }
        });
    }
    [Fact]
    public async Task ScanFilterPreviewSelectAndExportUseTheSameCatalog()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            Assert.True(viewModel.HasCatalog);
            Assert.Equal(5, viewModel.Items.Count);
            Assert.False(Directory.Exists(fixture.Output));
            viewModel.StateFilter = CacheState.CompletenessUnknown;
            Assert.Equal(2, viewModel.VisibleCount);
            Assert.All(viewModel.ItemsView.Cast<MediaItemViewModel>(), item => Assert.Equal("Completeness unknown", item.State));
            viewModel.StateFilter = CacheState.All;
            viewModel.UsageFilter = UsageChoice.All;
            viewModel.CategoryFilter = MediaCategory.Images;
            Assert.Equal(2, viewModel.VisibleCount);
            Assert.Equal("Select all visible files", viewModel.VisibleSelectionLabel);
            viewModel.VisibleSelection = true;
            Assert.Equal(2, viewModel.SelectedCount);
            viewModel.CategoryFilter = MediaCategory.Audio;
            Assert.Equal(2, viewModel.VisibleCount);
            Assert.Contains("2 hidden by filters", viewModel.SelectionSummary);
            viewModel.ReviewCheckedCommand.Execute(null);
            Assert.True(viewModel.IsReviewingChecked);
            Assert.Equal("Back to results", viewModel.ReviewCheckedLabel);
            Assert.Equal(2, viewModel.VisibleCount);
            Assert.DoesNotContain("hidden by filters", viewModel.SelectionSummary);
            Assert.True(viewModel.VisibleSelection);
            var reviewed = viewModel.ItemsView.Cast<MediaItemViewModel>().ToArray();
            Assert.All(reviewed, item => Assert.Equal(MediaKind.Image, item.Item.Format.Kind));
            reviewed[0].IsChecked = false;
            Assert.Same(reviewed[1], Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()));
            reviewed[1].IsChecked = false;
            Assert.Equal(0, viewModel.SelectedCount);
            Assert.Equal(0, viewModel.VisibleCount);
            Assert.False(viewModel.ExportCommand.CanExecute(null));
            Assert.True(viewModel.ReviewCheckedCommand.CanExecute(null));
            viewModel.ReviewCheckedCommand.Execute(null);
            Assert.False(viewModel.IsReviewingChecked);
            Assert.Equal(MediaCategory.Audio, viewModel.CategoryFilter);
            Assert.Equal(2, viewModel.VisibleCount);
            viewModel.ResetFiltersCommand.Execute(null);
            viewModel.Query = "png";
            Assert.Equal(1, viewModel.VisibleCount);
            var item = viewModel.Items.Single(i => i.Extension == "PNG");
            viewModel.CurrentItem = item;
            await viewModel.CurrentPreview;
            Assert.NotNull(viewModel.PreviewImage);
            await viewModel.EnsureThumbnailAsync(item);
            Assert.NotNull(item.Thumbnail);
            viewModel.VisibleSelection = true;
            await viewModel.ExportSelectedAsync(fixture.Output);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(viewModel.LastOutput, "manifest.json")));
            Assert.Equal(1, manifest.RootElement.GetProperty("Files").GetArrayLength());
            Assert.False(viewModel.IsBusy);
        });
    }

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
    [InlineData(Key.Space)]
    [InlineData(Key.Enter)]
    public Task FileShortcutsUseTheRowReceivingTheKeyInsteadOfThePreviousSelection(Key key) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        fixture.Add("cache", new CacheKey(0x780804, 2), RecoveryFixture.Bitmap(2));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await ShowOffscreenAsync(vm, async window =>
        {
            SetOffscreenSize(window, 900);
            await vm.ScanAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (DataGrid)window.FindName("MediaGrid");
            var previous = Assert.IsType<MediaItemViewModel>(grid.Items[0]);
            var target = Assert.IsType<MediaItemViewModel>(grid.Items[1]);
            vm.CurrentItem = previous;
            grid.CurrentCell = new DataGridCellInfo(target, grid.Columns[1]);
            var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(target));
            var cell = Descendants<DataGridCell>(row).Single(candidate => candidate.Column == grid.Columns[1]);
            Assert.Same(previous, grid.SelectedItem);
            var source = Assert.IsAssignableFrom<PresentationSource>(PresentationSource.FromVisual(cell));
            var press = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            cell.RaiseEvent(press);
            Assert.True(press.Handled);
            Assert.False(previous.IsChecked);
            if (key == Key.Space) { Assert.True(target.IsChecked); }
            else
            {
                Assert.Same(target, vm.CurrentItem);
                Assert.True(((RadioButton)window.FindName("PreviewTab")).IsChecked);
            }
        });
    });

    [Fact]
    public async Task MediaWorkspaceDocksFiltersOnDemandAndBulkChecksVisibleFiles()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            fixture.Add("cache", new CacheKey(0x780804, 1), Image(SKEncodedImageFormat.Png, false));
            fixture.Add("cache", new CacheKey(0x780804, 2), Image(SKEncodedImageFormat.Png, true));
            fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.Wave(35));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 1280, 740);
                var filtersPane = (Border)window.FindName("FiltersPane");
                Assert.False(filtersPane.IsVisible);
                await viewModel.ScanAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var footer = (Border)window.FindName("ExportPanel");
                var selection = (TextBlock)window.FindName("FooterSelectionText");
                var status = (TextBlock)window.FindName("FooterStatusText");
                var exportButton = (Button)window.FindName("ExportCheckedButton");
                Assert.Equal(viewModel.Text["NoFilesChecked"], selection.Text);
                Assert.Equal(viewModel.Text.Format("ScanComplete", 3), status.Text);
                var selectionEnd = selection.TranslatePoint(new Point(selection.ActualWidth, selection.ActualHeight / 2), footer);
                var statusStart = status.TranslatePoint(new Point(0, status.ActualHeight / 2), footer);
                var exportCenter = exportButton.TranslatePoint(new Point(0, exportButton.ActualHeight / 2), footer);
                Assert.True(statusStart.X > selectionEnd.X);
                Assert.InRange(Math.Abs(statusStart.Y - selectionEnd.Y), 0, 1);
                Assert.InRange(Math.Abs(statusStart.Y - exportCenter.Y), 0, 1);
                Assert.InRange(footer.ActualHeight - exportButton.ActualHeight, 0,
                    footer.Padding.Top + footer.Padding.Bottom + footer.BorderThickness.Top + footer.BorderThickness.Bottom + 1);
                RenderSampleWindow(window, viewModel, "footer-after-scan-zh-CN.png");

                var filtersColumn = (ColumnDefinition)window.FindName("FiltersColumn");
                var filesPane = (Border)window.FindName("FilesPane");
                var previewPane = (Border)window.FindName("PreviewPane");
                Assert.True(filtersPane.IsVisible && filesPane.IsVisible && previewPane.IsVisible);
                Assert.True(filtersColumn.ActualWidth >= 190);

                var audio = viewModel.Items.Single(item => item.Extension == "WAV");
                audio.IsChecked = true;
                viewModel.CategoryFilter = MediaCategory.Images;
                Assert.Equal(2, viewModel.VisibleCount);
                viewModel.ItemsView.Cast<MediaItemViewModel>().First().IsChecked = true;
                var grid = (DataGrid)window.FindName("MediaGrid");
                var master = Assert.IsType<SelectAllCheckBox>(grid.Columns[0].Header);
                Assert.Null(master.IsChecked);

                var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(master).GetPattern(PatternInterface.Toggle);
                toggle.Toggle();
                Assert.True(master.IsChecked);
                Assert.Equal(3, viewModel.SelectedCount);
                Assert.Contains(viewModel.Text.Format("HiddenByFilters", 1), viewModel.SelectionSummary);
                await viewModel.ExportSelectedAsync(fixture.Output);
                using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(viewModel.LastOutput, "manifest.json")));
                Assert.Equal(3, manifest.RootElement.GetProperty("Files").GetArrayLength());
                toggle.Toggle();
                Assert.False(master.IsChecked);
                Assert.True(audio.IsChecked);
                Assert.Equal(1, viewModel.SelectedCount);
            });
        });
    }

    [Fact]
    public async Task CacheStatusModesApplyToBrowsingReviewAndExportWhileRetainingChecks()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            fixture.Add("cache", new CacheKey(0x780804, 1), Image(SKEncodedImageFormat.Png, false));
            fixture.Add("cache", new CacheKey(0x104, 2), RecoveryFixture.Wave(11));
            fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.WaveWithGap(22, 48));
            fixture.Add("media_cache", new CacheKey(0x10000, 0x20000), RecoveryFixture.Wave(33));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 1280, 740);
                await viewModel.ScanAsync();
                Assert.Equal(4, viewModel.VisibleCount);
                var gaps = viewModel.Items.Single(item => item.StateKind == CacheState.Gaps);
                var unknown = viewModel.Items.Single(item => item.StateKind == CacheState.CompletenessUnknown);
                gaps.IsChecked = unknown.IsChecked = true;
                Assert.NotEmpty(viewModel.SelectionWarning);

                var state = (ComboBox)window.FindName("CacheStateSelector");
                var hint = (TextBlock)window.FindName("CacheStatusHint");
                var clearFilter = (Button)window.FindName("ClearCacheFilterButton");
                Assert.True(state.IsVisible);
                Assert.Equal(CacheState.All, state.SelectedValue);

                state.SetCurrentValue(Selector.SelectedValueProperty, CacheState.WithoutGaps);
                Assert.Equal("跳过缺块文件", clearFilter.Content);
                Assert.Contains("原文件长度未知也可导出", hint.Text);
                Assert.True(clearFilter.IsVisible);
                Assert.Equal(3, viewModel.VisibleCount);
                Assert.Equal(1, viewModel.SelectedCount);
                Assert.DoesNotContain(gaps, viewModel.ItemsView.Cast<MediaItemViewModel>());
                Assert.Contains(unknown, viewModel.ItemsView.Cast<MediaItemViewModel>());
                Assert.Equal(viewModel.Text.Format("GappedChecksExcluded", 1), viewModel.SelectionWarning);

                viewModel.VisibleSelection = true;
                viewModel.ChooseExportFolder = () => fixture.Output;
                await viewModel.ExportCommand.ExecuteAsync();
                using var withUnknown = JsonDocument.Parse(File.ReadAllText(Path.Combine(viewModel.LastOutput, "manifest.json")));
                var filesWithUnknown = withUnknown.RootElement.GetProperty("Files").EnumerateArray().ToArray();
                Assert.Equal(3, filesWithUnknown.Length);
                Assert.Contains(filesWithUnknown, file => file.GetProperty("OriginalLengthUnknown").GetBoolean());
                Assert.All(filesWithUnknown, file => Assert.False(file.GetProperty("Partial").GetBoolean()));

                viewModel.VisibleSelection = false;
                unknown.IsChecked = true;
                state.SetCurrentValue(Selector.SelectedValueProperty, CacheState.Verified);
                Assert.Equal(CacheState.Verified, state.SelectedValue);
                Assert.Equal("仅保留已校验文件", clearFilter.Content);
                Assert.Contains("通过缓存检查", hint.Text);
                Assert.Equal(2, viewModel.VisibleCount);
                Assert.All(viewModel.ItemsView.Cast<MediaItemViewModel>(), item => Assert.Equal(CacheState.Verified, item.StateKind));
                Assert.Equal(0, viewModel.SelectedCount);
                Assert.False(viewModel.VisibleSelection);
                Assert.False(viewModel.ExportCommand.CanExecute(null));
                Assert.Equal(viewModel.Text.Format("UnverifiedChecksExcluded", 2), viewModel.SelectionWarning);

                viewModel.VisibleSelection = true;
                Assert.Equal(2, viewModel.SelectedCount);
                Assert.True(viewModel.VisibleSelection);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                RenderSampleWindow(window, viewModel, "cache-status-zh-CN.png");

                viewModel.CategoryFilter = MediaCategory.Images;
                Assert.Equal(1, viewModel.VisibleCount);
                viewModel.ReviewCheckedCommand.Execute(null);
                Assert.True(viewModel.IsReviewingChecked);
                Assert.Equal(2, viewModel.VisibleCount);

                viewModel.ChooseExportFolder = () => throw new InvalidOperationException("The saved folder should be reused.");
                var export = viewModel.ExportCommand.ExecuteAsync();
                Assert.False(viewModel.ClearCacheFilterCommand.CanExecute(null));
                viewModel.StateFilter = CacheState.All;
                Assert.Equal(CacheState.Verified, viewModel.StateFilter);
                await export;
                using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(viewModel.LastOutput, "manifest.json")));
                var files = manifest.RootElement.GetProperty("Files");
                Assert.Equal(2, files.GetArrayLength());
                Assert.All(files.EnumerateArray(), file =>
                {
                    Assert.False(file.GetProperty("Partial").GetBoolean());
                    Assert.False(file.GetProperty("OriginalLengthUnknown").GetBoolean());
                });

                viewModel.ClearCacheFilterCommand.Execute(null);
                Assert.Equal(CacheState.All, viewModel.StateFilter);
                Assert.False(clearFilter.IsVisible);
                Assert.Equal(4, viewModel.VisibleCount);
                Assert.Equal(4, viewModel.SelectedCount);
                Assert.NotEmpty(viewModel.SelectionWarning);
                viewModel.ReviewCheckedCommand.Execute(null);
                viewModel.CategoryFilter = MediaCategory.AllTypes;
                state.SetCurrentValue(Selector.SelectedValueProperty, CacheState.Gaps);
                Assert.Same(gaps, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()));
                Assert.Equal(4, viewModel.SelectedCount);
                Assert.Contains("之前勾选的文件仍可导出", hint.Text);
                viewModel.ResetFiltersCommand.Execute(null);
                Assert.Equal(CacheState.All, state.SelectedValue);
                Assert.Equal(4, viewModel.VisibleCount);
            });
        });
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelAndWaitDrainsOperationsStartedWithoutCommands(bool export)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            if (export)
            {
                await viewModel.ScanAsync();
                viewModel.Items[0].IsChecked = true;
            }

            var operation = export ? viewModel.ExportSelectedAsync(fixture.Output) : viewModel.ScanAsync();
            Assert.True(viewModel.IsBusy);
            await viewModel.CancelAndWaitAsync();
            var completedWhenDrained = operation.IsCompleted;
            await operation;
            Assert.True(completedWhenDrained);
            Assert.False(viewModel.IsBusy);
            Assert.True(viewModel.CanEditSource);
        });
    }

    [Fact]
    public async Task AnOperationCanBeDrainedFromItsBusyNotification()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            Task? drain = null;
            var drainWaited = false;
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsBusy) && viewModel.IsBusy)
                {
                    drain = viewModel.CancelAndWaitAsync();
                    drainWaited = !drain.IsCompleted;
                }
            };

            var scan = viewModel.ScanCommand.ExecuteAsync();
            Assert.NotNull(drain);
            await Task.WhenAll(scan, drain);
            Assert.True(drainWaited);
            Assert.False(viewModel.HasCatalog);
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
            var window = new MainWindow(viewModel)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult(true);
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
            finally { window.Close(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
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
    public async Task MediaCategoriesGroupVideosAndStickersByTheirCacheRoles()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var videoHeader = new byte[32];
            "ftyp"u8.CopyTo(videoHeader.AsSpan(4));
            "isom"u8.CopyTo(videoHeader.AsSpan(8));
            fixture.Add("cache", new CacheKey(0x780804, 1), Image(SKEncodedImageFormat.Jpeg, false));
            fixture.Add("cache", new CacheKey(0x104, 2), videoHeader);
            fixture.Add("cache", new CacheKey(0x204, 2), Image(SKEncodedImageFormat.Png, false));
            fixture.Add("cache", new CacheKey(0x204, 3), Image(SKEncodedImageFormat.Png, true));
            fixture.Add("cache", new CacheKey(0x904, 4), Image(SKEncodedImageFormat.Webp, true));
            fixture.Add("cache", new CacheKey(0x104, 5), Image(SKEncodedImageFormat.Webp, false), tag: 2);
            fixture.Add("cache", new CacheKey(0x104, 6), Sticker());
            fixture.Add("cache", new CacheKey(0x104, 7), [0x1A, 0x45, 0xDF, 0xA3, 0x87, 0x42, 0x82, 0x84, .. "webm"u8], tag: 2);
            fixture.Add("cache", new CacheKey(0x104, 8), RecoveryFixture.Wave(22));
            fixture.Add("cache", new CacheKey(10, 9), Image(SKEncodedImageFormat.Png, true));
            fixture.Add("cache", new CacheKey(0x104, 10), Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"));
            fixture.Add("cache", new CacheKey(0x104, 11), "%PDF-1.7\n%%EOF"u8.ToArray());
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 1280, 740);
                await viewModel.ScanAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var categories = (ItemsControl)window.FindName("CategoryFilters");
                var rows = (DataGrid)window.FindName("MediaGrid");
                var checkboxes = Descendants<CheckBox>(categories).ToArray();
                Assert.Equal(new object[] { "图片", "视频", "贴纸与表情", "音频", "文件" },
                    checkboxes.Select(check => check.Content).ToArray());
                Assert.All(checkboxes, check => Assert.False(check.IsChecked));
                var images = checkboxes[0];
                var videos = checkboxes[1];
                var imageToggle = (IToggleProvider)new CheckBoxAutomationPeer(images).GetPattern(PatternInterface.Toggle);
                imageToggle.Toggle();
                Assert.Equal(new[] { "GIF", "JPG", "PNG" }, rows.Items.Cast<MediaItemViewModel>().Select(item => item.Extension).Order());
                var formats = (ComboBox)window.FindName("FormatSelector");
                Assert.Equal(new[] { string.Empty, "gif", "jpg", "png" }, formats.Items.Cast<KeyValuePair<string, string>>().Select(option => option.Key));
                formats.SetCurrentValue(Selector.SelectedValueProperty, "png");
                Assert.Equal("png", viewModel.FormatFilter);
                Assert.Equal(CacheUsage.Unknown, Assert.Single(rows.Items.Cast<MediaItemViewModel>()).Item.Usage);
                Assert.Equal(4, formats.Items.Count);
                viewModel.VisibleSelection = true;
                Assert.Equal(1, viewModel.SelectedCount);
                viewModel.VisibleSelection = false;

                videos.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.Equal(MediaCategory.Images | MediaCategory.Videos, viewModel.CategoryFilter);
                Assert.Equal("图片 · 视频", viewModel.CategorySummary);
                Assert.Equal("png", formats.SelectedValue);
                Assert.Equal("PNG", Assert.Single(rows.Items.Cast<MediaItemViewModel>()).Extension);
                formats.SetCurrentValue(Selector.SelectedValueProperty, string.Empty);
                Assert.Equal(new[] { "GIF", "JPG", "MP4", "PNG" }, rows.Items.Cast<MediaItemViewModel>().Select(item => item.Extension).Order());
                RenderSampleWindow(window, viewModel, "multi-category-filters-zh-CN.png");
                imageToggle.Toggle();
                var video = Assert.Single(rows.Items.Cast<MediaItemViewModel>());
                Assert.Equal("MP4", video.Extension);
                Assert.NotNull(video.Item.VideoThumbnail);
                video.IsChecked = true;
                viewModel.CurrentItem = video;
                await viewModel.CurrentPreview;
                Assert.True(viewModel.HasCachedVideoThumbnail);
                await viewModel.EnsureThumbnailAsync(video);
                RenderSampleWindow(window, viewModel, "video-category-zh-CN.png");

                viewModel.CategoryFilter = MediaCategory.Stickers;
                Assert.Equal(new[] { "TGS", "WEBM", "WEBP" }, rows.Items.Cast<MediaItemViewModel>().Select(item => item.Extension).Order());
                viewModel.CategoryFilter = MediaCategory.Audio;
                Assert.Equal("WAV", Assert.Single(rows.Items.Cast<MediaItemViewModel>()).Extension);

                viewModel.CategoryFilter = MediaCategory.Images;
                Assert.DoesNotContain(rows.Items.Cast<MediaItemViewModel>(), item => item.Item.IsAuxiliary);
                viewModel.UsageFilter = UsageChoice.Auxiliary;
                Assert.Equal(3, rows.Items.Count);
                viewModel.UsageFilter = UsageChoice.Thumbnail;
                Assert.Contains(rows.Items.Cast<MediaItemViewModel>(), item => item.Item == video.Item.VideoThumbnail);
                Assert.Equal(2, rows.Items.Count);
                viewModel.UsageFilter = UsageChoice.Default;
                viewModel.CategoryFilter = MediaCategory.Files;
                Assert.Equal("PDF", Assert.Single(rows.Items.Cast<MediaItemViewModel>()).Extension);
                Assert.Equal(1, viewModel.SelectedCount);
                viewModel.ReviewCheckedCommand.Execute(null);
                Assert.False(categories.IsEnabled);
                Assert.Same(video, Assert.Single(rows.Items.Cast<MediaItemViewModel>()));
                viewModel.ReviewCheckedCommand.Execute(null);
                Assert.True(checkboxes[4].IsChecked);

                SetOffscreenSize(window, 630, 480);
                viewModel.Language = UiLanguage.English;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.True(categories.IsVisible);
                Assert.Equal("Files", checkboxes[4].Content);
                Assert.True(checkboxes[4].IsChecked);
                Assert.All(checkboxes, item =>
                    Assert.InRange(item.TranslatePoint(new Point(item.ActualWidth, 0), categories).X, 0, categories.ActualWidth + 1));
                checkboxes[3].SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.Equal(new[] { "PDF", "WAV" }, rows.Items.Cast<MediaItemViewModel>().Select(item => item.Extension).Order());
                RenderSampleWindow(window, viewModel, "multi-category-filters-minimum-en.png");
                viewModel.ResetFiltersCommand.Execute(null);
                Assert.All(checkboxes, check => Assert.False(check.IsChecked));
                Assert.Equal(9, viewModel.VisibleCount);
            });
        });
    }

    [Fact]
    public async Task MessageTypeFiltersUseCacheDocumentEvidence()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            byte[] VideoHeader(byte identifier)
            {
                var bytes = new byte[32];
                "ftyp"u8.CopyTo(bytes.AsSpan(4));
                "isom"u8.CopyTo(bytes.AsSpan(8));
                bytes[^1] = identifier;
                return bytes;
            }
            fixture.Add("cache", new CacheKey(0x104, 1), VideoHeader(1), tag: 5);
            fixture.Add("cache", new CacheKey(0x104, 2), VideoHeader(2));
            fixture.Add("cache", new CacheKey(0x104, 3), VideoHeader(3), tag: 4);
            fixture.Add("cache", new CacheKey(0x730504, 4), VideoHeader(4), tag: 5);
            fixture.Add("cache", new CacheKey(0x104, 5), RecoveryFixture.Wave(7), tag: 3);
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 1280, 740);
                await viewModel.ScanAsync();
                var messageFields = (FrameworkElement)window.FindName("MessageTypeFields");
                var messageSelector = (ComboBox)window.FindName("MessageTypeSelector");
                viewModel.CategoryFilter = MediaCategory.Videos;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(viewModel.HasMessageTypeOptions);
                Assert.True(messageFields.IsVisible);
                Assert.Equal(3, viewModel.VisibleCount);
                Assert.Equal(new[] { MediaMessageType.None, MediaMessageType.RoundVideo, MediaMessageType.Animation },
                    viewModel.MessageTypeOptions.Select(option => option.Value));

                viewModel.UsageFilter = UsageChoice.Auxiliary;
                Assert.False(messageFields.IsVisible);
                Assert.True(Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()).Item.IsAuxiliary);
                viewModel.UsageFilter = UsageChoice.Default;
                messageSelector.SetCurrentValue(Selector.SelectedValueProperty, MediaMessageType.RoundVideo);
                Assert.Equal(MediaMessageType.RoundVideo, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()).Item.CacheMessageType);
                viewModel.CategoryFilter = MediaCategory.Audio;
                Assert.Equal(MediaMessageType.RoundVideo, viewModel.MessageTypeFilter);
                Assert.Equal(0, viewModel.VisibleCount);
                messageSelector.SetCurrentValue(Selector.SelectedValueProperty, MediaMessageType.VoiceMessage);
                Assert.Equal(MediaMessageType.VoiceMessage, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()).Item.CacheMessageType);

                viewModel.CategoryFilter = MediaCategory.Videos;
                Assert.True(messageFields.IsVisible);
                messageSelector.SetCurrentValue(Selector.SelectedValueProperty, MediaMessageType.Animation);
                Assert.Equal(MediaMessageType.Animation, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()).Item.CacheMessageType);
                RenderSampleWindow(window, viewModel, "contextual-video-filters-zh-CN.png");
            });
        });
    }

    [Fact]
    public async Task DraftFailedAndCancelledScansKeepTheCurrentListUntilAReplacementSucceeds()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Root };
            await viewModel.ScanAsync();
            foreach (var extension in new[] { "WEBP", "TGS" })
            {
                viewModel.CurrentItem = viewModel.Items.Single(i => i.Extension == extension);
                await viewModel.CurrentPreview;
                Assert.NotNull(viewModel.PreviewImage);
                Assert.DoesNotContain("unavailable", viewModel.PreviewMessage);
            }
            viewModel.CategoryFilter = MediaCategory.Audio;
            viewModel.VisibleSelection = true;
            viewModel.CurrentItem = viewModel.Items.First(i => i.Extension == "WAV");
            await viewModel.CurrentPreview;
            var preview = viewModel.PreviewUri!.LocalPath;
            Assert.True(File.Exists(preview));
            var oldItems = viewModel.Items;
            var activeSource = viewModel.ActiveSourcePath;
            Assert.Equal(fixture.Source, activeSource);
            viewModel.SourcePath = fixture.Source;
            Assert.True(viewModel.HasPendingSource);
            viewModel.SourcePath = fixture.Root;
            Assert.False(viewModel.HasPendingSource);
            Assert.Equal("Rescan", viewModel.ScanActionLabel);

            viewModel.SourcePath = Path.Combine(fixture.Root, "another-source");
            Assert.True(viewModel.HasPendingSource);
            Assert.Same(oldItems, viewModel.Items);
            Assert.Equal(2, viewModel.SelectedCount);
            Assert.Equal(activeSource, viewModel.ActiveSourcePath);
            Assert.Equal(preview, viewModel.PreviewUri!.LocalPath);
            await viewModel.ScanAsync();
            Assert.NotEmpty(viewModel.SourceError);
            Assert.Same(oldItems, viewModel.Items);
            Assert.Equal(2, viewModel.SelectedCount);
            Assert.True(File.Exists(preview));

            using var replacement = new RecoveryFixture("other-passcode");
            replacement.Add("cache", new CacheKey(1, 1), RecoveryFixture.Bitmap(4));
            replacement.Commit();
            viewModel.SourcePath = replacement.Source;
            viewModel.Passcode = "other-passcode";
            var cancelled = viewModel.ScanAsync();
            viewModel.CancelCommand.Execute(null);
            await cancelled;
            Assert.Contains("cancelled", viewModel.Status);
            Assert.Same(oldItems, viewModel.Items);
            Assert.Equal(2, viewModel.SelectedCount);

            await viewModel.ScanAsync();
            Assert.Empty(viewModel.SourceError);
            Assert.False(viewModel.HasPendingSource);
            Assert.Equal(replacement.Source, viewModel.ActiveSourcePath);
            Assert.Single(viewModel.Items);
            Assert.Equal(0, viewModel.SelectedCount);
            Assert.Null(viewModel.PreviewUri);
            Assert.False(File.Exists(preview));

            viewModel.Passcode = "different-passcode";
            Assert.True(viewModel.HasPendingSource);
            viewModel.SourcePath = replacement.Root;
            viewModel.SourcePath = replacement.Source;
            Assert.True(viewModel.HasPendingSource);
        });
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid_container")]
    [InlineData("invalid_first_record")]
    public async Task UnreadableIndexesKeepTheCurrentCatalogAndChecks(string problem)
    {
        await Wpf.Run(async () =>
        {
            using var original = Media();
            using var replacement = new RecoveryFixture();
            var version = Path.Combine(replacement.Source, "user_data", "cache", "0");
            Directory.CreateDirectory(version);
            if (problem == "invalid_container") { File.WriteAllBytes(Path.Combine(version, "binlog"), [1, 2, 3]); }
            if (problem == "invalid_first_record")
            {
                replacement.WriteBinlog("cache", [.. BinlogBuilder.Header(trackEstimatedTime: true), .. new byte[16]]);
            }
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = original.Source };
            await viewModel.ScanAsync();
            var catalog = viewModel.Items;
            var selected = catalog.First(item => item.Extension == "WAV");
            selected.IsChecked = true;
            viewModel.CurrentItem = selected;
            await viewModel.CurrentPreview;
            var preview = viewModel.PreviewUri;
            Assert.NotNull(preview);

            viewModel.SourcePath = replacement.Source;
            await viewModel.ScanAsync();

            Assert.Contains("No cache indexes could be read", viewModel.SourceError);
            Assert.Equal(original.Source, viewModel.ActiveSourcePath);
            Assert.Same(catalog, viewModel.Items);
            Assert.Equal(1, viewModel.SelectedCount);
            Assert.Equal(preview, viewModel.PreviewUri);
            Assert.True(viewModel.HasPendingSource);
        });
    }

    [Fact]
    public Task ScanFailureKeepsProfileDiagnosticsWhenTheDisplayLanguageChanges() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Source, "user_data", "cache", "0"));
        Directory.CreateDirectory(Path.Combine(fixture.Source, "user_archive", "cache", "0"));
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
        await viewModel.ScanAsync();

        Assert.Equal(Diagnostic(UiText.SimplifiedChinese), viewModel.SourceError);
        viewModel.Language = UiLanguage.English;
        Assert.Equal(Diagnostic(UiText.English), viewModel.SourceError);

        static string Diagnostic(UiText text) =>
            string.Join(Environment.NewLine, text["UnreadableIndexes"], text.Format("CacheProfileKeyUnavailable", "archive"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadableEmptyResultsUpdateTheBoundEmptyStateMessage(bool emptyIndex)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            if (emptyIndex) { fixture.WriteBinlog("cache", BinlogBuilder.Header(trackEstimatedTime: true)); }
            else
            {
                fixture.Add("cache", new CacheKey(1, 1), new byte[20]);
                fixture.Commit();
            }
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher);
            var message = new TextBlock();
            message.SetBinding(TextBlock.TextProperty, new Binding(nameof(MainViewModel.EmptyMessage)) { Source = viewModel });
            Assert.Contains("Choose a data source", message.Text);
            viewModel.SourcePath = fixture.Source;
            Assert.Contains("Scan the selected folder", message.Text);
            await viewModel.ScanAsync();
            Assert.True(viewModel.HasCatalog);
            Assert.Empty(viewModel.Items);
            Assert.Contains("No readable media found", message.Text);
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
    public async Task ScanErrorsExplainTheSourceProblemAndClearAfterCorrection()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture("test-passcode");
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            var message = new TextBlock();
            message.SetBinding(TextBlock.TextProperty, new Binding(nameof(MainViewModel.SourceError)) { Source = viewModel });

            await viewModel.ScanAsync();
            Assert.Contains("local passcode was rejected", message.Text);
            Assert.False(viewModel.HasCatalog);

            viewModel.Passcode = "test-passcode";
            Assert.Empty(message.Text);
            await viewModel.ScanAsync();
            Assert.Contains("No cache databases", message.Text);
            Assert.Contains("Choose a tdata folder or snapshot", message.Text);

            fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(11));
            fixture.Commit();
            await viewModel.ScanAsync();
            Assert.Empty(message.Text);
            Assert.True(viewModel.HasCatalog);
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
                if (Environment.GetEnvironmentVariable("TMR_UI_ARTIFACTS") is { Length: > 0 } output
                    && options.Child is FrameworkElement settingsPanel)
                {
                    Directory.CreateDirectory(output);
                    folderText.SetCurrentValue(TextBlock.TextProperty, @"D:\媒体备份\Telegram");
                    settingsPanel.UpdateLayout();
                    RenderBitmap(settingsPanel, (int)Math.Ceiling(settingsPanel.ActualWidth), (int)Math.Ceiling(settingsPanel.ActualHeight),
                        Path.Combine(output, "export-folder-settings-zh-CN.png"));
                }

                options.IsOpen = false;
                await reopened.ExportCommand.ExecuteAsync();
                Assert.Equal(newFolder, Path.GetDirectoryName(reopened.LastOutput));
                Assert.Equal(1, picks);

                ((Button)window.FindName("OptionsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                ((Button)window.FindName("ClearExportFolderButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitUntilAsync(() => !reopened.IsBusy);
                Assert.Empty(settings.Load());
                Assert.Equal("首次导出时选择", folderText.Text);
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

    [Fact]
    public Task FractionalSizeFiltersSelectOnlyWholeBytesInsideTheRange() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x104, 1), RecoveryFixture.Bitmap(11, 70));
        fixture.Add("cache", new CacheKey(0x104, 2), RecoveryFixture.Bitmap(22, 71));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        vm.MinimumSize = "70.5B";
        vm.MaximumSize = "71.5B";
        Assert.Equal(71, Assert.Single(vm.ItemsView.Cast<MediaItemViewModel>()).Bytes);
        vm.MaximumSize = "70.9B";
        Assert.NotEmpty(vm.FilterError);
        vm.MinimumSize = "";
        vm.MaximumSize = "0.5B";
        Assert.Empty(vm.FilterError);
        Assert.Equal(0, vm.VisibleCount);
    });

    [Fact]
    public async Task InvalidFiltersExplainWhyThereAreNoMatchingResults()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            viewModel.MinimumSize = "invalid-size";
            Assert.NotEmpty(viewModel.FilterError);
            Assert.Equal(0, viewModel.VisibleCount);
            viewModel.ResetFiltersCommand.Execute(null);
            Assert.Equal(4, viewModel.VisibleCount);
            viewModel.MaximumSize = "1.5MB";
            Assert.Empty(viewModel.FilterError);
            Assert.Equal(4, viewModel.VisibleCount);
            viewModel.MaximumSize = "0 B";
            Assert.Empty(viewModel.FilterError);
            Assert.Equal(0, viewModel.VisibleCount);
            viewModel.MinimumSize = "1 B";
            Assert.NotEmpty(viewModel.FilterError);
            viewModel.MinimumSize = "2MB";
            viewModel.MaximumSize = "1MB";
            Assert.NotEmpty(viewModel.FilterError);
        });
    }

    [Fact]
    public async Task DateFiltersExcludeUnknownDatesAndDateSortPlacesThemLast()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            var knownKey = new CacheKey(0x780804, 1);
            var bitmap = RecoveryFixture.Bitmap(11);
            fixture.Add("cache", knownKey, bitmap);
            fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.Wave(22));
            fixture.Commit(trackEstimatedTime: false);
            var place = new PlaceId([1, 2, 3, 4, 5, 6, 7]);
            fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(trackEstimatedTime: true),
                .. BinlogBuilder.CompactStore(knownKey, bitmap.Length, XxHash32.Compute(bitmap), place)]);

            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            var known = viewModel.Items.Single(item => item.Extension == "BMP");
            var unknown = viewModel.Items.Single(item => item.Extension == "WAV");
            var items = viewModel.ItemsView.Cast<MediaItemViewModel>();
            Assert.Equal("Unknown date", unknown.DateLabel);
            Assert.Equal([known, unknown], items);

            unknown.IsChecked = true;
            viewModel.DateTo = known.LocalDate;
            Assert.Same(known, Assert.Single(items));
            Assert.Contains("1 hidden by filters", viewModel.SelectionSummary);
            viewModel.DateTo = null;
            viewModel.DateFrom = known.LocalDate;
            Assert.Same(known, Assert.Single(items));
            viewModel.DateFrom = null;
            viewModel.Sort = MediaSort.OldestCacheDate;
            Assert.Equal([known, unknown], items);
            Assert.Equal(1, viewModel.SelectedCount);
        });
    }

    [Fact]
    public async Task FilteringAndCheckedReviewUseTheChosenSortOrder()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            viewModel.UsageFilter = UsageChoice.All;
            var list = viewModel.ItemsView;
            var items = list.Cast<MediaItemViewModel>();
            var photo = viewModel.Items.Single(item => item.Extension == "PNG");
            var avatar = viewModel.Items.Single(item => item.Extension == "WEBP");
            var audio = viewModel.Items.First(item => item.Extension == "WAV");
            photo.IsChecked = audio.IsChecked = true;

            viewModel.Sort = MediaSort.LargestSize;
            viewModel.Query = "image";
            Assert.Equal([photo, avatar], items);
            Assert.Contains("1 hidden by filters", viewModel.SelectionSummary);

            viewModel.ReviewCheckedCommand.Execute(null);
            Assert.Equal([audio, photo], items);
            viewModel.Sort = MediaSort.SmallestSize;
            Assert.Equal([photo, audio], items);
            viewModel.ReviewCheckedCommand.Execute(null);
            Assert.Equal([avatar, photo], items);
            Assert.Same(list, viewModel.ItemsView);
            Assert.Equal(2, viewModel.SelectedCount);
        });
    }

    [Fact]
    public async Task UsageFiltersSeparateAvatarsAndCoversWithoutDroppingUnknownMedia()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = new RecoveryFixture();
            fixture.Add("cache", new CacheKey(0x780804, 1), Image(SKEncodedImageFormat.Png, false));
            fixture.Add("cache", new CacheKey(0x904, 2), Image(SKEncodedImageFormat.Webp, true));
            fixture.Add("cache", new CacheKey(0x204, 3), Image(SKEncodedImageFormat.Png, true));
            fixture.Add("cache", new CacheKey(0x104, 4), Image(SKEncodedImageFormat.Webp, false), tag: 2);
            fixture.Add("cache", new CacheKey(10, 5), Image(SKEncodedImageFormat.Png, false));
            fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.Wave(11));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            Assert.Equal(4, viewModel.VisibleCount);
            Assert.Contains(viewModel.ItemsView.Cast<MediaItemViewModel>(), item => item.Item.Usage == CacheUsage.Unknown);
            viewModel.UsageFilter = UsageChoice.All;
            Assert.Equal(6, viewModel.VisibleCount);
            viewModel.UsageFilter = UsageChoice.Avatar;
            Assert.Equal(1, viewModel.VisibleCount);
            viewModel.CurrentItem = viewModel.Items.Single(i => i.Item.Usage == CacheUsage.ProfilePhoto);
            await viewModel.CurrentPreview;
            Assert.Contains("Avatars", viewModel.CurrentItem.Usage);
            Assert.Contains("cache key", viewModel.CurrentItem.UsageDescription);
            viewModel.VisibleSelection = true;
            viewModel.UsageFilter = UsageChoice.Default;
            Assert.Equal(4, viewModel.VisibleCount);
            Assert.Contains("1 hidden by filters", viewModel.SelectionSummary);
            viewModel.ReviewCheckedCommand.Execute(null);
            viewModel.VisibleSelection = false;
            viewModel.ReviewCheckedCommand.Execute(null);
            viewModel.UsageFilter = UsageChoice.Main;
            Assert.Equal(2, viewModel.VisibleCount);
            viewModel.FormatFilter = "png";
            Assert.Equal(1, viewModel.VisibleCount);
            viewModel.FormatFilter = string.Empty;
            viewModel.CategoryFilter = MediaCategory.Stickers;
            viewModel.UsageFilter = UsageChoice.Sticker;
            Assert.Equal(1, viewModel.VisibleCount); // Static WebP remains a sticker, even though its kind is Image.
            viewModel.CategoryFilter = MediaCategory.Images;
            viewModel.UsageFilter = UsageChoice.Unknown;
            Assert.Equal(1, viewModel.VisibleCount);
            viewModel.VisibleSelection = true;
            await viewModel.ExportSelectedAsync(fixture.Output);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(viewModel.LastOutput, "manifest.json")));
            var file = Assert.Single(manifest.RootElement.GetProperty("Files").EnumerateArray());
            Assert.Equal("Unknown", file.GetProperty("CacheUsage").GetString());
            viewModel.ResetFiltersCommand.Execute(null);
            Assert.Equal(UsageChoice.Default, viewModel.UsageFilter);
            Assert.Equal(4, viewModel.VisibleCount);
        });
    }

    [Fact]
    public async Task AsyncCommandsCannotStartTheSameOperationTwice()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var command = new AsyncRelayCommand(async () => { calls++; await ready.Task; });
        var first = command.ExecuteAsync();
        Assert.False(command.CanExecute(null));
        await command.ExecuteAsync();
        Assert.Equal(1, calls);
        ready.SetResult();
        await first;
        Assert.True(command.CanExecute(null));
    }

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

    [Fact]
    public async Task RefreshingDetectedSourcesPreservesTheSelectedPath()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher);
            viewModel.SetSourceEditorVisible(true);
            await ShowOffscreenAsync(viewModel, async window =>
            {
                var sourceBox = (ComboBox)window.FindName("SourcePathBox");
                viewModel.UpdateDetectedSources([fixture.Source, fixture.Root]);
                sourceBox.SelectedIndex = 0;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(fixture.Source, viewModel.SourcePath);

                viewModel.UpdateDetectedSources([fixture.Root, fixture.Source]);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                Assert.Equal(fixture.Source, sourceBox.Text);
                Assert.Equal(fixture.Source, viewModel.SourcePath);
                Assert.True(viewModel.ScanCommand.CanExecute(null));
            });
        });
    }

    [Fact]
    public async Task LanguageSelectorRetranslatesTheOpenCatalogAndExportSummary()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            var settings = new LanguagePreference(Path.Combine(fixture.Root, "settings", "language.txt"));
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, settings.Load(), CultureInfo.GetCultureInfo("en-GB"))
            {
                SourcePath = fixture.Source,
            };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 1320, 830);
                await viewModel.ScanAsync();
                viewModel.CategoryFilter = MediaCategory.Images;
                viewModel.FormatFilter = "png";
                viewModel.Sort = MediaSort.LargestSize;
                viewModel.StateFilter = CacheState.Verified;
                var list = viewModel.ItemsView;
                var item = viewModel.Items.Single(row => row.Extension == "PNG");
                viewModel.CurrentItem = item;
                item.IsChecked = true;
                await viewModel.CurrentPreview;
                var preview = viewModel.PreviewImage;
                Assert.NotNull(preview);
                await viewModel.ExportSelectedAsync(fixture.Output);
                Assert.Equal("Saved 1 of 1 files", viewModel.LastExportSummary);

                var advanced = (Expander)window.FindName("AdvancedFilters");
                advanced.IsExpanded = true;
                var datePicker = (LocalizedDatePicker)window.FindName("CacheDateFrom");
                window.UpdateLayout();
                Assert.Equal("Select a date", DateWatermark(datePicker));

                var options = (Popup)window.FindName("OptionsPopup");
                ((Button)window.FindName("OptionsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(options.IsOpen);
                var selector = (ComboBox)window.FindName("LanguageSelector");
                Assert.True(selector.IsVisible);
                Assert.Equal(LanguageSelection.System, selector.SelectedValue);
                Assert.Equal(new[] { "Follow system", "English", "简体中文" }, viewModel.Languages.Select(choice => choice.Label));
                selector.SetCurrentValue(Selector.SelectedValueProperty, LanguageSelection.English);
                Assert.Equal(LanguageSelection.English, settings.Load());
                Assert.Equal(UiLanguage.English, viewModel.Language);
                selector.SetCurrentValue(Selector.SelectedValueProperty, LanguageSelection.SimplifiedChinese);
                options.IsOpen = false;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                Assert.Equal(UiLanguage.SimplifiedChinese, viewModel.Language);
                Assert.Equal(LanguageSelection.SimplifiedChinese, settings.Load());
                Assert.Equal("跟随系统", viewModel.Languages[0].Label);
                Assert.Equal("zh-CN", window.Language.IetfLanguageTag, ignoreCase: true);
                Assert.Equal("Telegram 媒体恢复", window.Title);
                Assert.Equal("导出已勾选项…", ((Button)window.FindName("ExportCheckedButton")).Content);
                Assert.Equal("文件", ((RadioButton)window.FindName("FilesTab")).Content);
                Assert.Equal("选择日期", DateWatermark(datePicker));
                Assert.Equal("选择日期", DateWatermark((LocalizedDatePicker)window.FindName("CacheDateTo")));
                var datePopup = (Popup)datePicker.Template.FindName("PART_Popup", datePicker);
                var calendar = Assert.IsType<System.Windows.Controls.Calendar>(datePopup.Child);
                Assert.Equal("zh-CN", calendar.Language.IetfLanguageTag, ignoreCase: true);
                Assert.Equal("已保存 1 / 1 个文件", viewModel.LastExportSummary);
                Assert.Equal("缓存已校验", item.State);
                Assert.Equal("图片", viewModel.Categories.Single(option => option.Value == MediaCategory.Images).Label);
                Assert.Equal("全部格式", viewModel.FormatOptions[0].Value);
                Assert.Equal("png", viewModel.FormatFilter);
                Assert.Equal("png", ((ComboBox)window.FindName("FormatSelector")).SelectedValue);
                Assert.Equal(MediaSort.LargestSize, viewModel.Sort);
                Assert.Equal(CacheState.Verified, viewModel.StateFilter);
                Assert.Equal(1, viewModel.SelectedCount);
                Assert.Same(list, viewModel.ItemsView);
                Assert.Same(item, viewModel.CurrentItem);
                Assert.Same(preview, viewModel.PreviewImage);
                Assert.Contains("可浏览文件", viewModel.ScanDetails);
                datePicker.SelectedDate = item.LocalDate;
                datePicker.SelectedDate = null;
                Assert.Equal("选择日期", DateWatermark(datePicker));
                advanced.IsExpanded = false;
                viewModel.Query = "图片";
                Assert.Contains(item, viewModel.ItemsView.Cast<MediaItemViewModel>());
                viewModel.Query = string.Empty;
                await viewModel.ExportSelectedAsync(fixture.Output);
                var html = File.ReadAllText(Path.Combine(viewModel.LastOutput, "index.html"));
                Assert.Contains("lang=\"zh-CN\"", html);
                Assert.Contains("Telegram 媒体恢复报告", System.Net.WebUtility.HtmlDecode(html));
                Assert.StartsWith("account,database,", File.ReadAllText(Path.Combine(viewModel.LastOutput, "manifest.csv")));

                var output = Environment.GetEnvironmentVariable("TMR_UI_ARTIFACTS");
                if (!string.IsNullOrEmpty(output))
                {
                    Directory.CreateDirectory(output);
                    ((ComboBox)window.FindName("SourcePathBox")).SetBinding(ComboBox.TextProperty,
                        new Binding { Source = @"D:\示例数据\Telegram Desktop\tdata", Mode = BindingMode.OneWay });
                    ((TextBlock)window.FindName("ActiveSourceText")).Text = "当前浏览 Telegram Desktop";
                    RenderWindow(window, Path.Combine(output, "media-browser-zh-CN.png"));
                }

                selector.SetCurrentValue(Selector.SelectedValueProperty, LanguageSelection.System);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(LanguageSelection.System, settings.Load());
                Assert.Equal("Telegram Media Recovery", window.Title);
                Assert.Equal("Select a date", DateWatermark(datePicker));
                Assert.Equal("Saved 1 of 1 files", viewModel.LastExportSummary);
                Assert.Same(list, viewModel.ItemsView);
                Assert.Same(item, viewModel.CurrentItem);
            }, settings);
        });
    }

    [Theory]
    [InlineData("zh-CN", UiLanguage.SimplifiedChinese)]
    [InlineData("zh-TW", UiLanguage.SimplifiedChinese)]
    [InlineData("en-GB", UiLanguage.English)]
    [InlineData("fr-FR", UiLanguage.English)]
    public Task LanguagePreferenceResolvesTheSystemLanguageAndPersistsOverrides(string systemCulture, UiLanguage expected)
    {
        return Wpf.Run(() =>
        {
            using var fixture = new RecoveryFixture();
            var path = Path.Combine(fixture.Root, "language.txt");
            var settings = new LanguagePreference(path);
            var culture = CultureInfo.GetCultureInfo(systemCulture);
            using var initial = new MainViewModel(Dispatcher.CurrentDispatcher, settings.Load(), culture);
            Assert.Equal(LanguageSelection.System, initial.PreferredLanguage);
            Assert.Equal(expected, initial.Language);

            File.WriteAllText(path, "zh-CN");
            using var chinese = new MainViewModel(Dispatcher.CurrentDispatcher, settings.Load(), culture);
            Assert.Equal(UiLanguage.SimplifiedChinese, chinese.Language);
            File.WriteAllText(path, "en-US");
            using var english = new MainViewModel(Dispatcher.CurrentDispatcher, settings.Load(), culture);
            Assert.Equal(UiLanguage.English, english.Language);

            settings.Save(LanguageSelection.System);
            using var reopened = new MainViewModel(Dispatcher.CurrentDispatcher, settings.Load(), culture);
            Assert.Equal(LanguageSelection.System, reopened.PreferredLanguage);
            Assert.Equal(expected, reopened.Language);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ResizingWindowKeepsUserAdjustedPaneWidthsWhenRoomReturns(bool preview, bool keyboard)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 1350);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var splitter = (GridSplitter)window.FindName(preview ? "PreviewSplitter" : "FiltersSplitter");
                var column = (ColumnDefinition)window.FindName(preview ? "PreviewColumn" : "FiltersColumn");
                var originalWidth = column.ActualWidth;
                if (keyboard)
                {
                    splitter.KeyboardIncrement = 60;
                    var source = Assert.IsAssignableFrom<PresentationSource>(PresentationSource.FromVisual(splitter));
                    var key = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, preview ? Key.Left : Key.Right)
                    {
                        RoutedEvent = Keyboard.KeyDownEvent,
                    };
                    splitter.RaiseEvent(key);
                    Assert.True(key.Handled);
                }
                else
                {
                    var delta = preview ? -60 : 60;
                    splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                    splitter.RaiseEvent(new DragDeltaEventArgs(delta, 0) { RoutedEvent = Thumb.DragDeltaEvent });
                    splitter.RaiseEvent(new DragCompletedEventArgs(delta, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var adjustedWidth = column.ActualWidth;
                Assert.True(adjustedWidth > originalWidth + 30);

                window.Height += 15;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                Assert.InRange(Math.Abs(column.ActualWidth - adjustedWidth), 0, 1);
                SetOffscreenSize(window, 630);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.True(((FrameworkElement)window.FindName("FiltersPane")).IsVisible);
                if (preview) { Assert.Equal(0, column.ActualWidth); }
                else { Assert.InRange(column.ActualWidth, 190, adjustedWidth - 1); }

                SetOffscreenSize(window, 1350);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.InRange(Math.Abs(column.ActualWidth - adjustedWidth), 0, 1);
            });
        });
    }

    [Theory]
    [InlineData(UiLanguage.English)]
    [InlineData(UiLanguage.SimplifiedChinese)]
    public async Task MinimumWindowKeepsACompleteRowAfterExportAndOffersDirectPreview(UiLanguage language)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, language) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 630, 480);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var filesTab = (RadioButton)window.FindName("FilesTab");
                var previewTab = (RadioButton)window.FindName("PreviewTab");
                previewTab.IsChecked = true;
                await viewModel.ScanCommand.ExecuteAsync();
                Assert.True(filesTab.IsChecked);

                var grid = (DataGrid)window.FindName("MediaGrid");
                var item = Assert.IsType<MediaItemViewModel>(grid.Items[0]);
                item.IsChecked = true;
                await viewModel.ExportSelectedAsync(fixture.Output);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                var footer = (Border)window.FindName("ExportPanel");
                var status = (TextBlock)window.FindName("FooterStatusText");
                var folderButton = (Button)window.FindName("OpenOutputButton");
                var exportButton = (Button)window.FindName("ExportCheckedButton");
                Assert.Equal(viewModel.FooterStatus, status.Text);
                Assert.True(status.IsVisible && status.ActualWidth > 0);
                Assert.True(folderButton.IsVisible && folderButton.IsEnabled);
                Assert.True(exportButton.IsVisible && exportButton.IsEnabled);
                var folderCenter = folderButton.TranslatePoint(new Point(0, folderButton.ActualHeight / 2), footer);
                var statusEnd = status.TranslatePoint(new Point(status.ActualWidth, status.ActualHeight / 2), footer);
                Assert.InRange(Math.Abs(folderCenter.Y - statusEnd.Y), 0, 1);
                Assert.True(folderCenter.X > statusEnd.X);
                Assert.InRange(exportButton.TranslatePoint(new Point(exportButton.ActualWidth, 0), footer).X, 0, footer.ActualWidth);

                Assert.True(grid.IsVisible);
                var scroll = Descendants<ScrollViewer>(grid).First();
                var viewport = Descendants<ScrollContentPresenter>(grid).First();
                Assert.True(viewport.ActualHeight >= grid.RowHeight, $"Viewport {viewport.ActualHeight}, row {grid.RowHeight}");
                scroll.ScrollToVerticalOffset(grid.RowHeight / 2);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var onePixel = 1 / VisualTreeHelper.GetDpi(grid).DpiScaleY;
                Assert.InRange(Math.Abs(scroll.VerticalOffset - grid.RowHeight / 2), 0, onePixel);
                scroll.ScrollToTop();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var gridHeight = grid.ActualHeight;
                var diagnostics = (Popup)window.FindName("DiagnosticsPopup");
                var options = (Popup)window.FindName("OptionsPopup");
                var optionsButton = (Button)window.FindName("OptionsButton");
                var diagnosticsButton = (Button)window.FindName("DiagnosticsButton");
                Assert.False(diagnosticsButton.IsVisible);
                optionsButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(options.IsOpen);
                diagnosticsButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(diagnostics.IsOpen);
                Assert.False(options.IsOpen);
                Assert.Same(optionsButton, diagnostics.PlacementTarget);
                Assert.Same(viewModel.Log, Descendants<ListBox>(diagnostics.Child).Single().ItemsSource);
                Assert.Equal(gridHeight, grid.ActualHeight);
                var close = (Button)window.FindName("CloseDiagnosticsButton");
                var presentationSource = PresentationSource.FromVisual(close);
                Assert.NotNull(presentationSource);
                var escape = new KeyEventArgs(Keyboard.PrimaryDevice, presentationSource, 0, Key.Escape)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent,
                };
                close.RaiseEvent(escape);
                Assert.True(escape.Handled);
                Assert.False(diagnostics.IsOpen);
                optionsButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                diagnosticsButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.False(diagnostics.IsOpen);

                var output = Environment.GetEnvironmentVariable("TMR_UI_ARTIFACTS");
                if (!string.IsNullOrEmpty(output))
                {
                    Directory.CreateDirectory(output);
                    const string sample = @"D:\Sample Data\Telegram Desktop\tdata";
                    ((ComboBox)window.FindName("SourcePathBox")).SetBinding(ComboBox.TextProperty,
                        new Binding { Source = sample, Mode = BindingMode.OneWay });
                    ((TextBlock)window.FindName("ActiveSourceText")).Text = viewModel.Text["BrowsingPrefix"] + "Telegram Desktop";
                    RenderWindow(window, Path.Combine(output, $"media-browser-minimum-{viewModel.Text.LanguageTag}.png"));
                }

                var previewButton = Descendants<Button>(grid).First(button => ReferenceEquals(button.DataContext, item)
                    && AutomationProperties.GetName(button) == item.OpenPreviewLabel);
                Assert.True(previewButton.IsTabStop);
                previewButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(previewTab.IsChecked);
                Assert.Same(item, viewModel.CurrentItem);
                Assert.Equal(1, viewModel.SelectedCount);

                viewModel.SourcePath = Path.Combine(fixture.Root, "missing");
                await viewModel.ScanCommand.ExecuteAsync();
                Assert.NotEmpty(viewModel.SourceError);
                Assert.True(previewTab.IsChecked);
                Assert.Same(item, viewModel.CurrentItem);
                Assert.Equal(1, viewModel.SelectedCount);
            });
        });
    }

    [Theory]
    [InlineData(UiLanguage.English, false)]
    [InlineData(UiLanguage.English, true)]
    [InlineData(UiLanguage.SimplifiedChinese, false)]
    [InlineData(UiLanguage.SimplifiedChinese, true)]
    public async Task MinimumWindowKeepsAnOperableRowWhenAnotherSourceIsPending(UiLanguage language, bool failedScan)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, language) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 630, 480);
                await viewModel.ScanCommand.ExecuteAsync();
                var grid = (DataGrid)window.FindName("MediaGrid");
                var item = Assert.IsType<MediaItemViewModel>(grid.Items[0]);
                item.IsChecked = true;
                await viewModel.ExportSelectedAsync(fixture.Output);

                viewModel.SourcePath = Path.Combine(fixture.Root, "missing");
                if (failedScan)
                {
                    await viewModel.ScanCommand.ExecuteAsync();
                    Assert.NotEmpty(viewModel.SourceError);
                }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                Assert.Equal(fixture.Source, viewModel.ActiveSourcePath);
                Assert.True(viewModel.HasPendingSource);
                Assert.True(((FrameworkElement)window.FindName("FiltersPane")).IsVisible);
                var viewport = Descendants<ScrollContentPresenter>(grid).First();
                Assert.True(viewport.ActualHeight >= grid.RowHeight, $"Viewport {viewport.ActualHeight}, row {grid.RowHeight}");
                var errorButton = (Button)window.FindName("CompactSourceErrorButton");
                Assert.Equal(failedScan, errorButton.IsVisible);
                if (failedScan)
                {
                    Assert.Equal(viewModel.SourceError, AutomationProperties.GetHelpText(errorButton));
                    errorButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var diagnostics = (Popup)window.FindName("DiagnosticsPopup");
                    Assert.True(diagnostics.IsOpen);
                    Assert.Same(errorButton, diagnostics.PlacementTarget);
                    var errorMessage = (TextBlock)window.FindName("DiagnosticsSourceError");
                    Assert.True(errorMessage.IsVisible);
                    Assert.Equal(viewModel.SourceError, errorMessage.Text);
                    ((Button)window.FindName("CloseDiagnosticsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(diagnostics.IsOpen);

                    var output = Environment.GetEnvironmentVariable("TMR_UI_ARTIFACTS");
                    if (!string.IsNullOrEmpty(output))
                    {
                        Directory.CreateDirectory(output);
                        ((ComboBox)window.FindName("SourcePathBox")).SetBinding(ComboBox.TextProperty,
                            new Binding { Source = @"D:\Sample Data\Missing", Mode = BindingMode.OneWay });
                        ((TextBlock)window.FindName("ActiveSourceText")).Text = viewModel.Text["BrowsingPrefix"] + @"D:\Sample Data\Telegram Desktop\tdata";
                        RenderWindow(window, Path.Combine(output, $"minimum-after-failed-scan-{viewModel.Text.LanguageTag}.png"));
                    }
                }
                var checkBox = Descendants<CheckBox>(grid).First(box => ReferenceEquals(box.DataContext, item));
                Assert.True(checkBox.IsEnabled);
                checkBox.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                Assert.Equal(0, viewModel.SelectedCount);
            });
        });
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task FirstRunDiscoversSourcesAndLetsTheUserStartTheScan(int sourceCount, bool failed)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var other = sourceCount == 2 ? Media() : null;
            string[] candidates = sourceCount switch
            {
                0 => [],
                1 => [fixture.Source],
                _ => [other!.Source, fixture.Source],
            };
            using var completeDiscovery = new ManualResetEventSlim();
            var discoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.SimplifiedChinese, CultureInfo.GetCultureInfo("zh-CN"), token =>
            {
                discoveryStarted.SetResult();
                if (!completeDiscovery.Wait(TimeSpan.FromSeconds(5), token)) { throw new TimeoutException("The test did not release discovery."); }
                if (failed) { throw new IOException("Test source discovery failure."); }
                return candidates;
            });
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 920, 560);
                await discoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var browse = (Button)window.FindName("BrowseSourceButton");
                var sourceBox = (ComboBox)window.FindName("SourcePathBox");
                var scan = (Button)window.FindName("StartScanButton");
                var header = (FrameworkElement)window.FindName("FilesHeader");
                var sourceEditor = (FrameworkElement)window.FindName("SourceEditor");
                var activeSourceBar = (FrameworkElement)window.FindName("ActiveSourceBar");
                var sourcePanel = (FrameworkElement)window.FindName("SourcePanel");
                var options = (Button)window.FindName("OptionsButton");
                var rescan = (Button)window.FindName("RescanButton");
                Assert.Equal(viewModel.Text["AppTitle"], window.Title);
                var icon = Assert.IsAssignableFrom<BitmapFrame>(window.Icon);
                Assert.Contains(icon.Decoder.Frames, frame => frame.PixelWidth == 16 && frame.PixelHeight == 16);
                Assert.True(viewModel.IsBusy);
                Assert.Equal(viewModel.Text["FindingLocalData"], viewModel.EmptyMessage);
                var progress = (ProgressBar)window.FindName("FooterProgressBar");
                Assert.True(progress.IsVisible);
                Assert.True(options.IsVisible);
                Assert.False(activeSourceBar.IsVisible);
                Assert.False(sourceEditor.IsVisible);
                Assert.False(scan.IsVisible);
                Assert.False(header.IsVisible);
                completeDiscovery.Set();
                await WaitUntilAsync(() => viewModel.ShowSourceEditor && !viewModel.IsBusy);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(viewModel.HasCatalog);
                Assert.True(sourceEditor.IsVisible);
                Assert.False(progress.IsVisible);
                Assert.Equal(candidates, sourceBox.Items.Cast<string>());
                if (sourceCount == 1)
                {
                    Assert.Equal(fixture.Source, sourceBox.Text);
                    Assert.Equal(viewModel.Text["SourceReady"], viewModel.Status);
                    RenderSampleWindow(window, viewModel, "start-source-zh-CN.png");
                }
                else
                {
                    Assert.False(scan.IsEnabled);
                    Assert.Empty(sourceBox.Text);
                    if (sourceCount == 0)
                    {
                        Assert.True(browse.IsVisible && browse.IsEnabled && sourceBox.IsEditable);
                        Assert.Equal(viewModel.Text[failed ? "SourceSearchFailed" : "NoSourcesFound"], viewModel.Status);
                        sourceBox.SetCurrentValue(ComboBox.TextProperty, fixture.Source);
                    }
                    else
                    {
                        Assert.Equal(viewModel.Text["SelectDetectedSource"], viewModel.EmptyMessage);
                        sourceBox.SelectedIndex = 1;
                    }
                }
                Assert.Equal(fixture.Source, viewModel.SourcePath);
                Assert.True(scan.IsVisible && scan.IsEnabled);
                Assert.InRange(Math.Abs(options.TranslatePoint(new Point(), sourcePanel).Y - scan.TranslatePoint(new Point(), sourcePanel).Y), 0, 1);
                Assert.False(activeSourceBar.IsVisible);
                await Assert.IsType<AsyncRelayCommand>(scan.Command).ExecuteAsync();
                Assert.True(header.IsVisible);
                Assert.True(activeSourceBar.IsVisible && options.IsVisible);
                Assert.False(scan.IsVisible);
                Assert.True(rescan.IsVisible);
                Assert.Equal(4, viewModel.VisibleCount);

                ((Button)window.FindName("ChangeSourceButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(sourceEditor.IsVisible);
                viewModel.SourcePath = Path.Combine(fixture.Root, "another-source");
                ((Button)window.FindName("HideSourceEditorButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.False(sourceEditor.IsVisible);
                Assert.False(rescan.IsVisible);
                Assert.Equal(fixture.Source, viewModel.ActiveSourcePath);
                Assert.True(viewModel.HasPendingSource);
            });
        });
    }

    [Fact]
    public async Task FailedUnlockRevealsThePasscodeAndAllowsAnotherScan()
    {
        await Wpf.Run(async () =>
        {
            const string fixturePasscode = "synthetic test passcode";
            using var fixture = new RecoveryFixture(fixturePasscode);
            fixture.Add("cache", new CacheKey(0x780804, 1), Image(SKEncodedImageFormat.Png, false));
            fixture.Commit();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                var editor = (FrameworkElement)window.FindName("SourceEditor");
                var passcode = (PasswordBox)window.FindName("PasscodeBox");
                Assert.True(editor.IsVisible);
                Assert.False(passcode.IsVisible);

                await viewModel.ScanCommand.ExecuteAsync();
                Assert.False(viewModel.HasCatalog);
                Assert.Equal(viewModel.Text["WrongPasscode"], viewModel.SourceError);
                Assert.True(passcode.IsVisible);
                Assert.True(passcode.IsEnabled);

                passcode.Password = fixturePasscode;
                await viewModel.ScanCommand.ExecuteAsync();
                Assert.True(viewModel.HasCatalog);
                Assert.False(editor.IsVisible);
            });
        });
    }

    [Theory]
    [InlineData(630, 480)]
    [InlineData(920, 560)]
    public async Task NarrowWindowShowsFiltersAlongsideResultsAndPreview(int width, int height)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, width, height);
                await viewModel.ScanAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var filters = (FrameworkElement)window.FindName("FiltersPane");
                var summary = (TextBlock)window.FindName("ResultsCountText");
                var filesTab = (RadioButton)window.FindName("FilesTab");
                var grid = (DataGrid)window.FindName("MediaGrid");
                Assert.True(filters.IsVisible && grid.IsVisible);
                Assert.True(filesTab.IsChecked);
                Assert.True(summary.IsVisible);
                Assert.Equal("显示 4 / 5 项", summary.Text);

                var categories = (ItemsControl)window.FindName("CategoryFilters");
                var checks = Descendants<CheckBox>(categories).ToArray();
                var audio = checks.Single(check => ((MediaCategoryOption)check.DataContext).Value == MediaCategory.Audio);
                var images = checks.Single(check => ((MediaCategoryOption)check.DataContext).Value == MediaCategory.Images);
                audio.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.Equal("显示 2 / 5 项", summary.Text);
                Assert.All(grid.Items.Cast<MediaItemViewModel>(), item => Assert.Equal("WAV", item.Extension));
                RenderSampleWindow(window, viewModel, $"filters-alongside-results-{width}-zh-CN.png");

                var selected = Assert.IsType<MediaItemViewModel>(grid.Items[0]);
                viewModel.CurrentItem = selected;
                var previewTab = (RadioButton)window.FindName("PreviewTab");
                previewTab.IsChecked = true;
                Assert.True(filters.IsVisible && !grid.IsVisible);
                images.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.True(previewTab.IsChecked);
                Assert.Same(selected, viewModel.CurrentItem);
                audio.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                Assert.True(filesTab.IsChecked);
                Assert.True(filters.IsVisible && grid.IsVisible);
                Assert.Equal("显示 1 / 5 项", summary.Text);
                Assert.Equal("PNG", Assert.Single(grid.Items.Cast<MediaItemViewModel>()).Extension);
            });
        });
    }

    [Fact]
    public async Task RescanningTheSameSourceKeepsThePreviewByIdentityUntilTheFileDisappears()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 920, 560);
                await viewModel.ScanCommand.ExecuteAsync();
                var previewTab = (RadioButton)window.FindName("PreviewTab");
                previewTab.IsChecked = true;
                var original = viewModel.Items.Single(item => item.Extension == "PNG");
                viewModel.CurrentItem = original;
                original.IsChecked = true;
                await viewModel.CurrentPreview;

                var selectedDuringRescan = new List<MediaItemViewModel?>();
                var blankFrames = 0;
                viewModel.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(MainViewModel.CurrentItem)) { selectedDuringRescan.Add(viewModel.CurrentItem); }
                    if (e.PropertyName == nameof(MainViewModel.PreviewImage) && viewModel.PreviewImage is null) { blankFrames++; }
                };
                viewModel.SourcePath = fixture.Source + Path.DirectorySeparatorChar;
                await viewModel.ScanCommand.ExecuteAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await viewModel.CurrentPreview;
                Assert.True(previewTab.IsChecked);
                Assert.NotSame(original, viewModel.CurrentItem);
                Assert.Equal(original.Item.Id, viewModel.CurrentItem?.Item.Id);
                Assert.NotNull(viewModel.PreviewImage);
                Assert.NotEmpty(selectedDuringRescan);
                Assert.All(selectedDuringRescan, item => Assert.Same(viewModel.CurrentItem, item));
                Assert.Equal(0, blankFrames);
                Assert.Same(viewModel.CurrentItem, ((DataGrid)window.FindName("MediaGrid")).SelectedItem);
                Assert.Equal(0, viewModel.SelectedCount);

                File.Delete(fixture.Place(new CacheKey(0x780804, 1)));
                await viewModel.ScanCommand.ExecuteAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(((RadioButton)window.FindName("FilesTab")).IsChecked);
                Assert.Null(viewModel.CurrentItem);
                Assert.Equal(3, viewModel.VisibleCount);
            });
        });
    }

    [Fact]
    public async Task MinimumWindowShowsTheCompleteStickerPlayActionAndPoster()
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
            await ShowOffscreenAsync(viewModel, async window =>
            {
                SetOffscreenSize(window, 630, 480);
                await viewModel.ScanCommand.ExecuteAsync();
                ((RadioButton)window.FindName("PreviewTab")).IsChecked = true;
                viewModel.CurrentItem = viewModel.Items.Single(item => item.Extension == "TGS");
                await viewModel.CurrentPreview;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                var button = (Button)window.FindName("AnimationButton");
                var surface = (FrameworkElement)window.FindName("PreviewSurface");
                var pane = (FrameworkElement)window.FindName("PreviewPane");
                var viewport = Descendants<ScrollContentPresenter>(pane).First();
                Assert.True(button.IsVisible && button.IsEnabled);
                Assert.True(button.TranslatePoint(new Point(0, button.ActualHeight), pane).Y < pane.ActualHeight);
                Assert.InRange(surface.TranslatePoint(new Point(0, surface.ActualHeight), viewport).Y, 30, viewport.ActualHeight + 1);
                Assert.NotNull(viewModel.PreviewImage);
                RenderSampleWindow(window, viewModel, "minimum-sticker-play-zh-CN.png");
                button.Command.Execute(null);
                Assert.True(viewModel.IsAnimationPlaying);
            });
        });
    }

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

    private static void RenderSampleWindow(MainWindow window, MainViewModel viewModel, string screenshot)
    {
        var output = Environment.GetEnvironmentVariable("TMR_UI_ARTIFACTS");
        if (string.IsNullOrEmpty(output)) { return; }
        Directory.CreateDirectory(output);
        if (viewModel.HasCatalog)
        {
            const string sample = @"D:\Sample Data\Telegram Desktop\tdata";
            ((ComboBox)window.FindName("SourcePathBox")).SetBinding(ComboBox.TextProperty, new Binding { Source = sample, Mode = BindingMode.OneWay });
            ((TextBlock)window.FindName("ActiveSourceText")).Text = viewModel.Text["BrowsingPrefix"] + "Telegram Desktop";
        }
        RenderWindow(window, Path.Combine(output, screenshot));
    }

    private static string DateWatermark(DatePicker datePicker)
    {
        datePicker.ApplyTemplate();
        var editor = (DatePickerTextBox)datePicker.Template.FindName("PART_TextBox", datePicker);
        editor.ApplyTemplate();
        var watermark = (ContentControl)editor.Template.FindName("PART_Watermark", editor);
        return Assert.IsType<string>(watermark.Content);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) { yield return match; }
            foreach (var descendant in Descendants<T>(child)) { yield return descendant; }
        }
    }

    private static byte[] CaptureFrame(BitmapSource surface)
    {
        var stride = (surface.PixelWidth * surface.Format.BitsPerPixel + 7) / 8;
        var pixels = new byte[surface.PixelHeight * stride];
        surface.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3), "The expected UI update did not arrive.");
            await Task.Delay(30);
        }
    }

    private static void SetOffscreenSize(MainWindow window, double width, double? height = null)
    {
        // The requested viewport may be larger than a hosted runner's max tracking size.
        // Set the minimum first, including when resizing back to a narrow viewport.
        window.MinWidth = width;
        window.Width = width;
        if (height is { } requested)
        {
            window.MinHeight = requested;
            window.Height = requested;
        }
    }

    private static async Task ShowOffscreenAsync(MainViewModel viewModel, Func<MainWindow, Task> check, LanguagePreference? settings = null)
    {
        var window = new MainWindow(viewModel, settings)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            var initialSize = new Size(window.Width, window.Height);
            window.Show();
            // MainWindowRendersWithWorkingBindings exercises the real work-area fit separately.
            SetOffscreenSize(window, initialSize.Width, initialSize.Height);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.InRange(Math.Abs(window.ActualWidth - initialSize.Width), 0, 1);
            await check(window);
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(1440, 920, "media-browser.png")]
    [InlineData(1120, 700, "media-browser-compact.png")]
    [InlineData(920, 560, "media-browser-narrow.png")]
    public async Task MainWindowRendersWithWorkingBindings(int windowWidth, int windowHeight, string screenshot)
    {
        await Wpf.Run(async () =>
        {
            using var fixture = Media();
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var trace = new BindingErrors();
            PresentationTraceSources.DataBindingSource.Listeners.Add(trace);
            var window = new MainWindow(viewModel)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Width = windowWidth,
                Height = windowHeight,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            try
            {
                window.Show();
                var photo = viewModel.Items.First(item => item.Extension == "PNG");
                var sticker = viewModel.Items.First(item => item.Extension == "TGS");
                photo.IsChecked = true;
                sticker.IsChecked = true;
                viewModel.CurrentItem = photo;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.True(window.ActualWidth <= SystemParameters.WorkArea.Width);
                Assert.True(window.ActualHeight <= SystemParameters.WorkArea.Height);
                var exportButton = (Button)window.FindName("ExportCheckedButton");
                var exportPosition = exportButton.TranslatePoint(new Point(), window);
                Assert.True(exportPosition.Y + exportButton.ActualHeight <= window.ActualHeight);
                Assert.False(((Expander)window.FindName("AdvancedFilters")).IsExpanded);
                Assert.False(((Expander)window.FindName("PreviewDetails")).IsExpanded);
                Assert.Equal(Visibility.Collapsed, ((TextBlock)window.FindName("SourceErrorText")).Visibility);
                ((Button)window.FindName("ChangeSourceButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                var passcode = (PasswordBox)window.FindName("PasscodeBox");
                Assert.Equal("Local passcode", new PasswordBoxAutomationPeer(passcode).GetName());
                Assert.False(passcode.IsVisible);
                var sourceBox = (ComboBox)window.FindName("SourcePathBox");
                var sourceBinding = Assert.IsType<Binding>(BindingOperations.GetBinding(sourceBox, ComboBox.TextProperty));
                var sourceField = Assert.IsType<TextBox>(sourceBox.Template.FindName("PART_EditableTextBox", sourceBox));
                Assert.Equal(viewModel.SourcePath, sourceField.Text);
                ((Button)window.FindName("HideSourceEditorButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                var mediaGrid = (DataGrid)window.FindName("MediaGrid");
                var filters = (FrameworkElement)window.FindName("FiltersPane");
                Assert.True(filters.IsVisible);
                var filesTab = (RadioButton)window.FindName("FilesTab");
                var previewTab = (RadioButton)window.FindName("PreviewTab");
                var narrow = ((FrameworkElement)window.FindName("WorkspaceNavigation")).IsVisible;
                if (windowWidth == 920)
                {
                    Assert.True(narrow);
                    Assert.True(mediaGrid.ActualWidth > window.ActualWidth * 0.65);
                    Assert.False(((FrameworkElement)window.FindName("PreviewPane")).IsVisible);
                    Assert.Null(viewModel.PreviewImage);
                }
                if (windowHeight == 700 && window.ActualHeight >= 690)
                {
                    Assert.True(mediaGrid.ActualHeight >= mediaGrid.RowHeight * 4 + 32);
                }
                var artifacts = Environment.GetEnvironmentVariable("TMR_UI_ARTIFACTS");
                if (!string.IsNullOrEmpty(artifacts))
                {
                    Directory.CreateDirectory(artifacts);
                    sourceBox.SetBinding(ComboBox.TextProperty,
                        new Binding { Source = "Example data / Telegram Desktop / tdata", Mode = BindingMode.OneWay });
                    ((TextBlock)window.FindName("ActiveSourceText")).Text = "Browsing Telegram Desktop";
                }
                await viewModel.CurrentPreview;
                if (!string.IsNullOrEmpty(artifacts)) { RenderWindow(window, Path.Combine(artifacts, screenshot)); }

                if (narrow)
                {
                    previewTab.IsChecked = true;
                    Assert.True(filters.IsVisible);
                    Assert.False(mediaGrid.IsVisible);
                }
                await viewModel.CurrentPreview.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(viewModel.PreviewImage);
                var previewCheck = (CheckBox)window.FindName("PreviewCheckBox");
                Assert.True(previewCheck.IsChecked);
                previewCheck.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                Assert.False(photo.IsChecked);
                previewCheck.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                Assert.True(photo.IsChecked);
                if (windowWidth == 920)
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    var pane = (FrameworkElement)window.FindName("PreviewPane");
                    var viewport = Descendants<ScrollContentPresenter>(pane).First();
                    var surface = (FrameworkElement)window.FindName("PreviewSurface");
                    var bounds = surface.TransformToAncestor(viewport).TransformBounds(new Rect(surface.RenderSize));
                    Assert.InRange(bounds.Bottom, surface.ActualHeight, viewport.ActualHeight + 1);
                    if (!string.IsNullOrEmpty(artifacts))
                    {
                        RenderWindow(window, Path.Combine(artifacts, "media-browser-narrow-preview.png"));
                    }
                }
                if (narrow) { filesTab.IsChecked = true; }

                viewModel.CategoryFilter = MediaCategory.Audio;
                var reviewButton = (Button)window.FindName("ReviewCheckedButton");
                Assert.True(reviewButton.IsEnabled);
                reviewButton.Command.Execute(null);
                Assert.Equal("Back to results", reviewButton.Content);
                Assert.Equal(2, mediaGrid.Items.Count);
                Assert.All(mediaGrid.Items.Cast<MediaItemViewModel>(), item => Assert.True(item.IsChecked));
                if (!string.IsNullOrEmpty(artifacts) && windowHeight == 700)
                {
                    viewModel.CurrentItem = viewModel.Items.First(i => i.Extension == "PNG");
                    await viewModel.CurrentPreview;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    RenderWindow(window, Path.Combine(artifacts, "media-browser-checked.png"));
                }
                reviewButton.Command.Execute(null);
                viewModel.CurrentItem = viewModel.Items.First(item => item.Extension == "WAV");
                if (narrow) { previewTab.IsChecked = true; }
                await viewModel.CurrentPreview.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(((TextBlock)window.FindName("PreviewCompletenessWarning")).IsVisible);
                Assert.False(((FrameworkElement)window.FindName("CoveragePanel")).IsVisible);
                if (!string.IsNullOrEmpty(artifacts) && windowWidth == 920)
                {
                    ((Expander)window.FindName("PreviewDetails")).IsExpanded = true;
                    RenderWindow(window, Path.Combine(artifacts, "media-browser-coverage.png"));
                }
                ((Button)window.FindName("ChangeSourceButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                sourceBox.SetBinding(ComboBox.TextProperty, sourceBinding);
                var activeSource = viewModel.ActiveSourcePath;
                var checkedFiles = viewModel.SelectedCount;
                sourceField.SetCurrentValue(TextBox.TextProperty, viewModel.SourcePath + "x");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.EndsWith("x", viewModel.SourcePath);
                Assert.True(viewModel.HasPendingSource);
                Assert.Equal(activeSource, viewModel.ActiveSourcePath);
                Assert.Equal(checkedFiles, viewModel.SelectedCount);
                Assert.Empty(trace.Errors);
            }
            finally
            {
                window.Closed += (_, _) => closed.TrySetResult(true);
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                PresentationTraceSources.DataBindingSource.Listeners.Remove(trace);
            }
        });
    }

    private static void RenderWindow(MainWindow window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var width = (int)Math.Ceiling(content.ActualWidth + content.Margin.Left + content.Margin.Right);
        var height = (int)Math.Ceiling(content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
            var offset = VisualTreeHelper.GetOffset(content);
            var brush = new VisualBrush(content)
            {
                Viewbox = new Rect(offset.X, offset.Y, content.ActualWidth, content.ActualHeight),
                ViewboxUnits = BrushMappingMode.Absolute,
            };
            drawing.DrawRectangle(brush, null,
                new Rect(content.Margin.Left, content.Margin.Top, content.ActualWidth, content.ActualHeight));
        }
        RenderBitmap(visual, width, height, path);
    }

    private static void RenderBitmap(Visual visual, int width, int height, string path)
    {
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static RecoveryFixture Media()
    {
        var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), Image(SKEncodedImageFormat.Png, false));
        fixture.Add("cache", new CacheKey(0x904, 1), Image(SKEncodedImageFormat.Webp, true));
        fixture.Add("cache", new CacheKey(30, 1), Sticker());
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.Wave(11));
        fixture.Add("media_cache", new CacheKey(0x10000, 0x20000), RecoveryFixture.Wave(22));
        fixture.Commit();
        return fixture;
    }
    private static byte[] Image(SKEncodedImageFormat format, bool warm)
    {
        using var bitmap = new SKBitmap(640, 420);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColor.Parse(warm ? "#F7E3D5" : "#CBE9FA"));
        using var paint = new SKPaint { Color = SKColor.Parse(warm ? "#EBA572" : "#F5D980"), IsAntialias = true };
        canvas.DrawCircle(470, 105, 48, paint);
        using var pathBuilder = new SKPathBuilder();
        pathBuilder.MoveTo(0, 330);
        pathBuilder.LineTo(190, 110);
        pathBuilder.LineTo(380, 340);
        pathBuilder.LineTo(510, 210);
        pathBuilder.LineTo(640, 345);
        pathBuilder.LineTo(640, 420);
        pathBuilder.LineTo(0, 420);
        pathBuilder.Close();
        using var path = pathBuilder.Detach();
        paint.Color = SKColor.Parse(warm ? "#B77D75" : "#68AAB5");
        canvas.DrawPath(path, paint);
        paint.Color = SKColor.Parse(warm ? "#93697B" : "#417B99");
        canvas.DrawRoundRect(new SKRect(0, 348, 640, 470), 70, 70, paint);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 88);
        return data.ToArray();
    }
    private static byte[] Sticker(bool moving = false)
    {
        const string json = """
            {"v":"5.7.4","fr":30,"ip":0,"op":60,"w":256,"h":256,"nm":"Synthetic sticker","ddd":0,"assets":[],"layers":[{"ddd":0,"ind":1,"ty":4,"nm":"Circle","ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[128,128,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}},"shapes":[{"ty":"el","p":{"a":0,"k":[0,0]},"s":{"a":0,"k":[140,140]}},{"ty":"fl","c":{"a":0,"k":[0.16,0.67,0.93,1]},"o":{"a":0,"k":100}}],"ip":0,"op":60,"st":0,"bm":0}]}
            """;
        const string movingPosition = """{"a":1,"k":[{"t":0,"s":[40,128,0],"e":[216,128,0],"o":{"x":0.33,"y":0.33},"i":{"x":0.67,"y":0.67}},{"t":60,"s":[216,128,0]}]}""";
        var animation = moving ? json.Replace("""{"a":0,"k":[128,128,0]}""", movingPosition, StringComparison.Ordinal) : json;
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true)) { gzip.Write(Encoding.UTF8.GetBytes(animation)); }
        return output.ToArray();
    }

    private sealed class BindingErrors : TraceListener
    {
        public List<string> Errors { get; } = [];
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (message?.Contains("Error", StringComparison.Ordinal) == true) { Errors.Add(message); }
        }
    }
}

internal static class Wpf
{
    private static readonly Dispatcher Ui = Start();
    public static Task Run(Func<Task> action) => Ui.InvokeAsync(action).Task.Unwrap();
    private static Dispatcher Start()
    {
        using var ready = new ManualResetEventSlim();
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/TelegramMediaRecovery;component/Themes/Controls.xaml", UriKind.Relative),
            });
            dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            ready.Set();
            Dispatcher.Run();
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    }
}
