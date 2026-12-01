// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using DADrive.Secrets;
using DADrive.Sync.TestDrive;

namespace DADrive.Core.Backend;

/// <summary>A sign-in under way.</summary>
/// <param name="Url">The page to open in the browser; null when no browser is needed.</param>
/// <param name="Completion">Completes with the signed-in account, or fails or is cancelled.</param>
public sealed record SignInStart(string? Url, Task<IDriveBackend> Completion);

/// <summary>What a sign-in with the password asked in DA Drive needs next.</summary>
public enum PasswordSignInNext
{
    /// <summary>Signed in: <see cref="PasswordSignInStep.Backend"/> is the account.</summary>
    Done,

    /// <summary>The code of the account's second step (from an authenticator app).</summary>
    Code,

    /// <summary>The account's second password, which unlocks its keys (Proton's "mailbox password").</summary>
    MailboxPassword,
}

/// <summary>Where a sign-in with the password stands.</summary>
/// <param name="Backend">The account, once signed in.</param>
/// <param name="Continuation">Goes on with what is asked next; disposed, the sign-in is given up.</param>
/// <param name="Problem">Why the last answer was not taken (a code that is not right, say), in words for the user.</param>
public sealed record PasswordSignInStep(PasswordSignInNext Next, IDriveBackend? Backend, IPasswordSignInContinuation? Continuation, string? Problem = null);

/// <summary>A sign-in with the password that waits for the user's next answer.</summary>
public interface IPasswordSignInContinuation : IAsyncDisposable
{
    /// <param name="answer">The code, or the mailbox password, as <see cref="PasswordSignInStep.Next"/> asked.</param>
    Task<PasswordSignInStep> ContinueAsync(string answer, CancellationToken cancellationToken);
}

/// <summary>Signs in to, restores and signs out of a kind of Drive account.</summary>
public interface IBackendProvider
{
    string Kind { get; }

    /// <summary>The account signed in last time, if its session can still be used.</summary>
    Task<IDriveBackend?> RestoreAsync(SecretVault? vault, CancellationToken cancellationToken);

    /// <param name="cancellationToken">Cancels the whole sign-in, including the wait for the user.</param>
    Task<SignInStart> BeginSignInAsync(SecretVault? vault, CancellationToken cancellationToken);

    /// <summary>
    /// Signs in with the account name and password typed into DA Drive, not into a page the server sends; what is asked
    /// next, if anything, comes back with the step.
    /// </summary>
    Task<PasswordSignInStep> SignInWithPasswordAsync(SecretVault? vault, string username, string password, CancellationToken cancellationToken);

    /// <summary>The user signs out: everything stored for the account goes.</summary>
    /// <returns>Whether the session was ended at the Drive's end too (it answered in time).</returns>
    Task<bool> SignOutAsync(IDriveBackend backend, SecretVault? vault, CancellationToken cancellationToken);

    /// <summary>
    /// The session ended without the user signing out (the server ended it, or it could not be resumed): the session
    /// goes, but what protects the account's data from a server that ends sessions on purpose is kept.
    /// </summary>
    Task SessionEndedAsync(IDriveBackend backend, SecretVault? vault, CancellationToken cancellationToken) =>
        SignOutAsync(backend, vault, cancellationToken);
}

/// <summary>
/// The development stand-in. "Signing in" makes a small sample Drive, which is saved in the data folder so that
/// it survives a restart. Nothing leaves the computer.
/// </summary>
public sealed class TestBackendProvider : IBackendProvider
{
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(5);

    private readonly string _statePath;
    private readonly ILogger _logger;

    public TestBackendProvider(string dataDirectory, ILogger logger)
    {
        _statePath = Path.Combine(dataDirectory, "test-drive.json");
        _logger = logger;
    }

    public string Kind => "test";

    public Task<IDriveBackend?> RestoreAsync(SecretVault? vault, CancellationToken cancellationToken)
    {
        if (!File.Exists(_statePath))
        {
            return Task.FromResult<IDriveBackend?>(null);
        }

        var drive = FakeDrive.Load(File.ReadAllText(_statePath));

        return Task.FromResult<IDriveBackend?>(new SavingTestBackend(drive, _statePath, _logger));
    }

    public Task<SignInStart> BeginSignInAsync(SecretVault? vault, CancellationToken cancellationToken)
    {
        async Task<IDriveBackend> CompleteAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);

            var drive = new FakeDrive();
            drive.CreateFolder("Documents");
            drive.CreateFolder("Documents/Taxes");
            drive.CreateFolder("Photos");
            drive.PutFile("Documents/Welcome.txt", "This Drive is a stand-in for development. Nothing here leaves this computer.\n");
            drive.PutFile("Documents/Taxes/2025.txt", "Sample file.\n");
            drive.PutFile("Photos/README.txt", "Sample file.\n");

            var backend = new SavingTestBackend(drive, _statePath, _logger);
            backend.SaveNow();

            return backend;
        }

        return Task.FromResult(new SignInStart(null, CompleteAsync()));
    }

    /// <summary>Any name and password make the sample Drive, as the browser sign-in does.</summary>
    public async Task<PasswordSignInStep> SignInWithPasswordAsync(SecretVault? vault, string username, string password, CancellationToken cancellationToken)
    {
        var start = await BeginSignInAsync(vault, cancellationToken).ConfigureAwait(false);

        return new PasswordSignInStep(PasswordSignInNext.Done, await start.Completion.ConfigureAwait(false), null);
    }

    public Task<bool> SignOutAsync(IDriveBackend backend, SecretVault? vault, CancellationToken cancellationToken)
    {
        File.Delete(_statePath);

        return Task.FromResult(true);
    }

    /// <summary>The stand-in, saved to disk a few seconds after it changes, and when it is closed.</summary>
    private sealed class SavingTestBackend : IDriveBackend
    {
        private readonly TestDriveBackend _inner;
        private readonly string _path;
        private readonly ILogger _logger;
        private readonly Timer _timer;
        private long _savedVersion = -1;

        public SavingTestBackend(FakeDrive drive, string path, ILogger logger)
        {
            _inner = new TestDriveBackend(drive);
            _path = path;
            _logger = logger;
            _timer = new Timer(_ => SaveIfChanged(), null, SaveInterval, SaveInterval);
        }

        public event EventHandler? ConnectionChanged
        {
            add => _inner.ConnectionChanged += value;
            remove => _inner.ConnectionChanged -= value;
        }

        public event EventHandler<string>? Ended
        {
            add => _inner.Ended += value;
            remove => _inner.Ended -= value;
        }

        public string Kind => _inner.Kind;

        public string AccountId => _inner.AccountId;

        public string? ConnectionProblem => _inner.ConnectionProblem;

        public string AccountName => _inner.AccountName;

        public string VolumeId => _inner.VolumeId;

        public string ShareId => _inner.ShareId;

        public string RootFolderId => _inner.RootFolderId;

        public Proton.Drive.Sdk.Sync.Shared.FileSystem.IRemoteFileSystemClientFactory FileSystemClients => _inner.FileSystemClients;

        public Proton.Drive.Sdk.Sync.Shared.FileSystem.IRemoteEventLogClientFactory EventLogClients => _inner.EventLogClients;

        public IDriveBrowser Browser => _inner.Browser;

        public Task<StorageUse> GetStorageUseAsync(CancellationToken cancellationToken) => _inner.GetStorageUseAsync(cancellationToken);

        public Task WaitUntilReadyAsync(CancellationToken cancellationToken) => _inner.WaitUntilReadyAsync(cancellationToken);

        public void SaveNow()
        {
            lock (_timer)
            {
                var version = _inner.Drive.Version;
                var temporary = _path + ".new";
                File.WriteAllText(temporary, _inner.Drive.Save());
                File.Move(temporary, _path, overwrite: true);
                _savedVersion = version;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
            if (File.Exists(_path))
            {
                SaveIfChanged();
            }
        }

        private void SaveIfChanged()
        {
            try
            {
                if (_inner.Drive.Version != _savedVersion)
                {
                    SaveNow();
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning("Could not save the test Drive: {ExceptionType}", ex.GetType().Name);
            }
        }
    }
}
