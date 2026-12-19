// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Sync.Client.Sdk;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// Proton's SDK client for what others share with the user: a client of its own, with a cache of its own, as Photos
/// has. The SDK keeps a share's key by the share's ID alone, and checks the share's signature only when it reads the
/// share; read for "Shared with me", with the keys of other people pinned as first met, a share of the server's making
/// stayed in the one cache, and was later taken unchecked as the root of items of the user's own Drive, whose keys,
/// and so whose uploads, were then the server's (review of 01a6a8d, finding 1). The user's own Drive is never read
/// through this client, and what it reads never serves the user's own Drive.
/// </summary>
internal sealed class SharedContentClients(SdkClientFactory factory) : IDisposable
{
    /// <summary>The client, made anew after a new session as the main one is.</summary>
    public ProtonDriveClient Client() => factory.GetOrCreateClient();

    public void Dispose() => factory.Dispose();
}
