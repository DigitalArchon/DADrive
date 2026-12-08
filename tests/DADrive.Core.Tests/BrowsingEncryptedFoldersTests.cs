// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Encrypted;
using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Tests;

/// <summary>
/// How the Drive page finds out which encrypted folder an item is in, against a Drive that changes its answers: a
/// folder known to be encrypted, or to be inside one, is never taken as plain again, and where the answers do not add
/// up nothing is changed.
/// </summary>
public sealed class BrowsingEncryptedFoldersTests
{
    private const string Top = "top";

    private readonly DADriveCode _code = DADriveCode.New();
    private readonly FolderKey _key = FolderKey.New();
    private readonly EncryptionLayerTests.Drive _drive = new();
    private readonly Lying _lying;
    private readonly ManualTime _time = new();
    private readonly Dictionary<string, EncryptedFolder> _keptHere = [];
    private DADriveCode? _held;

    public BrowsingEncryptedFoldersTests()
    {
        _lying = new Lying(_drive);
        _held = _code;

        // top / Documents / Private (encrypted: a header) / Inner / Deeper;  top / Plain / Sub
        _drive.Add(Top, Folder("documents", Top, "Documents"));
        _drive.Add("documents", Folder("private", "documents", "Private"));
        _drive.Add("private", File("header", "private", FolderHeader.FileName, FolderHeader.Size));
        _drive.Content["header"] = FolderHeader.Seal(_code, _key);
        using var names = new NameCipher(_key);
        _drive.Add("private", File("report", "private", names.Encrypt("report.txt"), ContentFormat.EncryptedSize(8)));
        _drive.Add("private", Folder("inner", "private", names.Encrypt("Inner")));
        _drive.Add("inner", Folder("deeper", "inner", names.Encrypt("Deeper")));
        _drive.Add(Top, Folder("plain", Top, "Plain"));
        _drive.Add("plain", Folder("sub", "plain", "Sub"));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_folder_is_in_an_encrypted_folder_wherever_on_the_Drive_that_one_is()
    {
        using var browsing = New();

        // Never seen before, and not at the top of the Drive: found by the header on the way up, and opened with the code.
        var found = await browsing.OfChildrenAsync("deeper", toChange: true, Ct);
        Assert.NotNull(found);
        Assert.Equal(("private", false), (found.RootId, found.Locked));
        Assert.True(found.Key.Matches(_key));
        Assert.True(browsing.IsRoot("private"));
        Assert.False(browsing.IsRoot("inner"));
        Assert.Same(found, await browsing.OfChildrenAsync("private", toChange: true, Ct));
        Assert.Same(found, await browsing.OfItemAsync("deeper", null, toChange: true, Ct));
        Assert.Null(await browsing.OfItemAsync("private", null, toChange: true, Ct));

        // What is not in one is in none, down to the top of the Drive.
        Assert.Null(await browsing.OfChildrenAsync("sub", toChange: true, Ct));
        Assert.Null(await browsing.OfChildrenAsync("documents", toChange: true, Ct));
        Assert.Null(await browsing.OfChildrenAsync(Top, toChange: true, Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task With_no_room_left_to_remember_what_was_listed_nothing_is_changed_on_the_Drives_word()
    {
        // What a listing shows inside an encrypted folder is remembered, so that a folder the user opened is placed by
        // what was listed and not by asking the Drive where it is. A server can list any number of items: when there
        // is no room for more, a folder not met before is not taken for plain because the Drive says so.
        using var browsing = new BrowsingEncryptedFolders(_lying, Top, id => _keptHere.GetValueOrDefault(id), () => _held, clock: _time) { InsideKept = 3 };
        IEncryptionWitness witness = browsing;
        Assert.NotNull(await browsing.OfChildrenAsync("private", toChange: true, Ct));
        foreach (var listed in new[] { "report", "inner", "one more", "and another", "and another yet" })
        {
            witness.Passed("private", listed, content: false);
        }

        // Plain, by the Drive's word: shown as that, and not changed on that.
        Assert.Null(await browsing.OfChildrenAsync("sub", toChange: false, Ct));
        var refused = await Assert.ThrowsAsync<FileSystemClientException<string>>(async () => await browsing.OfChildrenAsync("sub", toChange: true, Ct));
        Assert.Contains("could not be made out for sure", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<FileSystemClientException<string>>(async () => await browsing.OfItemAsync("plain", Top, toChange: true, Ct));

        // What was found encrypted is that still.
        Assert.NotNull(await browsing.OfChildrenAsync("private", toChange: true, Ct));
        Assert.NotNull(await browsing.OfChildrenAsync("inner", toChange: true, Ct));
    }

    [Fact]
    public async Task What_a_reading_of_whole_trees_lists_takes_none_of_the_room_and_changes_in_plain_places_go_on()
    {
        // "Check my Drive", or the download of a folder: thousands of items listed inside an encrypted folder, none of
        // them to be changed. One such reading used up the room there is, and every change in a plain place was then
        // refused until DA Drive was started again.
        using var browsing = new BrowsingEncryptedFolders(_lying, Top, id => _keptHere.GetValueOrDefault(id), () => _held, clock: _time) { InsideKept = 3 };
        IEncryptionWitness witness = browsing;
        Assert.NotNull(await browsing.OfChildrenAsync("private", toChange: true, Ct));
        using (BulkListing.Begin())
        {
            await Task.Yield();
            foreach (var listed in Enumerable.Range(0, 500).Select(i => $"listed {i}"))
            {
                witness.Passed("private", listed, content: false);
                witness.Inside("private", listed);
            }
        }

        Assert.False(BulkListing.IsUnderWay);
        Assert.Null(await browsing.OfChildrenAsync("sub", toChange: true, Ct));
        Assert.Null(await browsing.OfItemAsync("plain", Top, toChange: true, Ct));

        // What the user opens afterwards is remembered as before.
        witness.Passed("private", "report", content: false);
        Assert.NotNull(await browsing.OfItemAsync("report", "private", toChange: true, Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task One_set_up_on_this_computer_is_known_by_its_key_whatever_the_Drive_shows()
    {
        using var kept = new EncryptedFolder("private", _key);
        _keptHere["private"] = kept;
        _drive.Add("private", File("header", "private", "not the header any more", FolderHeader.Size));
        _lying.Parents["inner"] = "documents";
        using var browsing = New();

        // No header is listed, and the Drive is not asked where the folder is: its key is here.
        Assert.Same(kept, await browsing.OfChildrenAsync("private", toChange: true, Ct));
        Assert.Empty(_lying.Listed);

        // A folder inside it that the Drive says is elsewhere, and that was never listed here: this is what cannot be
        // told (see the class's own remarks). Once listed in the folder, it is in it for good.
        Assert.Null(await browsing.OfChildrenAsync("inner", toChange: true, Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task What_was_found_encrypted_stays_so_when_the_Drive_changes_its_answers()
    {
        using var browsing = New();
        var found = await browsing.OfChildrenAsync("inner", toChange: false, Ct);
        Assert.Equal("private", found?.RootId);

        // The header is hidden, the folder inside is said to be elsewhere, and time passes: both stay what they were
        // found to be, for showing and for changing.
        _drive.Add("private", File("header", "private", "renamed away", FolderHeader.Size));
        _lying.Parents["inner"] = "plain";
        _lying.Parents["private"] = Top;
        foreach (var later in new[] { TimeSpan.Zero, TimeSpan.FromMinutes(6), TimeSpan.FromHours(30) })
        {
            _time.Advance(later);
            Assert.Same(found, await browsing.OfChildrenAsync("inner", toChange: true, Ct));
            Assert.Same(found, await browsing.OfChildrenAsync("inner", toChange: false, Ct));
            Assert.Same(found, await browsing.OfChildrenAsync("private", toChange: true, Ct));
            Assert.True(browsing.IsRoot("private"));
        }

        // A folder under it that is met only now is placed under the one already known, though that one "moved".
        Assert.Same(found, await browsing.OfChildrenAsync("deeper", toChange: true, Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_folder_listed_inside_an_encrypted_folder_is_in_it_whatever_the_Drive_says_of_its_parent_later()
    {
        using var browsing = New();
        var client = new EncryptedFileSystemClient(_lying, browsing, browsing);

        // The user opens Private on the Drive page: Inner is listed there, under a name the folder's key encrypted.
        var listed = new List<NodeInfo<string>>();
        await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId("private"), Ct))
        {
            listed.Add(child);
        }

        Assert.Equal(["Inner", "report.txt"], listed.Select(i => i.Name).Order());

        // From then on the Drive can say of Inner, and of the file, what it likes (no parent, another parent, a
        // circle): what goes into the folder, and what is done to the folder or the file itself (a rename, a move, a
        // removal), is done as in the encrypted folder.
        foreach (var lie in new string?[] { "plain", null, "inner", Top })
        {
            _lying.Parents["inner"] = lie;
            _lying.Parents["report"] = lie;
            Assert.Equal("private", (await browsing.OfChildrenAsync("inner", toChange: true, Ct))?.RootId);
            foreach (var item in new[] { "inner", "report" })
            {
                Assert.Equal("private", (await browsing.OfItemAsync(item, null, toChange: true, Ct))?.RootId);
                Assert.Equal("private", (await browsing.OfItemAsync(item, lie, toChange: true, Ct))?.RootId);
            }
        }

        // A rename from the Drive page asks the Drive for the item first, and gets the false parent: the name still
        // goes down encrypted, or not at all. Never in plain.
        _lying.Parents["report"] = "plain";
        var current = await client.GetInfoAsync(NodeInfo<string>.Empty().WithId("report"), Ct);
        Assert.Equal("report.txt", current.Name);
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.MoveAsync(current, NodeInfo<string>.Empty().WithParentId(current.ParentId).WithName("renamed.txt"), Ct));
        Assert.Empty(_drive.Moved);
        _lying.Parents.Remove("report");
        current = await client.GetInfoAsync(NodeInfo<string>.Empty().WithId("report"), Ct);
        await client.MoveAsync(current, NodeInfo<string>.Empty().WithParentId(current.ParentId).WithName("renamed.txt"), Ct);
        using var names = new NameCipher(_key);
        Assert.True(names.TryDecrypt(Assert.Single(_drive.Moved).To.Name, out var sent));
        Assert.Equal("renamed.txt", sent);

        // A folder made there from the page is in it from the moment it is made.
        var made = await client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId("inner").WithName("Made here"), Ct);
        _lying.Parents[made.Id!] = "plain";
        Assert.Equal("private", (await browsing.OfChildrenAsync(made.Id!, toChange: true, Ct))?.RootId);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_item_the_Drive_gives_no_parent_for_is_not_changed()
    {
        using var browsing = New();
        _lying.Parents["sub"] = null;
        Assert.Null(await browsing.OfItemAsync("sub", null, toChange: false, Ct));
        var refused = await Assert.ThrowsAsync<FileSystemClientException<string>>(async () => await browsing.OfItemAsync("sub", null, toChange: true, Ct));
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, refused.ErrorCode);
    }

    [Fact]
    public async Task Looks_at_one_folder_asked_for_together_are_one_look()
    {
        using var browsing = New();
        var together = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => browsing.OfChildrenAsync("plain", toChange: true, Ct).AsTask()));
        Assert.All(together, Assert.Null);
        Assert.InRange(_lying.Listed.Count(id => id == "plain"), 1, 3);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Where_a_folder_cannot_be_placed_nothing_is_changed_in_it()
    {
        using var browsing = New();

        // No parent, a circle, a parent that is not there: shown as it is, and refused for anything that changes the Drive.
        foreach (var lie in new string?[] { null, "sub", "nowhere" })
        {
            _lying.Parents["sub"] = lie;
            _time.Advance(TimeSpan.FromMinutes(6));
            if (lie == "nowhere")
            {
                await Assert.ThrowsAnyAsync<Exception>(async () => await browsing.OfChildrenAsync("sub", toChange: true, Ct));

                continue;
            }

            Assert.Null(await browsing.OfChildrenAsync("sub", toChange: false, Ct));
            var refused = await Assert.ThrowsAsync<FileSystemClientException<string>>(async () => await browsing.OfChildrenAsync("sub", toChange: true, Ct));
            Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, refused.ErrorCode);
        }
    }

    [Fact]
    public async Task A_plain_folder_is_looked_at_again_after_a_while_and_one_at_the_top_soon_before_a_change()
    {
        using var browsing = New();
        // A lookup can complete before its caller yields. Run posted work immediately on this first
        // read to exercise that ordering without depending on which scheduler wins on this machine.
        var context = SynchronizationContext.Current;
        ValueTask<EncryptedFolder?> firstRead;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new ImmediateContext());
            firstRead = browsing.OfChildrenAsync("sub", toChange: false, Ct);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
        Assert.Null(await firstRead);
        var first = _lying.Listed.Count;

        // Shown again within the time: nothing is asked. Changed: where it is is asked, and what was looked at is not listed again.
        Assert.Null(await browsing.OfChildrenAsync("sub", toChange: false, Ct));
        Assert.Null(await browsing.OfChildrenAsync("sub", toChange: true, Ct));
        Assert.Equal(first, _lying.Listed.Count);

        // Another computer makes the folder at the top encrypted: within 20 seconds, something put into it from here
        // is already encrypted.
        _time.Advance(BrowsingEncryptedFolders.TopKeptFor + TimeSpan.FromSeconds(1));
        _drive.Add("plain", File("plainHeader", "plain", FolderHeader.FileName, FolderHeader.Size));
        _drive.Content["plainHeader"] = FolderHeader.Seal(_code, FolderKey.New());
        Assert.Equal("plain", (await browsing.OfChildrenAsync("sub", toChange: true, Ct))?.RootId);
        Assert.Equal("plain", (await browsing.OfChildrenAsync("plain", toChange: false, Ct))?.RootId);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Without_the_code_a_folder_is_locked_and_opens_once_the_code_is_here()
    {
        _held = null;
        using var browsing = New();
        var locked = await browsing.OfChildrenAsync("inner", toChange: true, Ct);
        Assert.Equal(("private", true), (locked!.RootId, locked.Locked));
        Assert.Throws<FileSystemClientException<string>>(() => EncryptedFileSystemClient.ToDrive(File("new", "inner", "plain.txt", 5), locked));

        // A header of any size the Drive gives is not read whole; the folder is encrypted all the same.
        _drive.Add("plain", File("big", "plain", FolderHeader.FileName, 82));
        _drive.Content["big"] = new byte[100_000];
        Assert.True((await browsing.OfChildrenAsync("plain", toChange: true, Ct))!.Locked);

        _held = _code;
        browsing.LookAgainAtLocked();
        var opened = await browsing.OfChildrenAsync("inner", toChange: true, Ct);
        Assert.Equal(("private", false), (opened!.RootId, opened.Locked));
        Assert.True(opened.Key.Matches(_key));

        // The code forgotten on this computer: locked again, and still an encrypted folder though its header is hidden.
        _held = null;
        _drive.Add("private", File("header", "private", "hidden", FolderHeader.Size));
        browsing.LockAll();
        var again = await browsing.OfChildrenAsync("inner", toChange: true, Ct);
        Assert.Equal(("private", true), (again!.RootId, again.Locked));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Once_the_session_has_ended_nothing_is_answered()
    {
        using var kept = new EncryptedFolder("private", _key);
        _keptHere["private"] = kept;
        var browsing = New();
        Assert.Same(kept, await browsing.OfChildrenAsync("private", toChange: true, Ct));

        // The keys are let go of and the view closed: a transfer queued before is not told "no encrypted folder here".
        browsing.Close();
        _keptHere.Clear();
        _drive.Add("private", File("header", "private", "hidden", FolderHeader.Size));
        var refused = await Assert.ThrowsAsync<FileSystemClientException<string>>(async () => await browsing.OfChildrenAsync("private", toChange: true, Ct));
        Assert.Equal(FileSystemErrorCode.Offline, refused.ErrorCode);
        await Assert.ThrowsAsync<FileSystemClientException<string>>(async () => await browsing.OfItemAsync("inner", null, toChange: false, Ct));
    }

    private sealed class ImmediateContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => callback(state);
    }

    private BrowsingEncryptedFolders New() =>
        new(_lying, Top, id => _keptHere.GetValueOrDefault(id), () => _held, insideHere: null, _time);

    private static NodeInfo<string> File(string id, string parent, string name, long size) =>
        NodeInfo<string>.File().WithId(id).WithParentId(parent).WithName(name).WithSize(size);

    private static NodeInfo<string> Folder(string id, string parent, string name) =>
        NodeInfo<string>.Directory().WithId(id).WithParentId(parent).WithName(name);

    /// <summary>The Drive, answering for some folders with a parent that is not theirs, and counting what is listed.</summary>
    private sealed class Lying(IFileSystemClient<string> drive) : FileSystemClientDecoratorBase<string>(drive)
    {
        public Dictionary<string, string?> Parents { get; } = [];

        public List<string> Listed { get; } = [];

        public override IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            Listed.Add(info.Id!);

            return base.EnumerateAsync(info, cancellationToken);
        }

        public override async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            var own = await base.GetInfoAsync(info, cancellationToken).ConfigureAwait(false);

            return Parents.TryGetValue(info.Id!, out var parent) ? parent == "nowhere" ? throw new FileSystemClientException<string>("Not found", FileSystemErrorCode.ObjectNotFound, info.Id) : own.WithParentId(parent) : own;
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = 1_000_000;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
