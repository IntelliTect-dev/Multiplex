using System.Text.Json;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>What this client sends Grammarly's checker, and how Grammarly's alerts and scores read back.</summary>
public sealed class GrammarlyProtocolTests
{
    private const string Text = "She dont like the rain becuase its cold.";

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Submit_SendsTheWholeText_AsTheDocumentsFirstRevision_EndingInALineBreak()
    {
        var submit = Parse(GrammarlyProtocol.Submit(Text));

        Assert.Equal("submit_ot", submit.GetProperty("action").GetString());
        Assert.Equal(0, submit.GetProperty("rev").GetInt32());
        Assert.Equal(0, submit.GetProperty("doc_len").GetInt32());
        Assert.Equal(Text + "\n", submit.GetProperty("deltas")[0].GetProperty("ops")[0].GetProperty("insert").GetString());
    }

    [Fact]
    public void Start_AsksForTheFreeChecker_AndWholeSentenceRewrites_WithoutAnAccountOrContainer()
    {
        var start = Parse(GrammarlyProtocol.Start("doc-1"));

        Assert.Equal("start", start.GetProperty("action").GetString());
        Assert.Equal("doc-1", start.GetProperty("docid").GetString());
        Assert.Equal("funnel", start.GetProperty("client").GetString());
        Assert.Contains("full_sentence_rewrite_card", start.GetProperty("clientSupports").EnumerateArray().Select(s => s.GetString()));
        Assert.False(start.TryGetProperty("containerId", out _));
    }

    [Fact]
    public void Correction_ReadsAnAlert_IntoPlainText_WithAnIdForEachReplacement()
    {
        var alert = Parse(FakeGrammarly.Alert(7, Text, "its", ["it's", "it is"], category: "Confused", group: "Grammar",
            minicardTitle: "Use the right word", explanation: "<p>Use <b>it&#8217;s</b> &amp; not <i>its</i> here.\n"));

        var correction = GrammarlyProtocol.Correction(alert, Text)!;

        Assert.Equal(Text.IndexOf("its", StringComparison.Ordinal), correction.Begin);
        Assert.Equal("its", correction.Original);
        Assert.Equal("it's", correction.Replacement);
        Assert.Equal("it is", Assert.Single(correction.Alternatives).Replacement);
        Assert.Equal("Use the right word", correction.Title);
        Assert.Equal("Use it’s & not its here.", correction.Explanation);
        Assert.Equal("Confused", correction.Category);
        Assert.Equal("Grammar", correction.Group);
        Assert.Equal("Correctness", correction.Outcome);
        Assert.False(correction.Premium);
        Assert.False(correction.FullSentenceRewrite);
        Assert.Equal("She dont like the rain becuase it is cold.", GrammarlyEdits.Apply(Text, [correction.Alternatives[0].Id]).Text);
    }

    [Fact]
    public void Correction_MarksAWholeSentenceRewrite_AndAPaidSuggestion()
    {
        var alert = Parse(FakeGrammarly.Alert(8, Text, Text, ["She doesn't like the rain because it's cold."], free: false, fullSentence: true));

        var correction = GrammarlyProtocol.Correction(alert, Text)!;

        Assert.True(correction.FullSentenceRewrite);
        Assert.True(correction.Premium);
    }

    [Fact]
    public void Correction_WithNoReplacement_HasNoId()
    {
        var correction = GrammarlyProtocol.Correction(Parse(FakeGrammarly.Alert(9, Text, "rain", [])), Text)!;

        Assert.Null(correction.Id);
        Assert.Null(correction.Replacement);
    }

    [Fact]
    public void Correction_ForAMissingComma_InsertsTheComma_WhereGrammarlysOperationsPutIt_NotOverTheUnderlinedWord()
    {
        const string text = "I came home late and it was dark.";
        var alert = Parse(FakeGrammarly.MissingMark(3, text, "and", ","));

        var correction = GrammarlyProtocol.Correction(alert, text)!;

        Assert.Equal(text.IndexOf(" and", StringComparison.Ordinal), correction.Begin);
        Assert.Equal(correction.Begin, correction.End);
        Assert.Equal("", correction.Original);
        Assert.Equal(",", correction.Replacement);
        Assert.Equal("I came home late, and it was dark.", GrammarlyEdits.Apply(text, [correction.Id!]).Text);
    }

    [Fact]
    public void Correction_ForAWholeSentenceRewrite_SpansTheFirstChangeToTheLast_KeepingWhatIsBetween()
    {
        const string text = "Its cold, irregardless of the sun.";
        var alert = Parse("""
            {"action":"alert","id":4,"begin":0,"end":34,"highlightBegin":0,"highlightEnd":34,"free":false,
             "replacements":["It's cold, regardless of the sun."],"extra_properties":{"full_sentence_rewrite":"true"},
             "transformJson":{"context":{"s":0,"e":34},"alternatives":[{"ops":[
               {"delete":3},{"insert":"It's"},{"retain":7},{"delete":12},{"insert":"regardless"},{"retain":12}]}]}}
            """);

        var correction = GrammarlyProtocol.Correction(alert, text)!;

        Assert.Equal(0, correction.Begin);
        Assert.Equal(22, correction.End);
        Assert.Equal("It's cold, regardless", correction.Replacement);
        Assert.Equal("It's cold, regardless of the sun.", GrammarlyEdits.Apply(text, [correction.Id!]).Text);
    }

    [Fact]
    public void Correction_WithoutOperations_ReplacesBeginToEnd()
    {
        var alert = Parse(FakeGrammarly.Alert(5, Text, "becuase", ["because"], withOperations: false));

        var correction = GrammarlyProtocol.Correction(alert, Text)!;

        Assert.Equal("becuase", correction.Original);
        Assert.Equal("She dont like the rain because its cold.", GrammarlyEdits.Apply(Text, [correction.Id!]).Text);
    }

    [Theory]
    [InlineData("""[{"retain":99},{"insert":"x"}]""")]
    [InlineData("""[{"retain":2},{"delete":-1}]""")]
    [InlineData("""[{"retain":2}]""")]
    [InlineData("""[{"bogus":1}]""")]
    public void Correction_WithOperationsThatDoNotFitTheText_FallsBackToBeginToEnd(string ops)
    {
        var alert = Parse($$$"""
            {"action":"alert","id":6,"begin":4,"end":8,"replacements":["does not"],
             "transformJson":{"context":{"s":0,"e":8},"alternatives":[{"ops":{{{ops}}}}]}}
            """);

        var correction = GrammarlyProtocol.Correction(alert, Text)!;

        Assert.Equal("dont", correction.Original);
        Assert.Equal("does not", correction.Replacement);
    }

    [Fact]
    public void Correction_OutsideTheText_IsDropped()
    {
        var alert = Parse(FakeGrammarly.Alert(9, Text + " More text.", "More", ["Much more"]));

        Assert.Null(GrammarlyProtocol.Correction(alert, Text));
    }

    [Fact]
    public void Finished_ReadsTheScores_AndLeavesOutAScoreForTextTooShortToScore()
    {
        var scored = GrammarlyProtocol.Finished(Parse(FakeGrammarly.Finished(78, premium: 3, correctness: 0.68)));
        var tooShort = GrammarlyProtocol.Finished(Parse(FakeGrammarly.Finished(-1)));

        Assert.Equal(78, scored.Overall);
        Assert.Equal(3, scored.HiddenPremium);
        Assert.Equal(0.68, scored.ByOutcome!["Correctness"]);
        Assert.False(scored.ByOutcome.ContainsKey("GeneralScore"));
        Assert.Null(tooShort.Overall);
        Assert.Null(tooShort.ByOutcome);
    }
}
