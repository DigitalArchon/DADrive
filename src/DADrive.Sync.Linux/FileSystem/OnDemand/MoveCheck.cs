// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem.OnDemand;

/// <summary>
/// A rename, move or hard link in a folder with files on demand that the mount asks about before it is made (see
/// <see cref="OnDemandStore.CheckMove"/>). Paths are below the store.
/// </summary>
/// <param name="From">Where the item is.</param>
/// <param name="To">Where it is to go; null for a name that is not valid text (UTF-8), which sync never holds.</param>
/// <param name="Directory">Whether the item is a folder.</param>
/// <param name="Link">A second name for a file (a hard link): the item stays where it is too.</param>
/// <param name="Leaving">The item is in sync now and would not be at <paramref name="To"/>.</param>
internal sealed record MoveCheck(string From, string? To, bool Directory, bool Link, bool Leaving);
