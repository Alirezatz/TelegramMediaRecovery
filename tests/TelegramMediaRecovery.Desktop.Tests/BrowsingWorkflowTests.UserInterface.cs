using System.Diagnostics;
using System.Globalization;
using System.IO;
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
using System.Windows.Threading;
using SkiaSharp;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Tests;
using TelegramMediaRecovery.Desktop.ViewModels;
using TelegramMediaRecovery.Desktop.Views;

namespace TelegramMediaRecovery.Desktop.Tests;

public sealed partial class BrowsingWorkflowTests
{
    [Fact]
    public Task DensityAndPreviewSizePreserveTheSelectionAcrossWindowLayouts() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var blue = Image(SKEncodedImageFormat.Png, false);
        var orange = Image(SKEncodedImageFormat.Jpeg, true);
        for (var index = 1; index <= 60; index++)
        {
            var bytes = (index % 6) switch
            {
                0 => RecoveryFixture.Wave(18),
                2 => orange,
                3 => Sticker(),
                4 => "%PDF-1.7\n%%EOF"u8.ToArray(),
                _ => blue,
            };
            fixture.Add("cache", new CacheKey(0x104, (ulong)index), bytes);
        }
        fixture.Commit();
        var path = Path.Combine(fixture.Root, "workspace.json");
        using var model = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
        await model.ScanAsync();
        await ShowOffscreenAsync(model, async window =>
        {
            SetOffscreenSize(window, 1366, 768);
            var grid = (DataGrid)window.FindName("MediaGrid");
            var density = (CheckBox)window.FindName("CompactRowsCheck");
            var date = (DataGridTemplateColumn)window.FindName("CacheDateColumn");
            var expand = (ToggleButton)window.FindName("ExpandPreviewButton");
            var preview = (FrameworkElement)window.FindName("PreviewSurface");
            var photo = model.Items.First(item => item.Extension == "PNG");
            model.CurrentItem = photo;
            foreach (var row in model.Items.Where(item => item.Extension == "PNG").Take(12)) { row.IsChecked = true; }
            await model.CurrentPreview;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Visible, date.Visibility);
            var viewport = Descendants<ScrollContentPresenter>(grid).First();
            var comfortable = Math.Floor(viewport.ActualHeight / grid.RowHeight);
            RenderSampleWindow(window, model, "catalog-60-zh-CN.png");
            density.IsChecked = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.True(Math.Floor(viewport.ActualHeight / grid.RowHeight) > comfortable);
            Assert.Same(photo, model.CurrentItem);
            Assert.Equal(12, model.SelectedCount);
            RenderSampleWindow(window, model, "compact-list-zh-CN.png");

            var originalWidth = preview.ActualWidth;
            var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(expand).GetPattern(PatternInterface.Toggle);
            toggle.Toggle();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.False(grid.IsVisible);
            Assert.True(preview.ActualWidth > originalWidth);
            Assert.Same(photo, model.CurrentItem);
            RenderSampleWindow(window, model, "expanded-preview-zh-CN.png");
            var source = Assert.IsAssignableFrom<PresentationSource>(PresentationSource.FromVisual(expand));
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            expand.RaiseEvent(escape);
            window.UpdateLayout();
            Assert.True(escape.Handled);
            Assert.False(expand.IsChecked);
            Assert.True(grid.IsVisible);
            Assert.InRange(Math.Abs(preview.ActualWidth - originalWidth), 0, 1);
            Assert.Same(photo, model.CurrentItem);

            toggle.Toggle();
            SetOffscreenSize(window, 630, 480);
            model.CategoryFilter = MediaCategory.Audio;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.False(expand.IsChecked);
            Assert.True(grid.IsVisible);
            Assert.Equal(Visibility.Collapsed, date.Visibility);
            Assert.Equal(12, model.SelectedCount);
            var footer = (TextBlock)window.FindName("FooterSelectionText");
            Assert.Contains(model.Text.Format("HiddenByFilters", 12), footer.Text);
            Assert.Equal(TextTrimming.None, footer.TextTrimming);
            Assert.True(viewport.ActualHeight >= grid.RowHeight);
            RenderSampleWindow(window, model, "hidden-630-zh-CN.png");
        }, layoutPath: path);
        Assert.True(WorkspaceLayout.Load(path).CompactRows);
        using var reopened = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await ShowOffscreenAsync(reopened, window =>
        {
            Assert.True(((CheckBox)window.FindName("CompactRowsCheck")).IsChecked);
            Assert.False(((ToggleButton)window.FindName("ExpandPreviewButton")).IsChecked);
            return Task.CompletedTask;
        }, layoutPath: path);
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
            var layoutPath = Path.Combine(fixture.Root, "workspace.json");
            File.WriteAllText(layoutPath, "{");
            using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
            await viewModel.ScanAsync();
            double adjustedWidth = 0;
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
                adjustedWidth = column.ActualWidth;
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
                SetOffscreenSize(window, 630);
            }, layoutPath: layoutPath);
            var layout = WorkspaceLayout.Load(layoutPath);
            Assert.InRange(Math.Abs((preview ? layout.PreviewWidth ?? 0 : layout.FilterWidth) - adjustedWidth), 0, 1);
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

                RenderSampleWindow(window, viewModel, $"media-browser-minimum-{viewModel.Text.LanguageTag}.png");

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
                var destination = Path.Combine(fixture.Root, "Recovered Telegram media from archive");
                Directory.CreateDirectory(destination);
                viewModel.ChooseExportFolder = () => destination;
                await viewModel.ExportCommand.ExecuteAsync();
                Assert.True(viewModel.HasExportFolder);
                viewModel.Items.First(row => row.Extension != item.Extension).IsChecked = true;
                viewModel.FormatFilter = item.Extension;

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
                Assert.True(((Button)window.FindName("ExportDestinationButton")).IsVisible);
                Assert.Contains(viewModel.Text.Format("HiddenByFilters", 1), viewModel.SelectionSummary);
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

                    RenderSampleWindow(window, viewModel, $"minimum-after-failed-scan-{viewModel.Text.LanguageTag}.png",
                        sourcePath: @"D:\Sample Data\Missing", activeSource: SampleSource);
                }
                var checkBox = Descendants<CheckBox>(grid).First(box => ReferenceEquals(box.DataContext, item));
                Assert.True(checkBox.IsEnabled);
                checkBox.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                Assert.Equal(1, viewModel.SelectedCount);
                Assert.Contains(viewModel.Text.Format("HiddenByFilters", 1), viewModel.SelectionSummary);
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
            MainWindow? window = null;
            using var trace = new BindingErrors();
            PresentationTraceSources.DataBindingSource.Listeners.Add(trace);
            try
            {
                window = CreateOffscreenWindow(viewModel);
                window.Width = windowWidth;
                window.Height = windowHeight;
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
                await viewModel.CurrentPreview;
                RenderSampleWindow(window, viewModel, screenshot);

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
                    RenderSampleWindow(window, viewModel, "media-browser-narrow-preview.png");
                }
                if (narrow) { filesTab.IsChecked = true; }

                viewModel.CategoryFilter = MediaCategory.Audio;
                var reviewButton = (Button)window.FindName("ReviewCheckedButton");
                Assert.True(reviewButton.IsEnabled);
                reviewButton.Command.Execute(null);
                Assert.Equal("Back to results", reviewButton.Content);
                Assert.Equal(2, mediaGrid.Items.Count);
                Assert.All(mediaGrid.Items.Cast<MediaItemViewModel>(), item => Assert.True(item.IsChecked));
                if (ScreenshotDirectory is not null && windowHeight == 700)
                {
                    viewModel.CurrentItem = viewModel.Items.First(i => i.Extension == "PNG");
                    await viewModel.CurrentPreview;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    RenderSampleWindow(window, viewModel, "media-browser-checked.png");
                }
                reviewButton.Command.Execute(null);
                viewModel.CurrentItem = viewModel.Items.First(item => item.Extension == "WAV");
                if (narrow) { previewTab.IsChecked = true; }
                await viewModel.CurrentPreview.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(((TextBlock)window.FindName("PreviewCompletenessWarning")).IsVisible);
                Assert.False(((FrameworkElement)window.FindName("CoveragePanel")).IsVisible);
                if (ScreenshotDirectory is not null && windowWidth == 920)
                {
                    ((Expander)window.FindName("PreviewDetails")).IsExpanded = true;
                    RenderSampleWindow(window, viewModel, "media-browser-coverage.png");
                }
                ((Button)window.FindName("ChangeSourceButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Same(sourceBinding, BindingOperations.GetBinding(sourceBox, ComboBox.TextProperty));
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
                PresentationTraceSources.DataBindingSource.Listeners.Remove(trace);
                if (window is not null) { await CloseWindowAsync(window); }
            }
        });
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

                RenderSampleWindow(window, viewModel, "media-browser-zh-CN.png", sourcePath: @"D:\示例数据\Telegram Desktop\tdata");

                selector.SetCurrentValue(Selector.SelectedValueProperty, LanguageSelection.System);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(LanguageSelection.System, settings.Load());
                Assert.Equal("Telegram Media Recovery", window.Title);
                Assert.Equal("Browsing " + viewModel.ActiveSourceName, ((TextBlock)window.FindName("ActiveSourceText")).Text);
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

    private static string DateWatermark(DatePicker datePicker)
    {
        datePicker.ApplyTemplate();
        var editor = (DatePickerTextBox)datePicker.Template.FindName("PART_TextBox", datePicker);
        editor.ApplyTemplate();
        var watermark = (ContentControl)editor.Template.FindName("PART_Watermark", editor);
        return Assert.IsType<string>(watermark.Content);
    }
}
