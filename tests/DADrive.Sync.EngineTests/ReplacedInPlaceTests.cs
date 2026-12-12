// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A synced file replaced by another of the same size and modification time (sync-failure review of 6 December, item
/// 25): moved over it, or written anew in its place, as rsync -a, tar and VeraCrypt (which keeps a container's time)
/// do. The engine took it for the old file, unchanged, and never uploaded it.
/// </summary>
public class ReplacedInPlaceTests : EngineScenario
{
    private static readonly DateTime Earlier = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_replaced_by_other_content_of_the_same_size_and_time_goes_up(bool movedOver)
    {
        await using var h = await StartAsync(x =>
        {
            x.WriteLocal("vault.hc", "AAAAAAAAAAAAAAAA");
            File.SetLastWriteTimeUtc(x.Local("vault.hc"), Earlier);
        });
        await h.ConvergeAsync();
        Assert.Equal("AAAAAAAAAAAAAAAA", h.DriveSnapshot()["vault.hc"]);

        if (movedOver)
        {
            var staged = Path.Combine(Path.GetDirectoryName(h.LocalRoot)!, "staged.hc");
            File.WriteAllText(staged, "BBBBBBBBBBBBBBBB");
            File.SetLastWriteTimeUtc(staged, Earlier);
            File.Move(staged, h.Local("vault.hc"), overwrite: true);
        }
        else
        {
            File.Delete(h.Local("vault.hc"));
            File.WriteAllText(h.Local("vault.hc"), "BBBBBBBBBBBBBBBB");
            File.SetLastWriteTimeUtc(h.Local("vault.hc"), Earlier);
        }

        await h.WaitUntilAsync(() => h.DriveSnapshot().GetValueOrDefault("vault.hc") == "BBBBBBBBBBBBBBBB", "the new content on the Drive");
        await h.ConvergeAsync();
    }
}

/// <summary><see cref="ReplacedInPlaceTests"/> in a folder with files on demand.</summary>
public sealed class ReplacedInPlaceOnDemandTests : ReplacedInPlaceTests
{
    protected override bool OnDemand => true;
}
