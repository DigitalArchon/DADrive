// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Adapter.OperationExecution;
using Proton.Drive.Sdk.Sync.Adapter.Trees.Adapter;
using Proton.Drive.Sdk.Sync.Adapter.UpdateDetection.StateBased.Enumeration;
using Proton.Drive.Sdk.Sync.DataAccess;
using Proton.Drive.Sdk.Sync.DataAccess.Databases;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.Trees;
using Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.Trees.Operations;
using Proton.Drive.Shared.Extensions;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// Engine patch 0050 (Proton's own fix, of its 3.2.0): the engine marks a folder with what is still to be looked at in it.
/// A failed operation, or a failed reading, that adds a mark took the others away, and what they stood for (new items in
/// the folder, say) was not looked at until the whole sync folder was read again. The two steps are put before a folder
/// with such marks here: that a failure lands on one that has them is a matter of moments in a running engine.
/// </summary>
public sealed class FailureMarksTests : IDisposable
{
    private const int Volume = 1;
    private const long Folder = 3;
    private const long Item = 4;

    private readonly TestFolder _temp = new();
    private readonly RemoteAdapterDatabase _database;
    private readonly AdapterTree<long, string> _tree;

    public FailureMarksTests()
    {
        _database = new RemoteAdapterDatabase(new DatabaseConfig(_temp.Combine("tree.sqlite")));
        _database.Open();
        _tree = new AdapterTree<long, string>(_database.AdapterTreeRepository, new AdapterTreeNodeFactory<long, string>());
        Create(2, _tree.Root.Id, "root", NodeType.Directory, "Sync", AdapterNodeStatus.Synced);
        Create(Folder, 2, "folder", NodeType.Directory, "Trip", AdapterNodeStatus.Synced);
        Create(Item, Folder, "item", NodeType.File, "photo.jpg", AdapterNodeStatus.Synced);
    }

    public void Dispose()
    {
        _database.Close();
        _temp.Dispose();
    }

    /// <summary>An upload finds the file changed on the Drive meanwhile, or gone: the file, or its folder, is to be looked at again.</summary>
    [Theory]
    [InlineData(FileSystemErrorCode.ObjectNotFound, Folder, AdapterNodeStatus.DirtyAttributes, AdapterNodeStatus.DirtyChildren)]
    [InlineData(FileSystemErrorCode.PathNotFound, Folder, AdapterNodeStatus.DirtyAttributes, AdapterNodeStatus.DirtyChildren)]
    [InlineData(FileSystemErrorCode.MetadataMismatch, Item, AdapterNodeStatus.DirtyParent, AdapterNodeStatus.DirtyAttributes)]
    public void An_operation_that_fails_adds_its_mark_to_those_there(FileSystemErrorCode error, long marked, AdapterNodeStatus there, AdapterNodeStatus added)
    {
        Mark(marked, there);

        new FailureStep<long, string>(NullLogger<FailureStep<long, string>>.Instance, _tree).Execute(
            new FileSystemClientException<string>(error, "item", innerException: null),
            NodeInfo<string>.File().WithId("item").WithParentId("folder").WithName("photo.jpg").WithRoot(new RootInfo<string>(1, Volume, "root")),
            destinationInfo: null);

        Assert.Equal(AdapterNodeStatus.Synced | there | added, StatusOf(marked));
    }

    /// <summary>A file asked about is not there any more, in a folder that is still to be read for new items: it still is.</summary>
    [Fact]
    public void A_reading_that_fails_adds_its_mark_to_those_there()
    {
        Mark(Item, AdapterNodeStatus.DirtyAttributes);
        Mark(Folder, AdapterNodeStatus.DirtyChildren);

        new EnumerationFailureStep<long, string>(NullLogger<EnumerationFailureStep<long, string>>.Instance, _tree).Execute(
            new FileSystemClientException<string>(FileSystemErrorCode.ObjectNotFound, "item", innerException: null),
            _tree.NodeByIdOrDefault(Item)!.Model);

        Assert.Equal(AdapterNodeStatus.Synced | AdapterNodeStatus.DirtyChildren | AdapterNodeStatus.DirtyAttributes, StatusOf(Folder));
        Assert.Equal(AdapterNodeStatus.Synced | AdapterNodeStatus.DirtyAttributes | AdapterNodeStatus.DirtyDeleted, StatusOf(Item));
    }

    private AdapterNodeStatus StatusOf(long id) => _tree.NodeByIdOrDefault(id)!.Model.Status;

    private void Mark(long id, AdapterNodeStatus mark) =>
        _tree.Operations.Execute(new Operation<AdapterTreeNodeModel<long, string>>(OperationType.Update, _tree.NodeByIdOrDefault(id)!.Model.Copy().WithAppendedFlags(mark)));

    private void Create(long id, long parent, string driveId, NodeType type, string name, AdapterNodeStatus status) =>
        _tree.Operations.Execute(new Operation<AdapterTreeNodeModel<long, string>>(
            OperationType.Create,
            new AdapterTreeNodeModel<long, string>
            {
                Id = id,
                ParentId = parent,
                AltId = (Volume, driveId),
                Type = type,
                Name = name,
                Status = status,
            }));
}
