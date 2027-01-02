using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.Tests;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.Delta;

namespace Multiplex.Tests.Services.Delta;

/// <summary>The Delta service through its MCP address, on the real host with a stand-in Delta behind it.</summary>
public sealed class DeltaMcpTests : IDisposable
{
    private readonly FakeDelta _delta = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly McpTestClient _mcp;

    public DeltaMcpTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DeltaClient>();
            services.AddSingleton(new DeltaClient(new HttpClient(_delta)));
        }));
        _mcp = new McpTestClient(_factory.CreateClient(), token: null, path: "/delta/mcp");
    }

    public void Dispose() => _factory.Dispose();

    private static object Arguments(string? confirmToken = null, int expenses = 2) => new
    {
        first_name = "Pat",
        last_name = "Doe",
        email = "pat@example.com",
        phone_number = "206-555-0100",
        address_line1 = "1 Main St",
        city = "Seattle",
        state = "WA",
        postal_code = "98101",
        confirmation_number = "ABC123",
        flight_date = "2026-05-01",
        origin = "LAX",
        destination = "SEA",
        flight_number = "123",
        expenses = Enumerable.Range(0, expenses).Select(i => new
        {
            type = i == 0 ? "Hotel" : "meal",
            amount = i == 0 ? 189m : 23.5m,
            currency = "USD",
            file_name = $"receipt-{i}.pdf",
            content_base64 = Convert.ToBase64String(Encoding.ASCII.GetBytes($"%PDF-1.4 receipt {i}")),
        }).ToArray(),
        confirm_token = confirmToken,
    };

    [Fact]
    public async Task The_Delta_address_lists_exactly_its_twelve_tools()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["delta_cancel_trip", "delta_find_trip", "delta_flexible_dates", "delta_get_account", "delta_get_trip", "delta_list_trips",
                "delta_prepare_booking", "delta_preview_cancel", "delta_price_calendar", "delta_reimbursement_form_options",
                "delta_request_reimbursement", "delta_search_flights"],
            tools.Select(t => t.GetProperty("name").GetString()).Order());
    }

    [Fact]
    public async Task No_other_address_lists_the_Delta_tools()
    {
        var flights = new McpTestClient(_factory.CreateClient(), token: null, path: "/google-flights/mcp");

        Assert.DoesNotContain(await flights.ListToolsAsync(), t => t.GetProperty("name").GetString()!.StartsWith("delta_"));
    }

    [Fact]
    public async Task Only_the_request_tool_changes_anything_and_it_says_so()
    {
        var tools = (await _mcp.ListToolsAsync()).ToDictionary(t => t.GetProperty("name").GetString()!);

        Assert.True(tools["delta_find_trip"].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.True(tools["delta_reimbursement_form_options"].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.False(tools["delta_request_reimbursement"].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.Contains("REAL claim", tools["delta_request_reimbursement"].GetProperty("description").GetString());
        var expenses = tools["delta_request_reimbursement"].GetProperty("inputSchema").GetProperty("properties").GetProperty("expenses").GetRawText();
        Assert.Contains("content_base64", expenses);
    }

    [Fact]
    public async Task The_first_call_only_previews_and_sends_nothing_to_Delta()
    {
        var (isError, text) = await _mcp.CallAsync("delta_request_reimbursement", Arguments());

        Assert.False(isError, text);
        using var doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.GetProperty("confirmation_required").GetBoolean());
        var preview = doc.RootElement.GetProperty("preview").GetString()!;
        Assert.Contains("Pat Doe, pat@example.com", preview);
        Assert.Contains("DL 123 LAX to SEA on 2026-05-01, confirmation ABC123", preview);
        Assert.Contains("1. Hotel 189 USD, receipt \"receipt-0.pdf\"", preview);
        Assert.Contains("2. Meal 23.5 USD, receipt \"receipt-1.pdf\"", preview);
        Assert.Contains("Total USD: 212.5", preview);
        Assert.Empty(_delta.Requests);
    }

    [Fact]
    public async Task The_confirmed_call_uploads_the_receipts_and_files_the_request()
    {
        var (_, first) = await _mcp.CallAsync("delta_request_reimbursement", Arguments());
        var token = JsonDocument.Parse(first).RootElement.GetProperty("confirm_token").GetString();

        var (isError, text) = await _mcp.CallAsync("delta_request_reimbursement", Arguments(token));

        Assert.False(isError, text);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal("12345678", doc.RootElement.GetProperty("case_number").GetString());
        Assert.Equal(2, _delta.Requests.Count(r => r.Method == HttpMethod.Put));
        Assert.Single(_delta.To("/contact-aws/reimbursementform"));
    }

    [Fact]
    public async Task A_token_for_a_different_request_files_nothing()
    {
        var (_, first) = await _mcp.CallAsync("delta_request_reimbursement", Arguments(expenses: 1));
        var token = JsonDocument.Parse(first).RootElement.GetProperty("confirm_token").GetString();

        var (isError, _) = await _mcp.CallAsync("delta_request_reimbursement", Arguments(token, expenses: 2));

        Assert.True(isError);
        Assert.Empty(_delta.Requests);
    }

    [Fact]
    public async Task A_token_files_only_once()
    {
        var (_, first) = await _mcp.CallAsync("delta_request_reimbursement", Arguments());
        var token = JsonDocument.Parse(first).RootElement.GetProperty("confirm_token").GetString();
        await _mcp.CallAsync("delta_request_reimbursement", Arguments(token));

        var (isError, _) = await _mcp.CallAsync("delta_request_reimbursement", Arguments(token));

        Assert.True(isError);
        Assert.Single(_delta.To("/contact-aws/reimbursementform"));
    }

    [Fact]
    public async Task An_invalid_request_is_refused_at_the_preview_with_every_problem()
    {
        var bad = JsonSerializer.SerializeToNode(Arguments())!.AsObject();
        bad["country"] = "GB";
        bad["expenses"]![0]!["file_name"] = "receipt.heic";

        var (isError, text) = await _mcp.CallAsync("delta_request_reimbursement", bad);

        Assert.True(isError);
        Assert.Contains("US and Canadian", text);
        Assert.Contains("receipt.heic", text);
        Assert.Contains("Nothing was sent to Delta", text);
        Assert.Empty(_delta.Requests);
    }

    [Fact]
    public async Task A_token_for_the_same_request_with_a_different_receipt_files_nothing()
    {
        var (_, first) = await _mcp.CallAsync("delta_request_reimbursement", Arguments());
        var token = JsonDocument.Parse(first).RootElement.GetProperty("confirm_token").GetString();
        var swapped = JsonSerializer.SerializeToNode(Arguments(token))!.AsObject();
        swapped["expenses"]![0]!["content_base64"] = Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 another receipt"));

        var (isError, _) = await _mcp.CallAsync("delta_request_reimbursement", swapped);

        Assert.True(isError);
        Assert.Empty(_delta.Requests);
    }

    [Fact]
    public async Task A_submit_that_may_have_been_filed_tells_the_AI_not_to_call_again()
    {
        _delta.SubmitStatus = System.Net.HttpStatusCode.GatewayTimeout;
        var (_, first) = await _mcp.CallAsync("delta_request_reimbursement", Arguments());
        var token = JsonDocument.Parse(first).RootElement.GetProperty("confirm_token").GetString();

        var (isError, text) = await _mcp.CallAsync("delta_request_reimbursement", Arguments(token));

        Assert.True(isError);
        Assert.Contains("Do not send this request again", text);
        Assert.Contains("case number", text);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("Lodging")]
    public async Task An_expense_type_must_be_one_of_the_three_names(string type)
    {
        var bad = JsonSerializer.SerializeToNode(Arguments())!.AsObject();
        bad["expenses"]![0]!["type"] = type;

        var (isError, text) = await _mcp.CallAsync("delta_request_reimbursement", bad);

        Assert.True(isError);
        Assert.Contains("must be Hotel, Transportation or Meal", text);
    }

    [Fact]
    public async Task A_receipt_too_large_to_be_accepted_is_refused_before_it_is_decoded()
    {
        var bad = JsonSerializer.SerializeToNode(Arguments())!.AsObject();
        bad["expenses"]![0]!["content_base64"] = new string('A', ReimbursementInput.MaxBase64Length + 4);

        var (isError, text) = await _mcp.CallAsync("delta_request_reimbursement", bad);

        Assert.True(isError);
        Assert.Contains("larger than Delta's 20 MB", text);
        Assert.Empty(_delta.Requests);
    }

    [Fact]
    public async Task Find_trip_lists_the_bookings_flights()
    {
        var (isError, text) = await _mcp.CallAsync("delta_find_trip",
            new { confirmation_number = "abc123", first_name = "Pat", last_name = "Doe" });

        Assert.False(isError, text);
        using var doc = JsonDocument.Parse(text);
        var flight = doc.RootElement.GetProperty("trips")[0].GetProperty("flights")[0];
        Assert.Equal("2026-05-01", flight.GetProperty("date").GetString());
        Assert.Equal("123", flight.GetProperty("flight_number").GetString());
        Assert.Equal("LAX", flight.GetProperty("origin").GetString());
    }

    [Fact]
    public async Task Form_options_give_the_limits_and_the_states()
    {
        var (isError, text) = await _mcp.CallAsync("delta_reimbursement_form_options", new { country = "US" });

        Assert.False(isError, text);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(10, doc.RootElement.GetProperty("max_expenses").GetInt32());
        Assert.Equal(["Hotel", "Transportation", "Meal"], doc.RootElement.GetProperty("expense_types").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("WA", doc.RootElement.GetProperty("states")[0].GetProperty("code").GetString());
    }
}
