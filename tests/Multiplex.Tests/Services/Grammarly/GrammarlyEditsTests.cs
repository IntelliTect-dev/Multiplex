using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>Applying corrections from their ids alone: where they go, what wins an overlap, and what is refused.</summary>
public sealed class GrammarlyEditsTests
{
    private const string Text = "She dont like the the rain becuase its cold.";

    private static string Id(string span, string replacement, int occurrence = 1)
    {
        var begin = -1;
        for (var i = 0; i < occurrence; i++) begin = Text.IndexOf(span, begin + 1, StringComparison.Ordinal);
        return GrammarlyEdits.MakeId(begin, begin + span.Length, span, replacement);
    }

    [Fact]
    public void Apply_ReplacesEachSpan_WhateverOrderTheIdsComeIn()
    {
        var answer = GrammarlyEdits.Apply(Text, [Id("dont", "doesn't"), Id("becuase", "because"), Id("its", "it's")]);
        var reversed = GrammarlyEdits.Apply(Text, [Id("its", "it's"), Id("becuase", "because"), Id("dont", "doesn't")]);

        Assert.Equal("She doesn't like the the rain because it's cold.", answer.Text);
        Assert.Equal(answer.Text, reversed.Text);
        Assert.Empty(answer.Skipped);
        Assert.Equal(["dont", "becuase", "its"], answer.Applied.Select(a => a.Original));
    }

    [Fact]
    public void Apply_LeavesTheTextAlone_WhenNoIdIsGiven()
    {
        var answer = GrammarlyEdits.Apply(Text, []);

        Assert.Equal(Text, answer.Text);
        Assert.Empty(answer.Applied);
    }

    [Fact]
    public void Apply_ADeletion_RemovesTheRepeatedWord()
    {
        var answer = GrammarlyEdits.Apply(Text, [Id("the ", "", occurrence: 2)]);

        Assert.Equal("She dont like the rain becuase its cold.", answer.Text);
    }

    [Fact]
    public void Apply_WhenTwoCorrectionsOverlap_AppliesTheOneListedFirst_AndSaysWhyTheOtherWasSkipped()
    {
        var wholeClause = Id("rain becuase its", "rain, because it's");
        var oneWord = Id("becuase", "because");

        var answer = GrammarlyEdits.Apply(Text, [oneWord, wholeClause]);

        Assert.Equal("She dont like the the rain because its cold.", answer.Text);
        var skipped = Assert.Single(answer.Skipped);
        Assert.Equal(wholeClause, skipped.Id);
        Assert.Contains("overlaps", skipped.Reason);
    }

    [Fact]
    public void Apply_TwoInsertionsAtTheSamePlace_Clash_ButAnInsertionAtTheEdgeOfAnotherEditDoesNot()
    {
        var at = Text.IndexOf(" becuase", StringComparison.Ordinal);
        var comma = GrammarlyEdits.MakeId(at, at, "", ",");
        var semicolon = GrammarlyEdits.MakeId(at, at, "", ";");
        var rain = Id("rain", "snow");

        var answer = GrammarlyEdits.Apply(Text, [comma, semicolon, rain]);

        Assert.Equal("She dont like the the snow, becuase its cold.", answer.Text);
        Assert.Equal(semicolon, Assert.Single(answer.Skipped).Id);
    }

    [Fact]
    public void Apply_SkipsACorrection_WhoseTextHasChangedSinceTheCheck()
    {
        var id = Id("dont", "doesn't");

        var answer = GrammarlyEdits.Apply("She does not like the the rain becuase its cold.", [id]);

        Assert.Equal("She does not like the the rain becuase its cold.", answer.Text);
        var skipped = Assert.Single(answer.Skipped);
        Assert.Contains("grammarly_check", skipped.Reason);
        Assert.Empty(answer.Applied);
    }

    [Fact]
    public void Apply_SkipsACorrection_PastTheEndOfAShorterText()
    {
        var answer = GrammarlyEdits.Apply("She", [Id("cold", "warm")]);

        Assert.Equal("She", answer.Text);
        Assert.Single(answer.Skipped);
    }

    [Theory]
    [InlineData("not-an-id")]
    [InlineData("g1.%%%")]
    [InlineData("g1.WzFd")] // [1]: the wrong shape
    [InlineData("g1.WyJhIiwxLCJ4IiwiMDAiXQ")] // ["a",1,"x","00"]: not positions
    [InlineData("")]
    public void Apply_SkipsSomethingThatIsNotACorrectionId_AndAppliesTheRest(string id)
    {
        var answer = GrammarlyEdits.Apply(Text, [id, Id("dont", "doesn't")]);

        Assert.Equal("She doesn't like the the rain becuase its cold.", answer.Text);
        Assert.Contains("not a correction id", Assert.Single(answer.Skipped).Reason);
    }

    [Fact]
    public void Apply_TheSameIdTwice_AppliesItOnce()
    {
        var id = Id("dont", "doesn't");

        var answer = GrammarlyEdits.Apply(Text, [id, id]);

        Assert.Equal("She doesn't like the the rain becuase its cold.", answer.Text);
        Assert.Single(answer.Applied);
        Assert.Empty(answer.Skipped);
    }

    [Fact]
    public void Apply_CountsPositionsAsDotNetAndJavaScriptDo_ForTextBeyondTheBasicPlane()
    {
        const string text = "Rain 🌧 becuase cold";
        var begin = text.IndexOf("becuase", StringComparison.Ordinal);
        var id = GrammarlyEdits.MakeId(begin, begin + 7, "becuase", "because");

        Assert.Equal("Rain 🌧 because cold", GrammarlyEdits.Apply(text, [id]).Text);
    }
}
