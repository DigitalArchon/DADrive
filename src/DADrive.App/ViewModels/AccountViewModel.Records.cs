// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>Change records, on the Account page: turning them on or joining, and the changes held.</summary>
public sealed partial class AccountViewModel
{
    /// <summary>How long turning on or joining may take: the records on the Drive are read first.</summary>
    private static readonly TimeSpan RecordsSetUpLimit = TimeSpan.FromSeconds(60);

    [ObservableProperty]
    public partial bool RecordsAvailable { get; set; }

    [ObservableProperty]
    public partial bool RecordsOn { get; set; }

    /// <summary>What change records are doing now, in words.</summary>
    [ObservableProperty]
    public partial string RecordsStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RecordsProblem { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsConfirmingRecordsOff { get; set; }

    [ObservableProperty]
    public partial bool IsSettingUpRecords { get; set; }

    [ObservableProperty]
    public partial bool HasHeldChanges { get; set; }

    [ObservableProperty]
    public partial string MoreHeldChangesText { get; set; } = string.Empty;

    /// <summary>Changes in the sync folders that no DA Drive of the user's made: held until accepted.</summary>
    public ObservableCollection<HeldChangeRow> HeldChanges { get; } = [];

    /// <summary>Change records can be turned on or joined: they are off, and this computer has the code they are locked with.</summary>
    [ObservableProperty]
    public partial bool CanTurnOnRecords { get; set; }

    /// <summary>Change records could be used here, but the code has to be made or pasted first.</summary>
    [ObservableProperty]
    public partial bool RecordsNeedCode { get; set; }

    private void UpdateRecords(RecordsInfo? records, CodeInfo? code)
    {
        RecordsAvailable = records?.Available == true;
        CanTurnOnRecords = RecordsAvailable && records?.On != true && code?.Held == true;
        RecordsNeedCode = RecordsAvailable && records?.On != true && code?.Held != true;
        RecordsOn = records?.On == true;
        RecordsProblem = records?.Problem ?? string.Empty;
        RecordsStatus = DescribeRecords(records);
        if (!RecordsOn)
        {
            IsConfirmingRecordsOff = false;
        }

        var held = records?.HeldChanges ?? [];
        var count = Math.Max(records?.HeldChangeCount ?? 0, held.Count);
        MoreHeldChangesText = count > held.Count ? $"And {count - held.Count} more, not listed here." : string.Empty;
        // Row by row: one that has not changed stays where it is, with its button. (The list was emptied and filled
        // again at any difference, each time with new buttons under the pointer.)
        var rows = held.Select(HeldChangeRow.From).ToList();
        if (!rows.SequenceEqual(HeldChanges))
        {
            var was = HeldChanges.ToList();
            ListSync.Update(HeldChanges, rows, row => row, row => row);
            if (rows.Count < was.Count || !rows.Take(was.Count).SequenceEqual(was))
            {
                // Rows went, so those below moved up: a click meant for the one that went must not land on its neighbour.
                _heldChangesMovedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }

        HasHeldChanges = HeldChanges.Count > 0;
        if (!HasHeldChanges)
        {
            IsConfirmingAcceptAll = false;
        }

        OnPropertyChanged(nameof(AcceptAllQuestion));
    }

    internal static string DescribeRecords(RecordsInfo? records)
    {
        if (records is not { On: true })
        {
            return records?.Available == false
                ? "Not available here: change records need a Proton account and the desktop keyring."
                : "Off.";
        }

        if (records.Busy)
        {
            return records.Progress ?? "Reading what is in your sync folders on the Drive. Until that is done, changes there are not checked.";
        }

        var others = records.OtherComputers switch
        {
            [] => "No other computer has kept records yet.",
            var list => "Your other computers: " + string.Join(", ", list.Select(c =>
                $"{c.Name} (read {c.LastReadUtc.ToLocalTime().ToString("d MMM, HH:mm", CultureInfo.CurrentCulture)})")) + ".",
        };

        return $"On. This computer is {records.ComputerName}. {others}";
    }

    [RelayCommand]
    private async Task TurnOnRecordsAsync()
    {
        IsSettingUpRecords = true;
        try
        {
            await TryAsync(() => Service.CallAsync(Methods.StartRecords, timeout: RecordsSetUpLimit));
        }
        finally
        {
            IsSettingUpRecords = false;
        }
    }

    [RelayCommand]
    private async Task JoinRecordsAsync()
    {
        IsSettingUpRecords = true;
        try
        {
            await TryAsync(() => Service.CallAsync(Methods.JoinRecords, timeout: RecordsSetUpLimit));
        }
        finally
        {
            IsSettingUpRecords = false;
        }
    }

    [RelayCommand]
    private void AskToTurnOffRecords() => IsConfirmingRecordsOff = true;

    [RelayCommand]
    private void CancelTurnOffRecords() => IsConfirmingRecordsOff = false;

    [RelayCommand]
    private async Task TurnOffRecordsAsync()
    {
        if (await TryAsync(() => Service.CallAsync(Methods.StopRecords, timeout: RecordsSetUpLimit)))
        {
            IsConfirmingRecordsOff = false;
        }
    }

    private long _heldChangesMovedAt;

    /// <summary>
    /// For how long after rows of the list moved an "Accept" is not taken: when a change is accepted its row goes, and
    /// the next one moves up under the pointer. A second click (a slow double click, or one made because the row did
    /// not go at once) accepted that next change, which nobody had looked at: a change none of the user's computers made.
    /// </summary>
    internal TimeSpan HeldChangesSettle { get; set; } = TimeSpan.FromMilliseconds(800);

    [RelayCommand]
    private Task AcceptChangeAsync(HeldChangeRow row) =>
        _heldChangesMovedAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_heldChangesMovedAt) < HeldChangesSettle
            ? Task.CompletedTask
            : TryAsync(() => Service.CallAsync(Methods.AcceptHeldChange, new HeldChangeRequest(row.Id, row.Token)));

    /// <summary>"Accept all" is asked about first: it syncs up to a hundred changes none of the user's computers made.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingAcceptAll { get; set; }

    /// <summary>
    /// The changes the question is about: those listed when it was asked, each as it was then. A change held while
    /// the question is open is listed below it and is not among them: it was accepted unseen with the rest.
    /// </summary>
    private IReadOnlyList<HeldChangeRequest> _askedAbout = [];

    public string AcceptAllQuestion => (_askedAbout.Count == 1
        ? "Accept the one change that was listed here when you asked? It is synced to this computer, and your other computers then take it without asking."
        : $"Accept the {_askedAbout.Count:N0} changes that were listed here when you asked? Each is synced to this computer, and your other computers then take it without asking. None of your computers made them: look at them first.")
        + (HeldChanges.Count > _askedAbout.Count ? " Changes held since then are not among them, and stay held." : string.Empty);

    [RelayCommand]
    private void AskAcceptAll()
    {
        _askedAbout = [.. HeldChanges.Select(c => new HeldChangeRequest(c.Id, c.Token))];
        IsConfirmingAcceptAll = _askedAbout.Count > 0;
        OnPropertyChanged(nameof(AcceptAllQuestion));
    }

    [RelayCommand]
    private void CancelAcceptAll() => IsConfirmingAcceptAll = false;

    // Exactly the changes that were listed when the question was asked, each as it was listed then: one that has
    // changed since, or was held since, stays held (the service checks each against its token).
    [RelayCommand]
    private Task AcceptAllChangesAsync()
    {
        if (!IsConfirmingAcceptAll)
        {
            return Task.CompletedTask;
        }

        IsConfirmingAcceptAll = false;
        var asked = _askedAbout;
        _askedAbout = [];

        return TryAsync(() => Service.CallAsync(Methods.AcceptHeldChanges, new HeldChangesRequest([.. asked])));
    }

    [RelayCommand]
    private Task ReadRecordsNowAsync() => TryAsync(() => Service.CallAsync(Methods.ReadRecordsNow));
}

/// <summary>A held change as the Account page lists it.</summary>
public sealed record HeldChangeRow(string Id, int FolderId, string Title, string What, string Detail, string Token)
{
    public static HeldChangeRow From(HeldChangeInfo change)
    {
        var what = change.Change switch
        {
            "new" => "New on the Drive. No DA Drive of yours made it.",
            "changed" => "A new version on the Drive, or an earlier one put back. No DA Drive of yours made it.",
            "moved" => "Renamed or moved on the Drive, not by a DA Drive of yours.",
            "removed" => "Removed from the Drive, not by a DA Drive of yours. Your copy here is kept.",
            _ => "Its content on the Drive is not what your DA Drive recorded for it. Only something changing the Drive behind DA Drive's back does that.",
        };

        var since = change.SinceUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

        return new HeldChangeRow(change.Id, change.FolderId, change.Name, what, $"In {change.Folder}. Held since {since}.", change.Token);
    }
}
