// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A known issue in Proton's engine, not fixed (see "What is not done yet" in the manual): it takes its own upload's
/// echo for an edit made elsewhere when the feed reports the new version before the server's answer to the upload has
/// come back (the SDK uploader commits inside the content copy, and the engine postpones reading the feed only after it).
/// Brought about on purpose by holding that answer until the engine has taken the echo; then what clears it is tried.
/// Explicit, minutes each: run with <c>--explicit only</c> and a <c>--filter-class</c> for each UploadEcho class; each
/// writes what it found ("PROBE …"). Found on 16 December 2026: left alone, restarted, edited again (the edit then
/// stays here) and renamed, it stays stuck; other files sync; removing the folder and adding it again clears it, the
/// newer version here kept as a name-clash copy.
/// </summary>
public abstract class UploadEchoProbe : IDisposable
{
    private protected readonly ProtonDriveHarness Drive = new();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Drive.Dispose();

    private protected async Task<(DADriveService Service, string Local, string Remote)> StuckAsync()
    {
        var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "first");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The answer to the new version's upload is held until the engine has taken the feed's report of it.
        var held = 0;
        Drive.Proton.HoldAnswer = request =>
            request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal)
                && request.RequestUri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal)
                && Interlocked.Exchange(ref held, 1) == 0
                ? Drive.WaitUntilAsync(() => EchoTaken(), "the echo taken for an edit made elsewhere")
                : null;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "second, longer");
        await Drive.WaitUntilAsync(() => Diverged() > 0, "the download of the echo failing");
        Drive.Proton.HoldAnswer = null;
        Note("stuck", service);

        return (service, local, remote);
    }

    private protected bool EchoTaken() =>
        Drive.Log.Lines.Any(l => l.Contains("Detected Edit File", StringComparison.Ordinal) && l.Contains("\"a.txt\"", StringComparison.Ordinal) && l.Contains("(1/link-", StringComparison.Ordinal));

    private protected int Diverged() => Drive.Log.Lines.Count(l => l.Contains("ContentVersionDiverged", StringComparison.Ordinal));

    private protected int Commits() => Drive.Proton.Requests.Count(r => r.Method == HttpMethod.Put && r.Uri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal));

    private protected static void Note(string what, DADriveService service)
    {
        var state = service.GetState();
        TestContext.Current.SendDiagnosticMessage($"PROBE {what}: {state.Status} | {JsonSerializer.Serialize(state.Folders.Single())}");
        Console.WriteLine($"PROBE {what}: {state.Status} | {JsonSerializer.Serialize(state.Folders.Single())}");
    }

    /// <summary>How long until up to date, or null if not within <paramref name="limit"/>.</summary>
    private protected static async Task<TimeSpan?> UpToDateWithinAsync(DADriveService service, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            if (service.GetState().Status == OverallStatus.UpToDate)
            {
                return clock.Elapsed;
            }

            await Task.Delay(200, Ct);
        }

        return null;
    }

    protected static void Say(string text)
    {
        TestContext.Current.SendDiagnosticMessage("PROBE " + text);
        Console.WriteLine("PROBE " + text);
    }
}

public sealed class UploadEchoLeftAlone : UploadEchoProbe
{
    [Fact(Explicit = true)]
    public async Task Left_alone()
    {
        var (service, local, remote) = await StuckAsync();
        await using var _ = service;
        var diverged = Diverged();
        var cleared = await UpToDateWithinAsync(service, TimeSpan.FromMinutes(3));
        Say($"left alone: cleared {cleared?.ToString() ?? "no (3 min)"}; diverged {diverged} -> {Diverged()}; here '{await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct)}'; "
            + $"Drive size {(await service.ListDriveAsync(remote, Ct)).Single().Size}");
        Note("after", service);
    }
}

public sealed class UploadEchoEditedAgain : UploadEchoProbe
{
    [Fact(Explicit = true)]
    public async Task Edited_again()
    {
        var (service, local, remote) = await StuckAsync();
        await using var _ = service;
        var commits = Commits();
        var diverged = Diverged();
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "third, longer still");
        var cleared = await UpToDateWithinAsync(service, TimeSpan.FromMinutes(3));
        var conflicts = Directory.EnumerateFiles(local).Select(Path.GetFileName).ToList();
        Say($"edited again: cleared {cleared?.ToString() ?? "no (3 min)"}; commits {commits} -> {Commits()}; diverged {diverged} -> {Diverged()}; "
            + $"here [{string.Join(", ", conflicts)}] a.txt '{await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct)}'; "
            + $"Drive [{string.Join(", ", (await service.ListDriveAsync(remote, Ct)).Select(i => $"{i.Name}:{i.Size}"))}]");
        Note("after", service);
    }
}

public sealed class UploadEchoRestarted : UploadEchoProbe
{
    [Fact(Explicit = true)]
    public async Task Restarted()
    {
        var (service, local, remote) = await StuckAsync();
        var diverged = Diverged();
        await service.DisposeAsync();
        await using var again = await Drive.StartServiceAsync(signIn: false);
        var cleared = await UpToDateWithinAsync(again, TimeSpan.FromMinutes(3));
        Say($"restarted: cleared {cleared?.ToString() ?? "no (3 min)"}; diverged {diverged} -> {Diverged()}; here [{string.Join(", ", Directory.EnumerateFiles(local).Select(Path.GetFileName))}] "
            + $"a.txt '{await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct)}'; Drive [{string.Join(", ", (await again.ListDriveAsync(remote, Ct)).Select(i => $"{i.Name}:{i.Size}"))}]");
        Note("after", again);
    }
}

public sealed class UploadEchoOtherFile : UploadEchoProbe
{
    [Fact(Explicit = true)]
    public async Task Other_file()
    {
        var (service, local, remote) = await StuckAsync();
        await using var _ = service;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "b.txt"), "another file");
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromMinutes(2) && !(await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "b.txt"))
        {
            await Task.Delay(200, Ct);
        }

        Say($"other file: b.txt on the Drive {((await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "b.txt") ? $"after {clock.Elapsed}" : "no (2 min)")}; "
            + $"Drive [{string.Join(", ", (await service.ListDriveAsync(remote, Ct)).Select(i => $"{i.Name}:{i.Size}"))}]");
        Note("after", service);
    }
}

public sealed class UploadEchoRenamed : UploadEchoProbe
{
    [Fact(Explicit = true)]
    public async Task Renamed()
    {
        var (service, local, remote) = await StuckAsync();
        await using var _ = service;
        File.Move(Path.Combine(local, "a.txt"), Path.Combine(local, "a renamed.txt"));
        var cleared = await UpToDateWithinAsync(service, TimeSpan.FromMinutes(3));
        Say($"renamed: cleared {cleared?.ToString() ?? "no (3 min)"}; diverged -> {Diverged()}; here [{string.Join(", ", Directory.EnumerateFiles(local).Select(Path.GetFileName))}]; "
            + $"Drive [{string.Join(", ", (await service.ListDriveAsync(remote, Ct)).Select(i => $"{i.Name}:{i.Size}"))}]");
        Note("after", service);
    }
}

public sealed class UploadEchoReadded : UploadEchoProbe
{
    [Fact(Explicit = true)]
    public async Task Readded()
    {
        var (service, local, remote) = await StuckAsync();
        await using var _ = service;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "third, longer still");
        await Task.Delay(3000, Ct);
        await service.RemoveFolderAsync(service.GetState().Folders.Single().Id, Ct);
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var cleared = await UpToDateWithinAsync(service, TimeSpan.FromMinutes(3));
        Say($"re-added after a further edit: cleared {cleared?.ToString() ?? "no (3 min)"}; diverged -> {Diverged()}; here [{string.Join(", ", Directory.EnumerateFiles(local).Select(Path.GetFileName))}] "
            + $"a.txt '{await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct)}'; Drive [{string.Join(", ", (await service.ListDriveAsync(remote, Ct)).Select(i => $"{i.Name}:{i.Size}"))}]");
        Note("after", service);
    }
}
