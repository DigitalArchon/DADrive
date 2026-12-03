// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Secrets;

namespace DADrive.Core.Tests;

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

    /// <summary>When set, a lookup waits for it, as a locked keyring waits for the user to unlock it.</summary>
    public TaskCompletionSource? Locked { get; set; }

    /// <summary>Completed once a lookup is waiting on <see cref="Locked"/>.</summary>
    public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When set, the keyring cannot be used at all, for this reason (no keyring in the session, say).</summary>
    public KeyringProblem? Unavailable { get; set; }

    /// <summary>How many times the keyring was asked for something: each time can put a question on the user's screen.</summary>
    public int Asks { get; private set; }

    public async Task<string?> LookupAsync(string name, CancellationToken cancellationToken)
    {
        Asks++;
        if (Unavailable is { } problem)
        {
            throw new SecretStoreUnavailableException("Object does not exist at path “/org/freedesktop/secrets/collection/login”", problem);
        }

        if (Locked is { } locked)
        {
            Asked.TrySetResult();
            await locked.Task.WaitAsync(cancellationToken);
        }

        return _secrets.GetValueOrDefault(name);
    }

    public Task StoreAsync(string name, string label, string secret, CancellationToken cancellationToken)
    {
        _secrets[name] = secret;

        return Task.CompletedTask;
    }

    public Task<bool> ClearAsync(string name, CancellationToken cancellationToken) => Task.FromResult(_secrets.Remove(name));

    /// <summary>Another keyring is in use in the session (or this one was reset): what was kept in it is out of reach. Gives what it held.</summary>
    public Dictionary<string, string> TakeAway()
    {
        var held = new Dictionary<string, string>(_secrets);
        _secrets.Clear();

        return held;
    }

    /// <summary>The keyring that was out of reach is in use again.</summary>
    public void PutBack(Dictionary<string, string> held)
    {
        foreach (var (name, secret) in held)
        {
            _secrets[name] = secret;
        }
    }
}
