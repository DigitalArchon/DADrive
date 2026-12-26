// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Downloading what someone else's public link gives, as a visitor: the link opened with its address (and its owner's
/// password, where it has one) through a session of its own, never the user's, and a file or a whole folder brought
/// down and checked. The links are made by DA Drive's own sharing on the stand-in, as a sharer's would be.
/// </summary>
public sealed class PublicLinkDownloadTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private FakeDrive Server => _drive.Proton.Drive;

    private string Downloads => Directory.CreateDirectory(_drive.Folder.Combine("downloads")).FullName;

    private async Task<string> UploadAsync(DADriveService service, string folderId, string name, byte[] content)
    {
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources", Guid.NewGuid().ToString("N"))).FullName;
        await File.WriteAllBytesAsync(Path.Combine(sources, name), content, Ct);
        var upload = service.StartUpload(Path.Combine(sources, name), folderId);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == upload).Status == ActivityStatus.Done, "uploaded " + name);

        return (await service.ListDriveAsync(folderId, Ct)).Single(i => i.Name == name).Id;
    }

    private async Task WaitDoneAsync(DADriveService service, int transfer, string what) =>
        await _drive.WaitUntilAsync(
            () => service.GetState().Transfers.Single(t => t.Id == transfer).Status is ActivityStatus.Done or ActivityStatus.Failed,
            what);

    private static TransferInfo Line(DADriveService service, int transfer) => service.GetState().Transfers.Single(t => t.Id == transfer);

    [Fact]
    public async Task A_file_someone_shares_by_link_is_downloaded_with_a_session_of_the_links_own()
    {
        await using var service = await _drive.StartServiceAsync();
        var content = RandomNumberGenerator.GetBytes(9 * 1024 * 1024 + 17);
        var fileId = await UploadAsync(service, service.DriveRoot()!, "plan.bin", content);
        var link = await service.CreateDriveLinkAsync(fileId, null, null, Ct);

        var info = await service.OpenPublicLinkAsync(link.Url, null, Ct);
        Assert.Equal(new PublicLinkInfo(false, "plan.bin", false, content.Length), info);

        var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, transfer, "the download");
        Assert.Equal(ActivityStatus.Done, Line(service, transfer).Status);
        Assert.Equal("plan.bin", Line(service, transfer).Name);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(Downloads, "plan.bin"), Ct));
        Assert.Equal(["plan.bin"], Directory.GetFileSystemEntries(Downloads).Select(Path.GetFileName));

        // Every request of the visitor's: with no session, or the link's own; never the user's.
        var visits = _drive.Proton.Requests.Where(r => r.Uri.AbsolutePath.StartsWith("/drive/urls/", StringComparison.Ordinal) || r.Uri.AbsolutePath.StartsWith("/drive/unauth/", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(visits);
        Assert.All(visits, r => Assert.NotEqual($"Bearer {_drive.Proton.AccessToken}", r.Authorization));
        Assert.All(visits.Where(r => r.Uri.AbsolutePath.StartsWith("/drive/urls/", StringComparison.Ordinal)), r => Assert.Null(r.Session));
        Assert.All(visits.Where(r => r.Uri.AbsolutePath.StartsWith("/drive/unauth/", StringComparison.Ordinal)), r => Assert.StartsWith("visitor-", r.Session, StringComparison.Ordinal));

        // The link's password (after "#") is never sent.
        var secret = link.Url[(link.Url.IndexOf('#', StringComparison.Ordinal) + 1)..];
        Assert.DoesNotContain(_drive.Proton.Requests, r => r.Uri.ToString().Contains(secret, StringComparison.Ordinal) || (r.Body?.Contains(secret, StringComparison.Ordinal) ?? false));

        // Not written over: a second download into the same folder fails and leaves the first as it was.
        var again = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, again, "the second download");
        Assert.Equal(ActivityStatus.Failed, Line(service, again).Status);
        Assert.Contains("does not write over it", Line(service, again).Error, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(Downloads, "plan.bin"), Ct));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_folder_someone_shares_by_link_is_downloaded_whole_with_its_listings_read_page_by_page()
    {
        await using var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Holiday", Ct);
        var inner = await service.CreateDriveFolderAsync(folder, "Day 2", Ct);
        var files = new Dictionary<string, byte[]>
        {
            ["a.txt"] = "first"u8.ToArray(),
            ["b.txt"] = "second"u8.ToArray(),
            ["c.txt"] = "third"u8.ToArray(),
        };
        foreach (var (name, content) in files)
        {
            await UploadAsync(service, folder, name, content);
        }

        await UploadAsync(service, inner, "d.txt", "fourth"u8.ToArray());
        await UploadAsync(service, service.DriveRoot()!, "outside.txt", "not shared"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(folder, null, null, Ct);
        Server.VisitorChildrenPage = 2;

        Assert.Equal(new PublicLinkInfo(false, "Holiday", true, null), await service.OpenPublicLinkAsync(link.Url, null, Ct));
        var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, transfer, "the folder download");

        Assert.Equal(ActivityStatus.Done, Line(service, transfer).Status);
        var holiday = Path.Combine(Downloads, "Holiday");
        foreach (var (name, content) in files)
        {
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(holiday, name), Ct));
        }

        Assert.Equal("fourth", await File.ReadAllTextAsync(Path.Combine(holiday, "Day 2", "d.txt"), Ct));
        Assert.Equal(["Day 2", "a.txt", "b.txt", "c.txt"], Directory.GetFileSystemEntries(holiday).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains(_drive.Proton.Requests, r => r.Uri.Query.Contains("AnchorID=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_link_still_being_opened_as_the_user_signs_out_is_not_downloaded_and_leaves_no_line()
    {
        await using var service = await _drive.StartServiceAsync();
        var fileId = await UploadAsync(service, service.DriveRoot()!, "plan.txt", "the plan"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(fileId, null, null, Ct);

        // Held at the last thing asked of the link before it is downloaded: everything before that fails by itself.
        static bool OfTheLink(Uri uri) => uri.AbsolutePath.StartsWith("/drive/urls/", StringComparison.Ordinal) || uri.AbsolutePath.StartsWith("/drive/unauth/", StringComparison.Ordinal);
        await service.OpenPublicLinkAsync(link.Url, null, Ct);
        var last = _drive.Proton.Requests.Count(r => OfTheLink(r.Uri)) - 1; // It asked first whether there is a password.
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        _drive.Proton.HoldAnswer = request =>
        {
            if (!OfTheLink(request.RequestUri!) || Interlocked.Increment(ref requests) < last)
            {
                return null;
            }

            asked.TrySetResult();

            return release.Task;
        };
        var opening = service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await service.SignOutAsync(Ct);
        release.SetResult();
        Assert.StartsWith("Signed out while the link was opened", (await Assert.ThrowsAsync<ServiceException>(() => opening)).Message, StringComparison.Ordinal);
        Assert.Empty(service.GetState().Transfers);
        Assert.Empty(service.GetState().Activity);
        Assert.Empty(Directory.GetFileSystemEntries(Downloads));
    }

    [Fact]
    public async Task A_shared_folder_with_an_incomplete_listing_is_never_named_as_a_complete_download()
    {
        await using var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Shared", Ct);
        var link = await service.CreateDriveLinkAsync(folder, null, null, Ct);
        foreach (var reply in (string[])[
            """{"Code":1000,"LinkIDs":[],"More":true}""",
            """{"Code":1000,"LinkIDs":[7],"More":false}""",
            """{"Code":1000,"LinkIDs":[],"More":"yes"}""",
            """{"Code":1000,"More":false}"""])
        {
            _drive.Proton.AnswerWith = request => request.RequestUri!.AbsolutePath.EndsWith("/children", StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(reply) } : null;
            var target = Directory.CreateDirectory(Path.Combine(Downloads, Guid.NewGuid().ToString("N"))).FullName;
            var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, target, Ct);
            await WaitDoneAsync(service, transfer, "the incomplete listing refused");
            Assert.Equal(ActivityStatus.Failed, Line(service, transfer).Status);
            Assert.False(Directory.Exists(Path.Combine(target, "Shared")));
        }
    }

    /// <summary>
    /// A folder its owner is changing is still downloaded: what was trashed after it was listed is answered for as
    /// trashed and left out, and what was deleted outright is not answered for at all. (Both failed the whole
    /// download for a day: every listed item had to come back as one to download.)
    /// </summary>
    [Fact]
    public async Task A_shared_folder_is_downloaded_without_what_was_trashed_or_deleted_after_it_was_listed()
    {
        await using var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Changing", Ct);
        await UploadAsync(service, folder, "kept.txt", "kept"u8.ToArray());
        var trashed = await UploadAsync(service, folder, "trashed.txt", "trashed"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(folder, null, null, Ct);
        await service.TrashDriveItemAsync(trashed, Ct);
        Server.VisitorListsTrashed = true;

        var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, transfer, "the download without the trashed file");
        Assert.Equal(ActivityStatus.Done, Line(service, transfer).Status);
        Assert.Equal(["kept.txt"], Directory.GetFileSystemEntries(Path.Combine(Downloads, "Changing")).Select(Path.GetFileName));

        // Listed, and then not there when its details are asked for (twice: an answer may be short).
        Server.VisitorListsTrashed = false;
        _drive.Proton.AnswerWith = request => request.RequestUri!.AbsolutePath.EndsWith("/children", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"Code":1000,"LinkIDs":["deleted-since"],"More":false}""") }
            : null;
        var target = Directory.CreateDirectory(Path.Combine(Downloads, "second")).FullName;
        var second = await service.StartDownloadPublicLinkAsync(link.Url, null, target, Ct);
        await WaitDoneAsync(service, second, "the download without the deleted file");
        Assert.Equal(ActivityStatus.Done, Line(service, second).Status);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(target, "Changing")));
    }

    /// <summary>
    /// Details that come fewer at once than were asked for are asked for again until every listed item is answered
    /// for: a short answer does not end a download as whole with files missing.
    /// </summary>
    [Fact]
    public async Task A_shared_folders_details_given_fewer_at_once_than_asked_for_still_bring_every_file()
    {
        await using var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Many", Ct);
        string[] names = ["a.txt", "b.txt", "c.txt", "d.txt", "e.txt"];
        foreach (var name in names)
        {
            await UploadAsync(service, folder, name, System.Text.Encoding.UTF8.GetBytes(name));
        }

        var link = await service.CreateDriveLinkAsync(folder, null, null, Ct);
        Server.VisitorDetailsAtMost = 2;

        var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, transfer, "the download with short answers");
        Assert.Equal(ActivityStatus.Done, Line(service, transfer).Status);
        Assert.Equal(names, Directory.GetFileSystemEntries(Path.Combine(Downloads, "Many")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_link_with_its_owners_password_asks_for_it_and_opens_only_with_the_right_one()
    {
        await using var service = await _drive.StartServiceAsync();
        var fileId = await UploadAsync(service, service.DriveRoot()!, "secret.txt", "behind a password"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(fileId, null, "correct horse", Ct);

        Assert.Equal(new PublicLinkInfo(true, null, false, null), await service.OpenPublicLinkAsync(link.Url, null, Ct));
        var refusal = await Assert.ThrowsAsync<ServiceException>(() => service.OpenPublicLinkAsync(link.Url, "wrong horse", Ct));
        Assert.Contains("does not open", refusal.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ServiceException>(() => service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct));

        Assert.Equal("secret.txt", (await service.OpenPublicLinkAsync(link.Url, "correct horse", Ct)).Name);
        var transfer = await service.StartDownloadPublicLinkAsync(link.Url, "correct horse", Downloads, Ct);
        await WaitDoneAsync(service, transfer, "the download");
        Assert.Equal("behind a password", await File.ReadAllTextAsync(Path.Combine(Downloads, "secret.txt"), Ct));
    }

    [Fact]
    [Trait("Attack", "Links")]
    public async Task A_server_that_does_not_prove_it_knows_the_link_is_not_believed()
    {
        await using var service = await _drive.StartServiceAsync();
        var fileId = await UploadAsync(service, service.DriveRoot()!, "plan.txt", "the plan"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(fileId, null, null, Ct);
        Server.VisitorProofWrong = true;

        var refusal = await Assert.ThrowsAsync<ServiceException>(() => service.OpenPublicLinkAsync(link.Url, null, Ct));
        Assert.Contains("does not prove it knows the link", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Attack", "Links")]
    public async Task A_part_of_the_file_changed_on_the_way_is_refused_and_nothing_is_kept()
    {
        await using var service = await _drive.StartServiceAsync();
        var fileId = await UploadAsync(service, service.DriveRoot()!, "plan.txt", "the plan, whole"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(fileId, null, null, Ct);

        // Every block handed out with a byte changed: what was listed for it no longer matches.
        _drive.Proton.AnswerWith = request =>
        {
            if (request.RequestUri!.Host != FakeDrive.StorageHost || request.Method != HttpMethod.Get)
            {
                return null;
            }

            var answer = Server.Answer("GET", request.RequestUri, null, [], null, request.Headers.TryGetValues("pm-storage-token", out var tokens) ? tokens.Single() : null)!;
            var bytes = answer.Content.ReadAsByteArrayAsync(Ct).GetAwaiter().GetResult();
            bytes[^1] ^= 1;

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        };

        var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, transfer, "the download");

        Assert.Equal(ActivityStatus.Failed, Line(service, transfer).Status);
        Assert.Contains("not the one listed for it", Line(service, transfer).Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(Downloads));
    }

    [Fact]
    public async Task An_expired_session_reading_the_root_can_only_be_renewed_for_the_same_item()
    {
        await using var service = await _drive.StartServiceAsync();
        var file = await UploadAsync(service, service.DriveRoot()!, "plan.txt", "a plan"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(file, null, null, Ct);
        var expire = 1;
        _drive.Proton.AnswerWith = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/links", StringComparison.Ordinal)
                && request.RequestUri.AbsolutePath.Contains("/unauth/", StringComparison.Ordinal)
                && Interlocked.Exchange(ref expire, 0) == 1)
            {
                Server.EndVisitorSessions();
            }

            return null;
        };

        Assert.Equal("plan.txt", (await service.OpenPublicLinkAsync(link.Url, null, Ct)).Name);
        Assert.Equal(2, Server.VisitorsLetIn);

        _drive.Proton.AnswerWith = request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/unauth/", StringComparison.Ordinal) && Server.VisitorRootId is null)
            {
                Server.EndVisitorSessions();
                Server.VisitorRootId = "other";
            }

            return null;
        };
        var error = await Assert.ThrowsAsync<ServiceException>(() => service.OpenPublicLinkAsync(link.Url, null, Ct));
        Assert.Contains("changed", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_that_ends_part_way_is_opened_again_and_the_folder_still_comes_whole()
    {
        await using var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Shared", Ct);
        await UploadAsync(service, folder, "one.txt", "1"u8.ToArray());
        await UploadAsync(service, folder, "two.txt", "2"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(folder, null, null, Ct);

        // The session ends as soon as the folder's content has been listed.
        var ended = 0;
        _drive.Proton.AnswerWith = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/children", StringComparison.Ordinal) && Interlocked.Exchange(ref ended, 1) == 0)
            {
                Server.EndVisitorSessions();
            }

            return null;
        };

        var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, transfer, "the download");

        Assert.Equal(ActivityStatus.Done, Line(service, transfer).Status);
        Assert.Equal("2", await File.ReadAllTextAsync(Path.Combine(Downloads, "Shared", "two.txt"), Ct));
        Assert.True(Server.VisitorsLetIn >= 2);
    }

    /// <summary>
    /// Review of 12 December: a link opened for a download kept its session and keys until DA Drive ended, if its item
    /// then could not be read, or if the download was stopped while it still waited its turn (what lets go of them was
    /// inside the transfer, which never ran).
    /// </summary>
    [Fact]
    public async Task A_links_keys_are_let_go_of_once_when_its_item_cannot_be_read_and_when_its_download_ends()
    {
        await using var service = await _drive.StartServiceAsync();
        var fileId = await UploadAsync(service, service.DriveRoot()!, "plan.txt", "the plan"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(fileId, null, null, Ct);
        var released = 0;
        service.PublicLinkReleased = () => Interlocked.Increment(ref released);

        // The link opens, and its item is then refused.
        _drive.Proton.AnswerWith = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/links", StringComparison.Ordinal) && request.RequestUri.AbsolutePath.Contains("/unauth/", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
            : null;
        await Assert.ThrowsAsync<ServiceException>(() => service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct));
        Assert.Equal(1, released);
        _drive.Proton.AnswerWith = null;

        // A download that runs lets go of them when it ends, and not a second time.
        var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, transfer, "the download");
        Assert.Equal(ActivityStatus.Done, Line(service, transfer).Status);
        await _drive.WaitUntilAsync(() => Volatile.Read(ref released) == 2, "the link let go of after its download");

        // One that fails does too.
        var again = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
        await WaitDoneAsync(service, again, "the second download");
        Assert.Equal(ActivityStatus.Failed, Line(service, again).Status);
        await _drive.WaitUntilAsync(() => Volatile.Read(ref released) == 3, "the link let go of after its failed download");
    }

    [Fact]
    public async Task A_links_keys_are_let_go_of_when_its_download_is_stopped_while_it_waits_its_turn()
    {
        await using var service = await _drive.StartServiceAsync();
        var fileId = await UploadAsync(service, service.DriveRoot()!, "plan.txt", "the plan"u8.ToArray());
        var others = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            others.Add(await UploadAsync(service, service.DriveRoot()!, $"other {i}.txt", "x"u8.ToArray()));
        }

        var link = await service.CreateDriveLinkAsync(fileId, null, null, Ct);
        var released = 0;
        service.PublicLinkReleased = () => Interlocked.Increment(ref released);

        // Every place for a transfer is taken by a download whose content does not come yet.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        _drive.Proton.HoldAnswer = request =>
        {
            if (request.RequestUri!.Host != FakeDrive.StorageHost || request.Method != HttpMethod.Get)
            {
                return null;
            }

            Interlocked.Increment(ref asked);

            return held.Task;
        };
        try
        {
            for (var i = 0; i < others.Count; i++)
            {
                service.StartDownload(others[i], $"other {i}.txt", Directory.CreateDirectory(Path.Combine(Downloads, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName);
            }

            await _drive.WaitUntilAsync(() => Volatile.Read(ref asked) == others.Count, "the three downloads under way");

            var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);
            Assert.Equal(ActivityStatus.Waiting, Line(service, transfer).Status);
            Assert.Equal(0, released);

            service.CancelTransfer(transfer);
            await _drive.WaitUntilAsync(() => Volatile.Read(ref released) == 1, "the link let go of, though its download never ran");
            Assert.Equal(ActivityStatus.Cancelled, Line(service, transfer).Status);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            held.SetResult();
        }

        await _drive.WaitUntilAsync(() => service.GetState().Transfers.All(t => t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the other downloads over");
        Assert.Equal(1, released);
        Assert.False(File.Exists(Path.Combine(Downloads, "plan.txt")));
    }

    /// <summary>
    /// Review of 12 December: a folder's items were given on only once the whole folder had been read, page after page
    /// and then every item's details. The details of a page are asked for, and its items given on, before the next page.
    /// </summary>
    [Fact]
    public async Task A_links_folder_gives_each_page_of_its_items_on_before_the_next_page_is_read()
    {
        await using var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Shared", Ct);
        foreach (var name in (string[])["a.txt", "b.txt", "c.txt"])
        {
            await UploadAsync(service, folder, name, System.Text.Encoding.UTF8.GetBytes(name));
        }

        var link = await service.CreateDriveLinkAsync(folder, null, null, Ct);
        Server.VisitorChildrenPage = 2;

        // The second page of the listing does not come until the test lets it.
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request =>
            request.RequestUri!.AbsolutePath.EndsWith("/children", StringComparison.Ordinal) && request.RequestUri.Query.Contains("AnchorID=", StringComparison.Ordinal) ? second.Task : null;
        try
        {
            var transfer = await service.StartDownloadPublicLinkAsync(link.Url, null, Downloads, Ct);

            // The first page's two items have had their details asked for meanwhile (one request, after the one for the
            // shared folder itself).
            await _drive.WaitUntilAsync(
                () => _drive.Proton.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.Contains("/unauth/", StringComparison.Ordinal) && r.Uri.AbsolutePath.EndsWith("/links", StringComparison.Ordinal)) >= 2
                    && _drive.Proton.Requests.Any(r => r.Uri.Query.Contains("AnchorID=", StringComparison.Ordinal)),
                "the first page's details asked for while the second page is awaited");
            Assert.Equal(ActivityStatus.InProgress, Line(service, transfer).Status);

            second.SetResult();
            await WaitDoneAsync(service, transfer, "the folder download");
            Assert.Equal(ActivityStatus.Done, Line(service, transfer).Status);
            Assert.Equal(["a.txt", "b.txt", "c.txt"], Directory.GetFileSystemEntries(Path.Combine(Downloads, "Shared")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            second.TrySetResult();
        }
    }

    [Fact]
    public async Task A_blocks_buffer_takes_what_comes_up_to_its_limit_whatever_length_was_said_and_is_used_again()
    {
        var buffer = new ProtonPublicLink.BlockBuffer(1000);
        var block = RandomNumberGenerator.GetBytes(700);

        // The length said, less than comes, and none: the same bytes each time.
        foreach (var said in (long?[])[700, 10, null])
        {
            Assert.Equal(block, (await buffer.FillAsync(new MemoryStream(block), said, Ct)).ToArray());
        }

        // A smaller one after a larger: only its own bytes.
        Assert.Equal(block[..5], (await buffer.FillAsync(new MemoryStream(block[..5]), 5, Ct)).ToArray());

        // Up to the limit, and not a byte more, said or not.
        var most = RandomNumberGenerator.GetBytes(1000);
        Assert.Equal(most, (await buffer.FillAsync(new MemoryStream(most), null, Ct)).ToArray());
        await Assert.ThrowsAsync<ServiceException>(async () => await buffer.FillAsync(new MemoryStream(new byte[1001]), null, Ct));
        await Assert.ThrowsAsync<ServiceException>(async () => await buffer.FillAsync(new MemoryStream(new byte[1001]), 1000, Ct));
        await Assert.ThrowsAsync<ServiceException>(async () => await buffer.FillAsync(new MemoryStream(new byte[5]), 1001, Ct));
    }

    [Fact]
    public async Task A_link_that_was_removed_does_not_open()
    {
        await using var service = await _drive.StartServiceAsync();
        var fileId = await UploadAsync(service, service.DriveRoot()!, "plan.txt", "the plan"u8.ToArray());
        var link = await service.CreateDriveLinkAsync(fileId, null, null, Ct);
        await service.RemoveDriveLinkAsync(fileId, Ct);

        var refusal = await Assert.ThrowsAsync<ServiceException>(() => service.OpenPublicLinkAsync(link.Url, null, Ct));
        Assert.Contains("does not open", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://drive.proton.me/urls/ABCDEF#abcdef123456", "not an https:// address")]
    [InlineData("https://drive.example.com/urls/ABCDEF#abcdef123456", "not a Proton Drive link")]
    [InlineData("https://drive.proton.me/urls/ABCDEF", "missing its part after")]
    [InlineData("https://drive.proton.me/u/0/ABCDEF#abcdef123456", "not a Proton Drive link")]
    [InlineData("https://user@drive.proton.me/urls/ABCDEF#abcdef123456", "not a Proton Drive link")]
    [InlineData("drive.proton.me/urls/ABCDEF#abcdef123456", "not an address")]
    public void An_address_that_is_not_a_Proton_Drive_link_over_https_is_refused_before_anything_is_sent(string address, string said)
    {
        var refusal = Assert.Throws<ServiceException>(() => PublicLinkAddress.Parse(address));

        Assert.Contains(said, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Proton_Drive_link_is_read_into_its_token_and_password()
    {
        var address = PublicLinkAddress.Parse(" https://drive.proton.me/urls/ABCDEF1234#Abc123def456 ");

        Assert.Equal(("ABCDEF1234", "Abc123def456"), (address.Token, address.Password));
        Assert.DoesNotContain("Abc123def456", address.ToString(), StringComparison.Ordinal);
    }
}
