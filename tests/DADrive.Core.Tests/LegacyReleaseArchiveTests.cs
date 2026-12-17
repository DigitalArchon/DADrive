// SPDX-License-Identifier: GPL-3.0-or-later
// From the review of ec1169c (docs/review-2026-12-17-ec1169c.md): its diagnostic tests, kept as regression tests.

using System.Text;
using DADrive.Ipc;
using DADrive.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;

namespace DADrive.Core.Tests;

public sealed class LegacyReleaseArchiveTests : ChangeRecordsSyncBase
{
    private protected override Sync.RecordsTimings Timings => Quick with { ReReadInterval = TimeSpan.FromMilliseconds(200) };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pending_sync_change_does_not_hold_an_unrelated_archive_open(bool legacy)
    {
        var (a, _, remote) = await FirstComputerAsync();
        await using (a)
        {
            using var key = A.Proton.UnlockedAddressKey();
            var planted = ServerCrypto.PlantFile(Server, remote, "scan.pdf", "scan"u8.ToArray(), key, FakeProton.Email);
            await A.WaitUntilAsync(() => a.GetState().Records!.HeldChanges.Any(h => h.Id == planted.Id), "held");
            A.Proton.AnswerWith = request =>
                request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/links/" + planted.Id, StringComparison.Ordinal)
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent("""{"Code":2000,"Error":"not now"}""", Encoding.UTF8, "application/json"),
                    }
                    : null;
            await a.AcceptHeldChangeAsync(planted.Id, a.GetState().Records!.HeldChanges.Single(h => h.Id == planted.Id).Token, Ct);
            Assert.Equal(1, a.PendingReleaseCount);
        }
        if (legacy)
        {
            var vault = await SecretVault.OpenAsync(A.Keyring, A.Paths.VaultDirectory, NullLogger.Instance, Ct);
            var saved = vault.Read("records-state")!;
            Assert.Equal(3, saved[0]);
            var earlier = saved[..^sizeof(int)];
            earlier[0] = 2;
            vault.Write("records-state", earlier);
        }

        await using var b = await A.StartServiceAsync(signIn: false, before: s => s.ReleaseTriedFor = TimeSpan.Zero);
        await A.WaitUntilAsync(() => b.GetState().Folders.Single().NotSynced?.Contains("Compare with the Drive", StringComparison.Ordinal) == true
            || b.PendingReleaseCount == 0, "sync folder comparison notice");
        Assert.Equal(1, b.PendingReleaseCount);
        var source = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(source, "kept.txt"), "archived");
        var archive = await b.ArchiveFolderAsync(new ArchiveRequest(source, "Box", ArchiveEncryption.None), Ct);
        FolderInfo Card() => b.GetState().Archives!.Single();
        await A.WaitUntilAsync(async () => (await b.ListDriveAsync(archive.RemoteFolderId, Ct)).Any(i => i.Name == "kept.txt")
            && (Card().Paused || b.EngineOf(archive.Id) is { Status: SyncStatus.Idle, IsScanning: false, LeftWhenIdle: false }), "archive upload and idle");
        await FeedWentOnAsync();
        var before = Card();
        var blocked = b.PendingReleaseCount;
        A.Proton.AnswerWith = null;
        b.CompareWithDrive(b.GetState().Folders.Single().Id);
        await A.WaitUntilAsync(() => b.PendingReleaseCount == 0 && Card().Paused, "sync comparison releases archive");
        Assert.True(before.Paused, $"pending={blocked} archive={before.Status} notice={before.NotSynced} done={before.Archive!.DoneUtc} afterComparison={Card().Status}");
    }
}
