// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Which failures to read an invitation may pass (it is left to the next look) and which are about the invitation
/// itself (it is listed as one that cannot be read, to be declined). Found by the second review of 10 December: every
/// refusal was taken for the second kind.
/// </summary>
public sealed class InvitationRefusalTests
{
    [Theory]
    [InlineData(422, 9001)] // Proton wants to see that a person is there.
    [InlineData(422, 5003)] // It no longer takes this version of the app.
    [InlineData(400, 5002)]
    [InlineData(422, 7001)] // It is being worked on.
    [InlineData(422, 2503)] // It took Proton too long.
    [InlineData(422, 10003)] // The account's matter.
    [InlineData(429, null)]
    [InlineData(429, 85131)]
    [InlineData(408, null)]
    [InlineData(500, null)]
    [InlineData(502, null)]
    [InlineData(503, 7001)]
    [InlineData(401, null)]
    [InlineData(403, null)] // No answer of Proton's own: whatever stands in front of it.
    public void A_refusal_for_a_reason_of_Protons_own_may_pass(int status, int? code) =>
        Assert.True(ProtonDriveSharing.MayPass(ProtonDriveSharing.Refusal(status, code)));

    [Theory]
    [InlineData(422, 2000)]
    [InlineData(422, 2001)]
    [InlineData(422, 2011)]
    [InlineData(422, 2061)]
    [InlineData(404, 2501)]
    [InlineData(422, 2501)]
    [InlineData(422, 2511)]
    [InlineData(403, 2011)]
    [InlineData(400, null)]
    [InlineData(404, null)]
    [InlineData(410, null)]
    [InlineData(422, null)]
    public void A_refusal_that_says_the_request_is_wrong_is_about_the_invitation(int status, int? code) =>
        Assert.False(ProtonDriveSharing.MayPass(ProtonDriveSharing.Refusal(status, code)));

    [Fact]
    public void Not_reaching_Proton_may_pass_and_what_cannot_be_made_out_does_not()
    {
        Assert.True(ProtonDriveSharing.MayPass(new HttpRequestException("No connection")));
        Assert.True(ProtonDriveSharing.MayPass(new TimeoutException()));
        Assert.True(ProtonDriveSharing.MayPass(new IOException("Reset")));
        Assert.True(ProtonDriveSharing.MayPass(new TaskCanceledException()));

        Assert.False(ProtonDriveSharing.MayPass(new InvalidDataException("No key packet")));
        Assert.False(ProtonDriveSharing.MayPass(new FormatException()));
        Assert.False(ProtonDriveSharing.MayPass(new System.Text.Json.JsonException()));

        // A refusal that is DA Drive's own, not Proton's answer to a request: as before.
        Assert.False(ProtonDriveSharing.MayPass(new ServiceException("Something DA Drive refuses")));
    }

    [Fact]
    public void A_refusal_is_said_by_Protons_code_where_it_gave_one() =>
        Assert.Equal(
            ("Proton refused it (its answer: 2501).", "Proton refused it (its answer: 503)."),
            (ProtonDriveSharing.Refusal(422, 2501).Message, ProtonDriveSharing.Refusal(503, null).Message));
}
