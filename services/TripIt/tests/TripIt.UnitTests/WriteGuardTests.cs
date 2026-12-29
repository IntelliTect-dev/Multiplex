using System.Text.Json.Nodes;
using TripIt.Models;
using Xunit;

namespace TripIt.UnitTests;

/// <summary>
/// What is checked before a change, a delete, a move or an invitation is sent (#540): Stryker removed these checks without
/// a test failing.
/// </summary>
public sealed class WriteGuardTests
{
    private const string Uuid = "44444444-dddd-9000-0005-000000000001";
    private const string Bad = "../../account/delete";

    public static TheoryData<string, Func<TripItClient, Task>> BadIds => new()
    {
        { "replace a trip", c => c.Trips.ReplaceAsync(Bad, new TripInput { DisplayName = "x", StartDate = "2027-01-01", EndDate = "2027-01-02" }) },
        { "delete a trip", c => c.Trips.DeleteAsync(Bad) },
        { "add a plan", c => c.Objects.CreateAsync(TripItObjectType.Note, new JsonObject { ["display_name"] = "x" }, Bad) },
        { "replace a plan", c => c.Objects.ReplaceAsync(TripItObjectType.Note, Bad, new JsonObject { ["display_name"] = "x" }) },
        { "delete a plan", c => c.Objects.DeleteAsync(TripItObjectType.Note, Bad) },
        { "delete a leg", c => c.Objects.DeleteSegmentAsync(Bad) },
        { "move a plan", c => c.Objects.MoveAsync(TripItObjectType.Note, Bad, Uuid) },
        { "move a plan to a trip", c => c.Objects.MoveAsync(TripItObjectType.Note, Uuid, Bad) },
        { "invite", c => c.Trips.InviteAsync(Bad, ["pat@example.test"], TripRole.Viewer) },
        { "change a role", c => c.Trips.ChangeRoleAsync(Bad, "ref", TripRole.Viewer) },
        { "remove a person", c => c.Trips.RemoveParticipantAsync(Bad, "ref") },
        { "merge from", c => c.Trips.MergeAsync(Bad, Uuid) },
        { "merge into", c => c.Trips.MergeAsync(Uuid, Bad) },
    };

    [Theory]
    [MemberData(nameof(BadIds), DisableDiscoveryEnumeration = true)]
    public async Task An_id_that_is_not_a_uuid_is_refused_before_anything_is_sent(string what, Func<TripItClient, Task> write)
    {
        var (client, handler, _) = FakeTripIt.Create();

        var e = await Assert.ThrowsAsync<ArgumentException>(() => write(client));

        Assert.Contains($"'{Bad}' is not a TripIt UUID", e.Message, StringComparison.Ordinal);
        Assert.True(handler.Requests.Count == 0, what);
    }

    [Theory]
    [InlineData(null, "2027-01-02", "Paris", "StartDate and EndDate")]
    [InlineData("2027-01-01", " ", "Paris", "StartDate and EndDate")]
    [InlineData("2027-01-01", "2027-01-02", " ", "PrimaryLocation")]
    public async Task A_trip_without_its_dates_or_place_is_not_sent(string? start, string? end, string? place, string missing)
    {
        var (client, handler, _) = FakeTripIt.Create();
        var trip = new TripInput { StartDate = start!, EndDate = end!, PrimaryLocation = place };

        Assert.Contains(missing, (await Assert.ThrowsAsync<ArgumentException>(() => client.Trips.CreateAsync(trip))).Message, StringComparison.Ordinal);
        Assert.Contains(missing, (await Assert.ThrowsAsync<ArgumentException>(() => client.Trips.ReplaceAsync(Uuid, trip))).Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task An_invitation_with_only_blank_addresses_is_not_sent()
    {
        var (client, handler, _) = FakeTripIt.Create();

        await Assert.ThrowsAsync<ArgumentException>(() => client.Trips.InviteAsync(Uuid, [" ", ""], TripRole.Viewer));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(TripRole.Viewer, "true", "false")]
    [InlineData(TripRole.Editor, "false", "false")]
    [InlineData(TripRole.Traveler, "false", "true")]
    public async Task A_changed_role_is_sent_with_exactly_its_rights(TripRole role, string readOnly, string traveler)
    {
        var (client, handler, _) = FakeTripIt.Create();
        handler.OnJson("/api/v2/changeTripInvitations", "{}");

        await client.Trips.ChangeRoleAsync(Uuid, "ref-1", role);

        var sent = JsonNode.Parse(Assert.Single(handler.Requests).Body!)!["TripInvitations"]!;
        var invitee = sent["Invitees"]![0]!["Invitee"]!;
        Assert.Equal(Uuid, (string?)sent["trip_uuid"]);
        Assert.Equal("ref-1", (string?)invitee["@attributes"]!["profile_ref"]);
        Assert.Equal((readOnly, traveler), ((string?)invitee["is_read_only"], (string?)invitee["is_traveler"]));
    }
}
