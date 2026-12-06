using System.Net;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>
/// A 403 that renewing cannot explain is a block: every check pauses. Its own host, because the pause outlasts the
/// test. Every cookie here is invented.
/// </summary>
public sealed class GrammarlyProBlockTests(GrammarlyProBlockTests.BlockApp app) : IClassFixture<GrammarlyProBlockTests.BlockApp>
{
    private const string Member = "grammarly-blocked-user";
    private const string Text = "She dont like the rain.";

    [Fact]
    public async Task A403ThatRenewingCannotExplain_PausesEveryCheck_AndTheNextCallAsksGrammarlyNothing()
    {
        app.Reset();
        var session = new GrammarlyProSession("invented-grauth-1", "invented-csrf-1", Member, null);
        app.Store.Put(Member, session);
        app.Refresher.Next = session.ToSnapshotJson; // the profile is still signed in: the same cookies come back
        app.Grammarly.ConnectRefusals.Enqueue(HttpStatusCode.Forbidden);
        var mcp = app.McpFor(Member);

        var (firstError, first) = await mcp.CallAsync("grammarly_pro_check", new { text = Text });
        var connections = app.Grammarly.Connections.Count;
        var (secondError, second) = await mcp.CallAsync("grammarly_pro_check", new { text = Text });

        Assert.True(firstError);
        Assert.Contains("paused until", first);
        Assert.True(secondError);
        Assert.Contains("paused until", second);
        Assert.Equal(connections, app.Grammarly.Connections.Count);
        Assert.Empty(app.Grammarly.TokenRequests);
    }

    /// <summary>The same host as <see cref="GrammarlyProTests.App"/>, as a fixture of its own.</summary>
    public sealed class BlockApp : GrammarlyProTests.AppBase;
}
