using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Multiplex.Web.Services.LinkedIn;

namespace Multiplex.Tests.Services.LinkedIn;

/// <summary>
/// Invitations through LinkedIn's server-driven invitations page, against hand-made pages built
/// the way the recorded one (2026-11-19) is: each invitation's HTML row keyed by its id, and the
/// Accept / Ignore actions in the page's escaped flight data keyed by the same id. People are tied
/// to invitations by that id only.
/// </summary>
public sealed class LinkedInInvitationsTests
{
    private const string Me = "ACoAAMember000000000000000000000000000001";

    private readonly FakeLinkedInHttp _http = new();

    private LinkedInClient Client() => new(new LinkedInSession
    {
        Cookie = "li_at=a; JSESSIONID=\"ajax:1\"",
        CsrfToken = "ajax:1",
        ProfileId = Me,
    }, new HttpClient(_http), new LinkedInQueryIds());

    private sealed record Row(string Id, string Name, string Headline, string ProfileId, string? Note = null, bool Warned = false, string TokenSuffix = "");

    private static readonly Row s_jane = new("7000000000000000001", "Jane Doe", "Engineer at Contoso", "ACoAAJane0000000000000000000000000000002");
    private static readonly Row s_sam = new("7000000000000000002", "Sam Roe", "Recruiter at Fabrikam", "ACoAASam00000000000000000000000000000003",
        Note: "Hi,\nWe met at the conference.");
    private static readonly Row s_kim = new("7000000000000000003", "Kim Poe", "Data broker", "ACoAAKim00000000000000000000000000000004", Warned: true);

    // ── Reading the page ────────────────────────────────────────────────────

    [Fact]
    public void Each_person_is_tied_to_their_own_invitation_even_when_the_actions_come_in_another_order()
    {
        var html = Page([s_jane, s_sam, s_kim], actionOrder: [s_kim, s_sam, s_jane]);

        var invitations = LinkedInInvitationsPage.Parse(html);

        Assert.Equal([s_jane.Id, s_sam.Id, s_kim.Id], invitations.Select(i => i.InvitationId));
        foreach (var (row, parsed) in new[] { s_jane, s_sam, s_kim }.Zip(invitations))
        {
            Assert.Equal(row.Name, parsed.Person.Name);
            Assert.Equal(row.Headline, parsed.Person.Headline);
            Assert.Equal(row.ProfileId, parsed.Person.ProfileId);
            Assert.Contains(row.Id, parsed.IgnoreAction, StringComparison.Ordinal);
        }
        Assert.Equal("Hi,\nWe met at the conference.", invitations[1].Note);
        Assert.Null(invitations[0].Note);
        Assert.Null(invitations[2].AcceptAction);
        Assert.Equal("Take care when connecting", invitations[2].WarningTitle);
        Assert.Null(invitations[0].WarningTitle);
    }

    // #591: LinkedIn's page of 2027-01 opens the warning with a Navigate action, and carries its data without escaping.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_warned_invitation_on_the_current_page_is_listed_with_its_warning(bool doubleQuoted)
    {
        var html = Page([s_kim, s_jane], navigate: true, doubleQuoted: doubleQuoted);

        var invitations = LinkedInInvitationsPage.Parse(html);

        Assert.Equal(["Kim Poe", "Jane Doe"], invitations.Select(i => i.Person.Name));
        Assert.Equal("Take care when connecting", invitations[0].WarningTitle);
        Assert.Null(invitations[0].AcceptAction);
        Assert.Contains(s_kim.Id, invitations[0].WarningNavigation, StringComparison.Ordinal);
        Assert.Null(invitations[1].WarningTitle);
        Assert.NotNull(invitations[1].AcceptAction);
    }

    // #591: LinkedIn sends the data in pieces, each in a string in a script of its own, cut wherever the piece was full.
    [Theory]
    [InlineData(1_000, "", "'")]
    [InlineData(50, "", "'")]
    [InlineData(50, "", "`")]
    [InlineData(50, "", "\"")]
    [InlineData(50, "\n<div hidden><p>Loading</p></div>\n", "'")]
    [InlineData(50, "<script id=\"data\">$RC(\"B:1\",\"S:1\")</script>", "'")]
    [InlineData(50, "<script id=\"data\">/* LinkedIn's own */</script>", "'")]
    public void Data_cut_into_several_scripts_reads_as_one(int pieceLength, string between, string quote)
    {
        Row[] rows = [s_jane with { TokenSuffix = "\"q\\'" }, s_kim, s_sam];
        var pieces = ("0:" + Data(rows) + "\n1:[]\n").Chunk(pieceLength).Select(c => Script(new string(c), quote, "<script id=\"data\">"));

        var invitations = LinkedInInvitationsPage.Parse(Page(rows, pieces, between));

        Assert.Equal(["Jane Doe", "Kim Poe", "Sam Roe"], invitations.Select(i => i.Person.Name));
        Assert.Equal([false, true, false], invitations.Select(i => i.WarningTitle is not null));
        Assert.Equal("token-" + s_jane.Id + "\"q\\'", Token(invitations[0].AcceptAction!));
    }

    [Theory]
    [InlineData("window.x='", "window.x+='")]
    [InlineData("var x=x||[];(window.x=window.x||[]).push('", "window.x.push('")]
    [InlineData("window.x?.push('", "window.x?.push('")]
    [InlineData("x&&x.push('", "x&&x.push('")]
    [InlineData("new Chunk('", "new Chunk('")]
    [InlineData("!take('", "void take('")]
    [InlineData("/* data */take('", "// data\ntake('")]
    public void The_first_piece_may_be_handed_over_by_other_code_than_the_next(string first, string next)
    {
        var data = Data(s_jane, s_kim);
        var cut = data.IndexOf("ServerRequest", StringComparison.Ordinal) + 3;
        var close = next.Contains('(', StringComparison.Ordinal) ? "')" : "'";

        var invitations = LinkedInInvitationsPage.Parse(
            Page([s_jane, s_kim], [$"<script>{first}{data[..cut]}{close}</script>", $"<script>{next}{data[cut..]}{close}</script>"]));

        Assert.Equal(["Jane Doe", "Kim Poe"], invitations.Select(i => i.Person.Name));
    }

    [Fact]
    public void Json_on_the_page_that_holds_a_typed_action_is_not_the_pages_data()
    {
        var forged = Action(s_jane with { TokenSuffix = "-forged" }, "ACCEPT");
        var json = JsonSerializer.Serialize(new { note = JsonSerializer.Serialize(forged) });

        var invitation = Assert.Single(LinkedInInvitationsPage.Parse(
            Page([s_jane], [$"<script type=\"application/json\">{json}</script>", Script(Data(s_jane), false)])));

        Assert.Equal("token-" + s_jane.Id, Token(invitation.AcceptAction!));
    }

    [Fact]
    public async Task A_script_full_of_quotes_that_nothing_closes_does_not_slow_the_page()
    {
        var odd = "<script>// it'" + string.Concat(Enumerable.Repeat("\\'", 200_000)) + "</script>";

        var reading = Task.Run(() => LinkedInInvitationsPage.Parse(Page([s_jane], [odd, Script(Data(s_jane), false)])));

        Assert.Single(await reading.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private static string? Token(string action) => JsonDocument.Parse(action).RootElement.GetProperty("requestedArguments")
        .GetProperty("payload").GetProperty("validationToken").GetString();

    [Fact]
    public void An_action_written_in_the_pages_text_is_not_an_action_of_the_page()
    {
        var html = Page([s_jane], navigate: true, doubleQuoted: false)
            .Replace("<main>", "<main>" + JsonSerializer.Serialize(NavigateWarning(s_jane)), StringComparison.Ordinal);

        var invitation = Assert.Single(LinkedInInvitationsPage.Parse(html));

        Assert.Null(invitation.WarningTitle);
        Assert.NotNull(invitation.AcceptAction);
    }

    [Fact]
    public void Data_cut_into_scripts_with_different_tags_reads_as_one()
    {
        var data = Data(s_jane, s_kim);
        var cut = data.IndexOf("ServerRequest", StringComparison.Ordinal) + 3;

        var invitations = LinkedInInvitationsPage.Parse(
            Page([s_jane, s_kim], [Script(data[..cut], false, "<script id=\"1\">"), Script(data[cut..], false, "<script id=\"2\">")]));

        Assert.Equal(["Jane Doe", "Kim Poe"], invitations.Select(i => i.Person.Name));
    }

    // The page writes a repeated value as a path to its first copy, which means nothing to LinkedIn's server.
    [Fact]
    public void A_reference_in_what_the_page_does_on_failure_is_not_sent()
    {
        var action = ActionValue(s_jane);
        action["onClientRequestFailureAction"] = JsonNode.Parse("""{"actions":["$185:props:children:0:action:actions:6"]}""");

        var body = JsonNode.Parse(LinkedInClient.ActionEnvelope(action.ToJsonString(), "screen"))!;

        Assert.Equal("""{"actions":[]}""", body["serverRequest"]!["onClientRequestFailureAction"]!.ToJsonString());
        Assert.Equal(s_jane.Id, body["requestedArguments"]!["payload"]!["invitationUrn"]!["invitationId"]!.GetValue<string>());
    }

    [Fact]
    public void An_action_whose_own_arguments_hold_a_reference_is_never_sent()
    {
        var action = ActionValue(s_jane);
        action["requestedArguments"]!["payload"]!["postActionSentConfigs"] = "$185:props:configs";

        var error = Assert.Throws<LinkedInApiException>(() => LinkedInClient.ActionEnvelope(action.ToJsonString(), "screen"));

        Assert.Contains("nothing was sent", error.Message, StringComparison.Ordinal);
    }

    private static JsonObject ActionValue(Row row) =>
        JsonNode.Parse(JsonSerializer.Serialize(Action(row, "ACCEPT")))!["value"]!.DeepClone().AsObject();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_accept_action_somebody_typed_into_the_page_never_replaces_LinkedIns_warning(bool doubleQuoted)
    {
        var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var typed = JsonSerializer.Serialize(JsonSerializer.Serialize(Action(s_kim, "ACCEPT"), relaxed), relaxed);
        var html = Page([s_kim], [Script($"0:{Data(s_kim)}\n1:{typed}", doubleQuoted)]);

        var invitation = Assert.Single(LinkedInInvitationsPage.Parse(html));

        Assert.Null(invitation.AcceptAction);
        Assert.Equal("Take care when connecting", invitation.WarningTitle);
    }

    [Fact]
    public void LinkedIns_warning_wins_when_the_page_also_holds_a_direct_accept_for_that_invitation()
    {
        var html = Page([s_kim], [Script($"0:{JsonSerializer.Serialize(Action(s_kim, "ACCEPT"))}\n1:{Data(s_kim)}", false)]);

        var invitation = Assert.Single(LinkedInInvitationsPage.Parse(html));

        Assert.Null(invitation.AcceptAction);
        Assert.NotNull(invitation.WarningNavigation);
        Assert.Equal("Take care when connecting", invitation.WarningTitle);
    }

    [Fact]
    public void Another_screen_the_page_opens_is_not_taken_for_a_warning()
    {
        var html = Page([s_kim], navigate: true).Replace("AcceptConfirmationDialog", "CustomInvite", StringComparison.Ordinal);

        Assert.Throws<LinkedInPageChangedException>(() => LinkedInInvitationsPage.Parse(html));
    }

    [Fact]
    public void A_row_without_its_own_ignore_action_means_the_page_is_not_trusted()
    {
        var html = Page([s_jane, s_sam], actionOrder: [s_jane]);

        Assert.Throws<LinkedInPageChangedException>(() => LinkedInInvitationsPage.Parse(html));
    }

    // #591: the log must say what changed on a page that no longer reads, and nothing about the people on it.
    [Fact]
    public void A_page_that_does_not_read_is_outlined_without_anything_personal()
    {
        var html = Page([s_jane, s_sam], actionOrder: [s_jane]);

        var outline = Assert.Throws<LinkedInPageChangedException>(() => LinkedInInvitationsPage.Parse(html)).Outline;

        Assert.StartsWith("row 2 of 2 has no Ignore action (2 actions, 0 warnings)", outline, StringComparison.Ordinal);
        Assert.Contains("componentkey=invitation_manager_row_urn:li:invitation:~", outline, StringComparison.Ordinal);
        Assert.Contains("data-testid=expandable-text-box", outline, StringComparison.Ordinal);
        Assert.Contains("aria-label=View~", outline, StringComparison.Ordinal);
        Assert.Contains("com.linkedin.sdui.requests.mynetwork.addaInvitationAction", outline, StringComparison.Ordinal);
        Assert.Contains("InviteeActionType_IGNORE", outline, StringComparison.Ordinal);
        Assert.Contains("validationToken", outline, StringComparison.Ordinal);
        foreach (var personal in new[]
                 {
                     "Jane", "Doe", "Sam", "Roe", "Contoso", "Fabrikam", "Recruiter", "Engineer", "conference", "mutual",
                     s_jane.Id, s_sam.Id, "ACoAA", "token-", "linkedin.com/in",
                 })
        {
            Assert.DoesNotContain(personal, outline, StringComparison.Ordinal);
        }
    }

    // The page writes a repeated value as a path to its first copy; the log must show that, and still no person.
    [Fact]
    public void A_rows_own_data_is_outlined_with_the_references_in_it()
    {
        var profile = JsonSerializer.Serialize(new { profileId = s_sam.ProfileId });
        var html = Page([s_jane, s_sam], doubleQuoted: false);
        var accept = html.IndexOf("InviteeActionType_ACCEPT", html.IndexOf("InviteeActionType_ACCEPT", StringComparison.Ordinal) + 1, StringComparison.Ordinal);
        var at = html.IndexOf(profile, accept, StringComparison.Ordinal);
        html = html[..at] + "\"$1a:props:children:0:profileUrn\"" + html[(at + profile.Length)..]
               + Script("\n1a:[\"$\",\"div\",null,{\"firstName\":\"Sam\"}]", false);

        var outline = Assert.Throws<LinkedInPageChangedException>(() => LinkedInInvitationsPage.Parse(html)).Outline;

        Assert.StartsWith("row 2 of 2 has no Accept action or warning", outline, StringComparison.Ordinal);
        Assert.Contains("action types: InviteeActionType_IGNORE x2 InviteeActionType_ACCEPT x2", outline, StringComparison.Ordinal);
        Assert.Contains("this row's data 2: ", outline, StringComparison.Ordinal);
        Assert.Contains("\"profileUrn\":\"$1a:props:children:0:profileUrn\"", outline, StringComparison.Ordinal);
        Assert.Contains("chunk 1a: ", outline, StringComparison.Ordinal);
        Assert.Contains("\"firstName\":\"~\"", outline, StringComparison.Ordinal);
        Assert.Contains("2 pieces, starting window.__flight.push( window.__flight.push(", outline, StringComparison.Ordinal);
        foreach (var personal in new[] { "Sam", "Jane", "Contoso", "ACoAA", "token-", s_jane.Id, s_sam.Id })
            Assert.DoesNotContain(personal, outline, StringComparison.Ordinal);
    }

    [Fact]
    public void An_action_that_names_its_invitation_by_reference_is_outlined_too()
    {
        var urn = $$"""{"invitationId":"{{s_sam.Id}}"}""";
        var html = Page([s_jane, s_sam], doubleQuoted: false);
        var at = html.LastIndexOf(urn, StringComparison.Ordinal);
        html = html[..at] + "\"$2b:props:invitationUrn\"" + html[(at + urn.Length)..];
        // Every action on LinkedIn's page follows a reference of its own, which says nothing about the action.
        html = html.Replace("{\"$type\":\"proto.sdui.actions.core.ServerRequest\"", "\"$9f:props:children\",{\"$type\":\"proto.sdui.actions.core.ServerRequest\"", StringComparison.Ordinal);

        var outline = Assert.Throws<LinkedInPageChangedException>(() => LinkedInInvitationsPage.Parse(html)).Outline;

        Assert.Contains("action with a reference 1: ", outline, StringComparison.Ordinal);
        Assert.Contains("\"invitationUrn\":\"$2b:props:invitationUrn\"", outline, StringComparison.Ordinal);
        Assert.Contains("chunk 2b: not found", outline, StringComparison.Ordinal);
        Assert.DoesNotContain("action with a reference 2: ", outline, StringComparison.Ordinal);
    }

    // What somebody wrote can look like the page's own code: a quoted word before a colon, or a dotted name.
    [Theory]
    [InlineData("""{"message":"Re \"Acme\": meet at Zelda"}""", "Acme")]
    [InlineData("""{"message":"see com.linkedin.ZeldaInvitedAcme today"}""", "Zelda")]
    [InlineData("""{"message":"zelda-quux, hunter"}""", "zelda")]
    [InlineData("""{"message":"$:zelda:quux"}""", "zelda")]
    public void Words_a_person_wrote_are_never_taken_for_the_pages_own_names(string written, string personal)
    {
        foreach (var data in new[] { written, JsonSerializer.Serialize(written) })
        {
            foreach (var doubleQuoted in new[] { true, false })
            {
                var outline = LinkedInPageOutline.Describe(Script($"{data},\"proto.sdui.x\",addaInvitationAction,{data}", doubleQuoted));

                Assert.DoesNotContain(personal, outline, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("data at addaInvitationAction", outline, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("invitation_sender_zelda-quux", "componentkey=invitation_sender_~")]
    [InlineData("invitation_row_hunterXYZ123", "componentkey=invitation_row_~")]
    public void A_row_key_is_cut_before_what_identifies_a_person(string key, string expected)
    {
        var outline = LinkedInPageOutline.Describe($"""<div componentkey="{key}" zelda="1"><p>wants to connect</p></div>""", at: 0);

        Assert.Contains(expected, outline, StringComparison.Ordinal);
        Assert.DoesNotContain("zelda", outline, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter", outline, StringComparison.Ordinal);
    }

    [Fact]
    public void Actions_without_any_row_are_outlined_from_the_pages_data()
    {
        var html = Page([s_jane]).Replace("invitation_manager_row_", "row_", StringComparison.Ordinal);

        var outline = Assert.Throws<LinkedInPageChangedException>(() => LinkedInInvitationsPage.Parse(html)).Outline;

        Assert.StartsWith("no rows, but 2 actions", outline, StringComparison.Ordinal);
        Assert.Contains("componentkey=urn:li:invitation:~", outline, StringComparison.Ordinal);
        Assert.DoesNotContain("Jane", outline, StringComparison.Ordinal);
        Assert.DoesNotContain(s_jane.Id, outline, StringComparison.Ordinal);
    }

    [Fact]
    public void A_page_with_no_invitations_lists_none()
        => Assert.Empty(LinkedInInvitationsPage.Parse("<html><main>No pending invitations</main></html>"));

    // ── Through the client ──────────────────────────────────────────────────

    [Fact]
    public async Task Listing_reads_the_received_page_and_shows_LinkedIns_warning()
    {
        _http.Respond(r => r.Method == HttpMethod.Get, _ => Html(Page([s_jane, s_kim])));

        var page = await Client().ListInvitationsAsync(InvitationDirection.Received, CancellationToken.None);

        var request = Assert.Single(_http.Requests);
        Assert.Equal("https://www.linkedin.com/mynetwork/invitation-manager/received/", request.Url);
        Assert.Equal(["Jane Doe", "Kim Poe"], page.Invitations.Select(i => i.Person.Name));
        Assert.Null(page.Invitations[0].Warning);
        Assert.Equal("Take care when connecting", page.Invitations[1].Warning);
    }

    [Fact]
    public async Task Accepting_sends_the_pages_own_action_in_the_recorded_envelope()
    {
        _http.Respond(r => r.Method == HttpMethod.Get, _ => Html(Page([s_jane, s_sam])));
        _http.Respond(r => r.Method == HttpMethod.Post, _ => Flight(Ok));

        await Client().AcceptInvitationAsync(s_sam.Id, CancellationToken.None);

        var post = _http.Requests.Single(r => r.Method == "POST");
        Assert.Equal("https://www.linkedin.com/flagship-web/rsc-action/actions/server-request?sduiid=com.linkedin.sdui.requests.mynetwork.addaInvitationAction", post.Url);
        Assert.Equal("true", post.Headers["x-li-rsc-stream"]);
        Assert.Equal("ajax:1", post.Headers["csrf-token"]);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        Assert.Equal("com.linkedin.sdui.requests.mynetwork.addaInvitationAction", body.GetProperty("requestId").GetString());
        var payload = body.GetProperty("serverRequest").GetProperty("requestedArguments").GetProperty("payload");
        Assert.Equal("InviteeActionType_ACCEPT", payload.GetProperty("inviteeActionType").GetString());
        Assert.Equal(s_sam.Id, payload.GetProperty("invitationUrn").GetProperty("invitationId").GetString());
        Assert.Equal("token-" + s_sam.Id, payload.GetProperty("validationToken").GetString());
        Assert.Equal(payload.GetRawText(), body.GetProperty("requestedArguments").GetProperty("payload").GetRawText());
        Assert.Equal("com.linkedin.sdui.flagshipnav.mynetwork.invitations.InvitationReceivedWithType",
            body.GetProperty("requestedArguments").GetProperty("screenId").GetString());
    }

    [Fact]
    public async Task Ignoring_sends_the_pages_ignore_action_for_that_invitation_only()
    {
        _http.Respond(r => r.Method == HttpMethod.Get, _ => Html(Page([s_jane, s_sam])));
        _http.Respond(r => r.Method == HttpMethod.Post, _ => Flight(Ok));

        await Client().IgnoreInvitationAsync(s_jane.Id, CancellationToken.None);

        var payload = JsonDocument.Parse(_http.Requests.Single(r => r.Method == "POST").Body!).RootElement
            .GetProperty("serverRequest").GetProperty("requestedArguments").GetProperty("payload");
        Assert.Equal("InviteeActionType_IGNORE", payload.GetProperty("inviteeActionType").GetString());
        Assert.Equal(s_jane.Id, payload.GetProperty("invitationUrn").GetProperty("invitationId").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepting_a_warned_invitation_opens_LinkedIns_warning_then_sends_its_accept_action(bool navigate)
    {
        _http.Respond(r => r.Method == HttpMethod.Get, _ => Html(Page([s_kim], navigate: navigate, doubleQuoted: !navigate)));
        _http.Respond(r => r.RequestUri!.AbsolutePath.EndsWith("/navigation", StringComparison.Ordinal), _ => Flight(WarningAnswer(s_kim)));
        _http.Respond(r => r.RequestUri!.AbsolutePath.EndsWith("/server-request", StringComparison.Ordinal), _ => Flight(Ok));

        await Client().AcceptInvitationAsync(s_kim.Id, CancellationToken.None);

        var posts = _http.Requests.Where(r => r.Method == "POST").ToList();
        Assert.Equal(2, posts.Count);
        Assert.Contains("screenId=com.linkedin.sdui.flagshipnav.mynetwork.invitations.AcceptConfirmationDialog", posts[0].Url, StringComparison.Ordinal);
        var opened = JsonDocument.Parse(posts[0].Body!).RootElement;
        Assert.True(opened.GetProperty("isModal").GetBoolean());
        Assert.Equal(s_kim.Id, opened.GetProperty("clientArguments").GetProperty("payload").GetProperty("invitationUrn")
            .GetProperty("invitationId").GetString());
        var accepted = JsonDocument.Parse(posts[1].Body!).RootElement.GetProperty("serverRequest").GetProperty("requestedArguments").GetProperty("payload");
        Assert.Equal("InviteeActionType_ACCEPT", accepted.GetProperty("inviteeActionType").GetString());
        Assert.True(accepted.GetProperty("restoreOnServerFailure").GetBoolean());
    }

    [Fact]
    public async Task An_invitation_no_longer_on_the_page_is_not_acted_on()
    {
        _http.Respond(r => r.Method == HttpMethod.Get, _ => Html(Page([s_jane])));

        await Assert.ThrowsAsync<LinkedInApiException>(() => Client().AcceptInvitationAsync(s_sam.Id, CancellationToken.None));

        Assert.DoesNotContain(_http.Requests, r => r.Method == "POST");
    }

    [Theory]
    [InlineData("")]
    [InlineData("urn:li:invitation:7000000000000000001")]
    [InlineData("7000000000000000001&x=1")]
    public async Task Anything_but_an_invitation_id_is_refused_before_LinkedIn_is_asked(string invitationId)
    {
        await Assert.ThrowsAsync<LinkedInApiException>(() => Client().IgnoreInvitationAsync(invitationId, CancellationToken.None));
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task A_refusal_from_LinkedIn_is_reported()
    {
        _http.Respond(r => r.Method == HttpMethod.Get, _ => Html(Page([s_jane])));
        _http.Respond(r => r.Method == HttpMethod.Post, _ => Flight("""0:{"response":{"$type":"proto.sdui.responses.ServerRequestResponse","errors":[{"message":"nope"}],"isRetryable":false}}"""));

        var error = await Assert.ThrowsAsync<LinkedInApiException>(() => Client().AcceptInvitationAsync(s_jane.Id, CancellationToken.None));

        Assert.Contains("refused", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sent_invitations_are_not_connected_yet_and_nothing_is_read()
    {
        var error = await Assert.ThrowsAsync<LinkedInApiException>(() => Client().ListInvitationsAsync(InvitationDirection.Sent, CancellationToken.None));

        Assert.Contains("not connected", error.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was read", error.Message, StringComparison.Ordinal);
        Assert.Empty(_http.Requests);
    }

    // #141: the tool's own text must not offer 'sent' as working while the client refuses it
    // (the LinkedIn README marks direction = sent as "not connected yet").
    [Fact]
    public void The_list_tool_text_offers_received_invitations_only_and_says_sent_is_not_connected()
    {
        Assert.Contains("received", LinkedInDocs.ListInvitations, StringComparison.Ordinal);
        Assert.DoesNotContain("or sent", LinkedInDocs.ListInvitations, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("waiting for the other person", LinkedInDocs.ListInvitations, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'sent' is not connected yet", LinkedInDocs.Direction, StringComparison.Ordinal);
    }

    // ── Fixtures: pages shaped like the recorded one, with made-up people ───

    private const string Ok = """0:{"states":[],"response":{"$type":"proto.sdui.responses.ServerRequestResponse","errors":[],"isRetryable":false}}""";

    private static object Action(Row row, string type, bool fromWarning = false) => new Dictionary<string, object?>
    {
        ["$type"] = "proto.sdui.actions.core.ServerRequest",
        ["value"] = new Dictionary<string, object?>
        {
            ["requestId"] = "com.linkedin.sdui.requests.mynetwork.addaInvitationAction",
            ["requestedArguments"] = new Dictionary<string, object?>
            {
                ["$type"] = "proto.sdui.actions.requests.RequestedArguments",
                ["requestedStateKeys"] = Array.Empty<object>(),
                ["payload"] = new Dictionary<string, object?>
                {
                    ["inviteeActionType"] = "InviteeActionType_" + type,
                    ["invitationType"] = "GenericInvitationType_CONNECTION",
                    ["invitationUrn"] = new { invitationId = row.Id },
                    ["validationToken"] = "token-" + row.Id + row.TokenSuffix,
                    ["origin"] = "InvitationOrigin_INVITATION_MANAGER",
                    ["restoreOnServerFailure"] = fromWarning,
                    ["postActionSentConfigs"] = Array.Empty<object>(),
                    ["profileUrn"] = new { profileId = row.ProfileId },
                },
                ["requestMetadata"] = new Dictionary<string, object?> { ["$type"] = "proto.sdui.common.RequestMetadata" },
            },
            ["onClientRequestFailureAction"] = new { actions = Array.Empty<object>() },
            ["isApfcEnabled"] = false,
            ["isStreaming"] = false,
            ["rumPageKey"] = "",
        },
    };

    private static object Warning(Row row) =>
        new Dictionary<string, object?>(WarningScreen(row).Prepend(new("$type", "proto.sdui.actions.core.NavigateToScreen")));

    private static Dictionary<string, object?> WarningScreen(Row row) => new()
    {
        ["screenId"] = "com.linkedin.sdui.flagshipnav.mynetwork.invitations.AcceptConfirmationDialog",
        ["title"] = "Take care when connecting",
        ["requestedArguments"] = new Dictionary<string, object?>
        {
            ["$type"] = "proto.sdui.actions.requests.RequestedArguments",
            ["requestedStateKeys"] = Array.Empty<object>(),
            ["payload"] = new Dictionary<string, object?>
            {
                ["invitationUrn"] = new { invitationId = row.Id },
                ["validationToken"] = "token-" + row.Id + row.TokenSuffix,
                ["profileUrn"] = new { profileId = row.ProfileId },
            },
        },
    };

    /// <summary>The same warning as LinkedIn's page opens it since 2027-01.</summary>
    private static object NavigateWarning(Row row) => new Dictionary<string, object?>
    {
        ["$type"] = "proto.sdui.actions.core.Navigate",
        ["value"] = new Dictionary<string, object?>
        {
            ["content"] = new Dictionary<string, object?> { ["$case"] = "screen", ["screen"] = WarningScreen(row) },
        },
    };

    private static string RowHtml(Row row) =>
        $"""<div class="x" componentkey="invitation_manager_row_urn:li:invitation:{row.Id}"><div data-view-name="pending-invitation">""" +
        $"""<div role="listitem" componentkey="urn:li:invitation:{row.Id}"><p class="y"><a aria-label="View {row.Name}’s profile" href="https://www.linkedin.com/in/x/">""" +
        $"""<strong class="z">{WebUtility.HtmlEncode(row.Name)}<span> </span></strong></a><span> </span>wants to connect</p>""" +
        $"""<div><p class="h"><span>{WebUtility.HtmlEncode(row.Headline)}</span></p></div><div><p><span>Someone is a mutual connection</span></p></div>""" +
        (row.Note is null ? "" : $"""<div><p><span tabindex="-1" data-testid="expandable-text-box">{WebUtility.HtmlEncode(row.Note).Replace("\n", "<br/>", StringComparison.Ordinal)}</span></p></div>""") +
        $"""<button aria-label="Ignore an invitation to connect from {row.Name}">Ignore</button></div></div></div>""";

    private static string Page(Row[] rows, Row[]? actionOrder = null, bool navigate = false, bool doubleQuoted = true)
    {
        var actions = new List<object>();
        foreach (var row in actionOrder ?? rows)
        {
            actions.Add(Action(row, "IGNORE"));
            actions.Add(!row.Warned ? Action(row, "ACCEPT") : navigate ? NavigateWarning(row) : Warning(row));
        }
        return Page(rows, [Script(JsonSerializer.Serialize(new { actions }), doubleQuoted)]);
    }

    private static string Page(Row[] rows, IEnumerable<string> scripts, string between = "") =>
        "<html><body><main>" + string.Concat(rows.Select(RowHtml)) + "</main>" + string.Join(between, scripts) + "</body></html>";

    /// <summary>A piece of the page's data, in a script string with double quotes (recorded 2026-11-19) or single ones (seen 2027-01-02).</summary>
    private static string Script(string data, bool doubleQuoted, string tag = "<script>") => Script(data, doubleQuoted ? "\"" : "'", tag);

    private static string Script(string data, string quote, string tag = "<script>")
    {
        var text = data.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace(quote, "\\" + quote, StringComparison.Ordinal);
        return tag + (quote == "\"" ? $"self.__next_f.push([1,\"{text}\"])" : $"window.__flight.push({quote}{text}{quote})") + "</script>";
    }

    /// <summary>The data of a page with these invitations, before it is cut into scripts.</summary>
    private static string Data(params Row[] rows) => JsonSerializer.Serialize(new
    {
        actions = rows.SelectMany(row => new[] { Action(row, "IGNORE"), row.Warned ? NavigateWarning(row) : Action(row, "ACCEPT") }),
    });

    private static string WarningAnswer(Row row) =>
        "0:{\"states\":[]}\n1:[\"$\",\"$L9\",null,{\"children\":[[\"$\",\"$Lc\",null,{\"titleText\":\"Take care when connecting\"}]," +
        "{\"actions\":{\"actions\":[" + JsonSerializer.Serialize(Action(row, "ACCEPT", fromWarning: true)) + "]}}]}]\n";

    private static HttpResponseMessage Html(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static HttpResponseMessage Flight(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/octet-stream") };
}
