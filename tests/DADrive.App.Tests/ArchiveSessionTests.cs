// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.App.Tests;

public sealed class ArchiveSessionTests
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly FolderInfo Locked = new(40, "/example/tax", "archive-40", "Tax papers", true, FolderStatus.Paused, null, Encrypted: true, Archive: new ArchiveInfo(Now, Now, ArchiveEncryption.OwnCode, false, false, true));

    [Fact]
    public Task A_declined_removal_can_be_reviewed_from_the_archive_card() => Headless.RunAsync(async () =>
    {
        var running = Locked with { Paused = false, Declined = 1, Status = FolderStatus.Syncing };
        var service = new FakeService
        {
            State = FakeService.Busy() with
            {
                Folders = [],
                Archives = [running],
                HeldFolderRemovals = [new HeldFolderRemovalInfo("gone", "Removed folder", Now, FolderId: running.Id)]
            }
        };
        var (_, model) = Headless.Open(service);
        Assert.Contains(model.Banners, b => b.Message.Contains("Tax papers", StringComparison.Ordinal));
        var card = Assert.Single(model.Archive.Archives);
        Assert.True(card.HasDeclined);
        Assert.True(card.HasProblem);
        await card.AskAgainCommand.ExecuteAsync(null);
        Assert.Contains(service.Calls, c => c.Method == Methods.AskAgain && c.Parameters is FolderIdRequest { FolderId: 40 });
    });

    [Fact]
    public Task Sign_out_discards_code_on_recovery_sheet() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() with { Folders = [] } };
        var (_, m) = Headless.Open(service);
        var page = m.Archive;
        m.SelectedPage = page;
        page.StartMakingCommand.Execute(null);
        page.LocalPath = "/example/tax";
        page.IsOwnCode = true;
        page.ForgetsKey = true;
        page.KeptOwnCode = true;
        await ArchiveScreenTests.UntilAsync(() => page.CanStart, "archive setup ready");
        var secret = page.GeneratedCode;
        await page.StartCommand.ExecuteAsync(null);
        var signedIn = service.State! with { Archives = [Locked] };
        service.Set(signedIn);
        Headless.Settle();
        await page.Archives.Single().ShowSheetCommand.ExecuteAsync(null);
        Assert.True(page.Archives.Single().SheetText.Contains(secret, StringComparison.Ordinal));
        page.Archives.Single().CancelModeCommand.Execute(null);
        service.Set(signedIn with { Account = signedIn.Account with { SignedIn = false } });
        Headless.Settle();
        Assert.False(m.IsSignedIn);
        service.Set(signedIn);
        Headless.Settle();
        await page.Archives.Single().ShowSheetCommand.ExecuteAsync(null);
        Assert.False(page.Archives.Single().SheetText.Contains(secret, StringComparison.Ordinal), "After sign-out and sign-in, the sheet still reveals the entire generated code.");
    });

    [Fact]
    public Task First_use_of_account_code_still_asks_to_back_it_up() => Headless.RunAsync(() =>
    {
        var service = new FakeService { State = FakeService.Busy() with { Folders = [], Archives = [Locked], Code = new CodeInfo(true, true, "K7QP", null) } };
        var (_, m) = Headless.Open(service);
        var page = m.Archive;
        m.SelectedPage = page;
        page.StartMakingCommand.Execute(null);
        page.IsDriveCode = true;
        Assert.True(page.AsksKeptDriveCode);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Changed_secret_requires_renewed_confirmation() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() with { Folders = [] } };
        var (_, m) = Headless.Open(service);
        var page = m.Archive;
        m.SelectedPage = page;
        page.StartMakingCommand.Execute(null);
        page.LocalPath = "/example/tax";
        page.IsOwnCode = true;
        page.ChoosesPassphrase = true;
        page.Passphrase = page.PassphraseAgain = "pVgXwn94Jq8ZrLaF6shECuT2W";
        page.KeptOwnCode = true;
        await ArchiveScreenTests.UntilAsync(() => page.CanStart, "archive setup ready");
        page.MakesCode = true;
        Assert.False(page.CanStart, "Switching to a different generated code leaves the old confirmation accepted.");
    });
}
