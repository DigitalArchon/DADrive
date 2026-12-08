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

    private const string Phrase = "correct horse battery staple \u00fcn\u00efc\u00f6d\u00e9";

    /// <summary>The same passphrase typed in decomposed form: written out, not made with Normalize (which does nothing without ICU).</summary>
    private const string Decomposed = "correct horse battery staple u\u0308ni\u0308co\u0308de\u0301";

    [Fact]
    public void Argon2id_gives_the_RFC_9106_test_vector()
    {
        // RFC 9106, 5.3: the implementation DA Drive builds from source (it takes another path with AVX2: run everywhere).
        using var argon = new Konscious.Security.Cryptography.Argon2id(Enumerable.Repeat((byte)1, 32).ToArray())
        {
            Salt = Enumerable.Repeat((byte)2, 16).ToArray(),
            KnownSecret = Enumerable.Repeat((byte)3, 8).ToArray(),
            AssociatedData = Enumerable.Repeat((byte)4, 12).ToArray(),
            Iterations = 3,
            MemorySize = 32,
            DegreeOfParallelism = 4,
        };
        Assert.Equal("0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659", Convert.ToHexStringLower(argon.GetBytes(32)));
    }

    [Fact]
    public async Task A_passphrase_waiting_for_its_turn_to_be_stretched_can_be_cancelled()
    {
        // Found by the review of rc.12: one stretching runs at a time (each takes 256 MiB), and one waiting its turn
        // waited behind the others with no way out. It now gives up when asked; the one under way runs to its end.
        var first = Task.Run(() => Passphrase.Derive(Phrase, new byte[16]));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!Passphrase.Busy && !first.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(1, Ct);
        }

        Assert.SkipWhen(first.IsCompleted, "The first stretching ended before the second could wait for it");
        using var cancelled = new CancellationTokenSource();
        var second = Task.Run(() => Passphrase.Derive(Phrase, new byte[16], cancelled.Token));
        await cancelled.CancelAsync();
        var asked = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.False(first.IsCompleted && asked.Elapsed > TimeSpan.FromSeconds(1), "the second waited for the first to end");
        Assert.Equal(32, (await first).Length);
    }

    [Fact]
    public void A_passphrase_gives_fixed_keys_for_a_folder_and_for_its_account()
    {
        // The same values as tools/dadrive-decrypt.py gives (ReferenceScriptTests): neither may change on its own.
        Assert.Equal(ReferenceScriptTests.FolderVector, Convert.ToHexStringLower(Passphrase.Derive(Phrase, Enumerable.Range(0, 16).Select(i => (byte)i).ToArray(), TestContext.Current.CancellationToken)));
        Assert.Equal(ReferenceScriptTests.RecordsVector, Convert.ToHexStringLower(DADriveCode.FromPassphrase(Phrase, "user-1").Secret));
    }

    [Fact]
    public void A_passphrases_account_key_is_the_accounts_own()
    {
        // Found by the review of rc.10: one salt for everyone let a server test a guess against all users at once, and
        // see who shares a passphrase, by the group each change record carries in plain.
        var one = DADriveCode.FromPassphrase(Phrase, "user-1");
        Assert.NotEqual(Phrase, Decomposed);
        Assert.Equal(one.RecordsGroup, DADriveCode.FromPassphrase(Decomposed, "user-1").RecordsGroup);
        Assert.Equal(Passphrase.Estimate(Phrase), Passphrase.Estimate(Decomposed));
        Assert.NotEqual(one.RecordsGroup, DADriveCode.FromPassphrase(Phrase, "user-2").RecordsGroup);
        Assert.True(one.SameAs(DADriveCode.FromPassphrase(Phrase, "user-1")));
        Assert.False(one.SameAs(DADriveCode.FromPassphrase(Phrase + "!", "user-1")));
        Assert.False(one.SameAs(DADriveCode.New()));

        // Without the account, folders open (each is salted by its own ID), and nothing of the account is worked out.
        var tools = DADriveCode.FromPassphrase(Phrase, account: null);
        var key = FolderKey.New();
        Assert.True(FolderHeader.Open(tools, FolderHeader.Seal(one, key), TestContext.Current.CancellationToken).Matches(key));
        Assert.Throws<InvalidOperationException>(() => tools.Check);
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("a\ttab in it of many characters")]
    [InlineData(" leading space and many more words")]
    [InlineData("trailing space and many more words ")]
    [InlineData("")]
    public void A_passphrase_is_one_line_without_space_at_its_ends(string text) =>
        Assert.NotNull(Passphrase.Problem(System.Text.RegularExpressions.Regex.Unescape(text)));

    [Fact]
    public void The_service_normalizes_what_is_typed_as_the_recovery_tools_do()
    {
        // Found by the review of rc.11: run without ICU, the service's Normalize did nothing, and a passphrase typed in
        // decomposed form gave other keys than the recovery tools (which normalize) derive from it.
        Assert.Equal("\u00e9", "e\u0301".Normalize());
        var key = FolderKey.New();
        var header = FolderHeader.Seal(DADriveCode.FromPassphrase(Decomposed, "user-1"), key);
        Assert.True(FolderHeader.Open(DADriveCode.FromPassphrase(Phrase, account: null), header, TestContext.Current.CancellationToken).Matches(key));
    }

    [Fact]
    public void A_header_rc_11_wrote_from_a_passphrase_as_typed_still_opens()
    {
        // rc.11 stretched the passphrase as typed: such a header opens when it is typed the same way again.
        var key = FolderKey.New();
        var header = FolderHeader.Seal(DADriveCode.FromPassphrase(Phrase, account: null), key);
        var asTyped = Passphrase.Derive(Decomposed, header.AsSpan(6, FolderKey.IdSize), TestContext.Current.CancellationToken);
        var rc11 = (byte[])header.Clone();
        using (var aes = new System.Security.Cryptography.AesGcm(asTyped, 16))
        {
            var bound = rc11.Length - 12 - FolderKey.SecretSize - 16;
            aes.Encrypt(rc11.AsSpan(bound, 12), key.Secret, rc11.AsSpan(bound + 12, FolderKey.SecretSize), rc11.AsSpan(rc11.Length - 16), rc11.AsSpan(0, bound));
        }

        Assert.True(FolderHeader.Open(DADriveCode.FromPassphrase(Decomposed, account: null), rc11, TestContext.Current.CancellationToken).Matches(key));
        Assert.Equal(FolderHeaderProblem.NotOpened, Assert.Throws<FolderHeaderException>(() => FolderHeader.Open(DADriveCode.FromPassphrase(Phrase, account: null), rc11, TestContext.Current.CancellationToken)).Problem);
    }

    [Fact]
    public async Task Only_a_passphrase_chosen_now_is_held_to_the_minimum()
    {
        await using var service = await _harness.StartServiceAsync();
        Assert.Contains("70 estimated bits", (await Assert.ThrowsAsync<ServiceException>(() => service.EnterCodeAsync("passwordpasswordpassword", Ct, passphrase: true, choosing: true))).Message, StringComparison.Ordinal);
        Assert.Contains("one line", (await Assert.ThrowsAsync<ServiceException>(() => service.EnterCodeAsync(Phrase + "\n", Ct, passphrase: true))).Message, StringComparison.Ordinal);

        Assert.Contains("at most 1,024 bytes", (await Assert.ThrowsAsync<ServiceException>(() => service.EnterCodeAsync(Phrase + new string('x', 1000), Ct, passphrase: true, choosing: true))).Message, StringComparison.Ordinal);

        // One chosen before, on another computer, is taken as it is: estimates may change between versions. It opens
        // what is locked with it, and locks nothing new (found by the review of rc.11).
        await service.EnterCodeAsync("passwordpasswordpassword", Ct, passphrase: true);
        Assert.NotNull(service.GetState().Code?.Check);
        var local = Directory.CreateDirectory(_harness.Folder.Combine("New")).FullName;
        Assert.Contains("below the minimum", (await Assert.ThrowsAsync<ServiceException>(() => service.AddNewEncryptedFolderAsync(local, "New", Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("below the minimum", (await Assert.ThrowsAsync<ServiceException>(() => service.StartRecordsAsync(Ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_passphrase_longer_than_can_be_chosen_opens_what_it_locks_but_locks_nothing_new()
    {
        // Found by the review of rc.12: a strong passphrase of 16,534 bytes, entered as chosen before, made a new
        // encrypted folder that neither recovery tool could then open (they read at most 16,384 bytes from a pipe).
        await using var service = await _harness.StartServiceAsync();
        var long_ = string.Join(" ", Enumerable.Range(0, 2_100).Select(i => Convert.ToHexStringLower(BitConverter.GetBytes(i * 2_654_435_761u))));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(long_) > Passphrase.MostBytesChosen);
        await service.EnterCodeAsync(long_, Ct, passphrase: true);
        var local = Directory.CreateDirectory(_harness.Folder.Combine("New")).FullName;
        Assert.Contains("longer than a passphrase can be chosen", (await Assert.ThrowsAsync<ServiceException>(() => service.AddNewEncryptedFolderAsync(local, "New", Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("longer than a passphrase can be chosen", (await Assert.ThrowsAsync<ServiceException>(() => service.StartRecordsAsync(Ct))).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("passwordpasswordpassword", false)]
    [InlineData("alexanderalexander", false)]
    [InlineData("qwertyuiopasdfghjkl", false)]
    [InlineData("1990122519901225", false)]
    [InlineData("日日日日日日日日日日日日日日日日日日日日", false)]
    [InlineData("🐈🐈🐈🐈🐈🐈🐈🐈🐈🐈🐈🐈🐈🐈🐈🐈", false)]
    [InlineData("9NdYpVwRkHXm", false)]
    [InlineData("pVgXwn94Jq8ZrLaF6shECuT2W", true)]
    [InlineData("雲旅峰冬季猫廣秋島灯森草鶴塔虹南町夜藤砂鏡月舟青", true)]
    public void The_local_passphrase_estimate_counts_characters_and_recognizes_patterns(string text, bool accepted) =>
        Assert.Equal(accepted, Passphrase.Estimate(text).Accepted);

    /// <summary>
    /// Exact estimates, here in the service (no ICU: invariant globalization) and the same in the app's tests (with ICU,
    /// in the user's language): the meter the user sees and the minimum the service holds them to must agree.
    /// </summary>
    [Theory]
    [MemberData(nameof(Estimates))]
    public void The_service_estimates_a_passphrase_as_the_app_does(string text, int characters, int bits) =>
        Assert.Equal(new PassphraseStrength(characters, bits), Passphrase.Estimate(text));

    public static TheoryData<string, int, int> Estimates => EstimateSamples.All;

    [Fact]
    public void The_check_shown_for_a_code_is_the_same_for_the_same_code_and_is_no_part_of_it()
    {
        var code = DADriveCode.New();
        var again = DADriveCode.Parse(" " + code.ToString().ToLowerInvariant().Replace('-', ' ') + "\r\n")!;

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
        AssertNotLogged(code);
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
        AssertNotLogged(code);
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

        // Pasted again, they are taken up again as they were (no joining afresh): on, and the problem gone.
        await service.EnterCodeAsync(code, Ct);
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Problem: null }, "on again");

        await service.SignOutAsync(Ct);
        Assert.NotEqual(true, service.GetState().Code?.Held);
        vault = await SecretVault.OpenAsync(_harness.Keyring, _harness.Paths.VaultDirectory, NullLogger.Instance, Ct);
        Assert.Null(vault.Read("code-secret"));
        Assert.Null(vault.Read("code-account"));
    }
    [Fact]
    public async Task A_code_that_cannot_be_read_is_said_and_can_be_forgotten_and_pasted_again()
    {
        var service = await _harness.StartServiceAsync();
        var code = await service.CreateCodeAsync(Ct);
        await service.DisposeAsync();

        // The vault's file for it damaged (a disk fault, a restore of half the folder).
        var item = Path.Combine(_harness.Paths.VaultDirectory, "code-secret.bin");
        var bytes = await File.ReadAllBytesAsync(item, Ct);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(item, bytes, Ct);

        service = await _harness.StartServiceAsync(signIn: false);
        await using var _ = service;
        var state = service.GetState().Code!;
        Assert.False(state.Held);
        Assert.Contains("could not be read", state.Problem, StringComparison.Ordinal);
        Assert.Throws<ServiceException>(service.ShowCode);

        // Forgetting works though there is no code in use; then the code goes in again and the problem is gone.
        await service.ForgetCodeAsync(Ct);
        Assert.Equal(new CodeInfo(true, false, null, null), service.GetState().Code);
        await service.EnterCodeAsync(code, Ct);
        Assert.Equal(new CodeInfo(true, true, DADriveCode.Parse(code)!.Check, null), service.GetState().Code);
        AssertNotLogged(code);
    }

    [Fact]
    public async Task Taking_the_code_over_from_change_records_survives_being_stopped_at_any_step_and_never_takes_another_accounts()
    {
        var service = await _harness.StartServiceAsync();
        var code = await service.CreateCodeAsync(Ct);
        var account = (await OpenVaultAsync()).ReadString("code-account")!;
        await service.StartRecordsAsync(Ct);
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Busy: false }, "change records on");
        await service.DisposeAsync();
        var secret = (await OpenVaultAsync()).Read("code-secret")!;

        // Stopped after whose it is was written, before the code itself: the old copy is still there, and is taken over.
        var vault = await OpenVaultAsync();
        vault.Write("records-code", secret);
        vault.Delete("code-secret");
        Assert.Equal(account, vault.ReadString("code-account"));
        service = await _harness.StartServiceAsync(signIn: false);
        Assert.Equal(code, service.ShowCode());
        await service.DisposeAsync();

        // A code with no word of whose it is (stopped the other way round, by an earlier build): kept, not thrown away.
        vault = await OpenVaultAsync();
        vault.Delete("code-account");
        service = await _harness.StartServiceAsync(signIn: false);
        Assert.Equal(code, service.ShowCode());
        await service.DisposeAsync();
        Assert.Equal(account, (await OpenVaultAsync()).ReadString("code-account"));

        // The old copy unreadable: dropped once, not met again at every start; the code itself is untouched.
        vault = await OpenVaultAsync();
        vault.Write("records-code", secret);
        var old = Path.Combine(_harness.Paths.VaultDirectory, "records-code.bin");
        var bytes = await File.ReadAllBytesAsync(old, Ct);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(old, bytes, Ct);
        service = await _harness.StartServiceAsync(signIn: false);
        Assert.Equal(new CodeInfo(true, true, DADriveCode.Parse(code)!.Check, null), service.GetState().Code);
        await service.DisposeAsync();
        Assert.False(File.Exists(old));

        // Change records' old copy of another account's code: never taken over as this account's.
        vault = await OpenVaultAsync();
        vault.DeleteAll("code-");
        vault.Write("records-code", DADriveCode.New().Secret);
        vault.WriteString("records-account", "another account");
        service = await _harness.StartServiceAsync(signIn: false);
        await using var _ = service;
        Assert.False(service.GetState().Code!.Held);
        Assert.False(service.GetState().Records!.On);

        // Not used, and not deleted either (it may be the only copy, and whose it is was only ever written down):
        // said, and for the user to forget.
        Assert.Contains("another Proton account's", service.GetState().Code!.Problem, StringComparison.Ordinal);
        vault = await OpenVaultAsync();
        Assert.NotNull(vault.Read("code-secret"));
        Assert.Null(vault.Read("records-code"));
        await service.ForgetCodeAsync(Ct);
        Assert.Null((await OpenVaultAsync()).Read("code-secret"));
        Assert.Equal(new CodeInfo(true, false, null, null), service.GetState().Code);
        AssertNotLogged(code);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task When_the_server_ends_the_session_the_code_in_use_is_let_go_of_and_the_next_sign_in_takes_what_the_vault_holds_for_it()
    {
        var service = await _harness.StartServiceAsync();
        await using var _ = service;
        var code = await service.CreateCodeAsync(Ct);
        await service.StartRecordsAsync(Ct);
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Busy: false }, "change records on");

        // The server ends the session (it can, at any time). The code and the records stay in the vault.
        _harness.Proton.SessionRevoked = true;
        await _harness.WaitUntilAsync(() => !service.GetState().Account.SignedIn, "the session ended");
        await _harness.WaitUntilAsync(() => service.GetState().Code is not { Held: true } && service.GetState().Records is not { On: true }, "the code and the records let go of");
        var vault = await OpenVaultAsync();
        Assert.NotNull(vault.Read("code-secret"));

        // Whoever signs in next gets what the vault holds for that account, not what the last session had in use.
        // Here the vault says the code is another account's (as it would after a sign-in as someone else).
        vault.WriteString("code-account", "another account");
        vault.WriteString("records-account", "another account");
        _harness.Proton.SessionRevoked = false;
        await service.BeginSignInAsync();
        await _harness.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        _harness.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await _harness.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in again");

        // Not used, and not removed either: the user is asked which account this computer is for (which account a
        // sign-in is for is the server's word). Until then nothing can be set up.
        Assert.Equal(new CodeInfo(true, false, null, null), service.GetState().Code);
        Assert.False(service.GetState().Records!.On);
        Assert.Equal(new OtherAccountInfo(FakeProton.Email, Folders: 0, EncryptedFolders: 0, HasCode: true), service.GetState().Account.OtherAccount);
        Assert.NotNull((await OpenVaultAsync()).Read("code-secret"));
        Assert.Throws<ServiceException>(service.ShowCode);
        Assert.Contains("set up for another Proton account", (await Assert.ThrowsAsync<ServiceException>(() => service.StartRecordsAsync(Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("set up for another Proton account", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateCodeAsync(Ct))).Message, StringComparison.Ordinal);

        // "This computer is for this account": the other one's code goes, and a new code can be made for this one.
        await service.UseThisAccountAsync(Ct);
        Assert.Null(service.GetState().Account.OtherAccount);
        Assert.Null((await OpenVaultAsync()).Read("code-secret"));
        var newer = await service.CreateCodeAsync(Ct);
        Assert.NotEqual(code, newer);
        AssertNotLogged(code);
        AssertNotLogged(newer);
    }

    [Fact]
    public async Task The_same_account_signing_in_again_after_its_session_ended_has_its_code_and_records_as_before()
    {
        var service = await _harness.StartServiceAsync();
        await using var _ = service;
        var code = await service.CreateCodeAsync(Ct);
        await service.StartRecordsAsync(Ct);
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Busy: false }, "change records on");

        _harness.Proton.SessionRevoked = true;
        await _harness.WaitUntilAsync(() => !service.GetState().Account.SignedIn, "the session ended");
        await _harness.WaitUntilAsync(() => service.GetState().Records is not { On: true }, "the records let go of");
        _harness.Proton.SessionRevoked = false;
        await service.BeginSignInAsync();
        await _harness.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        _harness.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await _harness.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in again");

        Assert.Equal(code, service.ShowCode());
        await _harness.WaitUntilAsync(() => service.GetState().Records is { On: true, Problem: null }, "change records on as before");
        AssertNotLogged(code);
    }

    private Task<SecretVault> OpenVaultAsync() => SecretVault.OpenAsync(_harness.Keyring, _harness.Paths.VaultDirectory, NullLogger.Instance, Ct);

    /// <summary>The code is in no log line, whatever was done with it.</summary>
    private void AssertNotLogged(string code) =>
        Assert.DoesNotContain(_harness.Log.Lines, line => line.Contains(code, StringComparison.Ordinal) || line.Contains(code.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal));
}
