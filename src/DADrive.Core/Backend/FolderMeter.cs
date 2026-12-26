// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Backend;

/// <summary>
/// How far the transfer of a folder is, for its line: the files done and how much of them, how fast it goes now, and how
/// far the largest file on its way is. The line counted whole files alone, so that it stood still for as long as one of
/// 20 GB went up (the owner, 26 December 2026).
/// </summary>
/// <param name="files">How many files there are, those that cannot go included.</param>
/// <param name="sizes">The size of each that is to go.</param>
internal sealed class FolderMeter(int files, IReadOnlyCollection<long> sizes, TimeProvider clock)
{
    /// <summary>
    /// How far back the speed looks. Of the whole transfer it would say little of now: hundreds of small files, or a large
    /// one read for its checksum, come before the part that is waited for.
    /// </summary>
    internal static readonly TimeSpan SpeedOver = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How far back at most, where fewer than <see cref="SpeedFrom"/> steps were told of in <see cref="SpeedOver"/>: on a
    /// slow line content is counted in steps of several blocks of 4 MiB at once, seconds apart, and over 20 seconds the
    /// speed jumped between half and the whole of what it was (seen with real Proton at 1 MB/s).
    /// </summary>
    internal static readonly TimeSpan SpeedOverAtMost = TimeSpan.FromSeconds(90);

    internal const int SpeedFrom = 12;

    /// <summary>Before this long of sending, no speed is said: the first block says nothing yet.</summary>
    internal static readonly TimeSpan SpeedAfter = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan SampleEvery = TimeSpan.FromMilliseconds(250);

    /// <summary>A smaller file is through before its name could be read.</summary>
    internal const long NamedFrom = 4 * 1024 * 1024;

    /// <summary>
    /// From this size a file's time goes into its content. That of a smaller one goes into asking for its place, whatever
    /// the line can do: twenty of 20 KB took as long as 20 MB of one file (real Proton, 26 December 2026).
    /// </summary>
    internal const long ContentFrom = 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly List<File> _onTheirWay = [];
    private readonly Queue<(long At, double Bytes)> _samples = new();
    private long _lastSample;
    private long _lastMove;
    private long _total = sizes.Aggregate(0L, Added);
    private long _largerLeft = sizes.Where(size => size >= ContentFrom).Aggregate(0L, Added);
    private bool _largerMoved;
    private long _settled;
    private double _moved;
    private int _done;

    /// <summary>One file on its way: one of those done, or not, when it is over.</summary>
    internal sealed class File(FolderMeter whole, string name, long size)
    {
        internal string Name { get; } = name;

        internal long Size { get; } = size;

        internal bool Checking { get; set; }

        internal bool Moving { get; set; }

        internal double Reached { get; set; }

        internal double Checked { get; set; }

        /// <summary>It is read from its start: to be known by its content, or to be transferred.</summary>
        public void Start(bool checking)
        {
            lock (whole._gate)
            {
                Checking = checking;
                Checked = 0;
            }
        }

        /// <summary>How far it is, of what it does now (0 to 1).</summary>
        public void Report(double value)
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            value = Math.Clamp(value, 0, 1);
            lock (whole._gate)
            {
                if (Checking)
                {
                    Checked = Math.Max(Checked, value);
                }
                else if (value > Reached)
                {
                    whole.Move(this, (value - Reached) * Size);
                    Reached = value;
                }
            }
        }

        /// <summary>It is there.</summary>
        public void Done() => whole.End(this, done: true, leftOut: false);

        /// <summary>It is not, and will not be: what is left to do is less by all of it.</summary>
        public void LeftOut() => whole.End(this, done: false, leftOut: true);

        /// <summary>It is not, but may be tried again.</summary>
        public void Failed() => whole.End(this, done: false, leftOut: false);
    }

    public File Begin(string name, long size)
    {
        var file = new File(this, name, Math.Max(0, size));
        lock (_gate)
        {
            _onTheirWay.Add(file);
        }

        return file;
    }

    /// <summary>How far it is now.</summary>
    public FolderProgress Now()
    {
        lock (_gate)
        {
            var done = _settled + (long)Math.Round(_onTheirWay.Sum(f => f.Reached * f.Size));
            var left = Math.Max(0, _total - done);

            // Several large ones wait for each other in Proton's client, which sends one at a time: the one that is sent
            // is meant, not the largest of those that wait.
            var named = _onTheirWay.Where(f => f.Size > NamedFrom).MaxBy(f => (f.Moving && f.Reached < 1, f.Checking && f.Checked < 1, f.Size));

            return new FolderProgress(
                _done,
                files,
                Math.Min(done, _total),
                _total,
                Speed(),
                named is null ? null : new FileOnItsWay(named.Name, (long)Math.Round((named.Checking ? named.Checked : named.Reached) * named.Size), named.Size, named.Checking),
                OfSmallFiles: !_largerMoved && _largerLeft > left / 2);
        }
    }

    private void Move(File file, double bytes)
    {
        var now = clock.GetTimestamp();
        var idle = !_onTheirWay.Any(f => f.Moving) && (_samples.Count == 0 || clock.GetElapsedTime(_lastSample, now) >= SpeedAfter);

        // The first of the larger ones: how fast the small ones before it went says nothing of it.
        var largerNow = !_largerMoved && file.Size >= ContentFrom;
        _largerMoved |= largerNow;
        file.Moving = true;
        _moved += bytes;
        _lastMove = now;
        if (idle || largerNow)
        {
            // Nothing was being sent until now, while files were read or compared: that time says nothing of the speed. Nor
            // does this first block, whose sending began before it was told of. (Between small files there is no such while.)
            _samples.Clear();
            _samples.Enqueue((now, _moved));
            _lastSample = now;
        }
        else if (clock.GetElapsedTime(_lastSample, now) >= SampleEvery)
        {
            _samples.Enqueue((now, _moved));
            _lastSample = now;
        }
    }

    /// <summary>Bytes a second over the last while; 0 where that cannot be said, or nothing moved.</summary>
    private long Speed()
    {
        var now = clock.GetTimestamp();

        // The last one from before that while is where it begins.
        while (_samples.Count > 1 && clock.GetElapsedTime(_samples.ElementAt(1).At, now) >= (_samples.Count > SpeedFrom ? SpeedOver : SpeedOverAtMost))
        {
            _samples.Dequeue();
        }

        if (!_samples.TryPeek(out var from) || clock.GetElapsedTime(from.At, now) is var over && over < SpeedAfter)
        {
            return 0;
        }

        // What moved just after the last sample is in none, and would be a speed for ever, less by the second.
        // Longer than it has been between two steps, that is: Proton's client sends six blocks of 4 MiB at a time, which
        // on a line of 0.6 MB/s is one step in 40 seconds, and the speed went and came with each.
        var pause = TimeSpan.Zero;
        var before = from.At;
        foreach (var (at, _) in _samples)
        {
            pause = TimeSpan.FromTicks(Math.Max(pause.Ticks, clock.GetElapsedTime(before, at).Ticks));
            before = at;
        }

        if (clock.GetElapsedTime(_lastMove, now) >= (pause * 2 > SpeedOver ? pause * 2 : SpeedOver))
        {
            return 0;
        }

        return (long)((_moved - from.Bytes) / over.TotalSeconds);
    }

    /// <summary>The sizes in a folder that comes down are the server's word: together they may be more than there can be.</summary>
    private static long Added(long sum, long size) => size <= 0 ? sum : sum > long.MaxValue - size ? long.MaxValue : sum + size;

    private void End(File file, bool done, bool leftOut)
    {
        lock (_gate)
        {
            if (!_onTheirWay.Remove(file))
            {
                return;
            }

            if ((done || leftOut) && file.Size >= ContentFrom)
            {
                _largerLeft -= file.Size;
            }

            if (done)
            {
                _done++;
                _settled += file.Size;
            }
            else if (leftOut)
            {
                _total -= file.Size;
            }
        }
    }
}
