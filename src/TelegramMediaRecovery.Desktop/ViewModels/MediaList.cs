using System.ComponentModel;
using System.Windows.Data;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Desktop.ViewModels;

public enum MediaSort { NewestCacheDate, OldestCacheDate, LargestSize, SmallestSize, FileType }

/// <summary>Owns the filtered and sorted view of a catalog and its checked files.</summary>
internal sealed class MediaList
{
    private readonly MediaFilter _filter = new();
    private readonly HashSet<MediaItemViewModel> _checked = [];
    private List<MediaItemViewModel> _items = [];
    private Dictionary<RecoveryItem, MediaItemViewModel> _byItem = [];
    private readonly Dictionary<RecoveryItem, List<MediaItemViewModel>> _byCover = [];
    private List<MediaItemViewModel> _orderedItems = [];
    private ListCollectionView _view;
    private MediaSort? _appliedSort;
    private bool _batchSelection;
    private int _hiddenCount;
    private (MediaCategory Category, UsageChoice Usage)? _appliedFacets;

    public MediaList() => _view = CreateView();
    public IReadOnlyList<MediaItemViewModel> Items => _items;
    public ICollectionView View => _view;
    public int VisibleCount => _view.Count;
    public IReadOnlyList<string> AvailableFormats { get; private set; } = [];
    public MediaMessageType AvailableMessageTypes { get; private set; }
    public int SelectedCount { get; private set; }
    public int ExcludedCheckedCount => _checked.Count - SelectedCount;
    public long SelectedBytes { get; private set; }
    public int SelectedWithGaps { get; private set; }
    public int HiddenCount => IsReviewing ? 0 : _hiddenCount;
    public bool FiltersExport => _filter.SkipPartialFiles;
    public bool? VisibleSelection
    {
        get
        {
            var visibleChecked = SelectedCount - HiddenCount;
            return visibleChecked == 0 ? false : visibleChecked == VisibleCount ? true : null;
        }
    }
    public bool IsReviewing { get; private set; }
    public string? FilterError => _filter.ErrorKey;
    public event Action? SelectionChanged;

    public bool Owns(MediaItemViewModel row) => _byItem.TryGetValue(row.Item, out var current) && ReferenceEquals(row, current);

    public void ReplaceItems(IReadOnlyList<RecoveryItem> items, UiText text)
    {
        foreach (var item in _items) { item.PropertyChanged -= ItemChanged; }
        _items = [.. items.Select(item => new MediaItemViewModel(item, text))];
        _byItem = _items.ToDictionary(row => row.Item);
        _orderedItems = [.. _items];
        _byCover.Clear();
        foreach (var row in _items)
        {
            row.PropertyChanged += ItemChanged;
            foreach (var cover in row.Item.VideoThumbnails)
            {
                if (!_byCover.TryGetValue(cover, out var videos)) { _byCover.Add(cover, videos = []); }
                videos.Add(row);
            }
        }
        _checked.Clear();
        UpdateSelectionTotals();
        IsReviewing = false;
        _appliedSort = null;
        _appliedFacets = null;
        _view = CreateView();
    }

    public bool Apply(MediaCriteria criteria, MediaSort sort)
    {
        _filter.Update(criteria);
        var facets = (criteria.Category, criteria.Usage);
        var facetsChanged = _appliedFacets != facets;
        if (facetsChanged)
        {
            _appliedFacets = facets;
            UpdateAvailableFilters();
        }
        UpdateSelectionTotals();
        if (_appliedSort != sort)
        {
            // Keep the source ordered so WPF only needs to filter it during search.
            _orderedItems.Clear();
            _orderedItems.AddRange(OrderItems(sort));
            _appliedSort = sort;
        }
        _view.Refresh();
        return facetsChanged;
    }

    /// <summary>Updates affected rows and indicates whether the view or its filter choices need to be rebuilt.</summary>
    public bool ApplyObservations(IEnumerable<RecoveryObservation> observations, Action<MediaItemViewModel> invalidateThumbnail)
    {
        var refreshView = false;
        HashSet<MediaItemViewModel>? invalidated = null;
        foreach (var observation in observations)
        {
            if (!_byItem.TryGetValue(observation.Item, out var row)) { continue; }
            var wasInView = MatchesView(row);
            var size = row.Bytes;
            var date = row.CacheDate;
            var format = row.Format;
            var usage = row.UsageKind;
            var messageType = row.CacheMessageType;
            var contentRevision = row.ContentRevision;
            var isChecked = _checked.Contains(row);
            if (isChecked) { CountSelection(row, -1); }
            var detailsChanged = row.ApplyObservation(observation);
            if (isChecked) { CountSelection(row, 1); }
            var formatChanged = row.Format != format;
            var contentChanged = row.ContentRevision != contentRevision;
            if (formatChanged || (contentChanged && row.Format.Kind is (MediaKind.Image or MediaKind.Animation)))
            {
                (invalidated ??= []).Add(row);
            }
            if ((formatChanged || contentChanged) && _byCover.TryGetValue(row.Item, out var videos))
            {
                (invalidated ??= []).UnionWith(videos);
            }
            if (!detailsChanged) { continue; }
            if (row.Bytes != size && _appliedSort is MediaSort.LargestSize or MediaSort.SmallestSize) { _appliedSort = null; }
            if (row.CacheDate != date && _appliedSort is MediaSort.NewestCacheDate or MediaSort.OldestCacheDate) { _appliedSort = null; }
            if (formatChanged || row.UsageKind != usage || row.CacheMessageType != messageType) { _appliedFacets = null; }
            if (formatChanged && _appliedSort == MediaSort.FileType) { _appliedSort = null; }
            refreshView |= _appliedSort is null || _appliedFacets is null || wasInView != MatchesView(row);
        }
        if (invalidated is not null)
        {
            foreach (var row in invalidated) { invalidateThumbnail(row); }
        }
        return refreshView;
    }

    private void UpdateAvailableFilters()
    {
        var formats = new HashSet<string>(StringComparer.Ordinal);
        var types = MediaMessageType.None;
        foreach (var item in _items)
        {
            if (!_filter.MatchesCategoryAndUsage(item)) { continue; }
            formats.Add(item.Format.Extension);
            types |= item.CacheMessageType;
        }
        AvailableFormats = formats.Order(StringComparer.Ordinal).ToArray();
        AvailableMessageTypes = types;
    }

    public void ToggleReview()
    {
        IsReviewing = !IsReviewing;
        _view.Refresh();
    }

    public void SetVisibleChecks(bool isChecked) => SetChecks(_view.Cast<MediaItemViewModel>(), isChecked);
    public (RecoveryItem[] Items, bool SkipPartialFiles) TakeSelection() =>
        (_checked.Where(_filter.IsInExportScope).Select(item => item.Item).ToArray(), _filter.SkipPartialFiles);

    private void SetChecks(IEnumerable<MediaItemViewModel> items, bool isChecked)
    {
        _batchSelection = true;
        try
        {
            foreach (var item in items) { item.IsChecked = isChecked; }
        }
        finally
        {
            _batchSelection = false;
            NotifySelectionChanged();
        }
    }

    private void ItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MediaItemViewModel.IsChecked) || sender is not MediaItemViewModel item) { return; }
        if (item.IsChecked && _checked.Add(item)) { CountSelection(item, 1); }
        else if (!item.IsChecked && _checked.Remove(item)) { CountSelection(item, -1); }
        if (!_batchSelection) { NotifySelectionChanged(); }
    }

    private void UpdateSelectionTotals()
    {
        SelectedCount = SelectedWithGaps = _hiddenCount = 0;
        SelectedBytes = 0;
        foreach (var item in _checked) { CountSelection(item, 1); }
    }

    private void CountSelection(MediaItemViewModel item, int delta)
    {
        if (!_filter.IsInExportScope(item)) { return; }
        SelectedCount += delta;
        SelectedBytes += delta * item.Bytes;
        if (item.HasGaps) { SelectedWithGaps += delta; }
        if (!_filter.Matches(item)) { _hiddenCount += delta; }
    }

    private void NotifySelectionChanged()
    {
        if (IsReviewing) { _view.Refresh(); }
        SelectionChanged?.Invoke();
    }

    private ListCollectionView CreateView() => new(_orderedItems)
    {
        Filter = value => value is MediaItemViewModel item && MatchesView(item),
    };

    private bool MatchesView(MediaItemViewModel item) =>
        IsReviewing ? item.IsChecked && _filter.IsInExportScope(item) : _filter.Matches(item);

    private IEnumerable<MediaItemViewModel> OrderItems(MediaSort sort) => sort switch
    {
        MediaSort.LargestSize => _items.OrderByDescending(item => item.Bytes),
        MediaSort.SmallestSize => _items.OrderBy(item => item.Bytes),
        MediaSort.FileType => _items.OrderBy(item => item.Extension, StringComparer.Ordinal),
        MediaSort.OldestCacheDate => _items.OrderBy(item => item.CacheDate ?? DateTimeOffset.MaxValue),
        _ => _items.OrderByDescending(item => item.CacheDate ?? DateTimeOffset.MinValue),
    };
}
