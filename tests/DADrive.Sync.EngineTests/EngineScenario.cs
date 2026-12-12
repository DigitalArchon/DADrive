// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Safety;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// Scenario tests of the engine that run in both of a folder's modes: synced in full (the class itself), and with files
/// on demand (a class derived from it, named so, that says it is: <see cref="OnDemand"/>). In the second the engine syncs
/// the folder's store, where what the Drive brings is a placeholder until a program opens it; a test reading such a file
/// reads it as a program would, having it fetched first (<see cref="EngineHarness.ReadLocalAsync"/>). Changes made in the
/// store here are those a program makes through the mount, which writes into the store.
/// </summary>
public abstract class EngineScenario
{
    /// <summary>Whether the folder is one with files on demand.</summary>
    protected virtual bool OnDemand => false;

    /// <summary>As <see cref="EngineHarness.StartAsync"/>, in this class's mode.</summary>
    private protected Task<EngineHarness> StartAsync(Action<EngineHarness>? prepare = null, RemovalBrakeOptions? brakeOptions = null, bool journal = false, Action<string>? makeRoot = null) =>
        EngineHarness.StartAsync(prepare, brakeOptions, journal, makeRoot: makeRoot, onDemand: OnDemand);
}
