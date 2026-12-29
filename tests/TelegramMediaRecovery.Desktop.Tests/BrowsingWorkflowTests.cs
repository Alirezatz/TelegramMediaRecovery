using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkiaSharp;
using TelegramMediaRecovery.Core.Media;
using TelegramMediaRecovery.Core.Tests;
using TelegramMediaRecovery.Desktop.ViewModels;
using TelegramMediaRecovery.Desktop.Views;

namespace TelegramMediaRecovery.Desktop.Tests;

public sealed partial class BrowsingWorkflowTests
{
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
            var window = CreateOffscreenWindow(viewModel);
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
            Dispatcher.CurrentDispatcher.UnhandledException += handler;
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
                Dispatcher.CurrentDispatcher.UnhandledException -= handler;
                if (window.IsVisible) { window.Close(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            }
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

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) { yield return match; }
            foreach (var descendant in Descendants<T>(child)) { yield return descendant; }
        }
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

    private static MainWindow CreateOffscreenWindow(MainViewModel viewModel, LanguagePreference? settings = null, string? layoutPath = null)
        => new(viewModel, settings, layoutPath)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false,
        };

    private static async Task CloseWindowAsync(MainWindow window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task ShowOffscreenAsync(MainViewModel viewModel, Func<MainWindow, Task> check,
        LanguagePreference? settings = null, string? layoutPath = null)
    {
        var window = CreateOffscreenWindow(viewModel, settings, layoutPath);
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
        finally { await CloseWindowAsync(window); }
    }

    private static string? ScreenshotDirectory =>
        Environment.GetEnvironmentVariable("TMR_UI_ARTIFACTS") is { Length: > 0 } path ? path : null;

    private const string SampleSource = @"D:\Sample Data\Telegram Desktop\tdata";

    private static void RenderSampleWindow(MainWindow window, MainViewModel viewModel, string screenshot,
        string sourcePath = SampleSource, string activeSource = "Telegram Desktop")
    {
        if (ScreenshotDirectory is not { } output) { return; }
        var source = (ComboBox)window.FindName("SourcePathBox");
        var binding = source.GetBindingExpression(ComboBox.TextProperty)!.ParentBinding;
        // Replace only the name. Setting TextBlock.Text would discard both localized runs.
        var header = (TextBlock)window.FindName("ActiveSourceText");
        var name = (Run)header.Inlines.LastInline!;
        try
        {
            if (viewModel.HasSourceInput)
            {
                source.SetBinding(ComboBox.TextProperty, new Binding { Source = sourcePath, Mode = BindingMode.OneWay });
            }
            if (viewModel.HasCatalog) { name.SetCurrentValue(Run.TextProperty, activeSource); }
            RenderWindow(window, Path.Combine(output, screenshot));
        }
        finally
        {
            source.SetBinding(ComboBox.TextProperty, binding);
            name.GetBindingExpression(Run.TextProperty)!.UpdateTarget();
        }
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
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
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
}
