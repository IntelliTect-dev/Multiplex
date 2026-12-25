using System.Collections;
using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json.Nodes;
using TripIt.Models;
using TripIt.PowerShell;
using TripIt.Tools;
using Xunit;

namespace TripIt.UnitTests;

/// <summary>
/// Runs the TripIt cmdlets in-process against <see cref="FakeTripIt"/>. The cmdlets reach TripIt
/// only through <see cref="TripItOperations"/>, the same checks the MCP tools run.
/// </summary>
/// <remarks>
/// The operations seam is static, so the cmdlet tests run in a collection that runs alone.
/// </remarks>
[Collection(CmdletCollection.Name)]
public sealed class CmdletTests : IDisposable
{
    private const string Leg1 = "44444444-dddd-9000-0005-000000000001";
    private const string Leg2 = "44444444-dddd-9000-0005-000000000002";

    private static readonly InitialSessionState Session = CreateSession();

    private readonly Func<string?, TripItOperations> _originalFactory = TripItCmdletBase.OperationsFactory;
    private readonly FakeHandler _handler;

    public CmdletTests()
    {
        var (client, handler, _) = FakeTripIt.Create();
        _handler = handler;
        TripItCmdletBase.OperationsFactory = _ => new TripItOperations(client);
    }

    public void Dispose() => TripItCmdletBase.OperationsFactory = _originalFactory;

    private static InitialSessionState CreateSession()
    {
        var session = InitialSessionState.CreateDefault();
        session.ImportPSModule(typeof(TripItCmdletBase).Assembly.Location);
        return session;
    }

    private static Collection<PSObject> Run(string command, params (string Name, object? Value)[] parameters)
    {
        using var ps = System.Management.Automation.PowerShell.Create(Session);
        ps.AddCommand(command);
        foreach (var (name, value) in parameters)
        {
            if (value is null) ps.AddParameter(name); else ps.AddParameter(name, value);
        }
        return ps.Invoke();
    }

    private static string AirWithLegs(params string[] legs)
        => $$$"""{"AirObject":{"uuid":"{{{Fixtures.AirUuid}}}","supplier_conf_num":"ABC123","Segment":[{{{string.Join(",", legs.Select(l =>
            $$"""{"uuid":"{{l}}","start_airport_code":"JFK","end_airport_code":"LIS","marketing_airline_code":"EX","marketing_flight_number":"1"}"""))}}}]}}""";

    private bool AnyPost => _handler.Requests.Any(r => r.Method == HttpMethod.Post);

    // ── Stopping a command (Ctrl+C) ────────────────────────────────────────────────────

    [Fact]
    public async Task Stopping_Connect_TripIt_ends_its_sign_in_script()
    {
        var dir = Directory.CreateTempSubdirectory("tripit-stop").FullName;
        try
        {
            var pidFile = Path.Combine(dir, "pid");
            var script = Path.Combine(dir, "script.js");
            await File.WriteAllTextAsync(script,
                $"require('fs').writeFileSync({System.Text.Json.JsonSerializer.Serialize(pidFile)}, String(process.pid)); setTimeout(() => {{}}, 60000)");
            using var ps = System.Management.Automation.PowerShell.Create(Session);
            ps.AddCommand("Connect-TripIt").AddParameter("ExtractScriptPath", script);
            var running = ps.InvokeAsync();
            for (var i = 0; i < 300 && !(File.Exists(pidFile) && new FileInfo(pidFile).Length > 0); i++) await Task.Delay(100);
            using var process = System.Diagnostics.Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(pidFile)));

            var stopping = ps.StopAsync(null, null);

            Assert.True(process.WaitForExit(10_000), "the sign-in script still runs");
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAnyAsync<PipelineStoppedException>(() => running);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── Remove-TripItPlan -SegmentUuid: the segment must belong to the named plan ────────

    [Fact]
    public void Remove_plan_segment_refuses_a_leg_of_another_plan_and_deletes_nothing()
    {
        _handler.OnJson($"/api/v2/get/air/uuid/{Fixtures.AirUuid}", AirWithLegs(Leg2))
                .OnJson($"/api/v2/delete/segment/uuid/{Leg1}", """{"timestamp":"1"}""");

        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("Remove-TripItPlan",
            ("Type", "air"), ("Uuid", Fixtures.AirUuid), ("SegmentUuid", Leg1), ("Confirm", false)));

        Assert.Contains($"Segment {Leg1} is not a leg of air {Fixtures.AirUuid}", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was deleted", ex.Message, StringComparison.Ordinal);
        Assert.False(AnyPost);
    }

    [Fact]
    public void Remove_plan_segment_deletes_a_leg_of_the_named_plan()
    {
        _handler.OnJson($"/api/v2/get/air/uuid/{Fixtures.AirUuid}", AirWithLegs(Leg1, Leg2))
                .OnJson($"/api/v2/delete/segment/uuid/{Leg1}", """{"timestamp":"1"}""");

        Run("Remove-TripItPlan", ("Type", "air"), ("Uuid", Fixtures.AirUuid), ("SegmentUuid", Leg1), ("Confirm", false));

        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == $"/api/v2/delete/segment/uuid/{Leg1}");
    }

    [Fact]
    public void Remove_plan_segment_refuses_a_leg_that_left_the_plan_after_it_was_shown()
    {
        // The leg is in the plan when the prompt is shown, and gone from it when the delete runs.
        _handler.OnJson($"/api/v2/get/air/uuid/{Fixtures.AirUuid}", AirWithLegs(Leg1, Leg2))
                .OnJson($"/api/v2/get/air/uuid/{Fixtures.AirUuid}", AirWithLegs(Leg2))
                .OnJson($"/api/v2/delete/segment/uuid/{Leg1}", """{"timestamp":"1"}""");

        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("Remove-TripItPlan",
            ("Type", "air"), ("Uuid", Fixtures.AirUuid), ("SegmentUuid", Leg1), ("Confirm", false)));

        Assert.Contains($"Segment {Leg1} is not a leg of air {Fixtures.AirUuid}", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, _handler.Requests.Count(r => r.Uri.AbsolutePath == $"/api/v2/get/air/uuid/{Fixtures.AirUuid}"));
        Assert.False(AnyPost);
    }

    [Fact]
    public void Remove_plan_segment_needs_the_plan_it_belongs_to()
    {
        Assert.ThrowsAny<ParameterBindingException>(() =>
            Run("Remove-TripItPlan", ("SegmentUuid", Leg1), ("Confirm", false)));

        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public void Remove_plan_segment_with_WhatIf_checks_the_leg_and_deletes_nothing()
    {
        _handler.OnJson($"/api/v2/get/air/uuid/{Fixtures.AirUuid}", AirWithLegs(Leg1, Leg2));

        Run("Remove-TripItPlan", ("Type", "air"), ("Uuid", Fixtures.AirUuid), ("SegmentUuid", Leg1), ("WhatIf", null));

        Assert.Contains(_handler.Requests, r => r.Uri.AbsolutePath == $"/api/v2/get/air/uuid/{Fixtures.AirUuid}");
        Assert.False(AnyPost);
    }

    [Fact]
    public void Remove_plan_deletes_the_whole_plan_through_the_shared_operation()
    {
        _handler.OnJson($"/api/v2/get/air/uuid/{Fixtures.AirUuid}", AirWithLegs(Leg1, Leg2))
                .OnJson($"/api/v2/delete/air/uuid/{Fixtures.AirUuid}", """{"timestamp":"1"}""");

        Run("Remove-TripItPlan", ("Type", "air"), ("Uuid", Fixtures.AirUuid), ("Confirm", false));

        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == $"/api/v2/delete/air/uuid/{Fixtures.AirUuid}");
    }

    // ── Remove-TripItTrip / Merge-TripItTrip: PowerShell's confirmation, the operation's name check ──

    private const string OtherTripUuid = "11111111-aaaa-9000-0001-000000000009";
    private static readonly string TripPath = $"/api/v2/get/trip/uuid/{Fixtures.TripUuid}/include_objects/true";
    private static readonly string Renamed = Fixtures.TripWithObjects.Replace("Test Trip to Lisbon", "Lisbon (renamed)", StringComparison.Ordinal);

    [Fact]
    public void Remove_trip_deletes_the_trip_it_showed()
    {
        _handler.OnJson(TripPath, Fixtures.TripWithObjects)
                .OnJson($"/api/v2/delete/trip/uuid/{Fixtures.TripUuid}", """{"timestamp":"1"}""");

        Run("Remove-TripItTrip", ("Uuid", Fixtures.TripUuid), ("Confirm", false));

        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == $"/api/v2/delete/trip/uuid/{Fixtures.TripUuid}");
    }

    [Fact]
    public void Remove_trip_refuses_a_trip_renamed_after_it_was_shown()
    {
        // The name shown at the prompt is the typed name the shared operation checks before deleting.
        _handler.OnJson(TripPath, Fixtures.TripWithObjects)
                .OnJson(TripPath, Renamed)
                .OnJson($"/api/v2/delete/trip/uuid/{Fixtures.TripUuid}", """{"timestamp":"1"}""");

        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("Remove-TripItTrip", ("Uuid", Fixtures.TripUuid), ("Confirm", false)));

        Assert.Contains("('Test Trip to Lisbon') does not match. The trip is named 'Lisbon (renamed)'. Nothing was deleted.",
            ex.Message, StringComparison.Ordinal);
        Assert.False(AnyPost);
    }

    [Fact]
    public void Remove_trip_with_WhatIf_deletes_nothing()
    {
        _handler.OnJson(TripPath, Fixtures.TripWithObjects);

        Run("Remove-TripItTrip", ("Uuid", Fixtures.TripUuid), ("WhatIf", null));

        Assert.Contains(_handler.Requests, r => r.Uri.AbsolutePath == TripPath);
        Assert.False(AnyPost);
    }

    [Fact]
    public void Merge_trips_merges_and_emits_the_merged_trip()
    {
        _handler.OnJson(TripPath, Fixtures.TripWithObjects)
                .OnJson($"/api/v2/get/trip/uuid/{OtherTripUuid}/include_objects/true", Fixtures.TripWithObjects.Replace(Fixtures.TripUuid, OtherTripUuid, StringComparison.Ordinal))
                .OnJson("/api/v2/merge/trip", """{"timestamp":"1"}""");

        var merged = Assert.IsType<TripDetail>(Assert.Single(Run("Merge-TripItTrip",
            ("SourceUuid", Fixtures.TripUuid), ("DestinationUuid", OtherTripUuid), ("Confirm", false))).BaseObject);

        Assert.Equal(OtherTripUuid, merged.Trip.Uuid);
        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v2/merge/trip");
    }

    [Fact]
    public void Merge_trips_refuses_a_source_renamed_after_it_was_shown()
    {
        _handler.OnJson(TripPath, Fixtures.TripWithObjects)
                .OnJson(TripPath, Renamed)
                .OnJson($"/api/v2/get/trip/uuid/{OtherTripUuid}/include_objects/true", Fixtures.TripWithObjects.Replace(Fixtures.TripUuid, OtherTripUuid, StringComparison.Ordinal))
                .OnJson("/api/v2/merge/trip", """{"timestamp":"1"}""");

        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("Merge-TripItTrip",
            ("SourceUuid", Fixtures.TripUuid), ("DestinationUuid", OtherTripUuid), ("Confirm", false)));

        Assert.Contains("The trip is named 'Lisbon (renamed)'. Nothing was merged.", ex.Message, StringComparison.Ordinal);
        Assert.False(AnyPost);
    }

    [Fact]
    public void Merge_trips_with_WhatIf_merges_nothing()
    {
        _handler.OnJson(TripPath, Fixtures.TripWithObjects)
                .OnJson($"/api/v2/get/trip/uuid/{OtherTripUuid}/include_objects/true", Fixtures.TripWithObjects.Replace(Fixtures.TripUuid, OtherTripUuid, StringComparison.Ordinal));

        Run("Merge-TripItTrip", ("SourceUuid", Fixtures.TripUuid), ("DestinationUuid", OtherTripUuid), ("WhatIf", null));

        Assert.Contains(_handler.Requests, r => r.Uri.AbsolutePath == TripPath);
        Assert.False(AnyPost);
    }

    // ── Other cmdlets gain the operations' checks ───────────────────────────────────────

    [Fact]
    public void Set_plan_segment_refuses_an_unknown_leg_field_before_any_request()
    {
        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("Set-TripItPlan",
            ("Type", "air"), ("Uuid", Fixtures.AirUuid), ("SegmentUuid", Leg1),
            ("Changes", new Hashtable { ["hotel_name"] = "x" }), ("Confirm", false)));

        Assert.Contains("Unknown segment field(s): hotel_name", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_handler.Requests);
    }

    private const string CreatedNote = """{"NoteObject":{"uuid":"33333333-cccc-9000-0004-000000000001","display_name":"Room"}}""";

    private JsonNode SentNote()
        => JsonNode.Parse(Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/api/v2/create").Body!)!["NoteObject"]!;

    [Fact]
    public void New_plan_takes_an_object_as_its_help_says()
    {
        _handler.OnJson("/api/v2/create", CreatedNote);
        var date = new PSObject();
        date.Properties.Add(new PSNoteProperty("date", new DateTime(2027, 1, 18)));
        var fields = new PSObject();
        fields.Properties.Add(new PSNoteProperty("display_name", "Room"));
        fields.Properties.Add(new PSNoteProperty("DateTime", date));

        Run("New-TripItPlan", ("Type", "note"), ("Fields", fields), ("Confirm", false));

        Assert.Equal("Room", (string?)SentNote()["display_name"]);
        Assert.Equal("2027-01-18", (string?)SentNote()["DateTime"]!["date"]);
    }

    [Theory]
    [InlineData("[VIP] ask for a quiet room")]
    [InlineData("[1]")]
    [InlineData("{see the email}")]
    public void New_plan_keeps_text_that_starts_like_JSON_as_text(string text)
    {
        _handler.OnJson("/api/v2/create", CreatedNote);

        Run("New-TripItPlan", ("Type", "note"), ("Fields", new Hashtable { ["display_name"] = "Room", ["text"] = text }), ("Confirm", false));

        Assert.Equal(text, (string?)SentNote()["text"]);
    }

    [Fact]
    public void New_plan_takes_JSON_text()
    {
        _handler.OnJson("/api/v2/create", CreatedNote);

        Run("New-TripItPlan", ("Type", "note"), ("Fields", """ {"display_name":"Room"}"""), ("Confirm", false));

        Assert.Equal("Room", (string?)SentNote()["display_name"]);
    }

    [Theory]
    [InlineData("Room", "-Fields is not valid JSON")]
    [InlineData("""["Room"]""", "-Fields must be a hashtable, object or JSON object string")]
    public void New_plan_refuses_fields_that_are_not_an_object(string fields, string why)
    {
        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("New-TripItPlan", ("Type", "note"), ("Fields", fields), ("Confirm", false)));

        Assert.Contains(why, ex.Message, StringComparison.Ordinal);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("New-TripItTrip")]
    [InlineData("Set-TripItTrip")]
    [InlineData("New-TripItPlan")]
    [InlineData("Set-TripItPlan")]
    [InlineData("Move-TripItPlan")]
    [InlineData("Add-TripItParticipant")]
    [InlineData("Set-TripItParticipant")]
    [InlineData("Remove-TripItParticipant")]
    public void WhatIf_changes_nothing(string command)
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}", SharedTrip);
        (string, object?)[] parameters = command switch
        {
            "New-TripItTrip" => [("Destination", "Lisbon"), ("StartDate", new DateTime(2027, 1, 18)), ("EndDate", new DateTime(2027, 1, 20))],
            "Set-TripItTrip" => [("Uuid", Fixtures.TripUuid), ("Name", "New name")],
            "New-TripItPlan" => [("Type", "note"), ("Fields", new Hashtable { ["display_name"] = "Room" })],
            "Set-TripItPlan" => [("Type", "air"), ("Uuid", Fixtures.AirUuid), ("Changes", new Hashtable { ["notes"] = "x" })],
            "Move-TripItPlan" => [("Type", "air"), ("Uuid", Fixtures.AirUuid), ("Unfiled", null)],
            "Add-TripItParticipant" => [("TripUuid", Fixtures.TripUuid), ("Email", new[] { "friend@example.com" })],
            "Set-TripItParticipant" => [("TripUuid", Fixtures.TripUuid), ("ProfileRef", "p2"), ("Role", "Editor")],
            _ => [("TripUuid", Fixtures.TripUuid), ("ProfileRef", "p2")],
        };

        Run(command, [.. parameters, ("WhatIf", null)]);

        Assert.DoesNotContain(_handler.Requests, r => r.Method != HttpMethod.Get);
    }

    private static readonly string SharedTrip = """
        {"Trip":{"uuid":"TRIP","display_name":"Test Trip to Lisbon","start_date":"2027-01-18","end_date":"2027-01-20",
          "TripInvitees":{"Invitee":[
            {"@attributes":{"profile_ref":"p1"},"is_owner":"true","is_traveler":"true","is_read_only":"false"},
            {"@attributes":{"profile_ref":"p2"},"is_owner":"false","is_traveler":"false","is_read_only":"true"}]}}}
        """.Replace("TRIP", Fixtures.TripUuid, StringComparison.Ordinal);

    [Fact]
    public void Remove_participant_removes_only_the_person_named()
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}", SharedTrip);
        var removal = $"/api/v2/delete/trip_participant/trip_uuid/{Fixtures.TripUuid}/profile_ref/p2";
        _handler.OnJson(removal, """{"timestamp":"1"}""");

        Run("Remove-TripItParticipant", ("TripUuid", Fixtures.TripUuid), ("ProfileRef", "p2"), ("Confirm", false));

        Assert.Equal(removal, Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post).Uri.AbsolutePath);
    }

    [Theory]
    [InlineData("p3")]
    [InlineData("P2")]
    [InlineData(" ")]
    public void Remove_participant_refuses_someone_who_is_not_on_the_trip(string profileRef)
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}", SharedTrip);

        var ex = Assert.ThrowsAny<RuntimeException>(() =>
            Run("Remove-TripItParticipant", ("TripUuid", Fixtures.TripUuid), ("ProfileRef", profileRef), ("Confirm", false)));

        Assert.Contains("is not a participant", ex.Message, StringComparison.Ordinal);
        Assert.False(AnyPost);
    }

    [Fact]
    public void Add_participant_refuses_a_malformed_address_before_emailing_anyone()
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}", Fixtures.TripWithObjects);

        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("Add-TripItParticipant",
            ("TripUuid", Fixtures.TripUuid), ("Email", new[] { "friend@example.com", "not-an-address" }), ("Confirm", false)));

        Assert.Contains("'not-an-address' is not an email address", ex.Message, StringComparison.Ordinal);
        Assert.False(AnyPost);
    }

    [Fact]
    public void Add_participant_invites_every_address_in_one_request()
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}", Fixtures.TripWithObjects)
                .OnJson("/api/v2/invite", """{"timestamp":"1"}""");

        Run("Add-TripItParticipant", ("TripUuid", Fixtures.TripUuid),
            ("Email", new[] { "friend@example.com", "other@example.com" }), ("Confirm", false));

        var invite = Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/v2/invite");
        var invitation = JsonNode.Parse(invite.Body!)!["Invitation"]!;
        Assert.Equal(["friend@example.com", "other@example.com"],
            invitation["EmailAddresses"]!["email_address"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.Equal(Fixtures.TripUuid, invitation["TripShare"]!["trip_uuid"]!.GetValue<string>());
        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public void Remove_participant_refuses_the_trip_owner()
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}", Fixtures.TripWithObjects);

        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("Remove-TripItParticipant",
            ("TripUuid", Fixtures.TripUuid), ("ProfileRef", "p1"), ("Confirm", false)));

        Assert.Contains("The trip owner cannot be removed", ex.Message, StringComparison.Ordinal);
        Assert.False(AnyPost);
    }

    // ── Reads still emit TripIt's objects ───────────────────────────────────────────────

    [Fact]
    public void Get_trip_by_uuid_emits_the_trip_with_its_plans()
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}/include_objects/true", Fixtures.TripWithObjects);

        var detail = Assert.IsType<TripDetail>(Assert.Single(Run("Get-TripItTrip", ("Uuid", Fixtures.TripUuid))).BaseObject);

        Assert.Equal("Test Trip to Lisbon", detail.Trip.DisplayName);
        Assert.Equal(2, detail.ObjectCount);
    }

    [Fact]
    public void Get_itinerary_emits_each_leg_and_stay_tagged_with_its_trip()
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}/include_objects/true", Fixtures.TripWithObjects);

        var items = Run("Get-TripItItinerary", ("TripUuid", Fixtures.TripUuid));

        Assert.Equal(3, items.Count);
        Assert.All(items, i => Assert.Equal("Test Trip to Lisbon", i.Properties["TripName"].Value));
        Assert.Equal(["seg-1", "seg-2"], items.Select(i => ((ItineraryItem)i.BaseObject).SegmentUuid).OfType<string>());
    }

    [Fact]
    public void Get_object_lists_a_trips_plans_of_one_type()
    {
        _handler.OnJson("/api/v2/list/object", Fixtures.TripWithObjects);

        var objects = Run("Get-TripItObject", ("TripUuid", Fixtures.TripUuid), ("Type", "lodging"));

        var hotel = Assert.Single(objects);
        Assert.Equal("lodging", hotel.Properties["ObjectType"].Value);
        Assert.Equal("Hotel Example", hotel.Properties["supplier_name"].Value);
    }

    [Fact]
    public void Move_misfiled_plan_with_WhatIf_moves_nothing_and_reports_what_would_move()
    {
        var (ops, handler) = MisfiledPlanTests.OneMisfiledFlight();
        TripItCmdletBase.OperationsFactory = _ => ops;

        var result = (MisfiledPlanResult)Assert.Single(Run("Move-TripItMisfiledPlan", ("WhatIf", null))).BaseObject;

        Assert.Empty(result.Moved);
        Assert.Equal("2026-12: Abigail Falls City, WA", Assert.Single(result.NotMoved).To.Name);
        Assert.DoesNotContain(handler.Requests, r => r.Method != HttpMethod.Get || r.Uri.AbsolutePath.Contains("/move/"));
    }

    [Fact]
    public void Move_misfiled_plan_with_Confirm_false_moves_without_asking()
    {
        var (ops, handler) = MisfiledPlanTests.OneMisfiledFlight();
        TripItCmdletBase.OperationsFactory = _ => ops;

        var result = (MisfiledPlanResult)Assert.Single(Run("Move-TripItMisfiledPlan", ("Confirm", false))).BaseObject;

        Assert.True(Assert.Single(result.Moved).CreatedTrip);
        Assert.Contains(handler.Requests, r => r.Uri.AbsolutePath.Contains("/move/air/"));
    }

    [Fact]
    public void Invoke_raw_refuses_a_path_without_a_leading_slash()
    {
        var ex = Assert.ThrowsAny<RuntimeException>(() => Run("Invoke-TripItRaw", ("Path", "api/v2/get/profile")));

        Assert.Contains("must start with '/'", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_handler.Requests);
    }

    // ── #325: the trip commands default to the signed-in person's own trips ─────────────

    [Theory]
    [InlineData("Get-TripItTrip")]
    [InlineData("Get-TripItItinerary")]
    public void A_trip_command_without_Traveler_asks_for_the_persons_own_trips(string command)
    {
        _handler.OnJson("/api/v2/list/trip", Fixtures.TripWithObjects);

        Run(command);

        var list = Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/api/v2/list/trip");
        Assert.Contains("traveler=true", list.Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public void Search_TripItTrip_without_Traveler_asks_for_the_persons_own_trips()
    {
        _handler.OnJson("/api/v2/list/trip", Fixtures.TripWithObjects);

        Run("Search-TripItTrip", ("Text", "nothing matches this"), ("UpcomingOnly", null));

        var lists = _handler.Requests.Where(r => r.Uri.AbsolutePath == "/api/v2/list/trip").ToList();
        Assert.NotEmpty(lists);
        Assert.All(lists, r => Assert.Contains("traveler=true", r.Uri.Query, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Get-TripItTrip", "All", "traveler=all")]
    [InlineData("Get-TripItItinerary", "All", "traveler=all")]
    [InlineData("Search-TripItTrip", "All", "traveler=all")]
    [InlineData("Get-TripItTrip", "Others", "traveler=false")]
    public void Traveler_All_or_Others_still_reaches_TripIt(string command, string traveler, string expected)
    {
        _handler.OnJson("/api/v2/list/trip", Fixtures.TripWithObjects);

        if (command == "Search-TripItTrip")
            Run(command, ("Text", "nothing matches this"), ("UpcomingOnly", null), ("Traveler", traveler));
        else
            Run(command, ("Traveler", traveler));

        var lists = _handler.Requests.Where(r => r.Uri.AbsolutePath == "/api/v2/list/trip").ToList();
        Assert.NotEmpty(lists);
        Assert.All(lists, r => Assert.Contains(expected, r.Uri.Query, StringComparison.Ordinal));
    }

    [Fact]
    public void Get_TripItItinerary_for_one_trip_reads_it_whoever_travels_on_it()
    {
        _handler.OnJson($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}/include_objects/true", Fixtures.TripWithObjects);

        Run("Get-TripItItinerary", ("TripUuid", Fixtures.TripUuid));

        Assert.Contains(_handler.Requests, r => r.Uri.AbsolutePath.StartsWith($"/api/v2/get/trip/uuid/{Fixtures.TripUuid}", StringComparison.Ordinal));
        Assert.DoesNotContain(_handler.Requests, r => r.Uri.AbsolutePath == "/api/v2/list/trip");
    }
}
/// <summary>The cmdlet tests swap a static seam, so nothing else may run beside them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CmdletCollection
{
    public const string Name = "TripIt cmdlets";
}
