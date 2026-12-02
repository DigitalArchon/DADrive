// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Secrets.Tests;

/// <summary>
/// The real keyring, through libsecret. These run only when tests/run-keyring-tests.sh starts them, which
/// gives them a private keyring daemon on a private session bus; run any other way they are skipped, so
/// they never touch the keyring of the person running the tests.
/// </summary>
public sealed class KeyringSecretStoreTests
{
    /// <summary>
    /// A keyring the tests may write to: the private one tests/run-keyring-tests.sh starts, or, with
    /// DADRIVE_TEST_SESSION_KEYRING=1, the session's own keyring. Only for throwaway lab machines; it is how
    /// keyrings other than GNOME Keyring (KDE's) get tested. Test items go under a profile of their own and are removed.
    /// </summary>
    private static readonly bool PrivateKeyring =
        Environment.GetEnvironmentVariable("DADRIVE_TEST_PRIVATE_KEYRING") == "1" || Environment.GetEnvironmentVariable("DADRIVE_TEST_SESSION_KEYRING") == "1";
    private static readonly string? HangingBusSocket = Environment.GetEnvironmentVariable("DADRIVE_TEST_HANGING_BUS_SOCKET");

    private readonly KeyringSecretStore _store = new("test-" + Guid.NewGuid().ToString("N"), NullLogger.Instance, TimeSpan.FromSeconds(20));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_secret_is_stored_found_replaced_and_removed()
    {
        Assert.SkipUnless(PrivateKeyring, "Needs the private keyring set up by tests/run-keyring-tests.sh");

        Assert.Null(await _store.LookupAsync("item", Ct));

        await _store.StoreAsync("item", "DA Drive test item", "first", Ct);
        Assert.Equal("first", await _store.LookupAsync("item", Ct));

        await _store.StoreAsync("item", "DA Drive test item", "second", Ct);
        Assert.Equal("second", await _store.LookupAsync("item", Ct));

        Assert.True(await _store.ClearAsync("item", Ct));
        Assert.Null(await _store.LookupAsync("item", Ct));
        Assert.False(await _store.ClearAsync("item", Ct));
    }

    [Fact]
    public async Task Profiles_and_names_keep_secrets_apart()
    {
        Assert.SkipUnless(PrivateKeyring, "Needs the private keyring set up by tests/run-keyring-tests.sh");

        var other = new KeyringSecretStore("test-" + Guid.NewGuid().ToString("N"), NullLogger.Instance, TimeSpan.FromSeconds(20));
        await _store.StoreAsync("item", "DA Drive test item", "mine", Ct);
        await _store.StoreAsync("other-item", "DA Drive test item", "also mine", Ct);

        Assert.Null(await other.LookupAsync("item", Ct));
        Assert.Equal("also mine", await _store.LookupAsync("other-item", Ct));
        Assert.Equal("mine", await _store.LookupAsync("item", Ct));

        await _store.ClearAsync("item", Ct);
        await _store.ClearAsync("other-item", Ct);
    }

    [Fact]
    public async Task Text_outside_ascii_survives_the_round_trip()
    {
        Assert.SkipUnless(PrivateKeyring, "Needs the private keyring set up by tests/run-keyring-tests.sh");

        await _store.StoreAsync("item", "DA Drive test item", "pässwörd 日本 🔑", Ct);
        Assert.Equal("pässwörd 日本 🔑", await _store.LookupAsync("item", Ct));
        await _store.ClearAsync("item", Ct);
    }

    [Fact]
    public async Task The_vault_works_on_the_real_keyring()
    {
        Assert.SkipUnless(PrivateKeyring, "Needs the private keyring set up by tests/run-keyring-tests.sh");

        var directory = Path.Combine(AppContext.BaseDirectory, "work", Guid.NewGuid().ToString("N"));
        try
        {
            var vault = await SecretVault.OpenAsync(_store, directory, NullLogger.Instance, Ct);
            vault.WriteString("session", "token");

            Assert.Equal("token", (await SecretVault.OpenAsync(_store, directory, NullLogger.Instance, Ct)).ReadString("session"));

            await SecretVault.DestroyAsync(_store, directory, Ct);
            Assert.Null(await _store.LookupAsync("vault-key", Ct));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task A_keyring_that_never_answers_is_given_up_on_in_time()
    {
        Assert.SkipUnless(HangingBusSocket is not null, "Needs the silent bus set up by tests/run-keyring-tests.sh");

        SilentBus.EnsureListening(HangingBusSocket!);

        // Two minutes are given to a keyring that is there and asks the user something; one that is not there at all is
        // not waited on for them (nor for the 25 seconds the session bus takes to give up starting one).
        var store = new KeyringSecretStore("test", NullLogger.Instance, TimeSpan.FromMinutes(2), serviceLimit: TimeSpan.FromSeconds(3));
        var start = Stopwatch.GetTimestamp();

        var refused = await Assert.ThrowsAsync<SecretStoreUnavailableException>(() => store.LookupAsync("item", Ct));

        Assert.InRange(Stopwatch.GetElapsedTime(start).TotalSeconds, 2.5, 8);
        Assert.Equal(KeyringProblem.NoService, refused.Problem);
    }

    [Theory]
    [InlineData("Object does not exist at path “/org/freedesktop/secrets/collection/login”", KeyringProblem.NoKeyringYet)]
    [InlineData("The name org.freedesktop.secrets was not provided by any .service files", KeyringProblem.NoService)]
    [InlineData("Cannot autolaunch D-Bus without X11 $DISPLAY", KeyringProblem.NoService)]
    [InlineData("Could not connect: No such file or directory", KeyringProblem.NoService)]
    [InlineData("The prompt was dismissed", KeyringProblem.Other)]
    [InlineData(null, KeyringProblem.Other)]
    public void What_the_keyring_says_is_sorted_into_what_the_user_can_do_about_it(string? said, KeyringProblem problem)
    {
        // The first is what a desktop that never had a keyring said on a real computer, when its question about
        // making one could not be shown.
        Assert.Equal(problem, KeyringSecretStore.ProblemOf(said));
    }

    [Fact]
    public async Task Cancelling_returns_control_at_once()
    {
        Assert.SkipUnless(HangingBusSocket is not null, "Needs the silent bus set up by tests/run-keyring-tests.sh");

        SilentBus.EnsureListening(HangingBusSocket!);

        var store = new KeyringSecretStore("test", NullLogger.Instance, TimeSpan.FromMinutes(2));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var start = Stopwatch.GetTimestamp();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.LookupAsync("item", cancel.Token));

        Assert.InRange(Stopwatch.GetElapsedTime(start).TotalSeconds, 0.3, 4);
    }

    /// <summary>Something that accepts connections on the session bus address and never says a word.</summary>
    private static class SilentBus
    {
        private static readonly Lock Lock = new();
        private static readonly List<Socket> Accepted = [];
        private static Socket? _listener;

        public static void EnsureListening(string path)
        {
            lock (Lock)
            {
                if (_listener is not null)
                {
                    return;
                }

                File.Delete(path);
                _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                _listener.Bind(new UnixDomainSocketEndPoint(path));
                _listener.Listen(16);

                var thread = new Thread(() =>
                {
                    try
                    {
                        while (true)
                        {
                            var connection = _listener.Accept();
                            lock (Accepted)
                            {
                                Accepted.Add(connection);
                            }
                        }
                    }
                    catch (SocketException)
                    {
                    }
                })
                { IsBackground = true };
                thread.Start();
            }
        }
    }
}
