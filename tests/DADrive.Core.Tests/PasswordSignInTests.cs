// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Signing in with the password typed into DA Drive, through Proton's own sign-in code and real SRP against the stand-in
/// server: the password is proved, never sent, and the key password is worked out here.
/// </summary>
public sealed class PasswordSignInTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeProton Server => _drive.Proton;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_sign_in_cancelled_just_as_it_asks_its_next_question_ends_and_another_can_start()
    {
        using var folder = new DADrive.Sync.Linux.Tests.TestFolder();
        var runtime = Path.Combine(Path.GetTempPath(), "dad-" + Guid.NewGuid().ToString("N")[..10]);
        var provider = new AnswersLate();
        var service = new DADriveService(
            new Configuration.DADrivePaths(folder.Combine("config"), folder.Combine("data"), runtime),
            provider,
            new MemoryKeyring(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            new Sync.FolderSyncOptions());
        try
        {
            await service.StartAsync(Ct);
            await _drive.WaitUntilAsync(() => !service.GetState().Account.Starting, "started");

            // The step is with Proton when the user cancels: nothing waits for an answer, so the cancellation has
            // nothing to give up. Then Proton's answer arrives all the same, asking for the code.
            await service.SignInWithPasswordAsync("me@proton.me", "a password");
            service.CancelSignIn();
            provider.Answer.SetResult();

            await _drive.WaitUntilAsync(() => !service.GetState().Account.SignInInProgress, "the sign-in ended");
            Assert.Null(service.GetState().Account.SignInAsks);
            Assert.Null(service.GetState().Account.SignInError);
            Assert.True(provider.GivenUp, "the half-made session was not ended");

            // And the next one is not refused as "already under way".
            await service.SignInWithPasswordAsync("me@proton.me", "a password");
            service.CancelSignIn();
        }
        finally
        {
            provider.Answer.TrySetResult();
            await service.DisposeAsync();
            if (Directory.Exists(runtime))
            {
                Directory.Delete(runtime, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Signing_in_with_the_password_never_sends_it_or_the_key_password_and_the_session_resumes()
    {
        await using (var service = await StartedAsync())
        {
            await service.SignInWithPasswordAsync(FakeProton.Email, FakeProton.Password);
            await _drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in");

            // The keys open: a folder made here reads back by its name.
            await service.CreateDriveFolderAsync(service.DriveRoot(), "Made after signing in", Ct);
            Assert.Contains(await service.ListDriveAsync(service.DriveRoot(), Ct), i => i.Name == "Made after signing in");
            Assert.Equal(1, Server.PasswordProofsChecked);
        }

        // Neither the password nor what unlocks the keys went to the server, in any request, nor to the log.
        foreach (var secret in (string[])[FakeProton.Password, FakeProton.KeyPassword])
        {
            Assert.DoesNotContain(Server.Requests, r => r.Body?.Contains(secret, StringComparison.Ordinal) == true || r.Uri.ToString().Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(_drive.Log.Lines, l => l.Contains(secret, StringComparison.Ordinal));
        }

        await using var restarted = await _drive.StartServiceAsync(signIn: false);
        Assert.True(restarted.GetState().Account.SignedIn);
    }

    [Fact]
    public async Task A_wrong_password_is_said_and_nothing_is_kept()
    {
        await using var service = await StartedAsync();

        await service.SignInWithPasswordAsync(FakeProton.Email, "not the password");

        var account = await SignInEndedAsync(service);
        Assert.False(account.SignedIn);
        Assert.Equal("The email or password is not right.", account.SignInError);
        Assert.Empty(Directory.GetFiles(_drive.Paths.VaultDirectory, "proton-Session*"));
    }

    [Fact]
    public async Task The_code_of_the_second_step_is_asked_for_and_a_wrong_one_can_be_tried_again()
    {
        Server.SecondFactor = 1;
        await using var service = await StartedAsync();

        await service.SignInWithPasswordAsync(FakeProton.Email, FakeProton.Password);
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInAsks == SignInQuestion.Code, "the code asked for");

        await service.ContinueSignInAsync("000000");
        await _drive.WaitUntilAsync(() => service.GetState().Account is { SignInAsks: SignInQuestion.Code, SignInError: not null }, "the code asked for again");
        Assert.Equal("That code is not right. Try again.", service.GetState().Account.SignInError);

        await service.ContinueSignInAsync($" {FakeProton.TotpCode} ");
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in");
        Assert.Null(service.GetState().Account.SignInAsks);
    }

    [Fact]
    public async Task The_second_password_is_asked_for_in_two_password_mode_and_unlocks_the_keys_here()
    {
        Server.DualPassword = true;
        await using var service = await StartedAsync();

        await service.SignInWithPasswordAsync(FakeProton.Email, FakeProton.LoginPasswordWhenDual);
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInAsks == SignInQuestion.MailboxPassword, "the second password asked for");

        await service.ContinueSignInAsync("not it");
        await _drive.WaitUntilAsync(() => service.GetState().Account is { SignInAsks: SignInQuestion.MailboxPassword, SignInError: not null }, "asked again");

        await service.ContinueSignInAsync(FakeProton.Password);
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in");
        Assert.DoesNotContain(Server.Requests, r => r.Body?.Contains(FakeProton.Password, StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData(2, false, "security key")]
    [InlineData(0, true, "CAPTCHA")]
    public async Task What_DA_Drive_cannot_do_here_sends_the_user_to_the_browser(int secondFactor, bool captcha, string said)
    {
        Server.SecondFactor = secondFactor;
        Server.CaptchaAtSignIn = captcha;
        await using var service = await StartedAsync();

        await service.SignInWithPasswordAsync(FakeProton.Email, FakeProton.Password);

        var account = await SignInEndedAsync(service);
        Assert.False(account.SignedIn);
        Assert.Contains(said, account.SignInError, StringComparison.Ordinal);
        Assert.Contains("browser", account.SignInError, StringComparison.Ordinal);
    }

    /// <summary>
    /// As Proton's servers answered on a real account (2026-12-02): the request that starts a password sign-in is
    /// refused with 8004, "Operation not allowed". The user is told what to do instead, not only a number.
    /// </summary>
    [Fact]
    public async Task A_password_sign_in_Proton_will_not_start_for_this_app_sends_the_user_to_the_browser()
    {
        Server.AnswerWith = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/auth/v4/sessions"
            ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            {
                RequestMessage = request,
                Content = new StringContent(new System.Text.Json.Nodes.JsonObject { ["Code"] = 8004, ["Error"] = "Operation not allowed" }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
            }
            : null;
        await using var service = await StartedAsync();

        await service.SignInWithPasswordAsync(FakeProton.Email, FakeProton.Password);

        var account = await SignInEndedAsync(service);
        Assert.False(account.SignedIn);
        Assert.Contains("8004", account.SignInError, StringComparison.Ordinal);
        Assert.Contains("Sign in with your browser instead", account.SignInError, StringComparison.Ordinal);
        Assert.DoesNotContain("Operation not allowed", account.SignInError, StringComparison.Ordinal);
        Assert.DoesNotContain(Server.Requests, r => r.Body?.Contains(FakeProton.Password, StringComparison.Ordinal) == true);
    }

    [Fact]
    [Trait("Attack", "SignIn")]
    public async Task An_SRP_modulus_Proton_did_not_sign_is_refused_before_any_proof_of_the_password_is_made()
    {
        // A server that chose its own group could make a proof it can try passwords against faster; Proton signs the ones
        // it uses, and the sign-in checks the signature with a key built into Proton's code.
        Server.ModulusSent = FakeProton.SignedModulus.Replace("UwuGCW", "UwuGCX", StringComparison.Ordinal);
        await using var service = await StartedAsync();

        await service.SignInWithPasswordAsync(FakeProton.Email, FakeProton.Password);

        var account = await SignInEndedAsync(service);
        Assert.False(account.SignedIn);
        Assert.Contains("did not check out", account.SignInError, StringComparison.Ordinal);
        Assert.Equal(0, Server.PasswordProofsChecked);
    }

    [Fact]
    public async Task Cancelling_while_the_code_is_asked_for_ends_the_half_made_session_at_Proton()
    {
        Server.SecondFactor = 1;
        await using var service = await StartedAsync();
        await service.SignInWithPasswordAsync(FakeProton.Email, FakeProton.Password);
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInAsks == SignInQuestion.Code, "the code asked for");

        service.CancelSignIn();

        var account = await SignInEndedAsync(service);
        Assert.Null(account.SignInError);
        Assert.Null(account.SignInAsks);
        await _drive.WaitUntilAsync(() => Server.LoggedOut, "the session ended at Proton");
        await Assert.ThrowsAsync<ServiceException>(() => service.ContinueSignInAsync(FakeProton.TotpCode));
    }

    private async Task<DADriveService> StartedAsync()
    {
        var service = _drive.CreateService();
        await service.StartAsync(Ct);

        return service;
    }

    private async Task<AccountInfo> SignInEndedAsync(DADriveService service)
    {
        await _drive.WaitUntilAsync(() => !service.GetState().Account.SignInInProgress, "the sign-in over");

        return service.GetState().Account;
    }

    /// <summary>A Drive whose answer to the password arrives when the test says, whatever was cancelled meanwhile.</summary>
    private sealed class AnswersLate : Backend.IBackendProvider, Backend.IPasswordSignInContinuation
    {
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool GivenUp { get; private set; }

        public string Kind => "late";

        public Task<Backend.IDriveBackend?> RestoreAsync(DADrive.Secrets.SecretVault? vault, CancellationToken cancellationToken) =>
            Task.FromResult<Backend.IDriveBackend?>(null);

        public Task<Backend.SignInStart> BeginSignInAsync(DADrive.Secrets.SecretVault? vault, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<Backend.PasswordSignInStep> SignInWithPasswordAsync(DADrive.Secrets.SecretVault? vault, string username, string password, CancellationToken cancellationToken)
        {
            await Answer.Task;

            return new Backend.PasswordSignInStep(Backend.PasswordSignInNext.Code, null, this);
        }

        public Task<bool> SignOutAsync(Backend.IDriveBackend backend, DADrive.Secrets.SecretVault? vault, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<Backend.PasswordSignInStep> ContinueAsync(string answer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            GivenUp = true;

            return ValueTask.CompletedTask;
        }
    }
}
