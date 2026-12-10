using System.Text.Json.Nodes;
using TripIt.Tools;
using Xunit;

namespace TripIt.UnitTests;

/// <summary>
/// Finding and moving misfiled plans: bookings in a trip I travel on whose traveler list does not
/// include me. Every name, code and uuid is invented.
/// </summary>
public sealed class MisfiledPlanTests
{
    private const string MyTrip = "aaaaaaaa-0000-9000-0001-000000000001";
    private const string TheirTrip = "aaaaaaaa-0000-9000-0001-000000000002";
    private const string NewTrip = "aaaaaaaa-0000-9000-0001-000000000009";
    private const string Air1 = "bbbbbbbb-0000-9000-0004-000000000001";
    private const string Air2 = "bbbbbbbb-0000-9000-0004-000000000002";
    private const string Air3 = "bbbbbbbb-0000-9000-0004-000000000003";
    private const string Hotel = "bbbbbbbb-0000-9000-0004-000000000004";

    private const string Profile =
        """{"Profile":{"@attributes":{"ref":"p1"},"public_display_name":"Pat Example","first_name":"Pat","last_name":"Example"}}""";

    /// <summary>What the address search answers for the example airports.</summary>
    private const string Addresses = """
        [{"place_id":"x0","display_name":"Falls City Regional Airport (FCR), Field Road, Falls City, OR, USA"},
         {"place_id":"x1","display_name":"Example Falls International Airport (EXF), Airport Drive, Falls City, WA, USA"},
         {"place_id":"x3","display_name":"Hub Airport (HUB), Hub Road, Hub City, WA, USA"},
         {"place_id":"x2","display_name":"Kiwi Airport (KWI), Ray Drive, Kiwiton, New Zealand"}]
        """;

    // ── Detection and naming ─────────────────────────────────────────────────

    [Fact]
    public async Task Flight_without_me_moves_to_a_new_not_traveling_trip_named_for_the_person()
    {
        var (ops, handler) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["ABIGAIL", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        var plan = Assert.Single(report.Misfiled);
        Assert.Equal(Air1, plan.PlanUuid);
        Assert.Equal(["Abigail"], plan.People);
        Assert.Equal("Falls City, WA", plan.Destination);
        Assert.Equal(new MisfiledTripRef(null, "2026-12: Abigail Falls City, WA"), plan.To);
        Assert.Equal(new MisfiledTripRef(MyTrip, "My trip"), plan.From);
        Assert.Equal("EX 1 HOM → EXF 2026-12-18 (CONF1)", plan.Plan);
        Assert.DoesNotContain(handler.Requests, r => r.Method != HttpMethod.Get || r.Uri.AbsolutePath.Contains("/move/"));

        var result = await ops.MoveMisfiledPlansAsync(report, report.Misfiled, default);

        var moved = Assert.Single(result.Moved);
        Assert.True(moved.CreatedTrip);
        Assert.Equal(new MisfiledTripRef(NewTrip, "2026-12: Abigail Falls City, WA"), moved.To);
        var create = JsonNode.Parse(handler.Requests.Single(r => r.Uri.AbsolutePath == "/api/v2/create/trip").Body!)!["Trip"]!;
        Assert.Equal("2026-12: Abigail Falls City, WA", create["display_name"]!.GetValue<string>());
        Assert.Equal("Falls City, WA", create["primary_location"]!.GetValue<string>());
        Assert.Equal("false", create["is_private"]!.GetValue<string>());
        var replace = JsonNode.Parse(handler.Requests.Single(r => r.Uri.AbsolutePath == $"/api/v2/replace/trip/uuid/{NewTrip}").Body!)!["Trip"]!;
        Assert.Equal("false", replace["is_owner_traveler"]!.GetValue<string>());
        var move = handler.Requests.Single(r => r.Uri.AbsolutePath == $"/api/v2/move/air/uuid/{Air1}");
        Assert.Contains($"trip_uuid={NewTrip}", move.Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plans_that_include_me_or_name_nobody_are_left_alone()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["PAT J", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")),
            Air(Air2, MyTrip, null, Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")),
            Air(Air3, MyTrip, ["ABIGAIL", "EXAMPLE", "pat", "example"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Empty(report.Skipped);
    }

    [Fact]
    public async Task Plans_in_trips_I_do_not_travel_on_are_not_examined()
    {
        var (ops, _) = Setup(
            [TripJson(TheirTrip, "Their trip", "2026-12-01", "2026-12-31", traveler: false)],
            Air(Air1, TheirTrip, ["ABIGAIL", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        Assert.Empty((await ops.FindMisfiledPlansAsync(default)).Misfiled);
    }

    [Fact]
    public async Task Several_people_on_one_booking_share_one_trip_and_others_go_by_full_name()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["ABIGAIL", "EXAMPLE", "HANNA", "EXAMPLE", "LINDSAY", "OTHERNAME"],
                Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var plan = Assert.Single((await ops.FindMisfiledPlansAsync(default)).Misfiled);

        Assert.Equal(["Abigail", "Hanna", "Lindsay Othername"], plan.People);
        Assert.Equal("2026-12: Abigail, Hanna & Lindsay Othername Falls City, WA", plan.To.Name);
    }

    [Fact]
    public async Task Trip_month_is_the_start_month_even_when_the_flight_lands_next_month()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "KWI", "Kiwiton", "2026-12-31T22:00", "2027-01-01T06:00")));

        var plan = Assert.Single((await ops.FindMisfiledPlansAsync(default)).Misfiled);

        Assert.Equal("2026-12: Hanna Kiwiton, New Zealand", plan.To.Name);
        Assert.Equal(("2026-12-31", "2027-01-01"), (plan.StartDate, plan.EndDate));
    }

    [Fact]
    public async Task Round_trip_destination_is_where_the_outbound_legs_end()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"],
                Leg("HOM", "HUB", "Hub City", "2026-12-19T19:55", "2026-12-19T21:15"),
                Leg("HUB", "EXF", "Falls City", "2026-12-19T21:59", "2026-12-19T23:15"),
                Leg("EXF", "HUB", "Hub City", "2026-12-27T06:15", "2026-12-27T11:11"),
                Leg("HUB", "HOM", "Home Town", "2026-12-27T12:47", "2026-12-27T14:05")));

        var plan = Assert.Single((await ops.FindMisfiledPlansAsync(default)).Misfiled);

        Assert.Equal("Falls City, WA", plan.Destination);
        Assert.Equal(("2026-12-19", "2026-12-27"), (plan.StartDate, plan.EndDate));
        Assert.Equal("EX 1 HOM → EXF 2026-12-19 (CONF1)", plan.Plan);
    }

    // ── Where it goes ────────────────────────────────────────────────────────

    [Fact]
    public async Task An_overlapping_trip_I_do_not_travel_on_for_the_same_people_is_reused()
    {
        var (ops, handler) = Setup(
            [MyTripJson(), TripJson(TheirTrip, "Hanna Home for the Holidays", "2026-12-19", "2026-12-27", traveler: false)],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00")),
            Air(Air2, TheirTrip, ["Hanna", "Example"], Leg("HOM", "EXF", "Falls City", "2026-12-19T09:00", "2026-12-19T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);
        var plan = Assert.Single(report.Misfiled);
        Assert.Equal(new MisfiledTripRef(TheirTrip, "Hanna Home for the Holidays"), plan.To);

        var moved = Assert.Single((await ops.MoveMisfiledPlansAsync(report, report.Misfiled, default)).Moved);

        Assert.False(moved.CreatedTrip);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath == "/api/v2/create/trip");
        Assert.Contains($"trip_uuid={TheirTrip}", handler.Requests.Single(r => r.Uri.AbsolutePath.Contains("/move/")).Uri.Query,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_trip_for_the_same_people_that_does_not_overlap_is_not_reused()
    {
        var (ops, _) = Setup(
            [MyTripJson(), TripJson(TheirTrip, "Hanna in the summer", "2026-07-01", "2026-07-10", traveler: false)],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00")),
            Air(Air2, TheirTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-07-01T09:00", "2026-07-01T11:00")));

        var plan = Assert.Single((await ops.FindMisfiledPlansAsync(default)).Misfiled);

        Assert.Null(plan.To.Uuid);
    }

    [Fact]
    public async Task A_trip_I_may_only_view_is_not_a_destination()
    {
        var (ops, _) = Setup(
            [MyTripJson(), TripJson(TheirTrip, "2026-12: Hanna Falls City, WA", "2026-12-19", "2026-12-27", traveler: false, readOnly: true)],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00")));

        var plan = Assert.Single((await ops.FindMisfiledPlansAsync(default)).Misfiled);

        Assert.Null(plan.To.Uuid);
    }

    [Fact]
    public async Task Separate_bookings_for_the_same_new_trip_create_it_once_spanning_both()
    {
        var (ops, handler) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00")),
            Air(Air2, MyTrip, ["HANNA", "EXAMPLE"], Leg("HUB", "EXF", "Falls City", "2026-12-22T09:00", "2026-12-24T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);
        Assert.Equal(2, report.Misfiled.Count);
        Assert.All(report.Misfiled, p => Assert.Equal("2026-12: Hanna Falls City, WA", p.To.Name));

        var result = await ops.MoveMisfiledPlansAsync(report, report.Misfiled, default);

        Assert.Equal(2, result.Moved.Count);
        var create = Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == "/api/v2/create/trip");
        var trip = JsonNode.Parse(create.Body!)!["Trip"]!;
        Assert.Equal(("2026-12-20", "2026-12-24"), (trip["start_date"]!.GetValue<string>(), trip["end_date"]!.GetValue<string>()));
        Assert.Equal(2, handler.Requests.Count(r => r.Uri.Query.Contains($"trip_uuid={NewTrip}", StringComparison.Ordinal)));
    }

    // ── Skipped, never guessed ───────────────────────────────────────────────

    [Fact]
    public async Task An_airport_the_address_search_cannot_place_is_skipped_and_reported()
    {
        var (ops, handler) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "ZZZ", "Nowhere", "2026-12-20T09:00", "2026-12-20T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        var skip = Assert.Single(report.Skipped);
        Assert.Equal(Air1, skip.PlanUuid);
        Assert.Equal(["Hanna"], skip.People);
        Assert.Contains("ZZZ", skip.Reason, StringComparison.Ordinal);

        var result = await ops.MoveMisfiledPlansAsync(report, report.Misfiled, default);
        Assert.Empty(result.Moved);
        Assert.Single(result.Skipped);
        Assert.DoesNotContain(handler.Requests, r => r.Method != HttpMethod.Get || r.Uri.AbsolutePath.Contains("/move/"));
    }

    [Fact]
    public async Task A_round_trip_with_no_stopover_and_a_flight_without_times_are_skipped()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"],
                Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00"),
                Leg("EXF", "HOM", "Home Town", "2026-12-20T15:00", "2026-12-20T17:00")),
            $$$"""
            {"uuid":"{{{Air2}}}","trip_uuid":"{{{MyTrip}}}","Traveler":{"first_name":"HANNA","last_name":"EXAMPLE"},
             "Segment":{"start_airport_code":"HOM","end_airport_code":"EXF","StartDateTime":{"date":"2026-12-20"} } }
            """);

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Equal([Air1, Air2], report.Skipped.Select(s => s.PlanUuid).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_non_flight_plan_without_me_is_skipped_and_reported()
    {
        var (ops, _) = Build([MyTripJson()], [], lodging:
            $$$"""
            {"uuid":"{{{Hotel}}}","trip_uuid":"{{{MyTrip}}}","supplier_name":"Hotel Example","supplier_conf_num":"H1",
             "StartDateTime":{"date":"2026-12-20"},"Guest":{"first_name":"HANNA","last_name":"EXAMPLE"}}
            """);

        var report = await ops.FindMisfiledPlansAsync(default);

        var skip = Assert.Single(report.Skipped);
        Assert.Equal("Hotel Example 2026-12-20 (H1)", skip.Plan);
        Assert.Empty(report.Misfiled);
    }

    [Fact]
    public async Task A_failed_move_is_reported_and_the_rest_still_move()
    {
        var (ops, _) = Build(
            [MyTripJson(), TripJson(TheirTrip, "Hanna Home", "2026-12-01", "2026-12-31", traveler: false)],
            [
                Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00")),
                Air(Air2, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-21T09:00", "2026-12-21T11:00")),
                Air(Air3, TheirTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-01T09:00", "2026-12-01T11:00")),
            ],
            failMoveOf: Air1);
        var report = await ops.FindMisfiledPlansAsync(default);
        var result = await ops.MoveMisfiledPlansAsync(report, report.Misfiled, default);

        Assert.Equal(Air2, Assert.Single(result.Moved).Plan.PlanUuid);
        var failed = Assert.Single(result.Skipped);
        Assert.Equal(Air1, failed.PlanUuid);
        Assert.StartsWith("The move failed", failed.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_approved_plans_move_and_the_rest_are_reported_as_not_moved()
    {
        var (ops, handler) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);
        var result = await ops.MoveMisfiledPlansAsync(report, [], default);

        Assert.Empty(result.Moved);
        Assert.Equal(report.Misfiled, result.NotMoved);
        Assert.DoesNotContain(handler.Requests, r => r.Method != HttpMethod.Get || r.Uri.AbsolutePath.Contains("/move/"));
    }

    [Fact]
    public async Task A_profile_without_a_name_is_refused_before_anything_is_checked()
    {
        var (client, handler, _) = FakeTripIt.Create();
        handler.OnJson("/api/v2/get/profile", """{"Profile":{"@attributes":{"ref":"p1"},"public_display_name":"Pat"}}""");

        await Assert.ThrowsAsync<InvalidOperationException>(() => new TripItOperations(client).FindMisfiledPlansAsync(default));
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath == "/api/v2/list/trip");
    }

    [Fact]
    public async Task Mcp_find_lists_without_moving_and_move_reports_the_created_trip()
    {
        var (client, handler) = OneMisfiledFlightClient();

        using var found = System.Text.Json.JsonDocument.Parse(await new TripItMcp.TripItTools(client).FindMisfiledPlans());
        var plan = Assert.Single(found.RootElement.GetProperty("misfiled").EnumerateArray());
        Assert.Equal("2026-12: Abigail Falls City, WA", plan.GetProperty("to_trip").GetProperty("name").GetString());
        Assert.True(plan.GetProperty("to_trip").GetProperty("new").GetBoolean());
        Assert.DoesNotContain(handler.Requests, r => r.Method != HttpMethod.Get || r.Uri.AbsolutePath.Contains("/move/"));

        using var moved = System.Text.Json.JsonDocument.Parse(await new TripItMcp.TripItWriteTools(client).MoveMisfiledPlans());
        var item = Assert.Single(moved.RootElement.GetProperty("moved").EnumerateArray());
        Assert.Equal(NewTrip, item.GetProperty("to_trip").GetProperty("uuid").GetString());
        Assert.Equal(["Abigail"], item.GetProperty("people").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(0, moved.RootElement.GetProperty("skipped").GetArrayLength());
    }

    // ── From the independent review ──────────────────────────────────────────

    [Theory]
    [InlineData("2026-12-19T09:00", "Falls City, WA")] // 23 hours after landing: a connection
    [InlineData("2026-12-19T11:00", "Hub City, WA")]   // 25 hours: a stopover, so the destination is the hub
    public async Task A_stopover_is_a_gap_of_24_hours_or_more(string secondLegStart, string destination)
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"],
                Leg("HOM", "HUB", "Hub City", "2026-12-18T08:00", "2026-12-18T10:00"),
                Leg("HUB", "EXF", "Falls City", secondLegStart, "2026-12-19T23:00")));
        var plan = Assert.Single((await ops.FindMisfiledPlansAsync(default)).Misfiled);

        Assert.Equal(destination, plan.Destination);
    }

    [Fact]
    public async Task An_empty_trip_I_plan_with_the_generated_name_is_reused()
    {
        var (ops, _) = Setup(
            [MyTripJson(), TripJson(TheirTrip, "2026-12: Abigail Falls City, WA", "2026-12-18", "2026-12-18", traveler: false)],
            Air(Air1, MyTrip, ["ABIGAIL", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var plan = Assert.Single((await ops.FindMisfiledPlansAsync(default)).Misfiled);

        Assert.Equal(TheirTrip, plan.To.Uuid);
    }

    [Fact]
    public async Task A_trip_with_the_generated_name_that_marks_me_traveling_is_skipped_not_duplicated()
    {
        var (ops, _) = Setup(
            [MyTripJson(), TripJson(TheirTrip, "2026-12: Abigail Falls City, WA", "2026-12-18", "2026-12-18", traveler: true)],
            Air(Air1, MyTrip, ["ABIGAIL", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Contains(TheirTrip, Assert.Single(report.Skipped).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Separate_bookings_for_different_people_get_separate_trips()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["ABIGAIL", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")),
            Air(Air2, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var names = (await ops.FindMisfiledPlansAsync(default)).Misfiled.Select(p => p.To.Name).Order(StringComparer.Ordinal);

        Assert.Equal(["2026-12: Abigail Falls City, WA", "2026-12: Hanna Falls City, WA"], names);
    }

    [Fact]
    public async Task Two_existing_trips_that_both_fit_are_ambiguous_and_skipped()
    {
        const string ThirdTrip = "aaaaaaaa-0000-9000-0001-000000000003";
        var (ops, _) = Setup(
            [MyTripJson(), TripJson(TheirTrip, "Hanna one", "2026-12-15", "2026-12-25", traveler: false),
                TripJson(ThirdTrip, "Hanna two", "2026-12-18", "2026-12-28", traveler: false)],
            Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00")),
            Air(Air2, TheirTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-15T09:00", "2026-12-15T11:00")),
            Air(Air3, ThirdTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        var skip = Assert.Single(report.Skipped);
        Assert.Contains("Hanna one", skip.Reason, StringComparison.Ordinal);
        Assert.Contains("Hanna two", skip.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_traveler_without_a_full_name_beside_others_is_skipped()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            $$$"""
            {"uuid":"{{{Air1}}}","trip_uuid":"{{{MyTrip}}}","Traveler":[{"first_name":"PAT EXAMPLE"},{"first_name":"ABIGAIL","last_name":"EXAMPLE"}],
             "Segment":[{{{Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")}}}]}
            """);

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Equal(Air1, Assert.Single(report.Skipped).PlanUuid);
    }

    [Fact]
    public async Task A_traveler_who_may_be_me_is_skipped_not_moved()
    {
        // A first name that only starts mine ("PA" for Pat) is still ambiguous.
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["PA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Contains("may be you", Assert.Single(report.Skipped).Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PATJORDAN", "EXAMPLE")] // airlines run first and middle name together
    [InlineData("PAT JORDAN", "EXAMPLE")]
    [InlineData("Pat J", "Example")]
    [InlineData("PATJ", "example")]
    public async Task On_a_flight_my_last_name_and_a_first_name_starting_with_mine_is_me(string first, string last)
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, [first, last], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Empty(report.Skipped);
    }

    [Fact]
    public async Task On_a_flight_a_run_together_name_is_me_when_my_profile_first_name_has_two_words()
    {
        var (ops, _) = Build(
            [MyTripJson()],
            [Air(Air1, MyTrip, ["PATJORDAN", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00"))],
            profile: """{"Profile":{"@attributes":{"ref":"p1"},"public_display_name":"Pat Example","first_name":"Pat Jordan","last_name":"Example"}}""");

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Empty(report.Skipped);
    }

    [Fact]
    public async Task On_a_flight_a_relative_whose_first_name_starts_with_mine_counts_as_me()
    {
        // The booking cannot tell "PATRICK" (a relative) from "PAT RICK" run together, so both
        // count as me and the plan stays where it is: leaving it is the safe mistake.
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["PATRICK", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Empty(report.Skipped);
    }

    [Fact]
    public async Task A_first_name_starting_with_mine_under_another_last_name_is_not_me()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["PATRICK", "OTHERNAME"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Equal(["Patrick Othername"], Assert.Single(report.Misfiled).People);
        Assert.Empty(report.Skipped);
    }

    [Fact]
    public async Task A_non_flight_plan_for_a_first_name_starting_with_mine_is_still_skipped_as_maybe_me()
    {
        var (ops, _) = Build([MyTripJson()], [], lodging:
            $$$"""
            {"uuid":"{{{Hotel}}}","trip_uuid":"{{{MyTrip}}}","supplier_name":"Hotel Example","supplier_conf_num":"H1",
             "StartDateTime":{"date":"2026-12-20"},"Guest":{"first_name":"PATJORDAN","last_name":"EXAMPLE"}}
            """);

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Contains("may be you", Assert.Single(report.Skipped).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_address_search_skips_that_plan_only()
    {
        var (ops, _) = Build(
            [MyTripJson()],
            [Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00"))],
            failAddressSearch: true);

        var report = await ops.FindMisfiledPlansAsync(default);

        Assert.Empty(report.Misfiled);
        Assert.Equal(Air1, Assert.Single(report.Skipped).PlanUuid);
    }

    [Fact]
    public async Task Mixed_case_names_keep_their_case_and_capitals_are_title_cased()
    {
        var (ops, _) = Setup(
            [MyTripJson()],
            Air(Air1, MyTrip, ["Lindsay", "McDonald", "ABIGAIL", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00")));

        var plan = Assert.Single((await ops.FindMisfiledPlansAsync(default)).Misfiled);

        Assert.Equal(["Lindsay McDonald", "Abigail"], plan.People);
    }

    [Fact]
    public async Task A_create_whose_not_traveling_step_fails_moves_nothing_into_it_and_names_the_trip()
    {
        var (ops, handler) = Build(
            [MyTripJson()],
            [
                Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00")),
                Air(Air2, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-21T09:00", "2026-12-21T11:00")),
            ],
            failReplaces: 2);

        var report = await ops.FindMisfiledPlansAsync(default);
        var result = await ops.MoveMisfiledPlansAsync(report, report.Misfiled, default);

        Assert.Empty(result.Moved);
        Assert.Equal(2, result.Skipped.Count);
        Assert.All(result.Skipped, s => Assert.Contains(NewTrip, s.Reason, StringComparison.Ordinal));
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath == "/api/v2/create/trip");
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath.Contains("/move/"));
    }

    [Fact]
    public async Task A_create_whose_not_traveling_step_fails_once_is_repaired_and_used()
    {
        var (ops, handler) = Build(
            [MyTripJson()],
            [Air(Air1, MyTrip, ["HANNA", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-20T09:00", "2026-12-20T11:00"))],
            failReplaces: 1);

        var report = await ops.FindMisfiledPlansAsync(default);
        var result = await ops.MoveMisfiledPlansAsync(report, report.Misfiled, default);

        Assert.True(Assert.Single(result.Moved).CreatedTrip);
        Assert.Equal(2, handler.Requests.Count(r => r.Uri.AbsolutePath == $"/api/v2/replace/trip/uuid/{NewTrip}"));
    }

    [Theory]
    [InlineData("2026-12-18", new[] { "Abigail" }, "Spokane, WA", "2026-12: Abigail Spokane, WA")]
    [InlineData("2027-01-02", new[] { "Abigail", "Hanna" }, "Spokane, WA", "2027-01: Abigail & Hanna Spokane, WA")]
    public void MisfiledTripName_follows_the_naming_rule(string start, string[] people, string destination, string expected)
        => Assert.Equal(expected, TripItOperations.MisfiledTripName(start, people, destination));

    // ── Scripted TripIt ──────────────────────────────────────────────────────

    /// <summary>One flight for Abigail filed in my trip; it belongs in a new trip. For the cmdlet tests.</summary>
    internal static (TripItOperations Ops, FakeHandler Handler) OneMisfiledFlight()
    {
        var (client, handler) = OneMisfiledFlightClient();
        return (new TripItOperations(client), handler);
    }

    private static (TripItClient Client, FakeHandler Handler) OneMisfiledFlightClient()
        => Script([MyTripJson()],
            [Air(Air1, MyTrip, ["ABIGAIL", "EXAMPLE"], Leg("HOM", "EXF", "Falls City", "2026-12-18T09:00", "2026-12-18T11:00"))]);

    private static (TripItOperations Ops, FakeHandler Handler) Setup(string[] trips, params string[] air)
        => Build(trips, air);

    private static (TripItOperations Ops, FakeHandler Handler) Build(string[] trips, string[] air, string? lodging = null,
        string? failMoveOf = null, int failReplaces = 0, bool failAddressSearch = false, string profile = Profile)
    {
        var (client, handler) = Script(trips, air, lodging, failMoveOf, failReplaces, failAddressSearch, profile);
        return (new TripItOperations(client), handler);
    }

    private static (TripItClient Client, FakeHandler Handler) Script(string[] trips, string[] air, string? lodging = null,
        string? failMoveOf = null, int failReplaces = 0, bool failAddressSearch = false, string profile = Profile)
    {
        var (client, handler, _) = FakeTripIt.Create();
        handler.OnJson("/api/v2/get/profile", profile);
        handler.OnJson("/api/v2/list/trip", $$$"""
            {"timestamp":"1","Trip":[{{{string.Join(",", trips)}}}],
             "AirObject":[{{{string.Join(",", air)}}}],
             {{{(lodging is null ? "" : $"\"LodgingObject\":[{lodging}],")}}}
             "Profile":[{"@attributes":{"ref":"p1"},"public_display_name":"Pat Example"}],
             "page_num":"1","page_size":"100","max_page":"1"}
            """);
        handler.On("/api/v2/autocompleteAddress", _ => failAddressSearch
            ? FakeHandler.Json("""{"Error":{"code":"500","description":"down"}}""", System.Net.HttpStatusCode.InternalServerError)
            : FakeHandler.Json(Addresses));
        handler.OnJson($"/api/v2/get/trip/uuid/{NewTrip}", NewTripJson());
        for (var i = 0; i < failReplaces; i++)
        {
            handler.OnJson($"/api/v2/replace/trip/uuid/{NewTrip}", """{"Error":{"code":"500","description":"boom"}}""",
                System.Net.HttpStatusCode.InternalServerError);
        }
        handler.OnJson($"/api/v2/replace/trip/uuid/{NewTrip}", NewTripJson());
        handler.OnJson("/api/v2/create/trip", NewTripJson());
        foreach (var uuid in new[] { Air1, Air2, Air3 })
        {
            if (uuid == failMoveOf)
            {
                handler.OnJson($"/api/v2/move/air/uuid/{uuid}", """{"Error":{"code":"500","description":"boom"}}""",
                    System.Net.HttpStatusCode.InternalServerError);
                continue;
            }
            handler.On($"/api/v2/move/air/uuid/{uuid}", req => FakeHandler.Json(
                $$$"""{"AirObject":{"uuid":"{{{uuid}}}","trip_uuid":"{{{System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["trip_uuid"]}}}"}}"""));
        }
        return (client, handler);
    }

    private static string NewTripJson()
        => $$$"""{"Trip":{"uuid":"{{{NewTrip}}}","display_name":"created","start_date":"2026-12-01","end_date":"2026-12-02"}}""";

    private static string MyTripJson() => TripJson(MyTrip, "My trip", "2026-12-01", "2027-01-10", traveler: true);

    private static string TripJson(string uuid, string name, string start, string end, bool traveler, bool readOnly = false)
        => $$$"""
            {"uuid":"{{{uuid}}}","display_name":"{{{name}}}","start_date":"{{{start}}}","end_date":"{{{end}}}",
             "TripInvitees":{"Invitee":{"@attributes":{"profile_ref":"p1"},"is_owner":"true",
                "is_traveler":"{{{(traveler ? "true" : "false")}}}","is_read_only":"{{{(readOnly ? "true" : "false")}}}"} } }
            """;

    /// <summary>A flight with legs; <paramref name="names"/> alternate first and last name, null for none.</summary>
    private static string Air(string uuid, string trip, string[]? names, params string[] legs)
    {
        var travelers = names is null ? "" : ",\"Traveler\":[" + string.Join(",", names.Chunk(2).Select(n =>
            $$$"""{"first_name":"{{{n[0]}}}","last_name":"{{{n[1]}}}"}""")) + "]";
        return $$$"""{"uuid":"{{{uuid}}}","trip_uuid":"{{{trip}}}","supplier_conf_num":"CONF1","Segment":[{{{string.Join(",", legs)}}}]{{{travelers}}}}""";
    }

    /// <summary>One leg; times are local and, for brevity, all at UTC-08:00.</summary>
    private static string Leg(string from, string to, string toCity, string start, string end)
        => $$$"""
            {"start_airport_code":"{{{from}}}","end_airport_code":"{{{to}}}","end_city_name":"{{{toCity}}}",
             "marketing_airline_code":"EX","marketing_flight_number":"1",
             "StartDateTime":{"date":"{{{start[..10]}}}","time":"{{{start[11..]}}}:00","utc_offset":"-08:00"},
             "EndDateTime":{"date":"{{{end[..10]}}}","time":"{{{end[11..]}}}:00","utc_offset":"-08:00"}}
            """;
}
