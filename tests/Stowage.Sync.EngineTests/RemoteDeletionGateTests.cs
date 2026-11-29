// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging.Abstractions;
using Stowage.Sync.Linux.FileSystem;
using Stowage.Sync.Linux.Tests;
using Stowage.Sync.Safety;

namespace Stowage.Sync.EngineTests;

/// <summary>The rules of the gate in front of removals from the Drive, on their own.</summary>
public sealed class RemoteDeletionGateTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly string _root;
    private readonly RemoteDeletionGate _gate;
    private readonly List<HeldFolderRemoval> _asked = [];

    public RemoteDeletionGateTests()
    {
        _root = _folder.Combine("sync");
        Directory.CreateDirectory(_root);
        var identity = new SyncRootIdentity(_root, TestFolder.IdOf(_root));

        _gate = new RemoteDeletionGate(() => [identity], new LinuxRootInspector(), NullLogger<RemoteDeletionGate>.Instance);
        _gate.FolderRemovalHeld += (_, held) => _asked.Add(held);
    }

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void A_file_may_be_removed_when_the_sync_folder_is_in_place()
    {
        Assert.Null(_gate.GetRefusal("file-1", "a.txt", isFolder: false));
        Assert.Empty(_gate.HeldFolderRemovals);
    }

    [Fact]
    public void Nothing_may_be_removed_while_the_sync_folder_is_gone()
    {
        Directory.Delete(_root);

        Assert.NotNull(_gate.GetRefusal("file-1", "a.txt", isFolder: false));
        Assert.NotNull(_gate.GetRefusal("folder-1", "docs", isFolder: true));

        // Not even what the user had already agreed to: the question was asked about another situation.
        _gate.ConfirmRemoval("folder-2");
        Assert.NotNull(_gate.GetRefusal("folder-2", "old", isFolder: true));
    }

    [Fact]
    public void Nothing_may_be_removed_while_another_folder_sits_at_the_sync_folders_path()
    {
        // An unmounted disk: the path exists, as an empty folder that is not the sync folder.
        Directory.Move(_root, _root + "-real");
        Directory.CreateDirectory(_root);

        Assert.NotNull(_gate.GetRefusal("file-1", "a.txt", isFolder: false));

        Directory.Delete(_root);
        Directory.Move(_root + "-real", _root);

        Assert.Null(_gate.GetRefusal("file-1", "a.txt", isFolder: false));
    }

    [Fact]
    public void A_folder_removal_nobody_saw_is_held_and_the_user_is_asked_once()
    {
        Assert.NotNull(_gate.GetRefusal("folder-1", "docs", isFolder: true));
        Assert.NotNull(_gate.GetRefusal("folder-1", "docs", isFolder: true));

        var held = Assert.Single(_gate.HeldFolderRemovals);
        Assert.Equal(("folder-1", "docs"), (held.RemoteFolderId, held.Name));
        Assert.Equal([held], _asked);
    }

    [Fact]
    public void A_folder_removal_goes_ahead_once_the_user_confirms_it()
    {
        Assert.NotNull(_gate.GetRefusal("folder-1", "docs", isFolder: true));

        _gate.ConfirmRemoval("folder-1");

        Assert.Null(_gate.GetRefusal("folder-1", "docs", isFolder: true));
        Assert.Empty(_gate.HeldFolderRemovals);
    }

    [Fact]
    public void A_folder_removal_that_was_seen_happening_is_not_held()
    {
        _gate.RecordWitnessedRemoval("folder-1");

        Assert.Null(_gate.GetRefusal("folder-1", "docs", isFolder: true));
        Assert.NotNull(_gate.GetRefusal("folder-2", "other", isFolder: true));
        Assert.Equal(["folder-2"], _gate.HeldFolderRemovals.Select(h => h.RemoteFolderId));
    }
}
