// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Sync.EngineTests;

/// <summary>Where DA Drive's own code repeats a rule of Proton's engine, the two agree.</summary>
public sealed class EngineRuleTests
{
    /// <summary>The names DA Drive's walk takes for temporary files are the ones Proton's engine leaves out.</summary>
    [Theory]
    [InlineData("a.tmp", false)]
    [InlineData("A.TMP", false)]
    [InlineData("~WRL0001.tmp", false)]
    [InlineData("~$Report.docx", false)]
    [InlineData(".~lock.Report.odt#", false)]
    [InlineData("film.mkv.part", false)]
    [InlineData("x.crdownload", false)]
    [InlineData("x.download", false)]
    [InlineData("x.partial", false)]
    [InlineData("x.temp", false)]
    [InlineData("x.~tmp", false)]
    [InlineData("report.odt", false)]
    [InlineData("~notes.txt", false)]
    [InlineData(".tmp.driveupload", true)]
    [InlineData(".tmp.drivedownload", true)]
    [InlineData("a.tmp", true)]
    [InlineData(".~folder", true)]
    [InlineData("photos", true)]
    public void The_temporary_names_left_out_are_the_engines(string name, bool isFolder)
    {
        var filterType = Type.GetType("Proton.Drive.Sdk.Sync.Adapter.UpdateDetection.ItemExclusionFilter, Proton.Drive.Sdk.Sync.Adapter", throwOnError: true)!;
        // With no rules of the user's (patch 0039 adds them, and the folder's place for them): the engine's own only.
        // Patch 0041 adds what a parent move leaves out (none here) and whether the Drive's side waits for the local move.
        var filter = Activator.CreateInstance(filterType, [(IReadOnlyCollection<string>)[], null, null, false])!;
        var method = filterType.GetMethods().Single(m => m.Name == "ShouldBeIgnored" && m.GetParameters().Length == 6);
        var placeholderState = Enum.ToObject(method.GetParameters()[2].ParameterType, 0);
        object?[] arguments = [name, isFolder ? FileAttributes.Directory : FileAttributes.Normal, placeholderState, false, (Func<string>)(() => string.Empty), null];
        var engine = (bool)method.Invoke(filter, arguments)!;
        Assert.Null(arguments[5]);

        Assert.Equal(engine, NeverSynced.IsLeftOutByTheEngine(name, isFolder));
    }

    /// <summary>
    /// Live-readiness review of 16 December, finding 2: a rename to a name the engine leaves out takes an item out of
    /// sync, as a rule of the user's would, and the mount asks about it. By any name on its path: its own (as a file's or
    /// a folder's), or that of a folder it is in. The mount helper asks by the same names, taken widely
    /// (src/dadrive-mount/src/fs.rs, names_the_engine_leaves_out_are_asked_about).
    /// </summary>
    [Theory]
    [InlineData("docs/a.tmp", false, true)]
    [InlineData("docs/film.part", false, true)]
    [InlineData(".tmp.driveupload/a.txt", false, true)]
    [InlineData("x/.~lock.a.odt#", false, true)]
    [InlineData("docs/a.txt", false, false)]
    [InlineData("a.tmp/b.txt", false, false)]
    [InlineData("a.tmp", true, false)]
    public void A_path_is_left_out_by_any_name_on_it(string path, bool isFolder, bool leftOut) =>
        Assert.Equal(leftOut, NeverSynced.IsLeftOutByTheEngineAt(path, isFolder));
}
