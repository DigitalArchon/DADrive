// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Configuration;
using DADrive.Core.Sync;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// DA Drive signed in to the stand-in Proton with a new account: the client makes the volume with keys of its own,
/// and from then on the stand-in Drive keeps whatever the client sends. Proton's timings are shortened.
/// </summary>
internal sealed class ProtonDriveHarness : IDisposable
{
    // A socket path must be short (108 bytes), so the service's runtime folder goes in /tmp.
    private readonly string _runtime = Path.Combine(Path.GetTempPath(), "dad-" + Guid.NewGuid().ToString("N")[..10]);

    public ProtonDriveHarness()
    {
    }

    /// <summary>Another computer of the same user: a setup of its own, signed in to the same stand-in Proton.</summary>
    public ProtonDriveHarness(FakeProton proton)
        : this()
    {
        Proton = proton;
    }

    public TestFolder Folder { get; } = new();

    public FakeProton Proton { get; } = new() { HasVolume = false };

    public RecordingLogger Log { get; init; } = new();

    /// <summary>Which of a test's computers this is ("A", "B"), in the name of a log kept when a wait times out.</summary>
    public string? Name { get; init; }

    /// <summary>Other computers of the same test, whose logs are kept beside this one's when a wait of its times out.</summary>
    public List<ProtonDriveHarness> Others { get; } = [];

    /// <summary>The desktop keyring, kept across restarts of the service (it holds the vault's key).</summary>
    public MemoryKeyring Keyring { get; } = new();

    public DADrivePaths Paths => new(Folder.Combine("config"), Folder.Combine("data"), _runtime) { LogDirectory = Folder.Combine("state", "dadrive") };

    /// <summary>The integrity check's timings; by default it never starts during a test.</summary>
    public Integrity.IntegrityCheckOptions Integrity { get; set; } = new() { StartDelay = TimeSpan.FromDays(1) };

    /// <summary>Changes the service's options for a test (a start limit, a disk that does not answer).</summary>
    public Func<FolderSyncOptions, FolderSyncOptions>? Options { get; set; }

    /// <summary>How far apart two looks for editors of the user's shares are, for a test of a second look; a minute if not set.</summary>
    public TimeSpan? EditorLooksApart { get; set; }

    /// <summary>The change records' timings; the service's own by default.</summary>
    public Sync.RecordsTimings? Records { get; set; }

    public string TrashPath => Folder.Combine("Trash");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Folder.Dispose();
        if (Directory.Exists(_runtime))
        {
            Directory.Delete(_runtime, recursive: true);
        }
    }

    /// <summary>The backend on its own (the Drive browser), signed in.</summary>
    public async Task<IDriveBackend> SignInAsync()
    {
        var vault = await SecretVault.OpenAsync(new MemoryKeyring(), Folder.Combine("vault"), NullLogger.Instance, Ct);
        var provider = new ProtonBackendProvider(Log.Factory(), Settings());
        var start = await provider.BeginSignInAsync(vault, Ct);
        Proton.SignInInBrowser(start.Url!);

        return await start.Completion.WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }

    /// <summary>The whole service, signed in (or, when restarted, resuming the session it kept).</summary>
    /// <param name="before">Settings of the service's own (its timings), made before it starts.</param>
    public async Task<DADriveService> StartServiceAsync(bool signIn = true, Action<DADriveService>? before = null)
    {
        var service = CreateService();
        before?.Invoke(service);

        await service.StartAsync(Ct);
        if (!signIn)
        {
            await WaitUntilAsync(() => service.GetState().Account.SignedIn, "the session resumed");

            return service;
        }

        await service.BeginSignInAsync();
        await WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in");

        return service;
    }

    /// <summary>The whole service, not started.</summary>
    public DADriveService CreateService()
    {
        return new DADriveService(
            Paths,
            new ProtonBackendProvider(Log.Factory(), Settings()),
            Keyring,
            Log.Factory(),
            (Options ?? (options => options))(new FolderSyncOptions
            {
                Trash = new DesktopTrash(TrashPath),
                MinDelayBeforeFileUpload = TimeSpan.FromSeconds(1),
                EventsPollingInterval = TimeSpan.FromSeconds(1),
                MissingLookEvery = TimeSpan.FromMilliseconds(300),
                DriveFolderLookEvery = TimeSpan.FromMilliseconds(500),
                Integrity = Integrity,
                Records = Records,

                // Tests delete for good what they trashed a moment ago; the tests of the wait itself take it as it ships.
                DeleteForGoodAfter = TimeSpan.Zero,
            }));
    }

    public Task WaitUntilAsync(Func<bool> condition, string what) => WaitUntilAsync(() => Task.FromResult(condition()), what);

    /// <param name="what">Asked for only if the wait runs out: it can then say how things stand.</param>
    public Task WaitUntilAsync(Func<bool> condition, Func<string> what) => WaitUntilAsync(() => Task.FromResult(condition()), what);

    public Task WaitUntilAsync(Func<Task<bool>> condition, string what) => WaitUntilAsync(condition, () => what);

    public async Task WaitUntilAsync(Func<Task<bool>> condition, Func<string> what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                var kept = await KeepLogsAsync();

                var problems = Log.Lines.Where(l => l.Contains(" Warning ", StringComparison.Ordinal) || l.Contains(" Error ", StringComparison.Ordinal)).TakeLast(30);
                Assert.Fail($"Timed out waiting for {what()}. Unexpected requests: {string.Join(", ", Proton.Unexpected)}\n{string.Join("\n", problems)}\nSaved log: {kept}");
            }

            await Task.Delay(100, Ct);
        }
    }

    /// <summary>
    /// Waits for <paramref name="condition"/> for as long as <paramref name="progress"/> keeps changing: it gives up only
    /// after 90 seconds in which it stayed the same. For work whose length depends on the machine (a first sync of many
    /// files on a busy one): a fixed limit timed out while the work was well on its way (lab run of 7 December).
    /// </summary>
    public async Task WaitWhileProgressingAsync(Func<bool> condition, Func<object?> progress, string what)
    {
        var last = progress();
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (!condition())
        {
            var now = progress();
            if (!Equals(now, last))
            {
                last = now;
                deadline = DateTime.UtcNow.AddSeconds(90);
            }
            else if (DateTime.UtcNow > deadline)
            {
                var kept = await KeepLogsAsync();
                var problems = Log.Lines.Where(l => l.Contains(" Warning ", StringComparison.Ordinal) || l.Contains(" Error ", StringComparison.Ordinal)).TakeLast(30);
                Assert.Fail($"Timed out waiting for {what}: no progress for 90 s (last: {last}). Unexpected requests: {string.Join(", ", Proton.Unexpected)}\n{string.Join("\n", problems)}\nSaved log: {kept}");
            }

            await Task.Delay(100, Ct);
        }
    }

    /// <summary>This computer's log and those of the others (<see cref="Others"/>), kept; where this one's is.</summary>
    private async Task<string> KeepLogsAsync()
    {
        foreach (var other in Others)
        {
            await other.KeepLogAsync();
        }

        return await KeepLogAsync();
    }

    /// <summary>The captured log, kept next to the tests for a failure that does not come again when looked for; where it is.</summary>
    public async Task<string> KeepLogAsync()
    {
        var kept = Path.Combine(AppContext.BaseDirectory, "wait-timeouts", $"{TestContext.Current.Test?.TestDisplayName ?? "test"}-{DateTime.UtcNow:HHmmss}{(Name is null ? string.Empty : "-" + Name)}.log".Replace('/', '_'));
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        await File.WriteAllLinesAsync(kept, Log.Lines, CancellationToken.None);

        return kept;
    }

    /// <summary>
    /// A file with a modification time a minute ago, so the engine does not hold it back as just changed. It is
    /// written elsewhere and moved into place, as an editor saves: the sync folder sees it once, complete. Written
    /// in place and given its time afterwards, the engine is already uploading it by then, drops that upload because
    /// the file changed under it, and does not look again for a minute.
    /// </summary>
    public static async Task WriteOldAsync(string path, string text) => await WriteOldAsync(path, System.Text.Encoding.UTF8.GetBytes(text));

    public static async Task WriteOldAsync(string path, byte[] content)
    {
        var staged = Path.Combine(Staging.Value, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(staged, content, Ct);
        File.SetLastWriteTimeUtc(staged, DateTime.UtcNow.AddMinutes(-1));
        File.Move(staged, path, overwrite: true);
    }

    /// <summary>Beside the tests' folders, so on their file system (a move, not a copy) and in no sync folder.</summary>
    private static readonly Lazy<string> Staging = new(() =>
    {
        using var probe = new TestFolder();

        return Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(probe.Path)!, $".staged-{Environment.ProcessId}")).FullName;
    });

    private ProtonApiSettings Settings() => new()
    {
        TestNetwork = () => new Forwarder(Proton),

        // The sign-in page is "signed in on" at once here: asked about every 20 ms, not every five seconds. This
        // provider's own setting: it was one for the whole process, set by each harness and put back when it ended,
        // so that a test still signing in could be left with another's five seconds.
        SignInPollInterval = TimeSpan.FromMilliseconds(20),

        // In proportion to the looks at the change feed, which here come every second (Proton's: every 90 seconds,
        // an answer shared for 10). Left at 10 seconds, each change on the Drive would wait that long to be seen.
        EventsShareWindow = TimeSpan.FromMilliseconds(100),

        // Proton's client waits at least 20 seconds between two looks at the change feed.
        TestConfiguration = new Dictionary<string, string?> { ["DriveApi:EventsThrottleInterval"] = "00:00:00.1" },

        EditorLooksApart = EditorLooksApart,
    };
}
