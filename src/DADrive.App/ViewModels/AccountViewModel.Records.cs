// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>Change records, on the Account page: turning them on or joining, the code, and the changes held.</summary>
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

    /// <summary>The code while it is shown; empty otherwise. It is never kept by the app longer than it is shown.</summary>
    [ObservableProperty]
    public partial string RecordsCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsShowingRecordsCode { get; set; }

    [ObservableProperty]
    public partial bool IsJoiningRecords { get; set; }

    /// <summary>The code as the user types it to join.</summary>
    [ObservableProperty]
    public partial string JoinCode { get; set; } = string.Empty;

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

    private void UpdateRecords(RecordsInfo? records)
    {
        RecordsAvailable = records?.Available == true;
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
        var rows = held.Select(HeldChangeRow.From).ToList();
        if (!rows.SequenceEqual(HeldChanges))
        {
            HeldChanges.Clear();
            foreach (var row in rows)
            {
                HeldChanges.Add(row);
            }
        }

        HasHeldChanges = HeldChanges.Count > 0;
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
            await TryAsync(async () =>
            {
                var answer = await Service.CallAsync<RecordsCodeAnswer>(Methods.StartRecords, timeout: RecordsSetUpLimit);
                RecordsCode = answer?.Code ?? string.Empty;
                IsShowingRecordsCode = RecordsCode.Length > 0;
            });
        }
        finally
        {
            IsSettingUpRecords = false;
        }
    }

    [RelayCommand]
    private void StartJoiningRecords()
    {
        JoinCode = string.Empty;
        IsJoiningRecords = true;
    }

    [RelayCommand]
    private void CancelJoiningRecords()
    {
        JoinCode = string.Empty;
        IsJoiningRecords = false;
    }

    [RelayCommand]
    private async Task JoinRecordsAsync()
    {
        var code = JoinCode;
        IsSettingUpRecords = true;
        try
        {
            if (await TryAsync(() => Service.CallAsync(Methods.JoinRecords, new RecordsCodeRequest(code), RecordsSetUpLimit)))
            {
                JoinCode = string.Empty;
                IsJoiningRecords = false;
            }
        }
        finally
        {
            IsSettingUpRecords = false;
        }
    }

    [RelayCommand]
    private Task ShowRecordsCodeAsync() => TryAsync(async () =>
    {
        var answer = await Service.CallAsync<RecordsCodeAnswer>(Methods.ShowRecordsCode);
        RecordsCode = answer?.Code ?? string.Empty;
        IsShowingRecordsCode = RecordsCode.Length > 0;
    });

    [RelayCommand]
    private void HideRecordsCode()
    {
        RecordsCode = string.Empty;
        IsShowingRecordsCode = false;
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
            HideRecordsCode();
        }
    }

    [RelayCommand]
    private Task AcceptChangeAsync(HeldChangeRow row) => TryAsync(() => Service.CallAsync(Methods.AcceptHeldChange, new HeldChangeRequest(row.Id, row.Token)));

    // Exactly the changes listed here, each as it is listed: one that has changed since, or is not listed, stays held.
    [RelayCommand]
    private Task AcceptAllChangesAsync() => TryAsync(() => Service.CallAsync(
        Methods.AcceptHeldChanges,
        new HeldChangesRequest([.. HeldChanges.Select(c => new HeldChangeRequest(c.Id, c.Token))])));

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
