// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Proton announced a change of the Drive's encryption model, after which older clients "will not interoperate". When
/// a sign of it, or of Proton asking for an update, is seen, syncing stops on this computer and the user is told to
/// update DA Drive; the hold lasts across restarts of the same build, and the user may sync on all the same.
/// </summary>
public sealed class ProtonChangeTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public void The_signs_are_read_from_answers_and_nothing_else_is_taken_for_one()
    {
        // Today's answers: armoured keys, a success code, no requirement headers.
        var watch = new ProtonChangeWatch();
        watch.LookAt(Encoding.UTF8.GetBytes("""{"Code":1000,"Links":[{"LinkID":"a","NodeKey":"-----BEGIN PGP PRIVATE KEY BLOCK-----\nxx","NodePassphrase":"-----BEGIN PGP MESSAGE-----"},{"LinkID":"b","NodeKey":null,"HybridFolderKey":null}]}"""));
        watch.LookAt(Encoding.UTF8.GetBytes("""{"Code":2501,"Error":"5003"}"""));
        watch.LookAt(Encoding.UTF8.GetBytes("""{"Responses":[{"Response":{"Code":5003}}]}"""));
        watch.LookAt(Encoding.UTF8.GetBytes("not json at all"));
        var headers = new HttpResponseMessage().Headers;
        headers.Add("x-pm-drive-requirements", "drive=1 photos=2");
        headers.Add("x-pm-drive-platform-requirements", "required=0.0.1 suggested=9.9.9");
        watch.LookAt(headers);
        Assert.Null(watch.Seen);

        // A key in the new model's form: plain binary, no armour.
        watch.LookAt(Encoding.UTF8.GetBytes("""{"Code":1000,"Links":[{"LinkID":"c","NodeKey":"AAECAwQFBgc="}]}"""));
        Assert.Equal(ProtonChangeKind.NewEncryption, watch.Seen?.Kind);

        // The first sign is kept.
        watch.LookAt(Encoding.UTF8.GetBytes("""{"Code":5003}"""));
        Assert.Equal(ProtonChangeKind.NewEncryption, watch.Seen?.Kind);

        Assert.Equal(ProtonChangeKind.NewEncryption, Seen("""{"Link":{"LinkID":"d","HybridFolderKey":"AAEC"}}""")?.Kind);
        Assert.Equal(ProtonChangeKind.NewEncryption, Seen("""{"Link":{"NodeCryptoVersion":2}}""")?.Kind);
        Assert.Equal(ProtonChangeKind.AppRefused, Seen("""{"Code":5003,"Error":"Upgrade the app"}""")?.Kind);
        Assert.Equal(ProtonChangeKind.AppRefused, Seen("""{"Code":5002}""")?.Kind);
        Assert.Equal(ProtonChangeKind.UpdateRequired, SeenIn(("x-pm-drive-platform-requirements", "required=999.0.0 suggested=999.1.0"))?.Kind);
        Assert.Equal(ProtonChangeKind.NewRequirement, SeenIn(("x-pm-drive-requirements", "drive=3"))?.Kind);

        // The server's words are never shown: the version said is digits and dots only.
        Assert.DoesNotContain("evil", SeenIn(("x-pm-drive-platform-requirements", "required=999.0.0-evil"))!.What, StringComparison.Ordinal);

        static ProtonChangeSignal? Seen(string json)
        {
            var watch = new ProtonChangeWatch();
            watch.LookAt(Encoding.UTF8.GetBytes(json));

            return watch.Seen;
        }

        static ProtonChangeSignal? SeenIn((string Name, string Value) header)
        {
            var watch = new ProtonChangeWatch();
            var headers = new HttpResponseMessage().Headers;
            headers.Add(header.Name, header.Value);
            watch.LookAt(headers);

            return watch.Seen;
        }
    }

    [Fact]
    public async Task An_item_of_the_new_encryption_stops_syncing_until_DA_Drive_is_updated_or_the_user_says_go_on()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var service = await _drive.StartServiceAsync();
        try
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "before.txt"), "synced before");
            await service.AddFolderAsync(local, remote, "Sync", Ct);
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "before.txt") && service.GetState().Status == OverallStatus.UpToDate, "the folder synced");

            // A file made on the Drive in the new model's form: its key is plain binary.
            var other = await service.CreateDriveFolderAsync(remote, "Made elsewhere", Ct);
            var node = _drive.Proton.Drive.Find(other)!;
            var key = node.NodeKey;
            node.NodeKey = Convert.ToBase64String(new byte[64]);
            _drive.Proton.Drive.Changed(node, FakeDrive.EventType.UpdateMetadata);

            await _drive.WaitUntilAsync(() => service.GetState().ProtonChange is not null, "the change seen");
            var state = service.GetState();
            Assert.Equal(("NewEncryption", false), (state.ProtonChange!.Kind, state.ProtonChange.SyncAnyway));
            Assert.Contains("a key in a form this build does not know", state.ProtonChange.What, StringComparison.Ordinal);
            Assert.Equal(OverallStatus.NeedsAttention, state.Status);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused, "syncing stopped");

            // Restarted, the same build: still stopped, and still said.
            await service.DisposeAsync();
            service = await _drive.StartServiceAsync(signIn: false);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused && service.GetState().ProtonChange is { SyncAnyway: false }, "still stopped after a restart");

            // The user's word: syncing goes on, and stays on after a restart.
            await service.SyncDespiteProtonChangeAsync(Ct);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status is not (FolderStatus.Paused or FolderStatus.Starting), "syncing on");
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "written once syncing went on");
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "after.txt"), "a file going up");
            Assert.Contains("you chose to sync on", service.GetState().Problem, StringComparison.Ordinal);
            await service.DisposeAsync();
            service = await _drive.StartServiceAsync(signIn: false);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status != FolderStatus.Paused && service.GetState().ProtonChange is { SyncAnyway: true }, "syncing on after a restart");

            // Another build (DA Drive updated), and the item readable again: the record of the change is not taken up,
            // and the folder syncs.
            await service.DisposeAsync();
            var record = Path.Combine(_drive.Paths.DataDirectory, "proton-change.json");
            var kept = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(record, Ct))!;
            kept["Build"] = "an earlier build";
            await File.WriteAllTextAsync(record, kept.ToJsonString(), Ct);
            node.NodeKey = key;
            _drive.Proton.Drive.Changed(node, FakeDrive.EventType.UpdateMetadata);
            service = await _drive.StartServiceAsync(signIn: false);
            Assert.Null(service.GetState().ProtonChange);
            Assert.False(File.Exists(record));
            await _drive.WaitUntilAsync(() => service.GetState() is { Status: OverallStatus.UpToDate, ProtonChange: null }, "syncing as before");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task Proton_saying_the_app_must_be_updated_stops_syncing()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "the folder synced");

        // Every request from now on, as Proton's servers answer an app version they no longer take.
        _drive.Proton.AnswerWith = request => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"Code":5003,"Error":"This version of the app is no longer supported"}""", new MediaTypeHeaderValue("application/json")),
        };
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "a change to send");

        await _drive.WaitUntilAsync(() => service.GetState().ProtonChange is { Kind: "AppRefused" }, "the change seen");
        Assert.Equal("Proton answered that this app must be updated (code 5003)", service.GetState().ProtonChange!.What);
        Assert.Equal(OverallStatus.NeedsAttention, service.GetState().Status);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused, "syncing stopped");

        // No "sync anyway": Proton refuses this version, and nothing would go through.
        Assert.Contains("no longer accepts this version", (await Assert.ThrowsAsync<ServiceException>(() => service.SyncDespiteProtonChangeAsync(Ct))).Message, StringComparison.Ordinal);
    }
}
