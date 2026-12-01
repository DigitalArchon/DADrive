// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;
using DADrive.Secrets;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// The DA Drive code's own life on a computer: made or pasted, shown, kept across restarts, and forgotten only when
/// asked (or on signing out). Change records use it; turning them off leaves it.
/// </summary>
public sealed class DADriveCodeTests : IDisposable
{
    private readonly ProtonDriveHarness _harness = new()
    {
        Records = new Sync.RecordsTimings { WriteDelay = TimeSpan.FromMilliseconds(200), ReadDelay = TimeSpan.FromMilliseconds(100), HeldChangeGrace = TimeSpan.Zero },
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public void The_check_shown_for_a_code_is_the_same_for_the_same_code_and_is_no_part_of_it()
    {
        var code = DADriveCode.New();
        var again = DADriveCode.Parse(code.ToString().ToLowerInvariant().Replace('-', ' '))!;

        Assert.Equal(code.Check, again.Check);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}$", code.Check);
        Assert.DoesNotContain(code.Check, code.ToString(), StringComparison.Ordinal);

        // Twenty bits: sixty other codes share one about once in seventeen thousand runs, never most of them.
        var others = Enumerable.Range(0, 60).Select(_ => DADriveCode.New().Check).ToList();
        Assert.True(others.Count(c => c == code.Check) <= 1);
        Assert.True(others.Distinct().Count() >= 58);
    }

    [Fact]
    public async Task The_code_is_made_once_kept_across_a_restart_and_outlives_change_records_turned_off()
    {
        var service = await _harness.StartServiceAsync();
        Assert.Equal(new CodeInfo(true, false, null, null), service.GetState().Code);
        Assert.Contains("no DA Drive code yet", Assert.Throws<ServiceException>(service.ShowCode).Message, StringComparison.Ordinal);

        // Change records cannot be turned on, or joined, without it.
        Assert.Contains("Your DA Drive code comes first", (await Assert.ThrowsAsync<ServiceException>(() => service.StartRecordsAsync(Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("Your DA Drive code comes first", (await Assert.ThrowsAsync<ServiceException>(() => service.JoinRecordsAsync(Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("not a code DA Drive made", (await Assert.ThrowsAsync<ServiceException>(() => service.EnterCodeAsync("1234-5678", Ct))).Message, StringComparison.Ordinal);

        var code = await service.CreateCodeAsync(Ct);
        Assert.Equal(code, service.ShowCode());
        Assert.Equal(new CodeInfo(true, true, DADriveCode.Parse(code)!.Check, null), service.GetState().Code);
        Assert.Contains("already has your DA Drive code", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateCodeAsync(Ct))).Message, StringComparison.Ordinal);

        // The same code again is nothing new; another is refused, not swapped in.
        await service.EnterCodeAsync(code.ToLowerInvariant(), Ct);
        await Assert.ThrowsAsync<ServiceException>(() => service.EnterCodeAsync(DADriveCode.New().ToString(), Ct));
        Assert.Equal(code, service.ShowCode());

        // The code is in no log line and no state.
        Assert.DoesNotContain(_harness.Log.Lines, l => l.Contains(code, StringComparison.Ordinal) || l.Contains(code.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.DoesNotContain(code, Protocol.ToNode(service.GetState())!.ToJsonString(), StringComparison.Ordinal);

        await service.StartRecordsAsync(Ct);
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Busy: false }, "change records on");
        Assert.Contains("Turn them off", (await Assert.ThrowsAsync<ServiceException>(() => service.ForgetCodeAsync(Ct))).Message, StringComparison.Ordinal);
        Assert.True(service.GetState().Code!.Held);

        await service.DisposeAsync();
        service = await _harness.StartServiceAsync(signIn: false);
        await using var _ = service;
        Assert.Equal(code, service.ShowCode());
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true }, "change records on again after the restart");

        await service.StopRecordsAsync(Ct);
        Assert.False(service.GetState().Records!.On);
        Assert.Equal(code, service.ShowCode());

        await service.ForgetCodeAsync(Ct);
        Assert.Equal(new CodeInfo(true, false, null, null), service.GetState().Code);
        Assert.Throws<ServiceException>(service.ShowCode);

        // Pasted again, as on any other computer.
        await service.EnterCodeAsync(code, Ct);
        Assert.Equal(code, service.ShowCode());
    }

    [Fact]
    public async Task A_code_kept_as_change_records_own_becomes_the_DA_Drive_code_and_the_records_go_on()
    {
        var service = await _harness.StartServiceAsync();
        var code = await service.CreateCodeAsync(Ct);
        await service.StartRecordsAsync(Ct);
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Busy: false }, "change records on");
        await service.DisposeAsync();

        // As DA Drive kept it before the code had a card of its own: one item, named as change records' own.
        var vault = await SecretVault.OpenAsync(_harness.Keyring, _harness.Paths.VaultDirectory, NullLogger.Instance, Ct);
        vault.Write("records-code", vault.Read("code-secret")!);
        vault.DeleteAll("code-");
        Assert.Null(vault.Read("code-secret"));

        service = await _harness.StartServiceAsync(signIn: false);
        await using var _ = service;
        Assert.Equal(code, service.ShowCode());
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Problem: null }, "change records on as before");

        vault = await SecretVault.OpenAsync(_harness.Keyring, _harness.Paths.VaultDirectory, NullLogger.Instance, Ct);
        Assert.Null(vault.Read("records-code"));
        Assert.NotNull(vault.Read("code-secret"));
    }

    [Fact]
    public async Task Change_records_kept_on_without_their_code_say_so_and_signing_out_forgets_the_code()
    {
        var service = await _harness.StartServiceAsync();
        var code = await service.CreateCodeAsync(Ct);
        await service.StartRecordsAsync(Ct);
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Busy: false }, "change records on");
        await _harness.WaitUntilAsync(
            async () => (await service.ListDriveAsync(service.DriveRoot(), Ct)).FirstOrDefault(i => i.Name == DADriveService.RecordsFolderName) is { } folder
                && (await service.ListDriveAsync(folder.Id, Ct)).Count == 2,
            "this computer's record files on the Drive");
        await service.DisposeAsync();

        // The code is gone from the vault (deleted, or unreadable), with change records still marked as on.
        var vault = await SecretVault.OpenAsync(_harness.Keyring, _harness.Paths.VaultDirectory, NullLogger.Instance, Ct);
        vault.DeleteAll("code-");

        service = await _harness.StartServiceAsync(signIn: false);
        await using var _ = service;
        Assert.False(service.GetState().Code!.Held);
        Assert.False(service.GetState().Records!.On);
        Assert.Contains("no longer has the DA Drive code", service.GetState().Records!.Problem, StringComparison.Ordinal);

        // Pasted again and joined, they are on again and the problem is gone.
        await service.EnterCodeAsync(code, Ct);
        await service.JoinRecordsAsync(Ct);
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Problem: null }, "joined again");

        await service.SignOutAsync(Ct);
        Assert.NotEqual(true, service.GetState().Code?.Held);
        vault = await SecretVault.OpenAsync(_harness.Keyring, _harness.Paths.VaultDirectory, NullLogger.Instance, Ct);
        Assert.Null(vault.Read("code-secret"));
        Assert.Null(vault.Read("code-account"));
    }
}
