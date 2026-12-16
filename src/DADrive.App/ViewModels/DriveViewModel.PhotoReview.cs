// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using DADrive.Ipc;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DADrive.App.ViewModels;

public sealed record TimelineRow(string? Heading, DriveItemViewModel[] Photos);

public sealed partial class DriveViewModel
{
    // Only one page of tiles is realised. The ordinary list keeps its virtualising panel.
    private const int PageSize = 24;
    private CancellationTokenSource? _filtering;
    private IReadOnlyList<DriveItemViewModel>? _matches;
    private int _page;
    private bool _resetting;
    private bool _gallery;
    private string? _photoLocation;

    public IReadOnlyList<string> PhotoViews { get; } = ["All media", "Pictures", "Videos", "RAW", "RAW + JPEG", "Possible duplicates"];

    [ObservableProperty]
    public partial int PhotoView { get; set; }

    [ObservableProperty]
    public partial string? PhotoSearch { get; set; }

    [ObservableProperty]
    public partial bool FindingPhotos { get; private set; }

    partial void OnPhotoViewChanged(int value) => RefreshPhotoView();
    partial void OnPhotoSearchChanged(string? value) => RefreshPhotoView(debounce: true);

    public IReadOnlyList<DriveItemViewModel> VisibleItems => _matches ?? Items;
    public IReadOnlyList<DriveItemViewModel>? ListItems => ShowingList ? VisibleItems : null;
    private bool _timeline;
    public bool ShowingTimeline => _timeline && InPhotoList;
    public string TimelineLabel => ShowingTimeline ? "List" : "Timeline";
    public bool ShowingList => !ShowingTimeline && !ShowingGallery;
    public bool Reviewing => PhotoView is 4 or 5;
    public IReadOnlyList<TimelineRow> Rows { get; private set; } = [];

    [RelayCommand]
    private void Timeline()
    {
        if (!InPhotoList || IsLoading) return;
        _timeline = !_timeline;
        _gallery = false;
        ShowPage(0);
    }

    private static List<TimelineRow> TimelineRows(IReadOnlyList<DriveItemViewModel> items)
    {
        var rows = new List<TimelineRow>();
        (string? Group, DateTime? Date) last = default;
        for (var start = 0; start < items.Count;)
        {
            var key = Day(items[start]);
            var heading = start > 0 && last == key ? null
                : key.Group ?? key.Date?.ToString("D", CultureInfo.CurrentCulture) ?? "Undated";
            var end = start + 1;
            while (end < items.Count && end - start < 4 && Day(items[end]) == key) end++;
            var row = new DriveItemViewModel[end - start];
            for (var i = 0; i < row.Length; i++) row[i] = items[start + i];
            rows.Add(new TimelineRow(heading, row));
            start = end;
            last = key;
        }
        return rows;

        static (string? Group, DateTime? Date) Day(DriveItemViewModel item) =>
            item.ReviewGroup is { } group ? (group, null) : (null, item.Info.ModifiedUtc?.ToLocalTime().Date);
    }

    [RelayCommand]
    private void SelectGroup()
    {
        if (Selected?.ReviewGroup is not { } group) { Report("Select one member of a group first."); return; }
        var members = VisibleItems.Where(i => i.ReviewGroup == group).ToList();
        if (PhotoTiles is { } tiles && members.Any(i => !tiles.Contains(i)))
        {
            Report("This group crosses pages. Switch to Timeline or List to select the whole group.");
            return;
        }
        SetSelection(members);
    }

    [RelayCommand]
    private async Task ComparePhotosAsync()
    {
        var photos = Selection.ToList();
        if (photos.Count is < 2 or > 20) { Report("Select 2 to 20 photos to verify."); return; }
        // A transfer of its own: it shows how far it is, can be stopped, and says what it found when it ends.
        if (await TryAsync(() => Service.CallAsync<int>(Methods.ComparePhotos, photos.Select(p => p.Info.Id).ToArray(), ChangeLimit)))
            Report($"Reading the {photos.Count} originals to compare them. Its line among the transfers shows how far it is, and what it found.");
    }
    public IReadOnlyList<DriveItemViewModel>? PhotoTiles => ShowingGallery ? [.. VisibleItems.Skip(_page * PageSize).Take(PageSize)] : null;
    public bool ShowingGallery => _gallery && InPhotoList;
    public string SwitchLayout => ShowingGallery ? "List" : "Gallery";
    public bool HasOlderPage => (_page + 1) * PageSize < VisibleItems.Count;
    public bool HasNewerPage => _page > 0;
    public bool ShowsPages => ShowingGallery && VisibleItems.Count > PageSize;
    public string PhotoCount => FindingPhotos ? "Searching…" : IsLoading ? "" :
        (ShowsPages ? $"{_page * PageSize + 1:N0}–{Math.Min((_page + 1) * PageSize, VisibleItems.Count):N0} of {VisibleItems.Count:N0}"
            : VisibleItems.Count == 0 && Items.Count > 0 ? "No matches" : $"{VisibleItems.Count:N0} shown")
        + (_listedWhole ? "" : " · partial list");
    public string? ReviewNote => PhotoView switch
    {
        4 => "Same filename stem and capture day. Select one image and choose Select group to work with the pair.",
        5 => "Same size and signed checksum. Verify originals reads each selected file to compare SHA-256 checksums.",
        _ => null,
    };

    private void ResetPhotoView(string? location = null)
    {
        if (!IsPhotosPage) return;
        _filtering?.Cancel();
        _filtering = null;
        // Preserve the review when a favourite, album change or refresh reloads this location.
        // Leave no search text, photos or layout choice behind on sign-out.
        if (location is null || location != _photoLocation)
        {
            _resetting = true;
            PhotoView = 0;
            PhotoSearch = null;
            _resetting = false;
        }
        _photoLocation = location;
        if (location is null) _gallery = _timeline = false;
        FindingPhotos = false;
        _matches = InPhotoList && location is not null && (_gallery || PhotoView > 0 || !string.IsNullOrWhiteSpace(PhotoSearch)) ? [] : null;
        ShowPage(0);
    }

    [RelayCommand]
    private void ToggleGallery()
    {
        if (!InPhotoList || IsLoading) return;
        _timeline = false;
        _gallery = !_gallery;
        ShowPage(0);
    }

    [RelayCommand]
    private void NextPhotoPage()
    {
        if (HasOlderPage) ShowPage(_page + 1);
    }

    [RelayCommand]
    private void PreviousPhotoPage()
    {
        if (HasNewerPage) ShowPage(_page - 1);
    }

    private void ShowPage(int page)
    {
        // Buttons must never keep acting on selections hidden by a filter or a page change.
        SetSelection([]);
        _page = page;
        Rows = ShowingTimeline ? TimelineRows(VisibleItems) : [];
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(ShowingTimeline));
        OnPropertyChanged(nameof(TimelineLabel));
        OnPropertyChanged(nameof(ShowingList));
        OnPropertyChanged(nameof(Reviewing));
        foreach (var name in (string[])[nameof(ShowingGallery), nameof(SwitchLayout), nameof(ListItems), nameof(PhotoTiles),
            nameof(PhotoCount), nameof(ShowsPages), nameof(HasNewerPage), nameof(HasOlderPage), nameof(ReviewNote)])
        {
            OnPropertyChanged(name);
        }
    }

    private async void RefreshPhotoView(bool debounce = false)
    {
        if (_resetting || !InPhotoList || IsLoading) return;
        _filtering?.Cancel();
        using var request = _filtering = new CancellationTokenSource();
        var view = PhotoView;
        var query = PhotoSearch?.Trim() ?? "";
        try
        {
            if (view <= 0 && query.Length == 0)
            {
                _matches = null;
                return;
            }

            FindingPhotos = true;
            _matches = [];
            ShowPage(0);
            if (debounce) await Task.Delay(150, request.Token);
            var snapshot = Items.ToArray();
            var matches = await Task.Run(() => FindPhotos(snapshot, view, query, request.Token), request.Token);
            if (!request.IsCancellationRequested) _matches = matches;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (_filtering == request)
            {
                _filtering = null;
                FindingPhotos = false;
                ShowPage(0);
            }
        }
    }

    internal static IReadOnlyList<DriveItemViewModel> FindPhotos(DriveItemViewModel[] source, int view, string query, CancellationToken token)
    {
        bool Matches(DriveItemViewModel item)
        {
            token.ThrowIfCancellationRequested();
            if (query.Length == 0 || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (item.Info.ModifiedUtc is not { } date || query.Length > 10) return false;
            Span<char> day = stackalloc char[10];
            return date.ToLocalTime().TryFormat(day, out var length, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                && day[..length].Contains(query, StringComparison.Ordinal);
        }

        if (view is not (4 or 5))
        {
            return [.. source.Where(item => Matches(item) && view switch
            {
                1 => item.IsPicture,
                2 => item.MayHaveThumbnail && !item.IsPicture,
                3 => item.IsRaw,
                _ => true,
            })];
        }

        // Match a query against the whole group. Searching for the original name also finds renamed copies.
        // Most photos have no partner. Only allocate a group list on the second match.
        var groups = new Dictionary<(string Key, long? SizeOrDay), (DriveItemViewModel First, List<DriveItemViewModel>? Members)>();
        foreach (var item in source)
        {
            token.ThrowIfCancellationRequested();
            if (item.IsHeld || item.IsFolder || !item.MayHaveThumbnail) continue;
            if (view == 4)
            {
                if (item.Info.ModifiedUtc is null || (!item.IsRaw && System.IO.Path.GetExtension(item.Name).ToLowerInvariant() is not (".jpg" or ".jpeg"))) continue;
                var stem = System.IO.Path.GetFileNameWithoutExtension(item.Name);
                if (stem.Length > 0) Add((stem.ToUpperInvariant(), item.Info.ModifiedUtc.Value.ToLocalTime().Date.Ticks), item);
            }
            else if (item.Info is { PhotoMatch: { Length: > 0 } key, Size: > 0 }) Add((key, item.Info.Size), item);
        }

        var found = new List<DriveItemViewModel>();
        var number = 0;
        foreach (var (_, group) in groups.Values)
        {
            token.ThrowIfCancellationRequested();
            if (group is null || !group.Any(Matches)) continue;
            if (view == 4 && (!group.Any(i => i.IsRaw) || !group.Any(i => !i.IsRaw))) continue;
            var label = $"Group {++number:N0}";
            foreach (var item in group)
            {
                token.ThrowIfCancellationRequested();
                found.Add(new DriveItemViewModel(item.Info) { ReviewGroup = label });
            }
        }
        return found;

        void Add((string, long?) key, DriveItemViewModel item)
        {
            if (!groups.TryGetValue(key, out var group)) groups[key] = (item, null);
            else if (group.Members is null) groups[key] = (group.First, [group.First, item]);
            else group.Members.Add(item);
        }
    }
}
