using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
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
                    Assert.True(((FrameworkElement)window.FindName("WelcomeHeader")).IsVisible);
                    Assert.NotNull(((Image)window.FindName("WelcomeIcon")).Source);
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
                Assert.Equal("图片 · 视频 · PNG", viewModel.FilterSummary);
                Assert.Equal("筛选（3）", viewModel.FiltersTitle);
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
                window.UpdateLayout();
                var selection = (TextBlock)window.FindName("FooterSelectionText");
                Assert.Contains("1 hidden by filters", selection.Text);
                Assert.Equal(TextTrimming.None, selection.TextTrimming);
                Assert.Equal(TextWrapping.Wrap, selection.TextWrapping);
                Assert.Equal("Audio · Files", ((TextBlock)window.FindName("ActiveFiltersText")).Text);
                Assert.Equal("Filters (2)", viewModel.FiltersTitle);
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
                async Task SelectMessageType(MediaMessageType type)
                {
                    // Select an item as the control does. Forcing SelectedValue bypasses selection
                    // when the previous choice disappears from the refreshed list.
                    var options = messageSelector.Items.Cast<LocalizedOption<MediaMessageType>>().ToList();
                    messageSelector.SelectedIndex = options.FindIndex(option => option.Value == type);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.False(Validation.GetHasError(messageSelector));
                    Assert.Equal(type, messageSelector.SelectedValue);
                    Assert.Contains(messageSelector.Text, viewModel.FilterSummary);
                }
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
                await SelectMessageType(MediaMessageType.RoundVideo);
                Assert.Equal(MediaMessageType.RoundVideo, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()).Item.CacheMessageType);
                viewModel.CategoryFilter = MediaCategory.Audio;
                Assert.Equal(MediaMessageType.RoundVideo, viewModel.MessageTypeFilter);
                Assert.Equal(0, viewModel.VisibleCount);
                await SelectMessageType(MediaMessageType.VoiceMessage);
                Assert.Equal(MediaMessageType.VoiceMessage, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()).Item.CacheMessageType);

                viewModel.CategoryFilter = MediaCategory.Videos;
                Assert.True(messageFields.IsVisible);
                await SelectMessageType(MediaMessageType.Animation);
                Assert.Equal(MediaMessageType.Animation, Assert.Single(viewModel.ItemsView.Cast<MediaItemViewModel>()).Item.CacheMessageType);
                RenderSampleWindow(window, viewModel, "contextual-video-filters-zh-CN.png");
            });
        });
    }

    [Fact]
    public Task ResultHeadingTracksOffscreenFiltersAndRestoresThemAfterReview() => Wpf.Run(async () =>
    {
        using var fixture = Media();
        using var model = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
        await model.ScanAsync();
        await ShowOffscreenAsync(model, async window =>
        {
            SetOffscreenSize(window, 630, 480);
            var summary = (TextBlock)window.FindName("ActiveFiltersText");
            var photo = model.Items.First(item => item.Extension == "PNG");
            photo.IsChecked = true;
            model.FormatFilter = "png";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(summary.IsVisible);
            Assert.Equal("PNG", summary.Text);
            Assert.Equal("筛选结果", model.ResultsTitle);
            RenderSampleWindow(window, model, "format-only-630-zh-CN.png");

            model.MinimumSize = "1KB";
            model.MaximumSize = "9MB";
            model.DateFrom = new DateTime(2020, 1, 1);
            model.DateTo = new DateTime(2030, 12, 31);
            model.UsageFilter = UsageChoice.All;
            model.Query = " png ";
            Assert.Contains("≥ 1KB", summary.Text);
            Assert.Contains("≤ 9MB", summary.Text);
            Assert.Contains("2020-01-01", summary.Text);
            Assert.Contains("2030-12-31", summary.Text);
            Assert.Contains("“png”", summary.Text);
            Assert.Contains(model.Text["AllUsage"], summary.Text);
            Assert.Equal(summary.Text, summary.ToolTip);
            model.Language = UiLanguage.English;
            Assert.Contains("Include auxiliary files", summary.Text);
            Assert.Equal("Filtered results", model.ResultsTitle);
            Assert.Equal("Filters (7)", model.FiltersTitle);
            model.ReviewCheckedCommand.Execute(null);
            Assert.Empty(summary.Text);
            Assert.Equal("Filters", model.FiltersTitle);
            Assert.Same(photo, Assert.Single(model.ItemsView.Cast<MediaItemViewModel>()));
            model.ReviewCheckedCommand.Execute(null);
            Assert.Contains("PNG", summary.Text);
            model.ResetFiltersCommand.Execute(null);
            Assert.Empty(summary.Text);
            Assert.Equal("Cached media", model.ResultsTitle);
            Assert.True(photo.IsChecked);
        });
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
}
