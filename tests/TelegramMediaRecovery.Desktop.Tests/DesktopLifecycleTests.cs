using System.Globalization;
using System.IO;
using System.Windows.Threading;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Tests;
using TelegramMediaRecovery.Desktop.ViewModels;

namespace TelegramMediaRecovery.Desktop.Tests;

public sealed class DesktopLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpeningTheSameRowRebuildsALostOrTruncatedPlayerFile(bool truncate) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var audio = RecoveryFixture.Wave(19);
        fixture.Add("cache", new CacheKey(0x104, 1), audio);
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var row = Assert.Single(vm.Items);
        vm.CurrentItem = row;
        await vm.CurrentPreview;
        var path = Assert.IsType<Uri>(vm.PreviewUri).LocalPath;
        if (truncate) { File.WriteAllBytes(path, audio[..16]); }
        else { File.Delete(path); }

        vm.RequestPreview(row);
        await vm.CurrentPreview.WaitAsync(TimeSpan.FromSeconds(5));

        var replacement = Assert.IsType<Uri>(vm.PreviewUri).LocalPath;
        Assert.NotEqual(path, replacement);
        Assert.Equal(audio, File.ReadAllBytes(replacement));
        Assert.Equal(CacheState.Verified, row.StateKind);
        Assert.Empty(vm.PreviewMessage);
    });

    [Fact]
    public Task APlayerFileLostBeforePublicationStopsUntilTheUserRetries() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var audio = RecoveryFixture.Wave(19);
        fixture.Add("cache", new CacheKey(0x104, 1), audio);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var row = new MediaItemViewModel(Assert.Single(session.Scan().Items));
        using var first = session.CreatePreview(row.Item);
        var directory = Path.GetDirectoryName(first.Path)!;
        using var previews = new PreviewController(Dispatcher.CurrentDispatcher);
        var dispatcher = SynchronizationContext.Current!;
        var held = new HoldFirstPost(dispatcher);
        Task loading;
        SynchronizationContext.SetSynchronizationContext(held);
        try { loading = previews.ShowAsync(session, row, default); }
        finally { SynchronizationContext.SetSynchronizationContext(dispatcher); }
        var publish = await held.Posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var pending = Assert.Single(Directory.GetFiles(directory, "*.wav"), path => path != first.Path);
            File.Delete(pending);
        }
        finally { publish(); }
        await loading.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(previews.Failed);
        Assert.Null(previews.Uri);
        Assert.Equal(UiText.English["PreviewFileUnavailable"], previews.Message.Render(UiText.English));

        await previews.ShowAsync(session, row, default);
        Assert.False(previews.Failed);
        Assert.Equal(audio, File.ReadAllBytes(Assert.IsType<Uri>(previews.Uri).LocalPath));
    });

    [Fact]
    public Task CancellingWhileChoosingTheFirstExportFolderPreventsTheExport() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x104, 1), RecoveryFixture.Bitmap(7));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        Assert.Single(vm.Items).IsChecked = true;
        Task? drain = null;
        vm.ChooseExportFolder = () =>
        {
            drain = vm.CancelAndWaitAsync();
            return fixture.Output;
        };

        await vm.ExportCommand.ExecuteAsync();
        Assert.NotNull(drain);
        await drain;
        Assert.Empty(vm.LastOutput);
        Assert.False(Directory.Exists(fixture.Output));
        Assert.Empty(vm.ExportFolder);
        Assert.Equal(vm.Text["ExportCancelled"], vm.Status);
        Assert.True(vm.ExportCommand.CanExecute(null));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DismissingTheFolderPickerRestoresTheCurrentOperationSummary(bool replacing) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x104, 1), RecoveryFixture.Bitmap(7));
        fixture.Commit();
        var preference = new ExportFolderPreference(Path.Combine(fixture.Root, "folder.txt"));
        if (replacing) { preference.Save(Path.Combine(fixture.Root, "missing")); }
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.InvariantCulture,
            exportFolderPreference: preference)
        { SourcePath = fixture.Source };
        await vm.ScanAsync();
        Assert.Single(vm.Items).IsChecked = true;
        var previous = (vm.Status, vm.FooterStatus, vm.Progress);
        vm.ChooseExportFolder = () =>
        {
            Assert.True(vm.IsBusy);
            Assert.False(vm.CanEditSource);
            return null;
        };

        await vm.ExportCommand.ExecuteAsync();
        Assert.Equal(previous, (vm.Status, vm.FooterStatus, vm.Progress));
        Assert.Equal(preference.Load(), vm.ExportFolder);
        Assert.Empty(vm.LastOutput);
    });

    [Fact]
    public Task ADrainedPreviewReopensOnlyOnRequestWhileTheWindowIsActive() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x104, 1), RecoveryFixture.Wave(7));
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        var row = Assert.Single(vm.Items);
        vm.CurrentItem = row;
        await vm.CurrentPreview;
        var original = Assert.IsType<Uri>(vm.PreviewUri);

        var rescan = vm.ScanAsync();
        var stopping = vm.CancelAndWaitAsync();
        vm.RequestPreview(row);
        await Task.WhenAll(rescan, stopping);
        await vm.CurrentPreview;
        Assert.Same(row, vm.CurrentItem);
        Assert.Null(vm.PreviewUri);
        Assert.False(File.Exists(original.LocalPath));

        vm.RequestPreview(row);
        await vm.CurrentPreview;
        var reopened = Assert.IsType<Uri>(vm.PreviewUri);
        Assert.True(File.Exists(reopened.LocalPath));

        await vm.PrepareToCloseAsync();
        vm.RequestPreview(row);
        await vm.CurrentPreview;
        Assert.Null(vm.PreviewUri);
        Assert.False(File.Exists(reopened.LocalPath));
    });

    [Fact]
    public Task CancellingDuringDiscoveryTakesPrecedenceOverALateReadError() => Wpf.Run(async () =>
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.InvariantCulture, token =>
        {
            started.SetResult();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            throw new IOException("Synthetic directory became unavailable.");
        });

        var search = viewModel.FindSourcesAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.CancelCommand.Execute(null);
        await search;

        Assert.Equal(viewModel.Text["SourceSearchCancelled"], viewModel.Status);
        Assert.True(viewModel.ShowSourceEditor);
        Assert.Empty(viewModel.Log);
    });

    [Fact]
    public Task CancellingWhileUnlockingKeepsTheCatalogAndDismissesALatePasscodeError() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        fixture.Commit();
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await viewModel.ScanAsync();
        var checkedItem = Assert.Single(viewModel.Items);
        checkedItem.IsChecked = true;
        viewModel.Passcode = "wrong-synthetic-passcode";

        // Hold the unlock result before the UI consumes it, while Cancel is still available.
        var dispatcher = SynchronizationContext.Current!;
        var held = new HoldFirstPost(dispatcher);
        Task scan;
        SynchronizationContext.SetSynchronizationContext(held);
        try { scan = viewModel.ScanAsync(); }
        finally { SynchronizationContext.SetSynchronizationContext(dispatcher); }
        var publishResult = await held.Posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.CancelCommand.Execute(null);
        publishResult();
        await scan;

        Assert.Equal(viewModel.Text["ScanCancelledKeep"], viewModel.Status);
        Assert.Empty(viewModel.SourceError);
        Assert.False(viewModel.ShowPasscode);
        Assert.Same(checkedItem, Assert.Single(viewModel.Items));
        Assert.Equal(1, viewModel.SelectedCount);
    });

    [Theory]
    [InlineData("missing", "SourceMissing")]
    [InlineData("file", "SourcePathInvalid")]
    [InlineData("empty-folder", "NoReadableKey")]
    public Task SourceErrorsDistinguishMissingFoldersFromFoldersWithoutKeys(string kind, string messageKey) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        fixture.Commit();
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await viewModel.ScanAsync();
        var catalog = viewModel.Items;
        var input = Path.Combine(fixture.Root, kind);
        if (kind == "file") { File.WriteAllText(input, "synthetic"); }
        if (kind == "empty-folder") { Directory.CreateDirectory(input); }
        viewModel.SourcePath = input;
        await viewModel.ScanAsync();

        Assert.Same(catalog, viewModel.Items);
        Assert.Equal(viewModel.Text[messageKey], viewModel.SourceError);
        viewModel.Language = UiLanguage.SimplifiedChinese;
        Assert.Equal(viewModel.Text[messageKey], viewModel.SourceError);
    });

    [Fact]
    public Task AProfileUnlockPromptsWhenTheDefaultIndexIsUnreadableAndReportsMissingKeysInTheWindowLanguage() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        const string passcode = "locked-test-profile";
        using var named = new RecoveryFixture(passcode, new LocalKey(Enumerable.Repeat((byte)49, 256).ToArray()));
        named.Add("cache", new CacheKey(0x101, 7), RecoveryFixture.Bitmap(31));
        named.Commit();
        var keyPath = Path.Combine(fixture.Source, "key_customs");
        File.Copy(Path.Combine(named.Source, "key_datas"), keyPath);
        var namedAccount = Path.Combine(named.Source, "user_data");
        foreach (var path in Directory.GetFiles(namedAccount, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(fixture.Source, "user_custom", Path.GetRelativePath(namedAccount, path));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(path, destination);
        }
        Directory.CreateDirectory(Path.Combine(fixture.Source, "user_data", "cache"));

        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher, UiLanguage.SimplifiedChinese) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        Assert.True(vm.ShowPasscode);
        Assert.Equal(vm.Text["WrongPasscode"], vm.SourceError);

        vm.Passcode = passcode;
        await vm.ScanAsync();
        Assert.Equal("user_custom", Assert.Single(vm.Items).Item.Account);

        fixture.Add("cache", new CacheKey(0x101, 8), RecoveryFixture.Bitmap(47));
        fixture.Commit();
        File.Delete(keyPath);
        vm.Passcode = "";
        await vm.ScanAsync();
        Assert.Equal("user_data", Assert.Single(vm.Items).Item.Account);
        var warning = vm.Text.Format("CacheProfileKeyUnavailable", "custom");
        Assert.Contains(vm.Log, entry => entry.Contains(warning, StringComparison.Ordinal));
    });

    [Theory]
    [InlineData(false, "CacheEntryUnavailable")]
    [InlineData(true, "CachedFragmentsUnavailable")]
    public Task PreviewRetryAdviceFollowsTheOpenWindowLanguage(bool stream, string messageKey) => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x780804, 0x200);
        fixture.Add(stream ? "media_cache" : "cache", key, stream ? RecoveryFixture.Wave(7) : RecoveryFixture.Bitmap(7));
        fixture.Commit();
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await viewModel.ScanAsync();
        File.Delete(fixture.Place(key));
        viewModel.CurrentItem = Assert.Single(viewModel.Items);
        await viewModel.CurrentPreview;

        Assert.Equal(viewModel.Text.Format("PreviewUnavailable", viewModel.Text[messageKey]), viewModel.PreviewMessage);
        viewModel.Language = UiLanguage.SimplifiedChinese;
        Assert.Equal(viewModel.Text.Format("PreviewUnavailable", viewModel.Text[messageKey]), viewModel.PreviewMessage);
    });

    [Fact]
    public Task ADecoderErrorRetranslatesWhileTheSameImageStaysSelected() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x104, 5), [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52]);
        fixture.Commit();
        using var vm = new MainViewModel(Dispatcher.CurrentDispatcher) { SourcePath = fixture.Source };
        await vm.ScanAsync();
        vm.CurrentItem = Assert.Single(vm.Items);
        await vm.CurrentPreview;
        Assert.Equal("Preview unavailable: This image could not be decoded.", vm.PreviewMessage);
        vm.Language = UiLanguage.SimplifiedChinese;
        Assert.Equal(vm.Text.Format("PreviewUnavailable", vm.Text["PreviewImageDecodeFailed"]), vm.PreviewMessage);
        Assert.DoesNotContain("decoded", vm.PreviewMessage);
    });

    [Fact]
    public Task RejectingAnotherExportFolderPreservesAnUnsavedPreferenceWarning() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        fixture.Commit();
        Directory.CreateDirectory(fixture.Output);
        var settingsDirectory = Path.Combine(fixture.Root, "settings");
        File.WriteAllText(settingsDirectory, "synthetic file blocking the settings directory");
        var preference = new ExportFolderPreference(Path.Combine(settingsDirectory, "folder.txt"));
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.InvariantCulture,
            exportFolderPreference: preference)
        { SourcePath = fixture.Source };
        await viewModel.ScanAsync();
        Assert.Single(viewModel.Items).IsChecked = true;

        viewModel.ChooseExportFolder = () => fixture.Output;
        await viewModel.ChoosePreferredExportFolderAsync();
        Assert.Equal(viewModel.Text["ExportFolderSaveFailed"], viewModel.ExportFolderWarning);
        viewModel.ChooseExportFolder = () => fixture.Source;
        await viewModel.ChoosePreferredExportFolderAsync();
        Assert.Equal(fixture.Output, viewModel.ExportFolder);
        Assert.Contains(viewModel.Text["OutputOverlapsSource"], viewModel.ExportFolderWarning);
        Assert.Contains(viewModel.Text["ExportFolderSaveFailed"], viewModel.ExportFolderWarning);

        await viewModel.ExportCommand.ExecuteAsync();
        Assert.Equal(fixture.Output, Path.GetDirectoryName(viewModel.LastOutput));
        Assert.Empty(preference.Load());
        Assert.Equal(viewModel.Text["ExportFolderSaveFailed"], viewModel.ExportFolderWarning);
        Assert.Contains(viewModel.ExportFolderWarning, viewModel.FooterStatus);
        Assert.DoesNotContain(viewModel.Text["OutputOverlapsSource"], viewModel.FooterStatus);

        File.Delete(settingsDirectory);
        viewModel.ChooseExportFolder = () => fixture.Output;
        await viewModel.ChoosePreferredExportFolderAsync();
        Assert.Equal(fixture.Output, preference.Load());
        Assert.Empty(viewModel.ExportFolderWarning);
    });

    [Fact]
    public Task ClosingCancelsAnExportFolderChangeBeforeSavingThePreference() => Wpf.Run(async () =>
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        fixture.Commit();
        var preference = new ExportFolderPreference(Path.Combine(fixture.Root, "folder.txt"));
        preference.Save(fixture.Output);
        using var viewModel = new MainViewModel(Dispatcher.CurrentDispatcher, LanguageSelection.English, CultureInfo.InvariantCulture,
            exportFolderPreference: preference)
        { SourcePath = fixture.Source };
        await viewModel.ScanAsync();
        var status = viewModel.Status;
        var progress = viewModel.Progress;
        viewModel.ChooseExportFolder = () => Path.Combine(fixture.Root, "replacement");
        Task? closing = null;
        viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(viewModel.IsBusy) && viewModel.IsBusy)
            {
                closing = viewModel.PrepareToCloseAsync();
            }
        };

        await viewModel.ChoosePreferredExportFolderAsync();
        Assert.NotNull(closing);
        await closing;

        Assert.False(viewModel.IsBusy);
        Assert.Equal(fixture.Output, viewModel.ExportFolder);
        Assert.Equal(fixture.Output, preference.Load());
        Assert.Equal(status, viewModel.Status);
        Assert.Equal(progress, viewModel.Progress);
    });

    private sealed class HoldFirstPost(SynchronizationContext dispatcher) : SynchronizationContext
    {
        public TaskCompletionSource<Action> Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (!Posted.TrySetResult(() => dispatcher.Post(callback, state))) { dispatcher.Post(callback, state); }
        }
    }
}
