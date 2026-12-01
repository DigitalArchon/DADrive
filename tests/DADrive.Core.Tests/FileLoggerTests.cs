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
