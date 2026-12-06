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

        // The first sign is kept against another of its weight.
        watch.LookAt(Encoding.UTF8.GetBytes("""{"Link":{"HybridFolderKey":"AAEC"}}"""));
        Assert.Equal("an item on the Drive has a key in a form this build does not know", watch.Seen?.What);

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
    public void A_refusal_outweighs_any_other_sign_and_is_let_go_of_once_Proton_takes_a_request_sent_after_it()
    {
        var watch = new ProtonChangeWatch();
        var told = 0;
        watch.Changed += (_, _) => told++;
        Assert.False(watch.TakesThisApp);

        // Another sign, in an answer as Proton gives an app it takes.
        watch.LookAt("""{"Code":1000,"Links":[{"NodeKey":"AAECAwQ="}]}"""u8, watch.Sending(), succeeded: true);
        Assert.Equal((ProtonChangeKind.NewEncryption, true), (watch.Seen?.Kind, watch.TakesThisApp));

        // Proton refuses this app: the refusal takes the other's place, whatever came first.
        var onItsWay = watch.Sending();
        told = 0;
        watch.LookAt("""{"Code":5003,"Error":"Upgrade"}"""u8, watch.Sending(), succeeded: false);
        Assert.Equal((ProtonChangeKind.AppRefused, false), (watch.Seen?.Kind, watch.TakesThisApp));
        Assert.Equal(1, told);

        // Not let go of by an answer to a request sent before it, nor by one that failed, nor by a weaker sign.
        watch.LookAt("""{"Code":1000,"Link":{"NodeCryptoVersion":2}}"""u8, onItsWay, succeeded: true);
        watch.LookAt("""{"Code":1000}"""u8, watch.Sending(), succeeded: false);
        watch.LookAt("""{"Code":2501}"""u8, watch.Sending(), succeeded: true);
        watch.LookAt("""{"Code":1000}"""u8);
        Assert.Equal((ProtonChangeKind.AppRefused, false), (watch.Seen?.Kind, watch.TakesThisApp));
        Assert.Equal(1, told);

        // A request sent after it, answered as Proton answers an app it takes: let go of; the other sign stands again.
        watch.LookAt("""{"Code":1001,"Responses":[]}"""u8, watch.Sending(), succeeded: true);
        Assert.Equal((ProtonChangeKind.NewEncryption, true), (watch.Seen?.Kind, watch.TakesThisApp));
        Assert.Equal(2, told);

        // Refused again: refused again.
        watch.LookAt("""{"Code":5002}"""u8, watch.Sending(), succeeded: false);
        Assert.Equal(ProtonChangeKind.AppRefused, watch.Seen?.Kind);

        // A refusal first, then another sign: the refusal stands.
        var other = new ProtonChangeWatch();
        other.LookAt("""{"Code":5003}"""u8, other.Sending(), succeeded: false);
        other.LookAt("""{"Link":{"HybridFolderKey":"AAEC"}}"""u8, other.Sending(), succeeded: false);
        Assert.Equal(ProtonChangeKind.AppRefused, other.Seen?.Kind);
        other.LookAt("""{"Code":1000}"""u8, other.Sending(), succeeded: true);
        Assert.Equal(ProtonChangeKind.NewEncryption, other.Seen?.Kind);
    }

    [Fact]
    public async Task A_refusal_after_another_sign_stops_syncing_the_user_chose_to_go_on_with_and_lets_the_other_stand_again_once_Proton_takes_the_app()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var service = await _drive.StartServiceAsync();
        try
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await service.AddFolderAsync(local, remote, "Sync", Ct);
            await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "the folder synced");

            // An item of the new encryption, and the user's word to sync on past it.
            var other = await service.CreateDriveFolderAsync(remote, "Made elsewhere", Ct);
            var node = _drive.Proton.Drive.Find(other)!;
            node.NodeKey = Convert.ToBase64String(new byte[64]);
            _drive.Proton.Drive.Changed(node, FakeDrive.EventType.UpdateMetadata);
            await _drive.WaitUntilAsync(() => service.GetState().ProtonChange is { Kind: "NewEncryption" }, "the change seen");
            await service.SyncDespiteProtonChangeAsync(Ct);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status is not (FolderStatus.Paused or FolderStatus.Starting), "syncing on");

            // Then Proton refuses this app: syncing stops, and the user's word no longer stands.
            _drive.Proton.AnswerWith = Refused;
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "a change to send");
            await _drive.WaitUntilAsync(() => service.GetState().ProtonChange is { Kind: "AppRefused", SyncAnyway: false }, "the refusal taking the other's place");
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused, "syncing stopped");
            Assert.Equal(OverallStatus.NeedsAttention, service.GetState().Status);
            Assert.Contains("no longer accepts this version", (await Assert.ThrowsAsync<ServiceException>(() => service.SyncDespiteProtonChangeAsync(Ct))).Message, StringComparison.Ordinal);

            // Restarted with Proton still refusing: still stopped, for the refusal.
            await service.DisposeAsync();
            service = await _drive.StartServiceAsync(signIn: false);
            Assert.Equal(("AppRefused", false), (service.GetState().ProtonChange?.Kind, service.GetState().ProtonChange?.SyncAnyway));
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused, "still stopped after a restart");

            // Proton takes the app again: the refusal is let go of, and the other sign is held again, for the user to
            // choose anew.
            await service.DisposeAsync();
            _drive.Proton.AnswerWith = null;
            service = await _drive.StartServiceAsync(signIn: false);
            await _drive.WaitUntilAsync(() => service.GetState().ProtonChange is { Kind: "NewEncryption", SyncAnyway: false }, "the other sign held again");
            Assert.Equal(FolderStatus.Paused, service.GetState().Folders.Single().Status);
            await service.SyncDespiteProtonChangeAsync(Ct);
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "after.txt"), "the change going up");
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    private static HttpResponseMessage Refused(HttpRequestMessage request) => new(HttpStatusCode.BadRequest)
    {
        Content = new StringContent("""{"Code":5003,"Error":"This version of the app is no longer supported"}""", new MediaTypeHeaderValue("application/json")),
    };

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
    public async Task Proton_saying_the_app_must_be_updated_stops_syncing_until_it_takes_the_app_again()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var service = await _drive.StartServiceAsync();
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

        // Proton's library sends nothing more: the Drive page says why at once, rather than waiting out its limit.
        var started = TimeProvider.System.GetTimestamp();
        Assert.Contains("no longer accepts this version", (await Assert.ThrowsAsync<ServiceException>(() => service.ListDriveAsync(remote, Ct))).Message, StringComparison.Ordinal);
        Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(5));

        // Another build, Proton still refusing: the record is not taken up, the refusal is seen anew, and nothing goes up.
        await service.DisposeAsync();
        var record = Path.Combine(_drive.Paths.DataDirectory, "proton-change.json");
        var kept = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(record, Ct))!;
        kept["Build"] = "an earlier build";
        await File.WriteAllTextAsync(record, kept.ToJsonString(), Ct);
        await using var rebuilt = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => rebuilt.GetState().ProtonChange is { Kind: "AppRefused", SyncAnyway: false }, "the refusal seen anew");
        Assert.Empty(_drive.Proton.Drive.ChildrenOf(remote));

        // Proton takes it again (its refusal was a mistake of its own), and DA Drive is started again: it tries again,
        // as Proton's own app does, and syncs on with no record of the refusal left.
        await rebuilt.DisposeAsync();
        _drive.Proton.AnswerWith = null;
        await using var again = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(async () => (await again.ListDriveAsync(remote, Ct)).Any(i => i.Name == "after.txt"), "the change going up");
        await _drive.WaitUntilAsync(() => again.GetState() is { ProtonChange: null, Status: OverallStatus.UpToDate }, "syncing on");
        Assert.False(File.Exists(record));
    }
}
