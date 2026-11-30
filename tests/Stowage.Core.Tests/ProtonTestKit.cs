// SPDX-License-Identifier: GPL-3.0-or-later

using Stowage.Secrets;

namespace Stowage.Core.Tests;

/// <summary>Hands requests to the fake, which outlives the handlers the HTTP client factory makes and disposes.</summary>
internal sealed class Forwarder(HttpMessageHandler target) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _invoker = new(target, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _invoker.SendAsync(request, cancellationToken);
}

internal sealed class MemoryKeyring : ISecretStore
{
    private readonly Dictionary<string, string> _secrets = [];

    public Task<string?> LookupAsync(string name, CancellationToken cancellationToken) => Task.FromResult(_secrets.GetValueOrDefault(name));

    public Task StoreAsync(string name, string label, string secret, CancellationToken cancellationToken)
    {
        _secrets[name] = secret;

        return Task.CompletedTask;
    }

    public Task<bool> ClearAsync(string name, CancellationToken cancellationToken) => Task.FromResult(_secrets.Remove(name));
}
