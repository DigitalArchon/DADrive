// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// An accepted change in a Computer folder is passed on through the Computer's share, which Proton is asked for. An
/// answer that says nothing of the share (an error, no share named) leaves the change waiting, and it goes on once
/// Proton answers: taken for "not there", it was dropped for good while every status said up to date (review of
/// 18dedea, finding 3, whose test this is).
/// </summary>
public sealed class ComputerReleaseTests : ChangeRecordsSyncBase
{
    // The change waiting is passed on at the next regular go (five minutes as it ships): here, at once.
    private protected override Sync.RecordsTimings Timings => Quick with { ReReadInterval = TimeSpan.FromMilliseconds(500) };

    [Theory]
    [InlineData(0)]
    [InlineData(422)]
    [InlineData(200)]
    public async Task An_accepted_change_in_a_Computer_folder_waits_out_an_unclear_share_answer(int fault)
    {
        // The Computer is known after restart. Its nested files have to be routed individually.
        var local = Directory.CreateDirectory(A.Folder.Combine("Sync")).FullName;
        string nested;
        await using (var service = await A.StartServiceAsync())
        {
            var device = await service.RegisterComputerAsync("Desk", Ct);
            var remote = await service.CreateDriveFolderAsync(device, "Projects", Ct);
            Directory.CreateDirectory(Path.Combine(local, "nested"));
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "nested", "entry.txt"), "hello");
            await service.AddFolderAsync(local, remote, "Projects", Ct);
            await A.WaitUntilAsync(async () => service.GetState().Status == OverallStatus.UpToDate
                && (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "nested"), "the Computer's folder synced");
            nested = (await service.DriveItemOfPathAsync(Path.Combine(local, "nested", "entry.txt"), Ct)).FolderId;
            await service.CreateCodeAsync(Ct);
            await service.StartRecordsAsync(Ct);
            await A.WaitUntilAsync(() => service.GetState().Records is { On: true, Busy: false }, "the starting point read");
            await A.WaitUntilAsync(async () => (await RecordFilesAsync(service)).Count == 2, "record files on Drive");
        }

        await using var a = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate && a.GetState().Records is { On: true, Busy: false }, "up to date after restart");
        using var key = A.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, nested, "Invoice.pdf", Encoding.UTF8.GetBytes("on Drive"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChanges.Any(h => h.Id == planted.Id), "new file held by records");
        var copy = Path.Combine(local, "nested", "Invoice.pdf");
        Assert.False(File.Exists(copy));
        int asked = 0;
        A.Proton.AnswerWith = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/" + planted.Id + "/context", StringComparison.Ordinal)) return null;
            Interlocked.Increment(ref asked);
            return fault == 0 ? null : new HttpResponseMessage((System.Net.HttpStatusCode)fault)
            {
                Content = new StringContent(fault == 200 ? """{"Code":1000}""" : """{"Code":2000,"Error":"not now"}""", Encoding.UTF8, "application/json"),
            };
        };
        await a.AcceptHeldChangeAsync(planted.Id, a.GetState().Records!.HeldChanges.Single(h => h.Id == planted.Id).Token, Ct);
        await A.WaitUntilAsync(() => Volatile.Read(ref asked) > 0 || File.Exists(copy), "share lookup or file");
        if (fault != 0)
        {
            await A.WaitUntilAsync(() => Volatile.Read(ref asked) > 1, "the release retried");
            Assert.Equal(1, a.PendingReleaseCount);
            Assert.Equal(FolderStatus.Syncing, a.GetState().Folders.Single().Status);
            Assert.NotEqual(OverallStatus.UpToDate, a.GetState().Status);
        }
                A.Proton.AnswerWith = null;
        await FeedWentOnAsync();
        await FeedWentOnAsync();
        // Give the feed a chance to deliver the file again before testing manual recovery.
                a.SyncNow();
        await FeedWentOnAsync();

        // Then the file, or the folder said up to date without it: what the fault looked like. A download still on its
        // way is not a dropped change while the folder says it is syncing; a snapshot here took it for one on a busy lab
        // machine (Omarchy, release run of 19 December; brought about on purpose by slowing the file's download 8 s).
        await A.WaitUntilAsync(
            () => File.Exists(copy) || (a.PendingReleaseCount == 0 && a.GetState().Records!.HeldChangeCount == 0 && a.GetState().Status == OverallStatus.UpToDate),
            "the file, or the Computer up to date without it");
        var s = a.GetState();
        if (!File.Exists(copy))
        {
            // Even successful manual recovery must fail this test. The status was already wrong.
            a.CompareWithDrive(s.Folders.Single().Id);
            await A.WaitUntilAsync(() => File.Exists(copy) || A.Log.Lines.Any(l => l.Contains("compared with the Drive in", StringComparison.Ordinal)), "explicit comparison ended");
            await FeedWentOnAsync();
            Assert.Fail($"After Sync now, context={fault}, asked={asked}, pending=0, held=0, status={s.Status}, folder={s.Folders.Single().Status}. " +
                $"After Compare, file={File.Exists(copy)}, content={(File.Exists(copy) ? File.ReadAllText(copy) : "")}, held={a.GetState().Records!.HeldChangeCount}");
        }
        await A.WaitUntilAsync(() => File.Exists(copy), "accepted file synced");
        Assert.Equal("on Drive", File.ReadAllText(copy));
        await A.WaitUntilAsync(() => a.PendingReleaseCount == 0 && a.GetState().Status == OverallStatus.UpToDate, "the Computer up to date");
    }
}
