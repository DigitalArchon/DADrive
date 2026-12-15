// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

public sealed record SearchHit(DriveItemInfo Item)
{
    public string Label => DisplayText.Safe(Item.Name);
    public string Location => string.Join(" / ", Item.SearchPath!.Select(p => DisplayText.Safe(p.Name)));
}

public sealed partial class DriveViewModel
{
    [ObservableProperty] public partial string SearchName { get; set; } = "";
    [ObservableProperty] public partial string SearchStatus { get; set; } = "";
    [ObservableProperty] public partial bool SearchOpen { get; set; }
    [ObservableProperty] public partial bool Searching { get; set; }
    [ObservableProperty] public partial string ComputerName { get; set; } = "";
    public ObservableCollection<SearchHit> Results { get; } = [];
    public bool InComputers => Path.Count > 0 && Path[0].Id == Methods.Computers;
    public bool AtComputers => CurrentId == Methods.Computers;
    private CancellationTokenSource? _search;

    [RelayCommand]
    private async Task ShowComputersAsync()
    {
        if (IsDeleting || Path.Count == 0) return;
        CancelMode();
        InTrash = false;
        if (!AwayFromMyFiles) _ownPath = [.. Path];
        Path.Clear();
        Path.Add(new Crumb(Methods.Computers, "Computers"));
        await LoadAsync();
    }

    [RelayCommand]
    private async Task RegisterComputerAsync()
    {
        var name = ComputerName.Trim();
        if (!AtComputers || name.Length == 0) return;
        if (await TryAsync(() => Service.CallAsync<string>(Methods.RegisterComputer, new RemoteIdRequest(name), ChangeLimit)) && AtComputers)
        {
            ComputerName = "";
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        var query = SearchName.Trim();
        if (query.Length == 0) return;
        CloseSearch();
        SearchName = query;
        using var session = _search = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        SearchOpen = Searching = true;
        SearchStatus = "Searching Drive…";
        try
        {
            var problem = await DriveListing.SearchAsync(Service, query, items =>
            {
                if (_search != session) return;
                foreach (var hit in items)
                    if (hit.SearchPath is { Length: > 0 }) Results.Add(new(hit));
            }, session.Token, scanned =>
            {
                if (_search == session) SearchStatus = $"Searching Drive… {scanned:N0} checked, {Results.Count:N0} matches";
            });
            if (_search == session) SearchStatus = problem ?? $"{Results.Count:N0} matches";
        }
        catch (OperationCanceledException) { if (_search == session) SearchStatus = "Search stopped. Results may be incomplete."; }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            if (_search == session) SearchStatus = ex.Message;
        }
        finally
        {
            if (_search == session) { _search = null; Searching = false; }
        }
    }

    [RelayCommand]
    private void CloseSearch()
    {
        _search?.Cancel();
        _search = null;
        Searching = SearchOpen = false;
        SearchName = SearchStatus = "";
        Results.Clear();
    }

    [RelayCommand]
    private async Task LocateAsync(SearchHit hit)
    {
        if (IsDeleting || !Results.Contains(hit) || hit.Item.SearchPath is not { Length: > 0 } trail) return;
        CloseSearch();
        CancelMode();
        if (!AwayFromMyFiles) _ownPath = [.. Path];
        InTrash = false;
        Path.Clear();
        foreach (var part in trail) Path.Add(new Crumb(part.Id, part.Name));
        if (await LoadAsync() && CurrentId == trail[^1].Id)
        {
            Selected = Items.FirstOrDefault(i => i.Info.Id == hit.Item.Id);
            if (Selected is null) Report("This item moved or is no longer available.");
        }
    }
}
