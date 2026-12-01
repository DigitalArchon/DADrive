// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using Proton.Drive.Sdk.Sync.Client.Contracts;

namespace DADrive.Core.Tests;

/// <summary>A file's signed modification time, as Proton's sync client reads it (patch 0015): an instant, in UTC.</summary>
public sealed class ModificationTimeTests
{
    [Theory]
    [InlineData("2026-07-01T12:00:00Z", "2026-07-01T12:00:00")]
    [InlineData("2026-07-01T12:00:00.1234567Z", "2026-07-01T12:00:00.1234567")]
    [InlineData("2026-07-01T12:00:00+05:30", "2026-07-01T06:30:00")]
    [InlineData("2026-07-01T12:00:00-08:00", "2026-07-01T20:00:00")]
    [InlineData("2026-10-25T02:30:00+02:00", "2026-10-25T00:30:00")]
    [InlineData("2026-07-01T12:00:00", "2026-07-01T12:00:00")]
    public void A_time_is_read_as_the_instant_it_names_in_UTC_whatever_this_computers_zone(string written, string utc)
    {
        // Read as a plain date and time, one with an offset came out in this computer's zone: its value then changed
        // with the zone, and with daylight saving. (The fifth is in the hour that comes twice in Central Europe.)
        var read = JsonSerializer.Deserialize<CommonExtendedAttributes>($$"""{"ModificationTime":"{{written}}"}""")!.LastWriteTime!.Value;

        Assert.Equal(DateTimeKind.Utc, read.Kind);
        Assert.Equal(DateTime.SpecifyKind(DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc), read);
    }

    [Fact]
    public void A_time_is_written_in_UTC_and_one_that_is_not_a_time_is_refused()
    {
        var written = JsonSerializer.Serialize(new CommonExtendedAttributes { LastWriteTime = new DateTime(2026, 7, 1, 6, 30, 0, DateTimeKind.Utc) });
        Assert.Contains("\"ModificationTime\":\"2026-07-01T06:30:00Z\"", written, StringComparison.Ordinal);
        Assert.Null(JsonSerializer.Deserialize<CommonExtendedAttributes>("""{"ModificationTime":null}""")!.LastWriteTime);

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CommonExtendedAttributes>("""{"ModificationTime":"yesterday"}"""));
    }
}
