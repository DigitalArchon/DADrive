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

    /// <summary>What had been sent, and when. The first is where the speed is reckoned from.</summary>
    private readonly List<(long At, double Bytes)> _samples = [];
    private long _quietSince;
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

        /// <summary>It is being transferred, or waits for its turn at that, and since when; not, while it is read or compared.</summary>
        internal bool Sending { get; set; }

        internal (long At, double Bytes) SendingFrom { get; set; }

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
                if (checking)
                {
                    whole.NoLongerSends(this);
                }
                else
                {
                    whole.Sends(this);
                }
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

    /// <summary>A file's sending begins. Where nothing was being sent for a while before, that while says nothing of the speed.</summary>
    private void Sends(File file)
    {
        if (file.Sending)
        {
            return;
        }

        var now = clock.GetTimestamp();
        if (!_onTheirWay.Any(f => f.Sending) && clock.GetElapsedTime(_quietSince, now) >= SpeedAfter)
        {
            _samples.Clear();
        }

        file.Sending = true;
        file.SendingFrom = (now, _moved);
        if (_samples.Count == 0)
        {
            _samples.Add(file.SendingFrom);
        }
    }

    private void NoLongerSends(File file)
    {
        if (file.Sending)
        {
            file.Sending = false;

            // One of which nothing moved was only compared, or is read first: nothing was sent, and still is not.
            if (file.Moving && !_onTheirWay.Any(f => f.Sending))
            {
                _quietSince = clock.GetTimestamp();
            }
        }
    }

    private void Move(File file, double bytes)
    {
        var now = clock.GetTimestamp();
        file.Moving = true;
        _moved += bytes;
        _lastMove = now;

        // Not said to have begun: this much of it says nothing, as it is not known how long it took.
        Sends(file);
        if (!_largerMoved && file.Size >= ContentFrom)
        {
            // The first of the larger ones: how fast the small ones before it went says nothing of it.
            _largerMoved = true;
            _samples.Clear();
            _samples.Add(file.SendingFrom);
        }

        if (_samples.Count > 1 && clock.GetElapsedTime(_samples[^1].At, now) < SampleEvery)
        {
            // Several files that come to their end together are one step, and not one of them the step and the rest a sprint.
            _samples[^1] = (_samples[^1].At, _moved);
        }
        else
        {
            _samples.Add((now, _moved));
        }
    }

    /// <summary>Bytes a second over the last while; 0 where that cannot be said, or nothing moved.</summary>
    private long Speed()
    {
        var now = clock.GetTimestamp();
        if (!_onTheirWay.Any(f => f.Sending) && clock.GetElapsedTime(_quietSince, now) >= SpeedAfter)
        {
            return 0;
        }

        // The last one from before that while is where it begins.
        while (_samples.Count > 1 && clock.GetElapsedTime(_samples[1].At, now) >= (_samples.Count > SpeedFrom ? SpeedOver : SpeedOverAtMost))
        {
            _samples.RemoveAt(0);
        }

        if (_samples.Count == 0 || clock.GetElapsedTime(_samples[0].At, now) is var since && since < SpeedAfter)
        {
            return 0;
        }

        // What moved just after the last sample is in none, and would be a speed for ever, less by the second.
        // Longer than it has been between two steps, that is: Proton's client sends six blocks of 4 MiB at a time, which
        // on a line of 0.6 MB/s is one step in 40 seconds, and the speed went and came with each.
        var from = _samples[0];
        var pause = TimeSpan.Zero;
        for (var i = 1; i < _samples.Count; i++)
        {
            pause = TimeSpan.FromTicks(Math.Max(pause.Ticks, clock.GetElapsedTime(_samples[i - 1].At, _samples[i].At).Ticks));
        }

        if (clock.GetElapsedTime(_lastMove, now) >= (pause * 2 > SpeedOver ? pause * 2 : SpeedOver))
        {
            return 0;
        }

        // Up to the last step: until it has been longer than it usually is, the next is on its way, and the time since is
        // that one's. Reckoned up to now, the speed sank between two steps and rose with each.
        var over = TimeSpan.FromTicks(Math.Max(clock.GetElapsedTime(from.At, _lastMove).Ticks, (since - pause).Ticks));

        return over > TimeSpan.Zero ? (long)((_moved - from.Bytes) / over.TotalSeconds) : 0;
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

            NoLongerSends(file);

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
