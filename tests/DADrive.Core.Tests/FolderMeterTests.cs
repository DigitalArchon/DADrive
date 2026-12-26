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
        var meter = new FolderMeter(20, 19 * Mega + 20 * Giga, _clock);
        for (var i = 0; i < 19; i++)
        {
            var small = meter.Begin($"small {i}.txt", Mega);
            small.Start(checking: false);
            small.Report(1);
            small.Done();
            _clock.Seconds += 0.1;
        }

        // Read for its checksum first, which sends nothing: said as that, and no speed of the reading.
        var film = meter.Begin("film.mkv", 20 * Giga);
        film.Start(checking: true);
        film.Report(0.25);
        _clock.Seconds += 60;
        film.Report(0.5);
        Assert.Equal(new FolderProgress(19, 20, 19 * Mega, 19 * Mega + 20 * Giga, 0, new FileOnItsWay("film.mkv", 10 * Giga, 20 * Giga, Checking: true)), meter.Now());

        // Then sent, 40 MiB every 4 seconds: 10 MiB/s, whatever the minute of reading and the small files before it took.
        _clock.Seconds += 60;
        film.Start(checking: false);
        Assert.Equal(new FileOnItsWay("film.mkv", 0, 20 * Giga, Checking: false), meter.Now().File);
        for (var block = 1; block <= 64; block++)
        {
            _clock.Seconds += 4;
            film.Report(block * 40d / (20 * 1024));
            Assert.InRange(meter.Now().BytesPerSecond, block == 1 ? 0 : 10 * Mega - 1, block == 1 ? 0 : 10 * Mega + 1);
        }

        var now = meter.Now();
        Assert.Equal((19, 20, 19 * Mega + 2560 * Mega), (now.Done, now.Files, now.DoneBytes));
        Assert.Equal(new FileOnItsWay("film.mkv", 2560 * Mega, 20 * Giga, Checking: false), now.File);

        film.Report(1);
        film.Done();
        now = meter.Now();
        Assert.Equal((20, 19 * Mega + 20 * Giga, null), (now.Done, now.DoneBytes, now.File));
    }

    [Fact]
    public void The_speed_is_that_of_now_and_none_when_nothing_moves_any_more()
    {
        var meter = new FolderMeter(1, Giga, _clock);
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

        // The same where the last of it came right behind the one before.
        Send(3, 10);
        _clock.Seconds += 0.1;
        film.Report((sent + 4) / 1024);
        Assert.NotEqual(0, meter.Now().BytesPerSecond);
        _clock.Seconds += 30;
        Assert.Equal((0, 359 * Mega), (meter.Now().BytesPerSecond, meter.Now().DoneBytes));
    }

    [Fact]
    public void On_a_slow_line_where_content_is_counted_in_large_steps_the_speed_does_not_jump()
    {
        var meter = new FolderMeter(1, Giga, _clock);
        var film = meter.Begin("film.mkv", Giga);
        film.Start(checking: false);

        // 16 MiB every 16 seconds, as real Proton counted them: 1 MiB/s, whenever it is asked for.
        var said = new List<long>();
        for (var second = 1; second <= 300; second++)
        {
            _clock.Seconds++;
            if (second % 16 == 0)
            {
                film.Report(second / 1024d);
            }

            if (second > 100)
            {
                said.Add(meter.Now().BytesPerSecond);
            }
        }

        Assert.InRange(said.Min(), 0.8 * Mega, Mega);
        Assert.InRange(said.Max(), Mega, 1.2 * Mega);
    }

    [Fact]
    public void Many_small_files_have_a_speed_together_and_none_of_them_is_named()
    {
        var meter = new FolderMeter(1000, 1000 * Mega, _clock);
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
        var meter = new FolderMeter(3, 30 * Mega, _clock);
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
    public void Of_several_large_files_the_largest_is_the_one_named_and_a_report_out_of_order_takes_nothing_back()
    {
        var meter = new FolderMeter(2, 30 * Mega, _clock);
        var one = meter.Begin("one.bin", 10 * Mega);
        var two = meter.Begin("two.bin", 20 * Mega);
        one.Report(0.5);
        two.Report(0.5);
        two.Report(0.25);
        two.Report(double.NaN);
        Assert.Equal(new FolderProgress(0, 2, 15 * Mega, 30 * Mega, 0, new FileOnItsWay("two.bin", 10 * Mega, 20 * Mega, Checking: false)), meter.Now());
        two.Done();
        Assert.Equal("one.bin", meter.Now().File?.Name);
    }

    private sealed class Clock : TimeProvider
    {
        public double Seconds { get; set; }

        public override long GetTimestamp() => (long)(Seconds * TimestampFrequency);
    }
}
