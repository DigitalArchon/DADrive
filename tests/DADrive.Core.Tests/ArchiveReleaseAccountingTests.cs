// SPDX-License-Identifier: GPL-3.0-or-later
// From the review of ec1169c (docs/review-2026-12-17-ec1169c.md): its diagnostic tests, kept as regression tests.

using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class ArchiveReleaseAccountingTests : ChangeRecordsSyncBase
{
    private protected override Sync.RecordsTimings Timings => Quick with { ReReadInterval = TimeSpan.FromMilliseconds(200) };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_completed_archive_does_not_prevent_the_comparison_notice(bool archive)
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var lifetime = a;
        if (archive)
        {
            var source = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(source, "kept.txt"), "archived");
            await a.ArchiveFolderAsync(new ArchiveRequest(source, "Box", ArchiveEncryption.None), Ct);
            await A.WaitUntilAsync(() => a.GetState().Archives!.Single().Paused, "archive done");
        }
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Status == FolderStatus.UpToDate, "idle before external upload");
        using var key = A.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, remote, "scan.pdf", "scan"u8.ToArray(), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChanges.Any(h => h.Id == planted.Id), "held");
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
        await A.WaitUntilAsync(() => Volatile.Read(ref asked) >= 20 ||
            a.GetState().Folders.Single().NotSynced?.Contains("Compare with the Drive", StringComparison.Ordinal) == true, "20 answers or comparison notice");
        var state = a.GetState();
        var card = state.Folders.Single();
        var count = a.PendingReleaseCount;
        A.Proton.AnswerWith = null;
        a.CompareWithDrive(card.Id);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "scan.pdf")) && a.PendingReleaseCount == 0, "accepted change arrived");
        Assert.True(card.NotSynced?.Contains("Compare with the Drive", StringComparison.Ordinal) == true,
            $"answers={asked} pending={count} state={card.Status} notice={card.NotSynced} archive={state.Archives?.FirstOrDefault()?.Status}");
    }
}
