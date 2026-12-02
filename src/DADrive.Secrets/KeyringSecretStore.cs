// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using DADrive.Secrets.Interop;

namespace DADrive.Secrets;

/// <summary>Why the keyring could not be used, as far as it can be told: for saying it to the user in words that help.</summary>
public enum KeyringProblem
{
    /// <summary>Refused, or failed, in a way not told apart; the exception's message has what the keyring said.</summary>
    Other,

    /// <summary>The library that speaks to the keyring (libsecret) is not on this computer.</summary>
    NotInstalled,

    /// <summary>Nothing answered for the keyring in this desktop session.</summary>
    NoService,

    /// <summary>There is no keyring to keep secrets in, and none was made (the desktop's question was closed, or could not be shown).</summary>
    NoKeyringYet,

    /// <summary>The keyring is there and did not answer in time: usually its question to the user (unlock it?) went unanswered.</summary>
    NoAnswer,
}

/// <summary>The keyring could not be used: none running, locked and not unlocked in time, refused, or no answer.</summary>
public sealed class SecretStoreUnavailableException : Exception
{
    public SecretStoreUnavailableException(string message, KeyringProblem problem = KeyringProblem.Other)
        : base(message)
    {
        Problem = problem;
    }

    /// <summary>What kind of failure it was. The message is for the log; this is for what the user is told.</summary>
    public KeyringProblem Problem { get; }
}

/// <summary>Keeps short secrets in a store that protects them at rest.</summary>
public interface ISecretStore
{
    /// <returns>The secret, or null if there is none under that name.</returns>
    /// <exception cref="SecretStoreUnavailableException">The store could not be asked.</exception>
    Task<string?> LookupAsync(string name, CancellationToken cancellationToken);

    /// <exception cref="SecretStoreUnavailableException">The store could not be asked.</exception>
    Task StoreAsync(string name, string label, string secret, CancellationToken cancellationToken);

    /// <returns>Whether there was something to remove.</returns>
    /// <exception cref="SecretStoreUnavailableException">The store could not be asked.</exception>
    Task<bool> ClearAsync(string name, CancellationToken cancellationToken);
}

/// <summary>
/// Keeps secrets in the desktop's keyring through libsecret (GNOME Keyring, KDE's secret service, or any
/// other Secret Service provider).
/// </summary>
/// <remarks>
/// <para>
/// A keyring call can take a while: the keyring may be locked and ask the user to unlock it, or the service
/// may not answer at all. Every call therefore runs on a thread of its own and is given a fixed time. When
/// the time is up the call is cancelled; if it still does not return, it is let go of, and whatever it
/// returns later is thrown away. The caller always gets an answer, or an exception, within that time.
/// </para>
/// <para>
/// Items are found by attributes: the application ("dadrive"), a profile and the item's name. Nothing
/// else about the user is stored in the attributes, which other programs can read.
/// </para>
/// </remarks>
public sealed class KeyringSecretStore : ISecretStore
{
    private const string SchemaName = "dadrive.Secret";
    private const string ApplicationAttribute = "application";
    private const string ProfileAttribute = "profile";
    private const string NameAttribute = "name";
    private const string ApplicationValue = "dadrive";

    /// <summary>How long a call that may need the user (to unlock the keyring) is given.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long the keyring is given to be there at all, before anything is asked of it. A keyring that is running
    /// answers this at once; where none is, the session bus would otherwise be waited on for 25 seconds while it
    /// tries to start one (a remote desktop session, for one, whose bus cannot).
    /// </summary>
    public static readonly TimeSpan ServiceLimit = TimeSpan.FromSeconds(10);

    /// <summary>How long a call that timed out is given to stop after being cancelled, before it is let go of.</summary>
    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(2);

    private readonly string _profile;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _serviceLimit;
    private readonly ILogger _logger;

    /// <summary>The keyring has been found to be there: it is not asked again whether it is.</summary>
    private volatile bool _serviceSeen;

    /// <param name="profile">Separates independent sets of secrets, such as test runs from real use.</param>
    /// <param name="serviceLimit">How long the keyring is given to be there at all; <see cref="ServiceLimit"/> if not given, and never more than <paramref name="timeout"/>.</param>
    public KeyringSecretStore(string profile, ILogger logger, TimeSpan? timeout = null, TimeSpan? serviceLimit = null)
    {
        _profile = profile;
        _logger = logger;
        _timeout = timeout ?? DefaultTimeout;
        _serviceLimit = serviceLimit ?? ServiceLimit;
        if (_serviceLimit > _timeout)
        {
            _serviceLimit = _timeout;
        }
    }

    public Task<string?> LookupAsync(string name, CancellationToken cancellationToken)
    {
        return RunAsync("look up", name, LookupCall(), cancellationToken);
    }

    public Task StoreAsync(string name, string label, string secret, CancellationToken cancellationToken)
    {
        return RunAsync("store", name, StoreCall(label, secret), cancellationToken);
    }

    public async Task<bool> ClearAsync(string name, CancellationToken cancellationToken)
    {
        return await RunAsync("remove", name, ClearCall(), cancellationToken).ConfigureAwait(false) is not null;
    }

    private static unsafe Call LookupCall() => (schema, attributes, cancellable, error) =>
    {
        var password = LibSecret.LookupSync(schema, attributes, cancellable, error);
        if (password == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(password);
        }
        finally
        {
            LibSecret.PasswordFree(password);
        }
    };

    private static unsafe Call StoreCall(string label, string secret) => (schema, attributes, cancellable, error) =>
        LibSecret.StoreSync(schema, attributes, collection: null, label, secret, cancellable, error) != 0 ? string.Empty : null;

    /// <summary>Returns an empty string when something was removed, null when there was nothing to remove.</summary>
    private static unsafe Call ClearCall() => (schema, attributes, cancellable, error) =>
        LibSecret.ClearSync(schema, attributes, cancellable, error) != 0 ? string.Empty : null;

    private static nint Utf8(string value) => Marshal.StringToCoTaskMemUTF8(value);

    /// <summary>Connects to the keyring's service, nothing more: answered at once by a keyring that is running.</summary>
    private static unsafe Call ServiceCall() => (_, _, cancellable, error) =>
    {
        var service = LibSecret.ServiceGetSync(0, cancellable, error);
        if (service == 0)
        {
            return null;
        }

        LibSecret.ObjectUnref(service);

        return string.Empty;
    };

    private async Task<string?> RunAsync(string operation, string name, Call call, CancellationToken cancellationToken)
    {
        if (!LibSecret.IsAvailable())
        {
            throw new SecretStoreUnavailableException("libsecret is not installed, so the desktop keyring cannot be used", KeyringProblem.NotInstalled);
        }

        if (!_serviceSeen)
        {
            // First, and with a shorter limit, whether a keyring is there at all: the calls after it wait much longer,
            // for the user to answer the keyring's question.
            try
            {
                await WaitAsync(Start(string.Empty, ServiceCall()), "reach", _serviceLimit, KeyringProblem.NoService, cancellationToken).ConfigureAwait(false);
            }
            catch (SecretStoreUnavailableException ex) when (ex.Problem == KeyringProblem.Other)
            {
                throw new SecretStoreUnavailableException(ex.Message, KeyringProblem.NoService);
            }

            _serviceSeen = true;
        }

        return await WaitAsync(Start(name, call), operation, _timeout, KeyringProblem.NoAnswer, cancellationToken).ConfigureAwait(false);
    }

    private KeyringWork Start(string name, Call call)
    {
        var work = new KeyringWork(_profile, name, call);
        var thread = new Thread(work.Run) { IsBackground = true, Name = "dadrive-keyring" };
        thread.Start();

        return work;
    }

    private async Task<string?> WaitAsync(KeyringWork work, string operation, TimeSpan limit, KeyringProblem whenNoAnswer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);

        try
        {
            return await work.Completion.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!work.Completion.IsCompleted)
        {
            work.Cancel();

            try
            {
                // Cancelled in time: report the outcome the call reached, usually "cancelled".
                return await work.Completion.WaitAsync(CancelGrace, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("The keyring did not answer a request to {Operation} a secret and was let go of", operation);
            }
            catch (SecretStoreUnavailableException)
            {
            }

            cancellationToken.ThrowIfCancellationRequested();

            throw new SecretStoreUnavailableException($"The keyring did not answer within {limit.TotalSeconds:F0} seconds", whenNoAnswer);
        }
    }

    private unsafe delegate string? Call(nint schema, nint attributes, nint cancellable, LibSecret.GError** error);

    /// <summary>
    /// What a refusal means, from what the keyring's library says of it. Its words are all there is to go by: the two
    /// cases told apart here are the ones a user can do something about.
    /// </summary>
    internal static KeyringProblem ProblemOf(string? message)
    {
        if (message is null)
        {
            return KeyringProblem.Other;
        }

        // No keyring to store in: the default one ("login") does not exist, and making it needed a question to the
        // user that was closed or could not be shown. (libsecret reports the missing collection's path.)
        if (message.Contains("/org/freedesktop/secrets/collection/", StringComparison.Ordinal) && message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            return KeyringProblem.NoKeyringYet;
        }

        // Nothing provides the keyring's name on the bus, or there is no bus.
        if (message.Contains("org.freedesktop.secrets", StringComparison.Ordinal)
            || message.Contains("ServiceUnknown", StringComparison.Ordinal)
            || message.Contains("NameHasNoOwner", StringComparison.Ordinal)
            || message.Contains("Could not connect", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Cannot autolaunch D-Bus", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Error spawning command line", StringComparison.OrdinalIgnoreCase))
        {
            return KeyringProblem.NoService;
        }

        return KeyringProblem.Other;
    }

    /// <summary>
    /// One keyring call and everything native it needs. It owns that memory and frees it itself when the call
    /// returns, however late, so a call that was let go of never touches memory freed under it.
    /// </summary>
    private sealed unsafe class KeyringWork
    {
        private readonly string _profile;
        private readonly string _name;
        private readonly Call _call;
        private readonly TaskCompletionSource<string?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _lock = new();
        private nint _cancellable;

        public KeyringWork(string profile, string name, Call call)
        {
            _profile = profile;
            _name = name;
            _call = call;
        }

        public Task<string?> Completion => _completion.Task;

        public void Cancel()
        {
            lock (_lock)
            {
                if (_cancellable != 0)
                {
                    LibSecret.CancellableCancel(_cancellable);
                }
            }
        }

        public void Run()
        {
            var strings = new List<nint>();
            var schema = (nint)0;
            var attributes = (nint)0;

            try
            {
                schema = (nint)NativeMemory.AllocZeroed(LibSecret.SchemaSize);
                var schemaName = Utf8(SchemaName);
                strings.Add(schemaName);
                *(nint*)schema = schemaName;

                // Three string attributes, then a NULL name that ends the list.
                string[] attributeNames = [ApplicationAttribute, ProfileAttribute, NameAttribute];
                for (var i = 0; i < attributeNames.Length; i++)
                {
                    var attributeName = Utf8(attributeNames[i]);
                    strings.Add(attributeName);
                    var slot = (byte*)schema + LibSecret.SchemaAttributesOffset + (i * 16);
                    *(nint*)slot = attributeName;
                    *(int*)(slot + 8) = LibSecret.SchemaAttributeString;
                }

                attributes = LibSecret.NewStringTable();
                string[] values = [ApplicationValue, _profile, _name];
                for (var i = 0; i < values.Length; i++)
                {
                    var key = Utf8(attributeNames[i]);
                    var value = Utf8(values[i]);
                    strings.Add(key);
                    strings.Add(value);
                    LibSecret.HashTableInsert(attributes, key, value);
                }

                lock (_lock)
                {
                    _cancellable = LibSecret.CancellableNew();
                }

                LibSecret.GError* error = null;
                var result = _call(schema, attributes, _cancellable, &error);

                if (error is not null)
                {
                    var message = error->Message is null ? "unknown error" : Marshal.PtrToStringUTF8((nint)error->Message);
                    LibSecret.ErrorFree(error);
                    _completion.TrySetException(new SecretStoreUnavailableException($"The keyring refused the request: {message}", ProblemOf(message)));

                    return;
                }

                _completion.TrySetResult(result);
            }
            catch (Exception ex)
            {
                // A missing library shows up here as DllNotFoundException or EntryPointNotFoundException.
                _completion.TrySetException(new SecretStoreUnavailableException($"The keyring could not be used: {ex.GetType().Name}"));
            }
            finally
            {
                lock (_lock)
                {
                    if (_cancellable != 0)
                    {
                        LibSecret.ObjectUnref(_cancellable);
                        _cancellable = 0;
                    }
                }

                if (attributes != 0)
                {
                    LibSecret.HashTableUnref(attributes);
                }

                foreach (var pointer in strings)
                {
                    Marshal.ZeroFreeCoTaskMemUTF8(pointer);
                }

                if (schema != 0)
                {
                    NativeMemory.Free((void*)schema);
                }
            }
        }
    }
}
