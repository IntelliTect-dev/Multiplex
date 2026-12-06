using PuppeteerSharp;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>How the Grammarly Pro sign-in reads a browser: which page is signed in, which account, and what is kept.</summary>
public sealed class GrammarlyProSignInTests
{
    [Fact]
    public void Account_IsTheUsersId_WithTheirNameAndEmail()
    {
        var account = GrammarlyProSignInDefinition.Account(
            """{"id":"123456","name":"Pat Example","email":"pat@example.invalid","anonymous":false,"free":false}""")!;

        Assert.Equal("grammarly-pro", account.Site);
        Assert.Equal("123456", account.AccountId);
        Assert.Equal("Pat Example", account.DisplayName);
        Assert.Equal(["pat@example.invalid"], account.Emails);
    }

    [Fact]
    public void Account_AcceptsANumericId() =>
        Assert.Equal("123456", GrammarlyProSignInDefinition.Account("""{"id":123456,"anonymous":false}""")!.AccountId);

    [Theory]
    [InlineData("https://id.superhuman.com/signin", true, true)]
    [InlineData("https://id.superhuman.com/signin", false, false)]
    [InlineData("https://app.grammarly.com/", true, false)]
    public void SignedOut_NeedsTheSignInFormShown_NotJustTheAddress(string url, bool formShown, bool signedOut) =>
        Assert.Equal(signedOut, GrammarlyProSignInDefinition.IsSignedOut(url, formShown));

    [Theory]
    [InlineData("""{"id":"123456","anonymous":true}""")]
    [InlineData("""{"id":"123456"}""")]
    [InlineData("""{"id":"","anonymous":false}""")]
    [InlineData("""[1]""")]
    [InlineData("not json")]
    [InlineData(null)]
    public void Account_IsNone_ForAGuestOrAnAnswerThatNamesNoOne(string? json) =>
        Assert.Null(GrammarlyProSignInDefinition.Account(json));

    [Theory]
    [InlineData("https://id.superhuman.com/signin", true)]
    [InlineData("https://www.grammarly.com/signin/", true)]
    [InlineData("https://app.grammarly.com/", false)]
    [InlineData("https://id.superhuman.com/mediator/callback/grammarly", false)]
    [InlineData("https://www.grammarly.com/blocked", false)]
    [InlineData("not a url", false)]
    public void OnlyASignInPage_CountsAsSignedOut(string url, bool signedOut) =>
        Assert.Equal(signedOut, GrammarlyProSignInDefinition.IsSignInPage(url));

    [Theory]
    [InlineData("https://app.grammarly.com/ddocs/1", true)]
    [InlineData("http://app.grammarly.com/", false)]
    [InlineData("https://id.superhuman.com/signin", false)]
    public void OnlyTheEditor_IsAskedWhoIsSignedIn(string url, bool editor) =>
        Assert.Equal(editor, GrammarlyProSignInDefinition.IsEditorPage(url));

    [Fact]
    public void FromTheBrowsersCookies_OnlyTheTwoTheCheckerNeedsAreKept()
    {
        var jar = new[]
        {
            new CookieParam { Name = "grauth", Value = "invented-grauth" },
            new CookieParam { Name = "csrf-token", Value = "invented-csrf" },
            new CookieParam { Name = "gnar_containerId", Value = "invented-container" },
        };

        var session = GrammarlyProSignInDefinition.SessionOf(jar, "123456")!;

        Assert.Equal("grauth=invented-grauth; csrf-token=invented-csrf", session.CookieHeader);
        Assert.DoesNotContain("container", session.ToSnapshotJson());
        Assert.Null(GrammarlyProSignInDefinition.SessionOf(jar.Skip(1), "123456"));
    }

    [Fact]
    public void ASnapshot_ReadsBack_AndNeverPrintsACookie()
    {
        var session = new GrammarlyProSession("invented-grauth", "invented-csrf", "123456", DateTimeOffset.UnixEpoch);

        var read = GrammarlyProSession.TryFromSnapshotJson(session.ToSnapshotJson(), out var error);

        Assert.Equal(session, read);
        Assert.Null(error);
        Assert.DoesNotContain("invented", session.ToString());
    }

    [Theory]
    [InlineData("""{"grauth":"a","csrf_token":"b"}""")]
    [InlineData("""{"grauth":"a; other=1","csrf_token":"b","account_id":"1"}""")]
    [InlineData("""{"grauth":"a","csrf_token":"b\r\nX: y","account_id":"1"}""")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("")]
    public void ASnapshotMissingAPart_OrWithACookieThatCouldBreakTheHeader_IsRefused(string json)
    {
        Assert.Null(GrammarlyProSession.TryFromSnapshotJson(json, out var error));
        Assert.NotNull(error);
        Assert.DoesNotContain("other=1", error);
    }
}
