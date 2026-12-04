// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Sync;

/// <summary>A sync folder that must not start as things are: its message says why, and what to do, on its card.</summary>
public sealed class FolderStartRefusedException(string message) : Exception(message);
