using System.Text.Json;
using ModelContextProtocol.Protocol;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>
/// #326: a skip reason that tells the assistant to check again names the check tool of the connector it came from.
/// The Pro connector has no grammarly_check, only grammarly_pro_check.
/// </summary>
public sealed class GrammarlySkipReasonToolTests
{
    private const string Text = "She dont like the rain.";
    private static readonly string s_changed = GrammarlyEdits.MakeId(4, 8, "dont", "doesn't");

    public static TheoryData<string> BadIds => new() { "not-an-id", s_changed };

    [Theory]
    [MemberData(nameof(BadIds))]
    public async Task Under_the_Pro_connector_a_skip_reason_names_grammarly_pro_check(string id)
    {
        var result = await GrammarlyProTools.Apply(null!, null!, null!, null!, "She does not like the rain.", [id]);

        var reason = SingleSkipReason(result);
        Assert.Contains("grammarly_pro_check", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("grammarly_check", reason, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(BadIds))]
    public async Task Under_the_guest_connector_a_skip_reason_names_grammarly_check(string id)
    {
        var result = await GrammarlyTools.Apply(null!, "She does not like the rain.", [id]);

        var reason = SingleSkipReason(result);
        Assert.Contains("grammarly_check", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("grammarly_pro_check", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pro_apply_all_skips_name_grammarly_pro_check()
    {
        // A check of a text that has since changed under the correction: the id's fingerprint no longer matches.
        var check = new GrammarlyCheckAnswer("signed-in",
            [new GrammarlyCorrection(s_changed, 4, 8, "dont", "doesn't", [], false, "Verb form", "", "", "", null, false)],
            null, null, 0, null);

        var answer = await GrammarlyClient.ApplyAllAsync("She does not like the rain.", Task.FromResult(check), GrammarlyEdits.ProCheckTool);

        Assert.Contains("grammarly_pro_check", Assert.Single(answer.Skipped).Reason, StringComparison.Ordinal);
    }

    private static string SingleSkipReason(CallToolResult result)
    {
        var json = ((TextContentBlock)Assert.Single(result.Content)).Text;
        using var doc = JsonDocument.Parse(json);
        var skipped = doc.RootElement.EnumerateObject()
            .First(p => p.Name.Equals("skipped", StringComparison.OrdinalIgnoreCase)).Value;
        var only = Assert.Single(skipped.EnumerateArray());
        return only.EnumerateObject().First(p => p.Name.Equals("reason", StringComparison.OrdinalIgnoreCase)).Value.GetString()!;
    }
}
