using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Multiplex.Tests.Services.TripIt;
using Xunit.Abstractions;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>A test that reaches the real Grammarly as a guest (no browser, no cookies, no account); opt in with MULTIPLEX_LIVE_TESTS=1.</summary>
public sealed class GrammarlyLiveFactAttribute : FactAttribute
{
    public GrammarlyLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MULTIPLEX_LIVE_TESTS") != "1")
            Skip = "Live test against Grammarly. Set MULTIPLEX_LIVE_TESTS=1 to run it (one guest token, one check).";
    }
}

/// <summary>
/// One guest check against the real Grammarly over the real MCP pipeline, then the corrections applied locally.
/// Assertions are on structure and on one plain misspelling, never on Grammarly's wording or scores.
/// </summary>
public sealed class GrammarlyLiveTests(ITestOutputHelper output)
{
    [GrammarlyLiveFact]
    public async Task ACheck_AsAGuest_FindsAMisspelling_AndApplyingItFixesTheText()
    {
        const string text = "I recieved the package yesterday and it was exactly what I wanted.";
        await using var factory = new WebApplicationFactory<Program>();
        var mcp = new McpTestClient(factory.CreateClient(), token: null, path: "/grammarly/mcp");

        var (checkError, checkText) = await mcp.CallAsync("grammarly_check", new { text });
        Assert.False(checkError, checkText);
        var check = JsonDocument.Parse(checkText).RootElement;
        var corrections = check.GetProperty("corrections").EnumerateArray().ToList();
        foreach (var c in corrections)
            output.WriteLine($"{c.GetProperty("begin")}-{c.GetProperty("end")} '{c.GetProperty("original")}' -> '{c.GetProperty("replacement")}' ({c.GetProperty("title")}, {c.GetProperty("outcome")})");
        output.WriteLine($"score {check.GetProperty("overallScore")}, hidden premium {check.GetProperty("hiddenPremiumCount")}");
        Assert.Equal("guest", check.GetProperty("mode").GetString());
        var spelling = Assert.Single(corrections, c => c.GetProperty("original").GetString() == "recieved");

        var (applyError, applyText) = await mcp.CallAsync("grammarly_apply", new { text, ids = new[] { spelling.GetProperty("id").GetString() } });
        Assert.False(applyError, applyText);
        Assert.Equal(text.Replace("recieved", "received"), JsonDocument.Parse(applyText).RootElement.GetProperty("text").GetString());

        // Every suggestion at once, a missing comma among them when Grammarly offers one: an insertion, not a replacement.
        var (allError, allText) = await mcp.CallAsync("grammarly_apply", new { text, all = true });
        Assert.False(allError, allText);
        var corrected = JsonDocument.Parse(allText).RootElement.GetProperty("text").GetString()!;
        output.WriteLine($"all applied: {corrected}");
        Assert.StartsWith("I received the package yesterday", corrected);
        Assert.EndsWith("what I wanted.", corrected);
    }
}
