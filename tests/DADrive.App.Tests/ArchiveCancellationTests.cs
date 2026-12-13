// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.App.Tests;

public sealed class ArchiveCancellationTests
{
    [Fact]
    public Task Cancel_while_creating_does_not_close_a_later_form() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() with { Folders = [] } };
        var (_, m) = Headless.Open(service);
        var page = m.Archive;
        m.SelectedPage = page;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Held[Methods.ArchiveFolder] = held;
        page.StartMakingCommand.Execute(null);
        page.LocalPath = "/example/first";
        await ArchiveScreenTests.UntilAsync(() => page.CanStart, "archive setup ready");
        var starting = page.StartCommand.ExecuteAsync(null);
        Assert.Contains(service.Calls, c => c.Method == Methods.ArchiveFolder);
        Assert.False(starting.IsCompleted);
        Assert.True(page.CancelMakingCommand.CanExecute(null));
        page.CancelMakingCommand.Execute(null);
        Assert.False(page.IsMaking);
        page.StartMakingCommand.Execute(null);
        page.LocalPath = "/example/second";
        held.SetResult();
        await starting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(Methods.ArchiveFolder, service.GivenUp);
        Assert.True(page.IsMaking);
        Assert.Equal("/example/second", page.LocalPath);
    });
}
