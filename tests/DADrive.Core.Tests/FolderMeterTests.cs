// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// What the line of a folder's transfer says of how far it is: the case it was made for is twenty files, all small but
/// for one of 20 GB, while that one goes up.
/// </summary>
public sealed class FolderMeterTests
{
    private const long Mega = 1024 * 1024;
    private const long Giga = 1024 * Mega;

    private readonly Clock _clock = new();

    [Fact]
    public void The_large_file_on_its_way_is_named_with_how_far_it_is_and_how_fast_it_goes_now()
    {
        const long small = 19 * 20_000;
        var meter = new FolderMeter(20, [.. Enumerable.Repeat(20_000L, 19), 20 * Giga], _clock);
        for (var i = 0; i < 19; i++)
        {
            var file = meter.Begin($"small {i}.txt", 20_000);
            file.Start(checking: false);
            _clock.Seconds += 0.5;
            file.Report(1);
            file.Done();

            // Their speed is that of asking for places: with 20 GB to come it would have made some 150 hours of it.
            Assert.True(meter.Now().OfSmallFiles);
        }

        Assert.InRange(meter.Now().BytesPerSecond, 1, 100_000);

        // Read for its checksum first, which sends nothing: said as that, and no speed of the reading.
        var film = meter.Begin("film.mkv", 20 * Giga);
        film.Start(checking: true);
        film.Report(0.25);
        _clock.Seconds += 60;
        film.Report(0.5);
        Assert.Equal(new FolderProgress(19, 20, small, small + 20 * Giga, 0, new FileOnItsWay("film.mkv", 10 * Giga, 20 * Giga, Checking: true), OfSmallFiles: true), meter.Now());

        // Then sent, 40 MiB every 4 seconds: 10 MiB/s, whatever the minute of reading and the small files before it took.
        _clock.Seconds += 60;
        film.Start(checking: false);
        Assert.Equal(new FileOnItsWay("film.mkv", 0, 20 * Giga, Checking: false), meter.Now().File);
        for (var block = 1; block <= 64; block++)
        {
            _clock.Seconds += 4;
            film.Report(block * 40d / (20 * 1024));
            Assert.InRange(meter.Now().BytesPerSecond, 10 * Mega - 1, 10 * Mega + 1);
            Assert.False(meter.Now().OfSmallFiles);
        }

        var now = meter.Now();
        Assert.Equal((19, 20, small + 2560 * Mega), (now.Done, now.Files, now.DoneBytes));
        Assert.Equal(new FileOnItsWay("film.mkv", 2560 * Mega, 20 * Giga, Checking: false), now.File);

        film.Report(1);
        film.Done();
        now = meter.Now();
        Assert.Equal((20, small + 20 * Giga, null), (now.Done, now.DoneBytes, now.File));
    }

    [Fact]
    public void The_speed_of_the_small_files_just_before_it_is_not_that_of_the_large_one()
    {
        var meter = new FolderMeter(101, [.. Enumerable.Repeat(20_000L, 100), Giga], _clock);
        for (var i = 0; i < 100; i++)
        {
            var file = meter.Begin($"{i}.txt", 20_000);
            _clock.Seconds += 0.5;
            file.Report(1);
            file.Done();
        }

        // Sent from the moment the last of them is there, 10 MiB every second.
        var film = meter.Begin("film.mkv", Giga);
        for (var second = 1; second <= 4; second++)
        {
            _clock.Seconds++;
            film.Report(second * 10 / 1024d);
        }

        Assert.InRange(meter.Now().BytesPerSecond, 10 * Mega - 1, 10 * Mega + 1);
    }

    [Fact]
    public void Small_files_say_the_time_left_where_most_of_what_is_left_is_small_or_the_large_one_is_left_out()
    {
        var meter = new FolderMeter(1001, [.. Enumerable.Repeat(20_000L, 1000), 5 * Mega], _clock);
        Assert.False(meter.Now().OfSmallFiles);

        meter = new FolderMeter(1001, [.. Enumerable.Repeat(20_000L, 1000), Giga], _clock);
        var film = meter.Begin("film.mkv", Giga);
        Assert.True(meter.Now().OfSmallFiles);
        film.Failed();
        Assert.True(meter.Now().OfSmallFiles);
        film = meter.Begin("film.mkv", Giga);
        film.LeftOut();
        Assert.False(meter.Now().OfSmallFiles);
    }

    [Fact]
    public void The_speed_is_that_of_now_and_none_when_nothing_moves_any_more()
    {
        var meter = new FolderMeter(1, [Giga], _clock);
        var film = meter.Begin("film.mkv", Giga);
        film.Start(checking: false);
        var sent = 0d;
        void Send(int seconds, double megaPerSecond)
        {
            for (var i = 0; i < seconds; i++)
            {
                _clock.Seconds++;
                film.Report((sent += megaPerSecond) / 1024);
            }
        }

        Send(30, 10);
        Assert.InRange(meter.Now().BytesPerSecond, 10 * Mega - 1, 10 * Mega + 1);

        // Slower: said as it is after the while it looks back over, not as the average since it began.
        Send(25, 1);
        Assert.InRange(meter.Now().BytesPerSecond, Mega - 1, Mega + 1);

        // Nothing for longer than that: no speed is left on the line, and what there is of it stays.
        _clock.Seconds += 30;
        Assert.Equal((0, 325 * Mega), (meter.Now().BytesPerSecond, meter.Now().DoneBytes));

        // The same where the last of it came right behind the one before (and twice as long after it as the pause there was).
        Send(3, 10);
        _clock.Seconds += 0.1;
        film.Report((sent + 4) / 1024);
        Assert.NotEqual(0, meter.Now().BytesPerSecond);
        _clock.Seconds += 70;
        Assert.Equal((0, 359 * Mega), (meter.Now().BytesPerSecond, meter.Now().DoneBytes));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(40)]
    public void On_a_slow_line_where_content_is_counted_in_large_steps_the_speed_does_not_jump_or_go(int every)
    {
        var meter = new FolderMeter(1, [Giga], _clock);
        var film = meter.Begin("film.mkv", Giga);
        film.Start(checking: false);

        // Many MiB at once and then none for as many seconds, as real Proton counted them: 1 MiB/s, whenever it is asked for.
        var said = new List<long>();
        for (var second = 1; second <= 300; second++)
        {
            _clock.Seconds++;
            if (second % every == 0)
            {
                film.Report(second / 1024d);
            }

            if (second >= every)
            {
                said.Add(meter.Now().BytesPerSecond);
            }
        }

        Assert.InRange(said.Min(), Mega - 1, Mega);
        Assert.InRange(said.Max(), Mega, Mega + 1);

        // And none when nothing comes any more.
        _clock.Seconds += 90;
        Assert.Equal(0, meter.Now().BytesPerSecond);
    }

    /// <summary>
    /// Photos and music on an ordinary line: Proton counts a block when all of it is there, and a file of one block moves
    /// once, as it ends. Between two of them nothing was seen to move, which was taken for nothing being sent: no speed was
    /// said half of the time, and several times the line's in between (review of 26 December 2026).
    /// </summary>
    [Theory]
    [InlineData(0.8, 1)]
    [InlineData(2.5, 1)]
    [InlineData(3.5, 1)]
    [InlineData(3.5, 0.4)]
    [InlineData(3.5, 4)]
    [InlineData(7, 1)]
    [InlineData(12, 1)]
    [InlineData(12, 10)]
    [InlineData(45, 1)]
    public void Files_of_a_few_blocks_have_the_speed_of_the_line_while_they_go_up(double megaEach, double megaPerSecond)
    {
        const int files = 40;
        const double block = 4;
        const double step = 0.05;
        var size = (long)(megaEach * Mega);
        var meter = new FolderMeter(files, [.. Enumerable.Repeat(size, files)], _clock);
        var begun = 0;
        var ended = 0;
        var waiting = new Queue<(FolderMeter.File File, double Left)>();
        var sending = new List<(FolderMeter.File File, double Left)>();
        var left = new Dictionary<FolderMeter.File, (double All, double Sent)>();
        var said = new List<double>();
        for (var steps = 1; ended < files; steps++)
        {
            // Three at once, each read first; six blocks of all of them at once, which share the line.
            while (begun < files && begun - ended < 3)
            {
                var file = meter.Begin($"{begun++}.jpg", size);
                file.Start(checking: true);
                file.Report(1);
                file.Start(checking: false);
                left[file] = (megaEach, 0);
                for (var at = 0d; at < megaEach; at += block)
                {
                    waiting.Enqueue((file, Math.Min(block, megaEach - at)));
                }
            }

            while (sending.Count < 6 && waiting.TryDequeue(out var next))
            {
                sending.Add(next);
            }

            _clock.Seconds += step;
            var each = megaPerSecond * step / sending.Count;
            for (var i = sending.Count - 1; i >= 0; i--)
            {
                var (file, still) = sending[i] = (sending[i].File, sending[i].Left - each);
                if (still > 0)
                {
                    continue;
                }

                sending.RemoveAt(i);
                var (all, sent) = left[file];
                var now = Math.Min(all, sent + (all - sent <= block ? all - sent : block));
                left[file] = (all, now);
                file.Report(now / all);
                if (now >= all)
                {
                    file.Done();
                    ended++;
                }
            }

            if (steps % 20 == 0 && meter.Now() is { DoneBytes: > 0 } how)
            {
                said.Add(how.BytesPerSecond / (double)Mega / megaPerSecond);
            }
        }

        // The first few steps say it roughly: what is on its way beside a block that is there is not counted yet.
        Assert.True(said.Count(speed => speed == 0) <= 2, $"no speed {said.Count(speed => speed == 0)} times of {said.Count}");
        var settled = said.Skip(said.Count / 4).ToList();
        Assert.True(settled.Min() >= 0.7 && settled.Max() <= 1.3, $"from {settled.Min():0.00} to {settled.Max():0.00} of the line's");
    }

    [Fact]
    public void While_a_file_is_read_and_nothing_is_sent_no_speed_is_said_and_the_reading_is_not_in_the_next()
    {
        var meter = new FolderMeter(20, [.. Enumerable.Repeat(3 * Mega, 20)], _clock);
        for (var i = 0; i < 10; i++)
        {
            var photo = meter.Begin($"{i}.jpg", 3 * Mega);
            photo.Start(checking: true);
            _clock.Seconds += 5;
            photo.Report(1);
            Assert.Equal(0, meter.Now().BytesPerSecond);
            photo.Start(checking: false);
            _clock.Seconds += 3;
            photo.Report(1);
            Assert.InRange(meter.Now().BytesPerSecond, Mega - 1, Mega + 1);
            photo.Done();
        }
    }

    /// <summary>Resumed, most files are there already: each is read and nothing of it is sent, which is no part of the speed of the next one that is.</summary>
    [Fact]
    public void Files_that_are_only_compared_are_no_part_of_the_speed_of_the_next_one_sent()
    {
        var meter = new FolderMeter(62, [.. Enumerable.Repeat(100 * Mega, 62)], _clock);
        void Send(string name)
        {
            var file = meter.Begin(name, 100 * Mega);
            file.Start(checking: false);
            for (var second = 1; second <= 10; second++)
            {
                _clock.Seconds++;
                file.Report(second / 10d);
                Assert.InRange(meter.Now().BytesPerSecond, second < 2 ? 0 : 10 * Mega - 1, second < 2 ? 0 : 10 * Mega + 1);
            }

            file.Done();
        }

        Send("first.mkv");
        for (var i = 0; i < 60; i++)
        {
            var there = meter.Begin($"{i}.mkv", 100 * Mega);
            there.Start(checking: true);
            _clock.Seconds++;
            there.Report(1);
            there.Start(checking: false);
            there.Done();
        }

        Assert.Equal(0, meter.Now().BytesPerSecond);
        Send("last.mkv");
    }

    [Fact]
    public void Many_small_files_have_a_speed_together_and_none_of_them_is_named()
    {
        var meter = new FolderMeter(1000, [.. Enumerable.Repeat(Mega, 1000)], _clock);
        for (var i = 0; i < 100; i++)
        {
            var photo = meter.Begin($"{i}.jpg", Mega);
            photo.Start(checking: true);
            photo.Report(1);
            photo.Start(checking: false);
            _clock.Seconds += 0.5;
            photo.Report(1);
            Assert.Null(meter.Now().File);
            photo.Done();
        }

        Assert.InRange(meter.Now().BytesPerSecond, 1.9 * Mega, 2.1 * Mega);
        Assert.Equal((100, 100 * Mega), (meter.Now().Done, meter.Now().DoneBytes));
    }

    [Fact]
    public void A_file_left_out_is_no_longer_waited_for_and_one_tried_again_counts_once()
    {
        var meter = new FolderMeter(3, [10 * Mega, 10 * Mega, 10 * Mega], _clock);
        var refused = meter.Begin("refused.bin", 10 * Mega);
        refused.Start(checking: false);
        refused.Report(0.5);
        refused.LeftOut();
        Assert.Equal(new FolderProgress(0, 3, 0, 20 * Mega, 0), meter.Now());

        var broken = meter.Begin("broken.bin", 10 * Mega);
        broken.Report(0.5);
        Assert.Equal(5 * Mega, meter.Now().DoneBytes);
        broken.Failed();
        Assert.Equal(new FolderProgress(0, 3, 0, 20 * Mega, 0), meter.Now());

        var again = meter.Begin("broken.bin", 10 * Mega);
        again.Report(1);
        again.Done();
        again.Failed();
        again.LeftOut();
        Assert.Equal(new FolderProgress(1, 3, 10 * Mega, 20 * Mega, 0), meter.Now());
    }

    [Fact]
    public void Of_several_large_files_the_one_that_moves_is_named_and_the_largest_if_several_do()
    {
        var meter = new FolderMeter(3, [10 * Mega, 20 * Mega, 30 * Mega], _clock);
        var one = meter.Begin("one.bin", 10 * Mega);
        var two = meter.Begin("two.bin", 20 * Mega);
        var three = meter.Begin("three.bin", 30 * Mega);

        // Read for their checksums, one after the other done with it; those done wait for their turn.
        one.Start(checking: true);
        two.Start(checking: true);
        three.Start(checking: true);
        three.Report(1);
        two.Report(0.5);
        Assert.Equal(new FileOnItsWay("two.bin", 10 * Mega, 20 * Mega, Checking: true), meter.Now().File);
        one.Start(checking: false);
        two.Start(checking: false);
        three.Start(checking: false);
        Assert.Equal("three.bin", meter.Now().File?.Name);

        // Sent one at a time, as Proton's client does: that one is said, not the largest, which stands at nothing.
        one.Report(0.5);
        Assert.Equal(new FileOnItsWay("one.bin", 5 * Mega, 10 * Mega, Checking: false), meter.Now().File);
        two.Report(0.5);
        Assert.Equal("two.bin", meter.Now().File?.Name);

        // A report out of order takes nothing back.
        two.Report(0.25);
        two.Report(double.NaN);
        Assert.Equal((15 * Mega, new FileOnItsWay("two.bin", 10 * Mega, 20 * Mega, Checking: false)), (meter.Now().DoneBytes, meter.Now().File));
        two.Done();
        Assert.Equal("one.bin", meter.Now().File?.Name);
    }

    [Fact]
    public void Sizes_that_are_together_more_than_there_can_be_do_no_harm()
    {
        var meter = new FolderMeter(3, [long.MaxValue, long.MaxValue, -5], _clock);
        Assert.Equal((0, long.MaxValue), (meter.Now().DoneBytes, meter.Now().TotalBytes));
    }

    private sealed class Clock : TimeProvider
    {
        public double Seconds { get; set; }

        public override long GetTimestamp() => (long)(Seconds * TimestampFrequency);
    }
}
