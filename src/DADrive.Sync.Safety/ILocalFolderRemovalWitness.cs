// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Safety;

/// <summary>
/// Told by the folder watcher, at the moment it happens and before the engine hears of it, that a local
/// folder was removed from a sync folder (deleted, or moved out). This is what separates "the user
/// removed this folder" from "this folder is, for whatever reason, not there".
/// </summary>
public interface ILocalFolderRemovalWitness
{
    /// <param name="syncRootPath">The sync folder it happened in.</param>
    /// <param name="folderId">The file ID of the folder that was removed.</param>
    /// <param name="parentId">The ID of the folder it was in, and <paramref name="name"/> its name there, where the watcher knew them (0 and null otherwise).</param>
    void OnFolderRemoved(string syncRootPath, long folderId, long parentId = 0, string? name = null);
}
