using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;
using TelegramMediaRecovery.Desktop.ViewModels;

namespace TelegramMediaRecovery.Desktop.Views;

public partial class MainWindow : Window
{
    private enum WorkspacePage { Files, Preview }
    private const double CompactWindowHeight = 610;

    private readonly MainViewModel _viewModel;
    private readonly LanguagePreference? _languagePreference;
    private readonly DispatcherTimer _positionTimer;
    private bool _updatingPosition;
    private bool _videoPosterActive;
    private int _playerRevision;
    private bool _allowClose;
    private bool _closingInProgress;
    private bool _closed;
    private bool _narrowWorkspace;
    private WorkspacePage _workspacePage;
    private WorkspaceLayout _layout;
    private bool IsPreviewExpanded => ExpandPreviewButton.IsChecked == true;

    public MainWindow()
        : this(new MainViewModel(Dispatcher.CurrentDispatcher, LanguagePreference.Default.Load(), CultureInfo.CurrentUICulture,
            exportFolderPreference: ExportFolderPreference.Default),
            LanguagePreference.Default, WorkspaceLayout.DefaultPath)
    {
    }

    public MainWindow(MainViewModel viewModel) : this(viewModel, null) { }

    internal MainWindow(MainViewModel viewModel, LanguagePreference? languagePreference, string? layoutPath = null)
    {
        InitializeComponent();
        if (Icon is BitmapFrame { Decoder: { } decoder })
        {
            WelcomeIcon.Source = decoder.Frames.MaxBy(frame => frame.PixelWidth);
        }
        _viewModel = viewModel;
        _languagePreference = languagePreference;
        var initialLayout = layoutPath is null ? new WorkspaceLayout() : WorkspaceLayout.Load(layoutPath);
        _layout = initialLayout;
        CompactRowsCheck.IsChecked = _layout.CompactRows;
        CompactRowsCheck.Checked += OnDensityChanged;
        CompactRowsCheck.Unchecked += OnDensityChanged;
        MediaGrid.SizeChanged += (_, e) =>
        {
            CacheDateColumn.Visibility = e.NewSize.Width >= 560 ? Visibility.Visible : Visibility.Collapsed;
        };
        DataContext = viewModel;
        SourceInitialized += (_, _) => FitToWorkArea();
        SizeChanged += (_, e) => UpdateWorkspaceLayout(e.NewSize);
        StateChanged += (_, _) =>
        {
            viewModel.SetPreviewSuspended(WindowState == WindowState.Minimized);
            if (WindowState == WindowState.Minimized)
            {
                OptionsPopup.IsOpen = false;
                DiagnosticsPopup.IsOpen = false;
            }
        };
        RememberPaneWidth(FiltersSplitter, FiltersColumn, width => _layout = _layout with { FilterWidth = width });
        RememberPaneWidth(PreviewSplitter, PreviewColumn, width => _layout = _layout with { PreviewWidth = width });
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && viewModel.HasCatalog)
            {
                if (viewModel.IsReviewingChecked && viewModel.ReviewCheckedCommand.CanExecute(null)) { viewModel.ReviewCheckedCommand.Execute(null); }
                SelectWorkspacePage(WorkspacePage.Files);
                FocusSearch();
                SearchBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && DiagnosticsPopup.IsOpen)
            {
                CloseDiagnostics();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && IsPreviewExpanded && !OptionsPopup.IsOpen)
            {
                ExpandPreviewButton.IsChecked = false;
                ExpandPreviewButton.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && viewModel.CancelCommand.CanExecute(null))
            {
                viewModel.CancelCommand.Execute(null); e.Handled = true;
            }
        };
        viewModel.ChooseExportFolderWithInitialDirectory = directory => PickFolder(viewModel.Text["ChooseExportFolder"], directory);
        viewModel.OpenRequested += OpenPath;
        viewModel.PreviewChanging += ClosePlayer;
        viewModel.ThumbnailInvalidated += ReloadThumbnail;
        viewModel.PropertyChanged += ViewModelChanged;
        _positionTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => UpdatePosition(), Dispatcher);
        Loaded += OnLoaded;
        Closing += async (_, e) =>
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                if (_closingInProgress) { return; }
                _closingInProgress = true;
                OptionsPopup.IsOpen = false;
                DiagnosticsPopup.IsOpen = false;
                IsEnabled = false;
                await viewModel.PrepareToCloseAsync();
                if (_closed || Dispatcher.HasShutdownStarted) { return; }
                // Cleanup can complete synchronously. Always leave the current Closing event before closing again.
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    if (_closed) { return; }
                    _allowClose = true;
                    Close();
                }));
            }
        };
        Closed += (_, _) =>
        {
            _closed = true;
            if (layoutPath is not null && _layout != initialLayout) { _layout.Save(layoutPath); }
            _positionTimer.Stop();
            ClosePlayer();
            viewModel.Dispose();
            viewModel.PropertyChanged -= ViewModelChanged;
            viewModel.OpenRequested -= OpenPath;
            viewModel.PreviewChanging -= ClosePlayer;
            viewModel.ThumbnailInvalidated -= ReloadThumbnail;
        };
    }

    private void OnBrowseSource(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(_viewModel.Text["ChooseSourceFolder"]);
        if (folder is null) { return; }
        _viewModel.SourcePath = folder;
        StartScanButton.Focus();
    }
    private static void RememberPaneWidth(GridSplitter splitter, ColumnDefinition column, Action<double> remember)
    {
        splitter.DragCompleted += (_, e) =>
        {
            if (!e.Canceled) { remember(column.Width.Value); }
        };
        // GridSplitter handles an arrow key after updating the columns.
        splitter.AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Handled && e.Key is Key.Left or Key.Right) { remember(column.Width.Value); }
        }), handledEventsToo: true);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        UpdateWorkspaceLayout(new Size(ActualWidth, ActualHeight));
        _positionTimer.Start();
        if (!_viewModel.HasCatalog && !_viewModel.HasSourceInput && !_viewModel.ShowSourceEditor)
        {
            await FindSourcesAndFocusAsync();
        }
    }

    private async void OnFindSources(object sender, RoutedEventArgs e) => await FindSourcesAndFocusAsync();

    private async Task FindSourcesAndFocusAsync()
    {
        await _viewModel.FindSourcesAsync();
        if (!IsActive || OptionsPopup.IsOpen || DiagnosticsPopup.IsOpen || !SourcePathBox.IsVisible || !_viewModel.CanEditSource) { return; }
        if (_viewModel.HasSourceInput) { StartScanButton.Focus(); }
        else
        {
            SourcePathBox.Focus();
            SourcePathBox.IsDropDownOpen = _viewModel.DetectedSources.Count > 1;
        }
    }
    private void OnChangeSource(object sender, RoutedEventArgs e)
    {
        OptionsPopup.IsOpen = false;
        _viewModel.SetSourceEditorVisible(true);
        SourcePathBox.Focus();
    }
    private void OnHideSourceEditor(object sender, RoutedEventArgs e)
    {
        _viewModel.SetSourceEditorVisible(false);
        ChangeSourceButton.Focus();
    }
    private void OnShowPasscode(object sender, RoutedEventArgs e) => _viewModel.RevealPasscode();
    private void FitToWorkArea()
    {
        var available = SystemParameters.WorkArea;
        var width = Math.Max(320, available.Width - 24);
        var height = Math.Max(320, available.Height - 24);
        MinWidth = Math.Min(MinWidth, width);
        MinHeight = Math.Min(MinHeight, height);
        Width = Math.Min(Width, width);
        Height = Math.Min(Height, height);
    }

    private void OnDensityChanged(object sender, RoutedEventArgs e)
    {
        _layout = _layout with { CompactRows = CompactRowsCheck.IsChecked == true };
        UpdateRowSize(ActualHeight);
    }

    private void UpdateRowSize(double windowHeight)
    {
        var height = _layout.CompactRows ? 46 : windowHeight < CompactWindowHeight ? 58 : windowHeight < 800 || _narrowWorkspace ? 64 : 72;
        if (MediaGrid.RowHeight == height) { return; }
        MediaGrid.Resources["ThumbnailEdge"] = _layout.CompactRows ? 36d : 50d;
        MediaGrid.RowHeight = height;
    }

    private void UpdateWorkspaceLayout(Size size)
    {
        var wasNarrow = _narrowWorkspace;
        _narrowWorkspace = size.Width < 1110;
        var compact = size.Height < CompactWindowHeight;
        UpdateRowSize(size.Height);
        WindowBody.Margin = compact ? new Thickness(10, 7, 10, 7) : new Thickness(16, 12, 16, 8);
        SourcePanel.Padding = compact ? new Thickness(8, 5, 8, 5) : new Thickness(12, 10, 12, 10);
        SourcePanel.Margin = new Thickness(0, 0, 0, compact ? 5 : 10);
        SourceEditor.Margin = new Thickness(0, !_viewModel.HasCatalog ? 0 : compact ? 4 : 8, 0, 0);
        SourceNotices.Visibility = compact && _viewModel.HasCatalog ? Visibility.Collapsed : Visibility.Visible;
        FilesHeader.Margin = compact ? new Thickness(10, 4, 10, 2) : new Thickness(14, 9, 14, 6);
        ExportPanel.Margin = new Thickness(0, compact ? 5 : 10, 0, 0);
        ExportPanel.Padding = compact ? new Thickness(8, 4, 8, 4) : new Thickness(12, 8, 12, 8);
        DockPanel.SetDock(ExportDestinationButton, size.Width < 900 ? Dock.Top : Dock.Left);
        ExportDestinationButton.Margin = size.Width < 900 ? new Thickness(0) : new Thickness(0, 0, 10, 0);

        var stackScanControls = size.Width < 770;
        Grid.SetRow(ScanControls, stackScanControls ? 1 : 0);
        Grid.SetColumn(ScanControls, stackScanControls ? 0 : 4);
        Grid.SetColumnSpan(ScanControls, stackScanControls ? 5 : 1);
        ScanControls.Margin = stackScanControls ? new Thickness(0, compact ? 4 : 8, 0, 0) : new Thickness(12, 0, 0, 0);

        var page = _workspacePage;
        if (_narrowWorkspace && !wasNarrow)
        {
            if (FilesPane.IsKeyboardFocusWithin) { page = WorkspacePage.Files; }
            else if (PreviewPane.IsKeyboardFocusWithin) { page = WorkspacePage.Preview; }
        }
        SelectWorkspacePage(page);
    }

    private void UpdateDockedPaneWidths(double windowWidth)
    {
        var showFilters = _viewModel.HasCatalog && !IsPreviewExpanded;
        var showPreview = showFilters && !_narrowWorkspace;
        FiltersPane.Visibility = showFilters ? Visibility.Visible : Visibility.Collapsed;
        // Leave space for the window and gutters before reserving width for the list.
        var columnBudget = Math.Max(0, windowWidth - (showPreview ? 72 : 58));
        FilesColumn.MinWidth = showPreview ? 450 : showFilters ? Math.Min(350, columnBudget * 0.65) : 0;
        var sideBudget = Math.Max(0, columnBudget - FilesColumn.MinWidth);
        FiltersColumn.MinWidth = showFilters ? Math.Min(190, sideBudget) : 0;
        PreviewColumn.MinWidth = showPreview ? 285 : 0;
        FiltersGutter.Width = new GridLength(showFilters ? 10 : 0);
        PreviewGutter.Width = new GridLength(showPreview ? 10 : 0);
        FiltersSplitter.Visibility = showFilters ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitter.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;

        sideBudget = Math.Max(FiltersColumn.MinWidth + PreviewColumn.MinWidth, sideBudget);
        var filters = showFilters ? Math.Clamp(_layout.FilterWidth, FiltersColumn.MinWidth, sideBudget - PreviewColumn.MinWidth) : 0;
        var preview = showPreview ? Math.Clamp(_layout.PreferredPreviewWidth(windowWidth), PreviewColumn.MinWidth, sideBudget - filters) : 0;
        FiltersColumn.Width = new GridLength(filters);
        PreviewColumn.Width = new GridLength(preview);
    }

    private void SelectWorkspacePage(WorkspacePage page)
    {
        if (!_viewModel.HasCatalog) { page = WorkspacePage.Files; }
        _workspacePage = page;
        var tab = page == WorkspacePage.Preview ? PreviewTab : FilesTab;
        if (tab.IsChecked != true) { tab.IsChecked = true; }
        if (page == WorkspacePage.Files && IsPreviewExpanded)
        {
            ExpandPreviewButton.IsChecked = false;
            return;
        }
        Grid.SetColumn(PreviewPane, _narrowWorkspace || IsPreviewExpanded ? 2 : 4);
        WorkspaceNavigation.Visibility = _viewModel.HasCatalog && _narrowWorkspace && !IsPreviewExpanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateDockedPaneWidths(ActualWidth);
        var showFiles = !IsPreviewExpanded && (!_narrowWorkspace || page == WorkspacePage.Files);
        var showPreview = _viewModel.HasCatalog && (!_narrowWorkspace || page == WorkspacePage.Preview);
        _viewModel.SetFilesVisible(showFiles);
        FilesPane.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
        PreviewPane.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;
        _viewModel.SetPreviewVisible(showPreview);
    }

    private void OnPreviewExpansionChanged(object sender, RoutedEventArgs e) =>
        SelectWorkspacePage(IsPreviewExpanded ? WorkspacePage.Preview : _workspacePage);

    private void OnWorkspaceTabChecked(object sender, RoutedEventArgs e)
    {
        var page = ReferenceEquals(sender, PreviewTab) ? WorkspacePage.Preview : WorkspacePage.Files;
        if (page != _workspacePage) { SelectWorkspacePage(page); }
    }

    private void OnClearCacheFilter(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsReviewingChecked) { ReviewCheckedButton.Focus(); }
        else { FocusSearch(); }
    }

    private void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.BringIntoView();
    }

    private void OnReviewChecked(object sender, RoutedEventArgs e) => SelectWorkspacePage(WorkspacePage.Files);

    private void OnSelectVisible(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsReviewingChecked && _viewModel.VisibleCount == 0) { ReviewCheckedButton.Focus(); }
    }

    private void OnMediaGridKeyDown(object sender, KeyEventArgs e)
    {
        // Keyboard focus can move to another cell while the previous row stays selected.
        if (e.Key is not (Key.Space or Key.Enter) || Keyboard.Modifiers != ModifierKeys.None
            || e.OriginalSource is ButtonBase || e.OriginalSource is not DependencyObject origin
            || MediaGrid.ContainerFromElement(origin) is not DataGridRow { Item: MediaItemViewModel item }) { return; }
        if (e.Key == Key.Space && _viewModel.CanEditSource)
        {
            if (!e.IsRepeat) { item.IsChecked = !item.IsChecked; }
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _narrowWorkspace)
        {
            OpenPreviewFor(item);
            e.Handled = true;
        }
    }

    private void OnPreviewRow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MediaItemViewModel item })
        {
            OpenPreviewFor(item);
        }
    }

    private void OpenPreviewFor(MediaItemViewModel item)
    {
        _viewModel.RequestPreview(item);
        if (_narrowWorkspace)
        {
            SelectWorkspacePage(WorkspacePage.Preview);
            PreviewTab.Focus();
        }
    }

    private void OnOpenOptions(object sender, RoutedEventArgs e) => OptionsPopup.IsOpen = true;
    private void OnOptionsOpened(object? sender, EventArgs e) => LanguageSelector.Focus();

    private async void OnChangeExportFolder(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanEditSource) { return; }
        var fromOptions = sender == ChangeExportFolderButton;
        OptionsPopup.IsOpen = false;
        await _viewModel.ChoosePreferredExportFolderAsync();
        if (_closingInProgress) { return; }
        if (fromOptions || _viewModel.ExportFolderWarning.Length > 0)
        {
            OptionsPopup.IsOpen = true;
            ChangeExportFolderButton.Focus();
        }
        else { ExportDestinationButton.Focus(); }
    }

    private async void OnClearExportFolder(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanEditSource) { return; }
        await _viewModel.ClearPreferredExportFolderAsync();
        if (_closingInProgress) { return; }
        ChangeExportFolderButton.Focus();
    }

    private void OnOptionsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || LanguageSelector.IsDropDownOpen) { return; }
        OptionsPopup.IsOpen = false;
        OptionsButton.Focus();
        e.Handled = true;
    }

    private void OnOpenDiagnostics(object sender, RoutedEventArgs e)
    {
        OptionsPopup.IsOpen = false;
        DiagnosticsPopup.PlacementTarget = ReferenceEquals(sender, DiagnosticsButton) ? OptionsButton : (UIElement)sender;
        DiagnosticsPopup.IsOpen = true;
    }
    private void OnDiagnosticsOpened(object? sender, EventArgs e) => CloseDiagnosticsButton.Focus();
    private void OnCloseDiagnostics(object sender, RoutedEventArgs e) => CloseDiagnostics();

    private void OnDiagnosticsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) { return; }
        CloseDiagnostics();
        e.Handled = true;
    }

    private void CloseDiagnostics()
    {
        DiagnosticsPopup.IsOpen = false;
        DiagnosticsPopup.PlacementTarget?.Focus();
    }

    private string? PickFolder(string title, string? initialDirectory = null)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (initialDirectory is not null) { dialog.InitialDirectory = initialDirectory; }
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private void OnPasscodeChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel) { viewModel.Passcode = PasscodeBox.Password; }
    }
    private async void OnMediaRowLoaded(object sender, RoutedEventArgs e) => await RequestVisibleThumbnailAsync(sender);

    private async void OnMediaRowContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MediaItemViewModel previous && !ReferenceEquals(e.OldValue, e.NewValue)) { _viewModel.ReleaseThumbnail(previous); }
        await RequestVisibleThumbnailAsync(sender);
    }

    private async void OnMediaRowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) { await RequestVisibleThumbnailAsync(sender); }
        else if (sender is FrameworkElement { DataContext: MediaItemViewModel item }) { _viewModel.ReleaseThumbnail(item); }
    }

    private Task RequestVisibleThumbnailAsync(object sender) =>
        sender is FrameworkElement { IsLoaded: true, IsVisible: true, DataContext: MediaItemViewModel item }
            ? _viewModel.EnsureThumbnailAsync(item) : Task.CompletedTask;

    private async void ReloadThumbnail(MediaItemViewModel item)
    {
        if (MediaGrid.ItemContainerGenerator.ContainerFromItem(item) is DataGridRow row) { await RequestVisibleThumbnailAsync(row); }
    }

    private void OnPreviewLayoutChanged(object sender, SizeChangedEventArgs e) => ArrangePreview();

    private void ArrangePreview()
    {
        var kind = _viewModel.CurrentItem?.Format.Kind;
        var sideBySide = (_narrowWorkspace || IsPreviewExpanded) && PreviewContent.ActualWidth >= 700 && _viewModel.CanExpandPreview;
        PreviewFactsColumn.Width = new GridLength(sideBySide ? 292 : 0);
        Grid.SetColumn(PreviewFacts, sideBySide ? 1 : 0);
        Grid.SetRow(PreviewFacts, sideBySide ? 0 : 1);
        PreviewFacts.Margin = sideBySide ? new Thickness(12, 6, 0, 0) : new Thickness(0);

        PreviewSurface.Visibility = kind == MediaKind.Document ? Visibility.Collapsed : Visibility.Visible;
        PreviewSurface.Margin = kind == MediaKind.Audio ? new Thickness(0) : new Thickness(0, 9, 0, 6);
        var available = PreviewContent.ActualHeight - PreviewSurface.Margin.Top - PreviewSurface.Margin.Bottom;
        var desired = IsPreviewExpanded ? available : sideBySide ? Math.Min(420, available) : Math.Min(PreviewPane.ActualHeight * 0.5, available);
        PreviewSurface.Height = kind == MediaKind.Audio ? 0 : Math.Max(0, desired);
    }
    private void OnMediaRowUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MediaItemViewModel item }) { _viewModel.ReleaseThumbnail(item); }
    }
    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.HasCatalog))
        {
            if (!_viewModel.HasCurrentItem) { _workspacePage = WorkspacePage.Files; }
            UpdateWorkspaceLayout(new Size(ActualWidth, ActualHeight));
        }
        if (e.PropertyName == nameof(MainViewModel.ShowPasscode) && _viewModel.ShowPasscode)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (PasscodeBox.IsVisible && PasscodeBox.IsEnabled) { PasscodeBox.Focus(); }
            }));
        }
        if (e.PropertyName == nameof(MainViewModel.PreferredLanguage))
        {
            _languagePreference?.Save(_viewModel.PreferredLanguage);
        }
        if (e.PropertyName == nameof(MainViewModel.CurrentItem))
        {
            if ((_narrowWorkspace || IsPreviewExpanded) && _workspacePage == WorkspacePage.Preview && !_viewModel.HasCurrentItem)
            {
                SelectWorkspacePage(WorkspacePage.Files);
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.CanExpandPreview))
        {
            if (!_viewModel.CanExpandPreview) { ExpandPreviewButton.IsChecked = false; }
            ArrangePreview();
        }
        if (e.PropertyName == nameof(MainViewModel.HasMediaPreview) && _viewModel.HasMediaPreview && _viewModel.PreviewUri is null)
        {
            PlayButton.IsEnabled = true;
        }
        if (e.PropertyName == nameof(MainViewModel.PreviewUri) && _viewModel.PreviewUri is { } uri && !_viewModel.IsPreviewDeferred)
        {
            OpenPlayer(uri);
        }
    }
    private void OpenPlayer(Uri uri)
    {
        var isVideo = _viewModel.IsVideoPreview;
        var hasThumbnail = _viewModel.HasCachedVideoThumbnail;
        _videoPosterActive = isVideo && !hasThumbnail;
        Player.ScrubbingEnabled = isVideo;
        if (isVideo)
        {
            _viewModel.ReportPreviewMessage(new(hasThumbnail ? "OpeningVideoPlayback" : "OpeningVideoFrame"));
        }
        else { SetPlayerControlsEnabled(true); }
        Player.Source = uri;
        if (isVideo) { Player.Pause(); }
        else if (PlayButton.IsChecked == true) { PlayMedia(); }
    }
    private void ClosePlayer()
    {
        _playerRevision++;
        _viewModel.EmbeddedPlayerOpened = false;
        _videoPosterActive = false;
        OpenExternallyButton.IsEnabled = true;
        SetPlayerControlsEnabled(false);
        Player.Close();
        Player.Source = null;
        Player.ScrubbingEnabled = false;
        PreviewArtwork.Visibility = Visibility.Visible;
        _updatingPosition = true;
        Seek.Value = 0;
        Seek.Maximum = 1;
        _updatingPosition = false;
    }
    private void SetPlayerControlsEnabled(bool enabled)
    {
        PlayButton.IsEnabled = Seek.IsEnabled = enabled;
        if (!enabled) { PlayButton.IsChecked = false; }
    }

    private async void OnPlaybackToggled(object sender, RoutedEventArgs e)
    {
        if (!PlayButton.IsEnabled) { return; }
        var item = _viewModel.CurrentItem;
        if (PlayButton.IsChecked == true && _viewModel.RefreshPreparedMedia())
        {
            // Closing the stale player unchecks Play. Carry this click to the new file if its row stayed visible.
            if (ReferenceEquals(item, _viewModel.CurrentItem) && _viewModel.HasMediaPreview && PlayButton.IsEnabled)
            {
                PlayButton.IsChecked = true;
            }
            return;
        }
        if (!HasCurrentPlayerSource())
        {
            if (PlayButton.IsChecked == true)
            {
                var revision = _playerRevision;
                var uri = await _viewModel.PrepareMediaAsync();
                if (revision != _playerRevision || PlayButton.IsChecked != true) { return; }
                if (uri is null) { PlayButton.IsChecked = false; }
                else if (!HasCurrentPlayerSource()) { OpenPlayer(uri); }
            }
            return;
        }
        if (_viewModel.IsVideoPreview && !_viewModel.EmbeddedPlayerOpened) { return; }
        if (PlayButton.IsChecked != true)
        {
            Player.Pause();
            return;
        }
        PlayMedia();
    }
    private void PlayMedia()
    {
        if (_videoPosterActive)
        {
            _videoPosterActive = false;
            Player.Position = TimeSpan.Zero;
        }
        if (Player.HasVideo) { PreviewArtwork.Visibility = Visibility.Collapsed; }
        Player.Play();
    }
    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (!HasCurrentPlayerSource()) { return; }
        _viewModel.EmbeddedPlayerOpened = true;
        SetPlayerControlsEnabled(true);
        if (Player.NaturalDuration.HasTimeSpan) { Seek.Maximum = Player.NaturalDuration.TimeSpan.TotalSeconds; }
        if (!_viewModel.IsVideoPreview) { return; }
        if (!Player.HasVideo)
        {
            _videoPosterActive = false;
            if (PlayButton.IsChecked == true) { PlayMedia(); }
            _viewModel.ReportPreviewMessage(new("VideoFrameUnavailable"));
            return;
        }
        if (PlayButton.IsChecked == true) { PlayMedia(); }
        else if (_videoPosterActive)
        {
            // A short seek makes WPF render a frame while the player remains paused.
            const double firstFrameOffsetMs = 100;
            var offset = Player.NaturalDuration.HasTimeSpan
                ? Math.Min(firstFrameOffsetMs, Player.NaturalDuration.TimeSpan.TotalMilliseconds / 2)
                : firstFrameOffsetMs;
            Player.Position = TimeSpan.FromMilliseconds(offset);
        }
        _viewModel.ReportPreviewMessage(default);
    }
    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        if (!HasCurrentPlayerSource()) { return; }
        PlayButton.IsChecked = false;
        Player.Stop();
        PreviewArtwork.Visibility = Visibility.Visible;
    }
    private void OnMediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (!HasCurrentPlayerSource()) { return; }
        _viewModel.EmbeddedPlayerOpened = false;
        _videoPosterActive = false;
        SetPlayerControlsEnabled(false);
        PreviewArtwork.Visibility = Visibility.Visible;
        _viewModel.ReportPreviewFailure(new("WindowsPreviewUnavailable"));
    }
    private void OnSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingPosition || !HasCurrentPlayerSource() || !Player.NaturalDuration.HasTimeSpan) { return; }
        _videoPosterActive = false;
        if (Player.HasVideo) { PreviewArtwork.Visibility = Visibility.Collapsed; }
        Player.Position = TimeSpan.FromSeconds(e.NewValue);
    }
    private void UpdatePosition()
    {
        if (!HasCurrentPlayerSource() || !Player.NaturalDuration.HasTimeSpan) { return; }
        _updatingPosition = true;
        Seek.Value = Player.Position.TotalSeconds;
        _updatingPosition = false;
    }
    private bool HasCurrentPlayerSource() => !_closingInProgress && _viewModel.PreviewUri is { } uri && Player.Source == uri;
    private async void OnOpenPreview(object sender, RoutedEventArgs e)
    {
        if (!OpenExternallyButton.IsEnabled) { return; }
        var revision = _playerRevision;
        OpenExternallyButton.IsEnabled = false;
        try { await _viewModel.OpenPreviewExternallyAsync(); }
        finally
        {
            if (revision == _playerRevision) { OpenExternallyButton.IsEnabled = true; }
        }
    }
    private void OpenPath(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path)) { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            _viewModel.ReportPreviewMessage(new("OpenFailed", ex.Message));
        }
    }
}
