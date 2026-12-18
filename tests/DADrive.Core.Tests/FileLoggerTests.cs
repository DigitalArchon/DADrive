// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Shared.Logging;
using DADrive.Core.Logging;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>The service's log: nothing private in the normal one; everything in the detailed one, while it is on.</summary>
public sealed class FileLoggerTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly FileLoggerProvider _log;

    public FileLoggerTests()
    {
        _log = new FileLoggerProvider(_folder.Combine("daemon.log"), _folder.Combine("daemon-detailed.log"));
    }

    private string Normal => Read(_folder.Combine("daemon.log"));

    private string Detailed => Read(_log.Location);

    public void Dispose()
    {
        _log.Dispose();
        _folder.Dispose();
    }

    [Fact]
    public void Proton_writes_names_as_private_in_the_normal_log()
    {
        var engine = _log.CreateLogger("Proton.Drive.Sdk.Sync.Adapter.UpdateDetection.NodeUpdateDetection");

        // As Proton's components do it: the name is only written out when debug messages are wanted.
        engine.LogInformation("Detected Local Create File \"{Name}\"", engine.GetSensitiveValueForLogging("Tax return 2025.pdf"));
        engine.LogDebug("Adapter Tree node \"{Name}\"", "Tax return 2025.pdf");

        Assert.Contains("NodeUpdateDetection: Detected Local Create File \"<private>\"", Normal);
        Assert.DoesNotContain("Tax return", Normal);
    }

    [Fact]
    public void An_error_that_names_a_file_is_logged_without_its_text()
    {
        var logger = _log.CreateLogger("DADrive.Core.DADriveService");
        var named = new IOException("Could not find file '/home/me/Private/letter.txt'.", new UnauthorizedAccessException("Access to the path '/home/me/Private' is denied."));
        var plain = new InvalidOperationException("SQLite Error 1: 'no such table: Entries'.");

        logger.LogWarning(Thrown(named), "A transfer failed");
        logger.LogWarning(Thrown(plain), "A transfer failed");

        var log = Normal;
        Assert.DoesNotContain("letter.txt", log);
        Assert.DoesNotContain("/home/me", log);
        Assert.Contains($"IOException: {FileLoggerProvider.Withheld}", log);
        Assert.Contains($"inner: UnauthorizedAccessException: {FileLoggerProvider.Withheld}", log);
        Assert.Contains("InvalidOperationException: SQLite Error 1: 'no such table: Entries'.", log);
        Assert.Contains(nameof(Thrown), log);
    }

    /// <summary>
    /// Manual check of 18 December: a message of DA Drive's own passed a file's path at Information, and an error of
    /// its own quoted an item's name without a slash in it; both reached the normal log. A value passed as a path or a
    /// file's name is written as "&lt;private&gt;" there, whoever logs it, and an error's text that quotes a name is left
    /// out. The detailed log keeps both.
    /// </summary>
    [Fact]
    public void A_path_passed_to_a_message_or_a_name_quoted_in_an_error_stays_out_of_the_normal_log()
    {
        var logger = _log.CreateLogger("DADrive.Core.Sync.LateAdoption");
        logger.LogInformation("Not compared yet: \"{Path}\" in folder {FolderId} ({Share:P0} done, {{braces}})", "Taxes/2025 return.pdf", 7, 0.5);
        logger.LogInformation("Set aside: {FileName}", "letter to Sam.odt");
        logger.LogWarning(Thrown(new InvalidOperationException("\"secret plan.txt\" could not be kept where the folder was shown")), "A removal failed");
        logger.LogWarning(Thrown(new InvalidOperationException("The keyring did not answer in time")), "A look failed");

        var log = Normal;
        Assert.DoesNotContain("2025 return", log);
        Assert.DoesNotContain("letter to Sam", log);
        Assert.DoesNotContain("secret plan", log);
        Assert.Contains("Not compared yet: \"<private>\" in folder 7 (50 % done, {braces})", log);
        Assert.Contains("Set aside: <private>", log);
        Assert.Contains($"InvalidOperationException: {FileLoggerProvider.Withheld}", log);
        Assert.Contains("InvalidOperationException: The keyring did not answer in time", log);

        _log.Set(true);
        logger.LogInformation("Not compared yet: \"{Path}\"", "Taxes/2025 return.pdf");
        Assert.Contains("Not compared yet: \"Taxes/2025 return.pdf\"", Detailed);
    }

    /// <summary>Proton's internal IDs identify the account to Proton: the normal log leaves them out.</summary>
    [Fact]
    public void Protons_internal_IDs_are_left_out_of_the_normal_log_and_its_folder_is_private()
    {
        const string linkId = "5ATGbTKBLD1iCkzIaY_7z8xn5pmrNrS3ijrBO5i3d8TpuV9jGdaZTXCVz1bzqJxwKRgZAnU2D8n7LlY0r1w8Ow==";
        const string shareId = "wQ8FMlMQjmP0PZ0BYW8HGJyZzhsvU4l6aK4PSUi4KaE8OKpOs7dzWZ9oS6aYFQ0Wc3J0Sb_OpOXQq0lu6Ifw-g==";
        var engine = _log.CreateLogger("Proton.Drive.Sdk.Sync.Client.RemoteNodeService");

        engine.LogWarning("Failed to decrypt the link with ID={LinkId} on share with ID={ShareId}", linkId, shareId);
        engine.LogWarning(Thrown(new InvalidOperationException($"No key for share {shareId}")), "Listing failed");

        Assert.Contains("Failed to decrypt the link with ID=[id] on share with ID=[id]", Normal);
        Assert.Contains("InvalidOperationException: No key for share [id]", Normal);
        Assert.DoesNotContain(linkId, Normal);
        Assert.DoesNotContain(shareId, Normal);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_folder.Path));
    }

    [Fact]
    public void Routine_HTTP_messages_are_left_out_of_the_normal_log_but_not_problems()
    {
        var http = _log.CreateLogger("System.Net.Http.HttpClient.DriveApi.ClientHandler");

        http.LogInformation("Sending HTTP request GET https://drive-api.proton.me/drive/volumes");
        http.LogWarning("Retrying after 429");

        Assert.DoesNotContain("Sending HTTP request", Normal);
        Assert.Contains("ClientHandler: Retrying after 429", Normal);
    }

    [Fact]
    public void The_detailed_log_has_everything_while_on_and_is_deleted_when_turned_off()
    {
        var engine = _log.CreateLogger("Proton.Drive.Sdk.Sync.Adapter.UpdateDetection.NodeUpdateDetection");
        var http = _log.CreateLogger("System.Net.Http.HttpClient.DriveApi.ClientHandler");
        Assert.False(engine.IsEnabled(LogLevel.Debug));

        _log.Set(true);
        Assert.True(engine.IsEnabled(LogLevel.Debug));
        engine.LogInformation("Detected Local Create File \"{Name}\"", engine.GetSensitiveValueForLogging("Tax return 2025.pdf"));
        engine.LogDebug("Adapter Tree node \"{Name}\"", "Tax return 2025.pdf");
        http.LogInformation("Sending HTTP request GET https://drive-api.proton.me/drive/volumes");
        engine.LogWarning(Thrown(new IOException("Could not find file '/home/me/letter.txt'.")), "Reading failed");

        var detailed = Detailed;
        Assert.Contains("Detected Local Create File \"Tax return 2025.pdf\"", detailed);
        Assert.Contains("Adapter Tree node \"Tax return 2025.pdf\"", detailed);
        Assert.Contains("Sending HTTP request", detailed);
        Assert.Contains("/home/me/letter.txt", detailed);
        Assert.DoesNotContain("Tax return", Normal);
        Assert.DoesNotContain("letter.txt", Normal);
        Assert.Contains("Detailed logging is on", Normal);

        _log.Set(false);
        Assert.False(File.Exists(_log.Location));
        Assert.False(engine.IsEnabled(LogLevel.Debug));
        Assert.Contains("Detailed logging is off, and its log has been deleted", Normal);
    }

    [Fact]
    public void Just_after_the_detailed_log_is_turned_off_the_normal_log_takes_nothing()
    {
        var engine = _log.CreateLogger("Proton.Drive.Sdk.Sync.Agent.SyncAgent");
        _log.Set(true);

        // Made while the detailed log was on (so with the name written out), logged a moment after it went off.
        var name = engine.GetSensitiveValueForLogging("Tax return 2025.pdf");
        _log.Set(false);
        engine.LogInformation("Uploading \"{Name}\"", name);

        Assert.DoesNotContain("Tax return", Normal);
    }

    [Fact]
    public void A_log_that_cannot_be_written_never_fails_whoever_logs_and_is_taken_up_again_when_it_can_be()
    {
        var logger = _log.CreateLogger("Test");
        logger.LogInformation("the first line");

        // The log's file is taken away and something that is no file is put in its place (as good as a disk that takes
        // no more, for what the writer can do): turning to a new file fails, and so does every write after it.
        _log.Dispose();
        var path = _folder.Combine("daemon.log");
        File.Delete(path);
        Directory.CreateDirectory(path);
        using var broken = new FileLoggerProvider(path, _folder.Combine("daemon-detailed.log"));
        var lost = broken.CreateLogger("Test");

        // Made with a log that cannot be opened, and logged to: nothing is thrown.
        lost.LogWarning("a line with nowhere to go");
        lost.LogError(new IOException("disk full"), "another, with what went wrong");

        // Once it can be written again, it is: the lines in between are gone, the ones from then on are there.
        Directory.Delete(path);
        lost.LogInformation("written again");
        Assert.Contains("written again", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.DoesNotContain("nowhere to go", File.ReadAllText(path), StringComparison.Ordinal);

        // The same for the detailed log: turned on while it cannot be opened, it is written once it can be.
        var detailed = _folder.Combine("daemon-detailed.log");
        Directory.CreateDirectory(detailed);
        broken.Set(true);
        lost.LogDebug("a detailed line with nowhere to go");
        Directory.Delete(detailed);
        lost.LogDebug("a detailed line, written");
        Assert.Contains("a detailed line, written", File.ReadAllText(detailed), StringComparison.Ordinal);
    }

    [Fact]
    public void A_detailed_log_left_from_an_earlier_run_is_deleted_when_the_setting_is_off()
    {
        _log.Set(true);
        _log.CreateLogger("Test").LogInformation("from the run before");
        _log.Dispose();
        File.WriteAllText(_log.Location + ".1", "older");

        using var next = new FileLoggerProvider(_folder.Combine("daemon.log"), _folder.Combine("daemon-detailed.log"));
        next.Set(false);

        Assert.False(File.Exists(next.Location));
        Assert.False(File.Exists(next.Location + ".1"));
    }

    private static Exception Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }

    private static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
