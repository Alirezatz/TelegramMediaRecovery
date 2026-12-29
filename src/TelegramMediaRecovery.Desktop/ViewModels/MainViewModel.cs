using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TelegramMediaRecovery.Core;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Crypto;
using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Desktop.ViewModels;

/// <summary>Scan-first media browsing. Cache reading and export decisions live in RecoverySession.</summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly UiLanguage _systemUiLanguage;
    private readonly Func<CancellationToken, IReadOnlyList<string>> _discoverSources;
    private readonly ExportFolderWorkflow _exportFolders;
    private readonly ThumbnailLoader _thumbnails = new();
    private readonly MediaList _mediaList = new();
    private readonly PreviewController _previews;
    private readonly DesktopOperationRunner _operations;

    private ActiveCatalog? _catalog;

    private LanguageSelection _preferredLanguage;
    private string _sourcePath = string.Empty;
    private string _passcode = string.Empty;
    private bool _passcodeChanged;
    private bool _showSourceEditor;
    private bool _showPasscode;
    private string _query = string.Empty;
    private int _filterCount;
    private MediaCategory _categoryFilter;
    private string _formatFilter = string.Empty;
    private MediaMessageType _messageTypeFilter;
    private UsageChoice _usageFilter;
    private CacheState _stateFilter;
    private MediaSort _sort;
    private string _minimumSize = string.Empty;
    private string _maximumSize = string.Empty;
    private DateTime? _dateFrom;
    private DateTime? _dateTo;

    private Exception? _sourceError;
    private bool _previewVisible = true;
    private bool _embeddedPlayerOpened;
    private bool _filesVisible = true;
    private double _progress;
    private UiMessage _status;
    private StatusMode _statusMode;
    private UiMessage _scanDetails;
    private string _lastOutput = string.Empty;
    private ExportSummary? _lastExport;
    private MediaItemViewModel? _current;
    private bool _updatingResults;
    private bool _selectionBindingNeedsRefresh;

    private sealed record ExportSummary(int Saved, int Total, int Skipped, bool Cancelled, bool HasSkippedReport,
        bool MediaWritesIncomplete, bool ReportsIncomplete);
    private enum StatusMode { Message, Progress, ExportSummary }
    private readonly record struct OperationStatus(UiMessage Status, StatusMode Mode, double Progress);

    public MainViewModel(Dispatcher dispatcher, UiLanguage language = UiLanguage.English)
        : this(dispatcher, ExplicitLanguage(language), CultureInfo.CurrentUICulture)
    {
    }

    internal MainViewModel(Dispatcher dispatcher, LanguageSelection language, CultureInfo systemUiCulture,
        Func<CancellationToken, IReadOnlyList<string>>? discoverSources = null, ExportFolderPreference? exportFolderPreference = null)
    {
        _dispatcher = dispatcher;
        _operations = new DesktopOperationRunner(dispatcher);
        _discoverSources = discoverSources ?? SourceDiscovery.Find;
        _systemUiLanguage = systemUiCulture.TwoLetterISOLanguageName == "zh" ? UiLanguage.SimplifiedChinese : UiLanguage.English;
        _preferredLanguage = language;
        _exportFolders = new ExportFolderWorkflow(exportFolderPreference);
        _exportFolders.FolderChanged += OnExportFolderChanged;
        _exportFolders.ValidationWarningChanged += () =>
        {
            Raise(nameof(ExportFolderWarning));
            Raise(nameof(FooterStatus));
        };
        Text = UiText.For(ResolveLanguage(language));
        Languages = Options((LanguageSelection.System, "FollowSystemLanguage"), (LanguageSelection.English, "LanguageEnglish"),
            (LanguageSelection.SimplifiedChinese, "LanguageSimplifiedChinese"));
        Categories = [
            new(MediaCategory.Images, "Images", Text, SetCategoryChecked),
            new(MediaCategory.Videos, "Videos", Text, SetCategoryChecked),
            new(MediaCategory.Stickers, "StickersEmoji", Text, SetCategoryChecked),
            new(MediaCategory.Audio, "Audio", Text, SetCategoryChecked),
            new(MediaCategory.Files, "Files", Text, SetCategoryChecked),
        ];
        MessageTypes = Options((MediaMessageType.None, "AllMessageTypes"), (MediaMessageType.VoiceMessage, "VoiceMessages"),
            (MediaMessageType.RoundVideo, "RoundVideos"), (MediaMessageType.Animation, "TelegramAnimations"));
        Usages = Options((UsageChoice.Default, "DefaultUsage"), (UsageChoice.All, "AllUsage"),
            (UsageChoice.Main, "MediaFiles"), (UsageChoice.Auxiliary, "AuxiliaryUsage"),
            (UsageChoice.Avatar, "Avatars"), (UsageChoice.Thumbnail, "ThumbnailsCovers"),
            (UsageChoice.Sticker, "StickersEmoji"), (UsageChoice.Unknown, "UnknownUsage"));
        States = Options((CacheState.All, "AllStates"), (CacheState.WithoutGaps, "SkipFilesWithGaps"),
            (CacheState.Verified, "VerifiedCacheOnly"), (CacheState.Gaps, "GapsOnly"),
            (CacheState.CompletenessUnknown, "UnknownCompletenessOnly"), (CacheState.Unavailable, "CacheUnavailable"));
        Sorts = Options((MediaSort.NewestCacheDate, "NewestCacheDate"), (MediaSort.OldestCacheDate, "OldestCacheDate"),
            (MediaSort.LargestSize, "LargestSize"), (MediaSort.SmallestSize, "SmallestSize"), (MediaSort.FileType, "FileType"));
        _previews = new PreviewController(dispatcher);
        ToggleAnimationCommand = new RelayCommand(_ => _previews.ToggleAnimation(), _ => CanPlayAnimation);
        _previews.Changing += () => PreviewChanging?.Invoke();
        _previews.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PreviewController.Image))
            {
                Raise(nameof(PreviewImage));
                Raise(nameof(HasCachedVideoThumbnail));
            }
            if (e.PropertyName == nameof(PreviewController.Uri)) { Raise(nameof(PreviewUri)); Raise(nameof(HasMediaPreview)); }
            if (e.PropertyName == nameof(PreviewController.HasDeferredMedia)) { Raise(nameof(HasMediaPreview)); }
            if (e.PropertyName is nameof(PreviewController.Message) or nameof(PreviewController.Image)
                or nameof(PreviewController.Uri) or nameof(PreviewController.HasDeferredMedia)) { Raise(nameof(PreviewMessage)); }
            if (e.PropertyName == nameof(PreviewController.CanPlayAnimation) || e.PropertyName == nameof(PreviewController.IsAnimationPlaying))
            {
                Raise(nameof(CanPlayAnimation));
                Raise(nameof(IsAnimationPlaying));
                Raise(nameof(AnimationActionLabel));
                ToggleAnimationCommand.RaiseCanExecuteChanged();
            }
        };
        _mediaList.SelectionChanged += OnSelectionChanged;
        ScanCommand = new AsyncRelayCommand(ScanAsync, () => CanScan);
        ExportCommand = new AsyncRelayCommand(() => StartExportAsync(destination: null), () => CanExport);
        CancelCommand = new RelayCommand(_ => RequestCancellation(), _ => _operations.CanCancel);
        ReviewCheckedCommand = new RelayCommand(_ => ToggleCheckedReview(), _ => CanEditSource && (SelectedCount > 0 || IsReviewingChecked));
        ResetFiltersCommand = new RelayCommand(_ => ResetFilters(), _ => CanEditSource);
        ClearCacheFilterCommand = new RelayCommand(_ => StateFilter = CacheState.All, _ => CanEditSource && StateFilter != CacheState.All);
        OpenOutputCommand = new RelayCommand(_ => OpenRequested?.Invoke(LastOutput), _ => Directory.Exists(LastOutput));
        OpenSkippedCommand = new RelayCommand(_ => OpenRequested?.Invoke(SkippedReportPath), _ => HasSkippedReport && File.Exists(SkippedReportPath));
        _operations.BusyChanged += () =>
        {
            Raise(nameof(IsBusy));
            RefreshWorkAvailability();
        };
        _operations.AvailabilityChanged += RefreshWorkAvailability;
        _operations.ProgressChanged += PublishProgress;
    }

    public AsyncRelayCommand ScanCommand { get; }
    public AsyncRelayCommand ExportCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ReviewCheckedCommand { get; }
    public RelayCommand ResetFiltersCommand { get; }
    public RelayCommand ClearCacheFilterCommand { get; }
    public RelayCommand OpenOutputCommand { get; }
    public RelayCommand OpenSkippedCommand { get; }
    public RelayCommand ToggleAnimationCommand { get; }
    public Func<string?>? ChooseExportFolder
    {
        get => ChooseExportFolderWithInitialDirectory is { } choose ? () => choose(null) : null;
        set => ChooseExportFolderWithInitialDirectory = value is null ? null : _ => value();
    }
    internal Func<string?, string?>? ChooseExportFolderWithInitialDirectory
    {
        get => _exportFolders.PickFolder;
        set => _exportFolders.PickFolder = value;
    }
    public event Action<string>? OpenRequested;
    public event Action? PreviewChanging;
    internal event Action<MediaItemViewModel>? ThumbnailInvalidated;
    public ObservableCollection<string> DetectedSources { get; } = [];
    public ObservableCollection<string> Log { get; } = [];
    public IReadOnlyList<LocalizedOption<LanguageSelection>> Languages { get; }
    public IReadOnlyList<MediaCategoryOption> Categories { get; }
    private IReadOnlyList<LocalizedOption<MediaMessageType>> MessageTypes { get; }
    public IReadOnlyList<LocalizedOption<UsageChoice>> Usages { get; }
    public IReadOnlyList<LocalizedOption<CacheState>> States { get; }
    public IReadOnlyList<LocalizedOption<MediaSort>> Sorts { get; }
    public UiText Text { get; private set; }
    public XmlLanguage WindowLanguage => XmlLanguage.GetLanguage(Text.LanguageTag);
    public UiLanguage Language
    {
        get => Text.Language;
        set => PreferredLanguage = ExplicitLanguage(value);
    }
    public LanguageSelection PreferredLanguage
    {
        get => _preferredLanguage;
        set
        {
            if (_preferredLanguage == value) { return; }
            _preferredLanguage = value;
            ApplyLanguage(ResolveLanguage(value));
            Raise();
        }
    }

    private static LanguageSelection ExplicitLanguage(UiLanguage language) =>
        language == UiLanguage.SimplifiedChinese ? LanguageSelection.SimplifiedChinese : LanguageSelection.English;

    private UiLanguage ResolveLanguage(LanguageSelection selection) => selection switch
    {
        LanguageSelection.English => UiLanguage.English,
        LanguageSelection.SimplifiedChinese => UiLanguage.SimplifiedChinese,
        _ => _systemUiLanguage,
    };

    private void ApplyLanguage(UiLanguage language)
    {
        var text = UiText.For(language);
        if (ReferenceEquals(Text, text)) { return; }
        Text = text;
        SetOptionLanguage(Languages, text);
        SetOptionLanguage<MediaCategory>(Categories, text);
        SetOptionLanguage(MessageTypes, text);
        SetOptionLanguage(Usages, text);
        SetOptionLanguage(Sorts, text);
        SetOptionLanguage(States, text);
        foreach (var item in Items) { item.SetLanguage(text); }
        UpdateFilterSummary();
        Raise(nameof(FormatOptions));
        Raise(nameof(FormatFilter));
        foreach (var property in new[] { nameof(Text), nameof(WindowLanguage), nameof(Language), nameof(Status), nameof(FooterStatus), nameof(SourceError),
            nameof(ScanDetails), nameof(LastExportSummary), nameof(ScanActionLabel), nameof(ReviewCheckedLabel), nameof(VisibleSelectionLabel),
            nameof(ResultsSummary), nameof(CacheFilterHint),
            nameof(EmptyMessage), nameof(SelectionSummary), nameof(EstimatedExportSize), nameof(SelectionWarning), nameof(SizeDateFiltersLabel),
            nameof(ExportFolderLabel), nameof(ExportDestinationLabel), nameof(ExportFolderWarning), nameof(ExportActionLabel), nameof(ExportActionHint),
            nameof(FilterError), nameof(PreviewMessage), nameof(PreviewTitle), nameof(AnimationActionLabel) })
        {
            Raise(property);
        }
    }

    private LocalizedOption<T>[] Options<T>(params (T Value, string LabelKey)[] choices) =>
        choices.Select(choice => new LocalizedOption<T>(choice.Value, choice.LabelKey, Text)).ToArray();

    private static void SetOptionLanguage<T>(IEnumerable<LocalizedOption<T>> options, UiText text)
    {
        foreach (var option in options) { option.SetLanguage(text); }
    }

    public ICollectionView ItemsView => _mediaList.View;
    public IReadOnlyList<MediaItemViewModel> Items => _mediaList.Items;
    public string SourcePath
    {
        get => _sourcePath;
        set { if (CanEditSource && Set(ref _sourcePath, value)) { SourceDraftChanged(); } }
    }
    public string Passcode
    {
        get => _passcode;
        set
        {
            if (!CanEditSource || _passcode == value) { return; }
            _passcode = value;
            _passcodeChanged = true;
            Raise();
            SourceDraftChanged();
        }
    }
    public bool IsBusy => _operations.IsBusy;
    public bool CanEditSource => CanStartWork && !IsBusy;
    private bool CanStartWork => _operations.CanStartWork;
    private bool CanScan => CanEditSource && HasSourceInput;
    private bool CanExport => CanEditSource && HasCatalog && SelectedCount > 0;
    public bool HasSourceInput => !string.IsNullOrWhiteSpace(SourcePath);
    public bool HasCatalog => _catalog is not null;
    public bool ShowSourceEditor { get => _showSourceEditor; private set => Set(ref _showSourceEditor, value); }
    public bool ShowPasscode { get => _showPasscode; private set => Set(ref _showPasscode, value); }
    internal void SetSourceEditorVisible(bool visible) => ShowSourceEditor = visible;
    internal void RevealPasscode() => ShowPasscode = true;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string Status => _status.Render(Text);
    public string FooterStatus
    {
        get
        {
            if (_statusMode != StatusMode.ExportSummary) { return Status; }
            var warning = ExportFolderWarning;
            return Text["LastExportPrefix"] + LastExportSummary + (warning.Length > 0 ? " · " + warning : string.Empty);
        }
    }
    public string ActiveSourcePath => _catalog?.Session.SourcePath ?? string.Empty;
    public string ActiveSourceName
    {
        get
        {
            var path = Path.TrimEndingDirectorySeparator(ActiveSourcePath);
            var name = Path.GetFileName(path);
            var parent = string.Equals(name, "tdata", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(Path.GetDirectoryName(path))
                : null;
            return string.IsNullOrEmpty(parent) ? name : parent;
        }
    }
    public string ScanDetails => _scanDetails.Render(Text);
    public bool HasPendingSource => _catalog is { } catalog
        && (_passcodeChanged || !string.Equals(SourcePath, catalog.InputPath, StringComparison.Ordinal));
    public string ScanActionLabel => Text[HasCatalog && !HasPendingSource ? "Rescan" : "ScanMedia"];
    public string SourceError => _sourceError is { } error ? DescribeScanFailure(error) : string.Empty;
    public string ExportFolder => _exportFolders.PreferredFolder;
    public bool HasExportFolder => ExportFolder.Length > 0;
    public string ExportFolderLabel => HasExportFolder ? ExportFolder : Text["ExportFolderFirstUse"];
    public string ExportDestinationLabel
    {
        get
        {
            if (!HasExportFolder) { return string.Empty; }
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(ExportFolder));
            return Text.Format("ExportToFolder", name.Length > 0 ? name : ExportFolder);
        }
    }
    public string ExportFolderWarning => (_exportFolders.ValidationWarning, _exportFolders.SaveFailed) switch
    {
        ({ } key, true) => Text[key] + " · " + Text["ExportFolderSaveFailed"],
        ({ } key, false) => Text[key],
        (null, true) => Text["ExportFolderSaveFailed"],
        _ => string.Empty,
    };
    public string ExportActionLabel => Text[HasExportFolder ? "ExportCheckedDirect" : "ExportChecked"];
    public string ExportActionHint => HasExportFolder ? Text.Format("ExportToFolder", ExportFolder) : Text["ChooseExportFolder"];
    public string LastOutput { get => _lastOutput; private set { Set(ref _lastOutput, value); OpenOutputCommand.RaiseCanExecuteChanged(); } }
    public string LastExportSummary
    {
        get
        {
            if (_lastExport is not { } export) { return string.Empty; }
            return Text.Format("ExportSaved", export.Saved, export.Total)
                + (export.Skipped > 0 ? " · " + Text.Format("ExportSkipped", export.Skipped) : string.Empty)
                + (export.Cancelled ? " · " + Text["CancelledTag"] : string.Empty)
                + (export.MediaWritesIncomplete ? " · " + Text["ExportMediaWritesIncomplete"] : string.Empty)
                + (export.ReportsIncomplete ? " · " + Text["ExportReportsIncomplete"] : string.Empty);
        }
    }
    public bool HasSkippedReport => _lastExport is { HasSkippedReport: true };
    private string SkippedReportPath => Path.Combine(LastOutput, "skipped.csv");
    public int VisibleCount => _mediaList.VisibleCount;
    public bool IsReviewingChecked => _mediaList.IsReviewing;
    public bool IsBrowsingResults => !IsReviewingChecked;
    public string ReviewCheckedLabel => Text[IsReviewingChecked ? "ReviewBack" : "ReviewChecked"];
    public bool? VisibleSelection
    {
        get => _mediaList.VisibleSelection;
        set
        {
            if (CanToggleVisibleSelection && value is { } check && VisibleSelection != check) { _mediaList.SetVisibleChecks(check); }
        }
    }
    public bool CanToggleVisibleSelection => CanEditSource && VisibleCount > 0;
    public string VisibleSelectionLabel => Text[VisibleSelection == true ? "UncheckVisibleFiles" : "CheckVisibleFiles"];
    public string ResultsTitle => IsReviewingChecked ? Text.Format("CheckedFilesTitle", VisibleCount)
        : Text[_filterCount > 0 ? "FilteredResults" : "CachedMedia"];
    public string ResultsSummary => IsReviewingChecked ? Text["ExportSelectionInfo"]
        : HasCatalog ? Text.Format("VisibleResults", VisibleCount, Items.Count) : Text["ScanToStart"];
    private bool HasCategoryFilter => CategoryFilter != MediaCategory.AllTypes && !Categories.All(option => option.IsChecked);
    public string CacheFilterLabel => StateFilter == CacheState.All || IsReviewingChecked && !_mediaList.FiltersExport
        ? string.Empty : States.First(option => option.Value == StateFilter).Label;
    public string FiltersTitle => _filterCount > 0 && IsBrowsingResults ? Text.Format("ActiveFilterCount", _filterCount) : Text["Filters"];
    public string FilterSummary { get; private set; } = string.Empty;
    public string CacheFilterHint => Text[StateFilter switch
    {
        CacheState.WithoutGaps => "SkipFilesWithGapsHint",
        CacheState.Verified => "VerifiedCacheOnlyHint",
        CacheState.Gaps or CacheState.CompletenessUnknown or CacheState.Unavailable => "CacheStatusBrowseOnlyHint",
        _ => "ChooseCacheStatusHint",
    }];
    public string EmptyMessage => Text[IsReviewingChecked ? _mediaList.ExcludedCheckedCount > 0 ? "NoExportableChecks" : "EmptyChecked"
        : HasCatalog ? Items.Count == 0 ? "EmptyScan" : "EmptyFiltered"
        : HasSourceInput ? "EmptySourceReady" : IsBusy ? "FindingLocalData"
        : DetectedSources.Count > 1 ? "SelectDetectedSource" : "EmptyBeforeScan"];
    public int SelectedCount => _mediaList.SelectedCount;
    public string SelectionSummary
    {
        get
        {
            var hidden = _mediaList.HiddenCount;
            var excluded = _mediaList.ExcludedCheckedCount;
            var count = SelectedCount == 0 ? Text[excluded > 0 ? "NoExportableChecks" : "NoFilesChecked"]
                : Text.Format(excluded > 0 ? "ExportableSelectionSummary" : "SelectionSummary", SelectedCount);
            return count + (hidden > 0 ? " · " + Text.Format("HiddenByFilters", hidden) : string.Empty);
        }
    }
    public string EstimatedExportSize => SelectedCount > 0 ? Text.Format("EstimatedExportSize", ByteSize.Format(_mediaList.SelectedBytes)) : string.Empty;
    public string SelectionWarning => _mediaList.ExcludedCheckedCount > 0
        ? Text.Format(StateFilter == CacheState.WithoutGaps ? "GappedChecksExcluded" : "UnverifiedChecksExcluded", _mediaList.ExcludedCheckedCount)
        : _mediaList.SelectedWithGaps > 0 ? Text.Format("CheckedFilesWithGaps", _mediaList.SelectedWithGaps) : string.Empty;
    public string Query { get => _query; set { if (Set(ref _query, value)) { RefreshFilters(); } } }
    public MediaCategory CategoryFilter
    {
        get => _categoryFilter;
        set
        {
            if (!Set(ref _categoryFilter, value)) { return; }
            foreach (var category in Categories) { category.UpdateCheck(value); }
            RefreshFilters();
        }
    }
    private void SetCategoryChecked(MediaCategory category, bool isChecked) =>
        CategoryFilter = isChecked ? CategoryFilter | category : CategoryFilter & ~category;
    public string FormatFilter
    {
        get => _formatFilter;
        set
        {
            if (value is null || string.Equals(_formatFilter, value, StringComparison.OrdinalIgnoreCase)) { return; }
            var removeOldChoice = _formatFilter.Length > 0 && !_mediaList.AvailableFormats.Contains(_formatFilter);
            _formatFilter = value.ToLowerInvariant();
            RefreshFilters();
            if (removeOldChoice) { Raise(nameof(FormatOptions)); }
            Raise();
        }
    }
    public MediaMessageType MessageTypeFilter
    {
        get => _messageTypeFilter;
        set
        {
            if (value == _messageTypeFilter) { return; }
            var removeOldChoice = _messageTypeFilter != MediaMessageType.None && (_mediaList.AvailableMessageTypes & _messageTypeFilter) == 0;
            _messageTypeFilter = value;
            RefreshFilters();
            if (removeOldChoice)
            {
                Raise(nameof(MessageTypeOptions));
                Raise(nameof(HasMessageTypeOptions));
            }
            Raise();
        }
    }
    public IReadOnlyList<KeyValuePair<string, string>> FormatOptions =>
        [new(string.Empty, Text["AllFormats"]), .. _mediaList.AvailableFormats.Append(FormatFilter)
            .Where(format => format.Length > 0).Distinct(StringComparer.Ordinal)
            .Select(format => new KeyValuePair<string, string>(format, format.ToUpperInvariant()))];
    public IReadOnlyList<LocalizedOption<MediaMessageType>> MessageTypeOptions =>
        [.. MessageTypes.Where(option => option.Value == MediaMessageType.None || option.Value == MessageTypeFilter
            || (_mediaList.AvailableMessageTypes & option.Value) != 0)];
    public bool HasMessageTypeOptions => MessageTypeOptions.Count > 1;
    public UsageChoice UsageFilter { get => _usageFilter; set { if (Set(ref _usageFilter, value)) { RefreshFilters(); } } }
    public CacheState StateFilter
    {
        get => _stateFilter;
        set
        {
            if (!CanEditSource || !Set(ref _stateFilter, value)) { return; }
            RefreshFilters();
        }
    }
    public MediaSort Sort { get => _sort; set { if (Set(ref _sort, value)) { RefreshFilters(); } } }
    public string MinimumSize { get => _minimumSize; set { if (Set(ref _minimumSize, value)) { RefreshFilters(); } } }
    public string MaximumSize { get => _maximumSize; set { if (Set(ref _maximumSize, value)) { RefreshFilters(); } } }
    public DateTime? DateFrom { get => _dateFrom; set { if (Set(ref _dateFrom, value)) { RefreshFilters(); } } }
    public DateTime? DateTo { get => _dateTo; set { if (Set(ref _dateTo, value)) { RefreshFilters(); } } }
    public string FilterError => _mediaList.FilterError is { } key ? Text[key] : string.Empty;
    private bool HasSizeDateFilters => !string.IsNullOrWhiteSpace(MinimumSize) || !string.IsNullOrWhiteSpace(MaximumSize)
        || DateFrom.HasValue || DateTo.HasValue;
    public string SizeDateFiltersLabel => Text[HasSizeDateFilters ? "SizeDateFiltersActive" : "SizeDateFilters"];
    public MediaItemViewModel? CurrentItem
    {
        get => _current;
        set => SetCurrentItem(value);
    }

    private void SetCurrentItem(MediaItemViewModel? value, bool retainPreviewImage = false)
    {
        // The grid can clear SelectedItem while its view is being refreshed or replaced.
        if (_updatingResults)
        {
            _selectionBindingNeedsRefresh |= !ReferenceEquals(value, _current);
            return;
        }
        if (value is not null && !_mediaList.Owns(value)) { return; }
        if (Set(ref _current, value, nameof(CurrentItem)))
        {
            Raise(nameof(HasCurrentItem));
            Raise(nameof(CanExpandPreview));
            Raise(nameof(IsVideoPreview));
            Raise(nameof(HasCachedVideoThumbnail));
            Raise(nameof(PreviewTitle));
            RefreshPreview(retainPreviewImage);
        }
    }
    public Task CurrentPreview { get; private set; } = Task.CompletedTask;
    internal void RequestPreview(MediaItemViewModel item)
    {
        if (!CanStartWork || !ItemsView.Contains(item)) { return; }
        if (!ReferenceEquals(item, CurrentItem)) { CurrentItem = item; }
        else if (_previewVisible && _previews.CanRetry(item)) { RefreshPreview(); }
    }

    public bool HasCurrentItem => CurrentItem is not null;
    public bool CanExpandPreview => CurrentItem?.Format.Kind is MediaKind.Image or MediaKind.Animation or MediaKind.Video;
    public bool IsVideoPreview => CurrentItem?.Format.Kind == MediaKind.Video;
    public bool HasCachedVideoThumbnail => IsVideoPreview && PreviewImage is not null;
    public BitmapSource? PreviewImage => _previews.Image;
    public Uri? PreviewUri => _previews.Uri;
    public bool HasMediaPreview => PreviewUri is not null || _previews.HasDeferredMedia;
    internal bool IsPreviewDeferred => _previews.HasDeferredMedia;
    internal bool EmbeddedPlayerOpened
    {
        get => _embeddedPlayerOpened;
        set { if (Set(ref _embeddedPlayerOpened, value)) { Raise(nameof(PreviewMessage)); } }
    }
    internal bool RefreshPreparedMedia()
    {
        if (PreviewUri is not { } previous || _catalog is not { } catalog) { return false; }
        FlushPreviewState(catalog);
        return previous != PreviewUri;
    }

    internal async Task<Uri?> PrepareMediaAsync()
    {
        if (_catalog is not { } catalog || CurrentItem is not { } item || !_previewVisible || !CanStartWork) { return null; }
        FlushPreviewState(catalog);
        if (!ReferenceEquals(item, CurrentItem)) { return null; }
        var uri = await _previews.PrepareMediaAsync();
        FlushPreviewState(catalog);
        return uri == PreviewUri ? uri : null;
    }
    internal async Task OpenPreviewExternallyAsync()
    {
        if (await PrepareMediaAsync() is not { IsFile: true } uri || OpenRequested is not { } open) { return; }
        try
        {
            if (!_previews.TryRetainForExternalOpen(uri)) { return; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportPreviewMessage(new("OpenFailed", error.Message));
            return;
        }
        open(uri.LocalPath);
    }
    public string PreviewTitle => CurrentItem?.Name ?? Text["Preview"];
    public string PreviewMessage
    {
        get
        {
            var status = _previews.Message.Render(Text);
            return status.Length == 0 && IsVideoPreview && IsPreviewDeferred && !EmbeddedPlayerOpened && PreviewImage is null
                ? Text["VideoWithoutCover"] : status;
        }
    }
    internal void ReportPreviewMessage(UiMessage message) => _previews.Message = message;
    internal void ReportPreviewFailure(UiMessage message) => _previews.ReportFailure(message);
    public bool CanPlayAnimation => _previews.CanPlayAnimation;
    public bool IsAnimationPlaying => _previews.IsAnimationPlaying;
    public string AnimationActionLabel => Text[IsAnimationPlaying ? "PauseAnimation" : "PlayAnimation"];

    internal void SetPreviewVisible(bool visible)
    {
        if (_previewVisible == visible) { return; }
        _previewVisible = visible;
        RefreshPreview();
    }

    internal void SetPreviewSuspended(bool suspended) => _previews.SetPlaybackSuspended(suspended);

    internal void SetFilesVisible(bool visible)
    {
        if (_filesVisible == visible) { return; }
        _filesVisible = visible;
        if (!visible) { _thumbnails.CancelPending(); }
    }

    private void RefreshPreview(bool retainImage = false)
    {
        if (_previewVisible && CanStartWork && _current is not null && _catalog is { } catalog)
        {
            CurrentPreview = ShowPreviewAsync(catalog, _current, retainImage);
        }
        else
        {
            ClearPreview();
            CurrentPreview = Task.CompletedTask;
        }
    }

    private async Task ShowPreviewAsync(ActiveCatalog catalog, MediaItemViewModel item, bool retainImage)
    {
        await _previews.ShowAsync(catalog.Session, item, catalog.Token, retainImage);
        FlushPreviewState(catalog);
    }

    private void FlushPreviewState(ActiveCatalog catalog)
    {
        catalog.Flush();
        if (ReferenceEquals(catalog, _catalog) && CurrentItem is { } item)
        {
            _previews.InvalidateStaleMedia(item);
            RefreshChangedImage(item);
        }
    }

    private bool RefreshChangedImage(MediaItemViewModel item)
    {
        if (item.CachedBytes == 0) { return _previews.InvalidateUnreadableImage(item); }
        if (!_previews.ImageNeedsRefresh(item.ContentRevision)) { return false; }
        RefreshPreview(retainImage: true);
        return true;
    }

    internal async Task FindSourcesAsync()
    {
        if (!CanEditSource) { return; }
        IReadOnlyList<string>? sources = null;
        await RunOperationAsync(new("FindingLocalData"), async (token, _) =>
        {
            try
            {
                var found = await Task.Run(() => _discoverSources(token), token);
                token.ThrowIfCancellationRequested();
                sources = found;
            }
            catch (Exception error) when (error is OperationCanceledException or Win32Exception or COMException || IsExpected(error))
            {
                if (token.IsCancellationRequested || error is OperationCanceledException) { SetStatus(new("SourceSearchCancelled")); }
                else
                {
                    SetStatus(new("SourceSearchFailed"));
                    Append(error.Message);
                }
            }
        });
        if (!CanEditSource) { return; }
        if (sources is not null) { UpdateDetectedSources(sources); }
        else { ShowSourceEditor = true; }
    }

    internal void UpdateDetectedSources(IReadOnlyList<string> sources)
    {
        var source = SourcePath;
        DetectedSources.Clear();
        foreach (var path in sources) { DetectedSources.Add(path); }
        SourcePath = string.IsNullOrWhiteSpace(source) && sources.Count == 1 ? sources[0] : source;
        ShowSourceEditor = true;
        SetStatus(DetectedSources.Count switch
        {
            0 => new("NoSourcesFound"),
            1 => new("SourceReady"),
            _ => new("SourcesFound", DetectedSources.Count),
        });
        Raise(nameof(EmptyMessage));
    }

    public Task ScanAsync()
    {
        if (!CanScan) { return Task.CompletedTask; }
        var source = SourcePath;
        var passcode = Passcode;
        return RunOperationAsync(new("OpeningSource"), (token, progress) => ScanCoreAsync(source, passcode, token, progress));
    }

    private async Task ScanCoreAsync(string source, string passcode, CancellationToken token, IProgress<RecoveryProgress> progress)
    {
        Set(ref _sourceError, null, nameof(SourceError));
        var warningLanguage = Language;
        RecoverySession? session = null;
        try
        {
            var catalog = await Task.Run(() =>
            {
                session = new RecoverySession(source, passcode, token);
                return session.Scan(progress, token, warningLanguage);
            }, token);
            token.ThrowIfCancellationRequested();
            ReplaceCatalog(session!, catalog, source);
            session = null;
            foreach (var warning in catalog.Warnings) { Append(warning); }
            SetStatus(new("ScanComplete", Items.Count));
            Progress = 100;
            Append(Status);
        }
        catch (Exception ex) when (ex is OperationCanceledException || IsExpected(ex))
        {
            if (token.IsCancellationRequested || ex is OperationCanceledException)
            {
                SetStatus(new(HasCatalog ? "ScanCancelledKeep" : "ScanCancelled"));
                return;
            }
            Set(ref _sourceError, ex, nameof(SourceError));
            ShowSourceEditor = true;
            if (ex is LocalBlobCipher.WrongPasscodeException) { ShowPasscode = true; }
            SetStatus(new(HasCatalog ? "ScanFailedKeep" : "ScanFailed"));
            Append(ex.Message);
        }
        finally { session?.Dispose(); }
    }

    internal Task ChoosePreferredExportFolderAsync() => UpdatePreferredExportFolderAsync(selectFolder: true);

    internal Task ClearPreferredExportFolderAsync() => UpdatePreferredExportFolderAsync(selectFolder: false);

    private Task UpdatePreferredExportFolderAsync(bool selectFolder)
    {
        if (!CanEditSource) { return Task.CompletedTask; }
        var session = _catalog?.Session;
        var previousStatus = CaptureStatus();
        return RunOperationAsync(new("UpdatingExportFolder"), async (token, _) =>
        {
            try
            {
                await _exportFolders.UpdatePreferenceAsync(session, selectFolder, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { RestoreStatus(previousStatus); }
        });
    }

    private void OnExportFolderChanged(Exception? saveError)
    {
        if (saveError is not null) { Append(saveError.Message); }
        foreach (var property in new[] { nameof(ExportFolder), nameof(HasExportFolder), nameof(ExportFolderLabel), nameof(ExportFolderWarning),
            nameof(ExportDestinationLabel), nameof(ExportActionLabel), nameof(ExportActionHint), nameof(FooterStatus) }) { Raise(property); }
    }

    public Task ExportSelectedAsync(string destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return StartExportAsync(destination);
    }

    private Task StartExportAsync(string? destination)
    {
        if (!CanExport) { return Task.CompletedTask; }
        var session = _catalog!.Session;
        // A modal folder picker pumps dispatcher callbacks. Capture the selection and start cancellation tracking first.
        var selection = _mediaList.TakeSelection();
        var previousStatus = CaptureStatus();
        return RunOperationAsync(new("ExportStarting", selection.Items.Length),
            (token, progress) => ExportCoreAsync(session, selection, destination, previousStatus, token, progress));
    }

    private async Task ExportCoreAsync(RecoverySession session, (RecoveryItem[] Items, bool SkipPartialFiles) selection,
        string? destination, OperationStatus previousStatus,
        CancellationToken token, IProgress<RecoveryProgress> progress)
    {
        try
        {
            var attempt = await _exportFolders.ExportAsync(session, selection, destination, progress, Language, token);
            if (attempt is not { } exported)
            {
                RestoreStatus(previousStatus);
                return;
            }

            var result = exported.Export;
            _catalog?.Flush();
            await _exportFolders.CompleteExportAsync(exported.FolderToRemember);
            LastOutput = result.Report.OutputDirectory;
            var skipped = result.Report.Skipped.Count;
            var reportFailures = result.Report.ReportFailures;
            var mediaWritesIncomplete = result.Report.HasMediaWriteFailures;
            _lastExport = new ExportSummary(result.Report.Items.Count, selection.Items.Length, skipped, result.Cancelled,
                skipped > 0 && File.Exists(SkippedReportPath), mediaWritesIncomplete, reportFailures.Count > 0);
            Raise(nameof(HasSkippedReport));
            Raise(nameof(LastExportSummary));
            OpenSkippedCommand.RaiseCanExecuteChanged();
            var status = mediaWritesIncomplete && result.Report.Items.Count == 0 ? "ExportFailed" : "ExportFinished";
            SetStatus(new(result.Cancelled ? "ExportCancelled" : status), StatusMode.ExportSummary);
            foreach (var failure in result.Failures) { Append(failure); }
            foreach (var failure in reportFailures) { Append(Text.Format("ExportReportFileFailed", failure.FileName, Text.Describe(failure.Error))); }
            Append(LastExportSummary + " · " + LastOutput);
            Progress = 100.0 * (result.Report.Items.Count + result.Report.Skipped.Count) / selection.Items.Length;
        }
        catch (OperationCanceledException) { SetStatus(new("ExportCancelled")); }
        catch (Exception ex) when (IsExpected(ex))
        {
            SetStatus(new(ex switch
            {
                SourceLayoutUnverifiedException => SourceLayoutUnverifiedException.MessageKey,
                ArgumentException { ParamName: nameof(destination) } => "OutputOverlapsSource",
                IOException or UnauthorizedAccessException => "ExportFolderUnavailable",
                _ => "ExportFailed",
            }));
            Append(Text.Describe(ex));
        }
    }

    // A recycled row can outlive a scan. Its cache key may already belong to another row.
    public Task EnsureThumbnailAsync(MediaItemViewModel item) => _filesVisible && CanStartWork && _catalog is { } catalog && _mediaList.Owns(item)
        ? _thumbnails.EnsureAsync(item, catalog.Session, catalog.Token) : Task.CompletedTask;
    public void ReleaseThumbnail(MediaItemViewModel item) => _thumbnails.Release(item);
    private void RefreshFilters(bool refreshChoices = false) => UpdateResults(() => ApplyFilters(refreshChoices));

    private void ApplySourceChanges(ActiveCatalog catalog, IReadOnlyList<RecoveryObservation> changes)
    {
        if (_operations.IsDisposed || !ReferenceEquals(catalog, _catalog)) { return; }
        var current = CurrentItem;
        var cachedBefore = current?.CachedBytes ?? 0;
        var previousFormat = current?.Format;
        UpdateResults(() =>
        {
            if (_mediaList.ApplyObservations(changes, row =>
            {
                if (_thumbnails.Invalidate(row)) { ThumbnailInvalidated?.Invoke(row); }
            })) { ApplyFilters(); }
        });
        if (current is null || !ReferenceEquals(current, CurrentItem)) { return; }
        if (current.Format != previousFormat)
        {
            Raise(nameof(PreviewTitle));
            Raise(nameof(CanExpandPreview));
            Raise(nameof(IsVideoPreview));
            Raise(nameof(HasCachedVideoThumbnail));
            if (current.Format.Kind is MediaKind.Image or MediaKind.Animation
                || (previousFormat?.Kind != current.Format.Kind && !_previews.TryKeepRequestedMedia(current)))
            {
                RefreshPreview();
                return;
            }
        }
        _previews.InvalidateStaleMedia(current);
        _previews.RefreshVideoCover(current);
        if (RefreshChangedImage(current)) { return; }
        if (_previews.Failed && current.CachedBytes > cachedBefore) { RefreshPreview(); }
    }

    private void ApplyFilters(bool refreshChoices = false)
    {
        var facetsChanged = _mediaList.Apply(new MediaCriteria(CategoryFilter, FormatFilter, MessageTypeFilter, UsageFilter, StateFilter, Query,
            MinimumSize, MaximumSize, DateFrom, DateTo), Sort);
        if (facetsChanged || refreshChoices)
        {
            Raise(nameof(FormatOptions));
            Raise(nameof(MessageTypeOptions));
            Raise(nameof(HasMessageTypeOptions));
            Raise(nameof(FormatFilter));
            Raise(nameof(MessageTypeFilter));
        }
        Raise(nameof(FilterError));
        Raise(nameof(CacheFilterHint));
        Raise(nameof(SizeDateFiltersLabel));
        ClearCacheFilterCommand.RaiseCanExecuteChanged();
    }

    private void UpdateResults(Action update, bool keepCurrentItem = true)
    {
        if (_updatingResults)
        {
            update();
            return;
        }

        var previousItem = CurrentItem;
        var item = keepCurrentItem ? previousItem : null;
        var previousView = ItemsView;
        _updatingResults = true;
        bool refreshSelectionBinding;
        try { update(); }
        finally
        {
            _updatingResults = false;
            refreshSelectionBinding = _selectionBindingNeedsRefresh;
            _selectionBindingNeedsRefresh = false;
        }

        if (item is not null && !ReferenceEquals(previousView, ItemsView))
        {
            var id = item.Item.Id;
            item = ItemsView.Cast<MediaItemViewModel>().FirstOrDefault(candidate => candidate.Item.Id == id);
        }
        else if (item is not null && !ItemsView.Contains(item)) { item = null; }

        if (refreshSelectionBinding && ReferenceEquals(item, CurrentItem)) { Raise(nameof(CurrentItem)); }
        else { SetCurrentItem(item, retainPreviewImage: item is not null && item.Format == previousItem?.Format); }
        NotifyResults();
        NotifySelection();
    }

    private void UpdateFilterSummary()
    {
        // Checked review ignores browsing filters. The cache rule has its own removal button.
        var labels = new List<string>();
        if (IsBrowsingResults)
        {
            if (!string.IsNullOrWhiteSpace(Query)) { labels.Add($"“{Query.Trim()}”"); }
            if (HasCategoryFilter) { labels.AddRange(Categories.Where(option => option.IsChecked).Select(option => option.Label)); }
            if (FormatFilter.Length > 0) { labels.Add(FormatFilter.ToUpperInvariant()); }
            if (UsageFilter != UsageChoice.Default) { labels.Add(Usages.First(u => u.Value == UsageFilter).Label); }
            if (MessageTypeFilter != MediaMessageType.None)
            {
                labels.AddRange(MessageTypes.Where(option => (option.Value & MessageTypeFilter) != 0).Select(option => option.Label));
            }
            if (!string.IsNullOrWhiteSpace(MinimumSize)) { labels.Add($"≥ {MinimumSize.Trim()}"); }
            if (!string.IsNullOrWhiteSpace(MaximumSize)) { labels.Add($"≤ {MaximumSize.Trim()}"); }
            if (DateFrom is { } from) { labels.Add(FormattableString.Invariant($"≥ {from:yyyy-MM-dd}")); }
            if (DateTo is { } to) { labels.Add(FormattableString.Invariant($"≤ {to:yyyy-MM-dd}")); }
        }
        FilterSummary = string.Join(" · ", labels);
        _filterCount = labels.Count + (StateFilter == CacheState.All ? 0 : 1);
        Raise(nameof(FilterSummary));
        Raise(nameof(FiltersTitle));
        Raise(nameof(CacheFilterLabel));
        Raise(nameof(ResultsTitle));
    }

    private void NotifyResults()
    {
        UpdateFilterSummary();
        Raise(nameof(VisibleCount));
        Raise(nameof(ResultsSummary));
        Raise(nameof(EmptyMessage));
        Raise(nameof(CanToggleVisibleSelection));
    }

    private void ToggleCheckedReview() => UpdateResults(() =>
    {
        _mediaList.ToggleReview();
        NotifyReviewState();
    });

    private void NotifyReviewState()
    {
        Raise(nameof(IsReviewingChecked));
        Raise(nameof(IsBrowsingResults));
        Raise(nameof(ReviewCheckedLabel));
    }

    private void OnSelectionChanged()
    {
        if (_updatingResults) { return; }
        if (IsReviewingChecked)
        {
            if (CurrentItem is { } item && !ItemsView.Contains(item)) { CurrentItem = null; }
            NotifyResults();
        }
        NotifySelection();
    }

    private void NotifySelection()
    {
        Raise(nameof(VisibleSelection));
        Raise(nameof(VisibleSelectionLabel));
        Raise(nameof(SelectedCount));
        Raise(nameof(SelectionSummary));
        Raise(nameof(EstimatedExportSize));
        Raise(nameof(SelectionWarning));
        ExportCommand.RaiseCanExecuteChanged();
        ReviewCheckedCommand.RaiseCanExecuteChanged();
    }

    private void ResetFilters()
    {
        _query = _minimumSize = _maximumSize = string.Empty;
        _categoryFilter = MediaCategory.AllTypes;
        _formatFilter = string.Empty;
        _messageTypeFilter = MediaMessageType.None;
        _usageFilter = UsageChoice.Default;
        _stateFilter = CacheState.All;
        _dateFrom = _dateTo = null;
        foreach (var category in Categories) { category.UpdateCheck(CategoryFilter); }
        foreach (var property in new[] { nameof(Query), nameof(MinimumSize), nameof(MaximumSize), nameof(CategoryFilter),
            nameof(UsageFilter), nameof(StateFilter), nameof(DateFrom), nameof(DateTo) }) { Raise(property); }
        RefreshFilters(refreshChoices: true);
    }

    private OperationStatus CaptureStatus() => new(_status, _statusMode, Progress);

    private void RestoreStatus(OperationStatus previous)
    {
        SetStatus(previous.Status, previous.Mode);
        Progress = previous.Progress;
    }

    private void SetStatus(UiMessage status, StatusMode mode = StatusMode.Message)
    {
        _statusMode = mode;
        Set(ref _status, status, nameof(Status));
        Raise(nameof(FooterStatus));
    }

    private Task RunOperationAsync(UiMessage status, Func<CancellationToken, IProgress<RecoveryProgress>, Task> work) =>
        _operations.RunAsync(() =>
        {
            SetStatus(status, StatusMode.Progress);
            Progress = 0;
        }, work);

    private void RequestCancellation()
    {
        if (!_operations.Cancel()) { return; }
        SetStatus(new("Stopping"));
        CancelCommand.RaiseCanExecuteChanged();
    }

    private void PublishProgress(RecoveryProgress progress)
    {
        // A queued dispatcher tick can arrive after the result but before the runner stops its timer.
        if (_statusMode != StatusMode.Progress) { return; }
        var percent = progress.Total == 0 ? 0 : 100.0 * progress.Completed / progress.Total;
        if (percent < Progress) { return; }
        Progress = percent;
        SetStatus(progress.Phase == "export"
            ? new("ExportProgress", progress.Completed, progress.Total)
            : new("ScanProgress", progress.Phase, progress.Completed, progress.Total, progress.Files), StatusMode.Progress);
    }

    private void RefreshWorkAvailability()
    {
        Raise(nameof(CanEditSource));
        Raise(nameof(CanToggleVisibleSelection));
        Raise(nameof(EmptyMessage));
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        ScanCommand.RaiseCanExecuteChanged(); ExportCommand.RaiseCanExecuteChanged(); CancelCommand.RaiseCanExecuteChanged();
        ReviewCheckedCommand.RaiseCanExecuteChanged();
        ResetFiltersCommand.RaiseCanExecuteChanged();
        ClearCacheFilterCommand.RaiseCanExecuteChanged();
    }
    private void Append(string message)
    {
        Log.Add($"{DateTime.Now:HH:mm:ss}  {message}");
        while (Log.Count > 200) { Log.RemoveAt(0); }
    }
    private static bool IsExpected(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or DllNotFoundException or TypeInitializationException
        or System.Security.Cryptography.CryptographicException or LocalBlobCipher.WrongPasscodeException;

    private string DescribeScanFailure(Exception error) => error switch
    {
        LocalBlobCipher.WrongPasscodeException => Text["WrongPasscode"],
        DirectoryNotFoundException => Text["SourceMissing"],
        UnauthorizedAccessException => Text["SourceAccessDenied"],
        InvalidDataException => Text.Describe(error, "SourceReadError"),
        ArgumentException or NotSupportedException => Text["SourcePathInvalid"],
        _ => Text["SourceReadError"],
    };

    private void ClearPreview() => _previews.Clear();

    private void SourceDraftChanged()
    {
        ShowSourceEditor = true;
        Set(ref _sourceError, null, nameof(SourceError));
        SetStatus(HasPendingSource ? new("SourceChangesPending") : HasCatalog ? new("CurrentListReady")
            : HasSourceInput ? new("SourceReady") : default);
        Raise(nameof(HasSourceInput));
        Raise(nameof(EmptyMessage));
        Raise(nameof(HasPendingSource));
        Raise(nameof(ScanActionLabel));
        RefreshCommands();
    }

    private void ReplaceCatalog(RecoverySession session, RecoveryCatalog catalog, string inputPath)
    {
        var previous = _catalog;
        var sameSource = string.Equals(previous?.Session.SourcePath, session.SourcePath, StringComparison.OrdinalIgnoreCase);
        try
        {
            UpdateResults(() =>
            {
                _thumbnails.Reset();
                _catalog = new ActiveCatalog(session, inputPath, _dispatcher, ApplySourceChanges);
                _passcodeChanged = false;
                ShowSourceEditor = false;
                _mediaList.ReplaceItems(catalog.Items, Text);
                ApplyFilters();
                NotifyReviewState();
                Raise(nameof(ItemsView));
                Raise(nameof(Items));
            }, keepCurrentItem: sameSource);
        }
        finally { previous?.Dispose(); }
        Raise(nameof(HasCatalog));
        Raise(nameof(ActiveSourcePath));
        Raise(nameof(ActiveSourceName));
        var avatars = catalog.Items.Count(item => item.Usage == CacheUsage.ProfilePhoto);
        var thumbnails = catalog.Items.Count(item => item.Usage is CacheUsage.DocumentThumbnail or CacheUsage.StickerSetThumbnail or CacheUsage.AudioAlbumCover);
        Set(ref _scanDetails, new UiMessage("ScanDetailsSummary", catalog.Items.Count, avatars, thumbnails,
            catalog.UnreadableValues, catalog.UnknownValues, catalog.Databases, catalog.Warnings.Count), nameof(ScanDetails));
        Raise(nameof(HasPendingSource));
        Raise(nameof(ScanActionLabel));
    }
    public void Dispose()
    {
        if (_operations.IsDisposed) { return; }
        _operations.Dispose();
        ClearPreview();
        _thumbnails.Reset();
        _catalog?.Dispose();
        _catalog = null;
    }

    internal Task PrepareToCloseAsync() => _operations.DrainAsync(StopCatalogWorkAsync, closing: true);

    public Task CancelAndWaitAsync() => _operations.DrainAsync(StopCatalogWorkAsync);

    private Task StopCatalogWorkAsync() => Task.WhenAll(_previews.StopAsync(), _thumbnails.StopAsync());
}
