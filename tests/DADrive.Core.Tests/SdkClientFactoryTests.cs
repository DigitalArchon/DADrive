// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Client.Sdk;
using Proton.Drive.Shared.Devices;
using DADrive.Core.Backend.ProtonAccount;

namespace DADrive.Core.Tests;

/// <summary>
/// Engine patch 0051 (Proton's own fix, of its 3.2.0): two that ask for Proton's SDK client at the same moment, a sync
/// folder that starts as the Drive page is opened, say, get the same one. Each made one before, and the one that a later
/// session start did not know of was never closed; or one closed what the other had just been given.
/// </summary>
public sealed class SdkClientFactoryTests
{
    [Fact]
    public async Task Two_who_ask_for_the_client_at_the_same_moment_get_the_same_one()
    {
        await using var api = ProtonApi.Create(null, NullLoggerFactory.Instance);
        using var identity = new FirstCallHeld();
        using var factory = ActivatorUtilities.CreateInstance<SdkClientFactory>(api.Services, identity);

        // The first is making the client; the second asks.
        var first = Task.Run(factory.GetOrCreateClient, TestContext.Current.CancellationToken);
        Assert.True(await identity.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        var second = Task.Run(factory.GetOrCreateClient, TestContext.Current.CancellationToken);

        // It has its chance to make another: it took that within a few milliseconds.
        await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken));
        identity.Release();

        Assert.Same(await first, await second);
        Assert.Same(await first, factory.GetOrCreateClient());
    }

    /// <summary>Asked for while a client is made: keeps the first who asks waiting.</summary>
    private sealed class FirstCallHeld : IClientInstanceIdentityProvider, IDisposable
    {
        private readonly ManualResetEventSlim _go = new();
        private int _calls;

        public TaskCompletionSource<bool> Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string GetClientInstanceId()
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Reached.TrySetResult(true);
                _go.Wait(TimeSpan.FromSeconds(30));
            }

            return "test";
        }

        public void Release() => _go.Set();

        public void Dispose() => _go.Dispose();
    }
}
