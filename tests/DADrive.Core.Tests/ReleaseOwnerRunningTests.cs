// SPDX-License-Identifier: GPL-3.0-or-later
// From the review of 8daf93c (docs/review-2026-12-18-8daf93c.md): its diagnostic tests, kept as regression tests.

using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class ReleaseOwnerRunningTests : ChangeRecordsSyncBase
{
    private protected override Sync.RecordsTimings Timings => Quick with { ReReadInterval = TimeSpan.FromMilliseconds(200) };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_pausing_the_owning_folder_stops_the_count(bool pauseOwner)
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var lifetime = a;
        var owner = a.GetState().Folders.Single().Id;
        var side = Directory.CreateDirectory(A.Folder.Combine("Side")).FullName;
        var sideId = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Side", Ct);
        var other = (await a.AddFolderAsync(side, sideId, "Side", Ct)).Id;
        await A.WaitUntilAsync(() => a.GetState().Folders.All(f => f.Status == FolderStatus.UpToDate), "both folders running");
        using var key = A.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, remote, "scan.pdf", "scan"u8.ToArray(), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChanges.Any(h => h.Id == planted.Id), "held");
        var paused = pauseOwner ? owner : other;
        await a.SetFolderPausedAsync(paused, true, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single(f => f.Id == paused).Status == FolderStatus.Paused, "paused");
        bool Notice(int id) => a.GetState().Folders.Single(f => f.Id == id).NotSynced?.Contains("Compare with the Drive", StringComparison.Ordinal) == true;
        a.ReleaseTriedFor = TimeSpan.Zero;
        var asked = 0;
        A.Proton.AnswerWith = request =>
        {
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith("/links/" + planted.Id, StringComparison.Ordinal)) return null;
            Interlocked.Increment(ref asked);
            return new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"Code":2000,"Error":"not now"}""", Encoding.UTF8, "application/json"),
            };
        };
        await a.AcceptHeldChangeAsync(planted.Id, a.GetState().Records!.HeldChanges.Single(h => h.Id == planted.Id).Token, Ct);
        await A.WaitUntilAsync(() => Volatile.Read(ref asked) >= 20 || Notice(owner) || Notice(other), "20 answers or comparison notice");
        Assert.False(Notice(other));
        Assert.Equal(!pauseOwner, Notice(owner));
        Assert.Equal(1, a.PendingReleaseCount);
        A.Proton.AnswerWith = null;
        if (pauseOwner) await a.SetFolderPausedAsync(owner, false, Ct);
        else a.CompareWithDrive(owner);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "scan.pdf")) && a.PendingReleaseCount == 0, "accepted change arrived");
    }
}
