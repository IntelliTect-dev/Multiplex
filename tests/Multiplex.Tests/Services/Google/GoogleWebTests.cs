using System.Text.Json;
using Multiplex.Hosting;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Tests.Services.Google;

public class GoogleWebTests
{
    private const string Site = "Google Test";

    private static string FReq(string body) =>
        Uri.UnescapeDataString(body.Split('&')[0]["f.req=".Length..]);

    [Fact]
    public void Body_ForOneRpc_UsesTheGenericIndex_AndCarriesAt()
    {
        var body = BatchExecute.Body("EzkLib", "[null,\"a\"]", at: "AT:123");

        Assert.Equal("[[[\"EzkLib\",\"[null,\\u0022a\\u0022]\",null,\"generic\"]]]", FReq(body));
        Assert.EndsWith("&at=AT%3A123", body);
    }

    [Fact]
    public void Body_ForABatch_NumbersEachRpc_AndLeavesOutAtWhenNotGiven()
    {
        var body = BatchExecute.Body([new BatchRpc("VrseUb", "[1]"), new BatchRpc("fDcn4b", "[2]")]);

        using var freq = JsonDocument.Parse(FReq(body));
        var calls = freq.RootElement[0];
        Assert.Equal(2, calls.GetArrayLength());
        Assert.Equal("VrseUb", calls[0][0].GetString());
        Assert.Equal("1", calls[0][3].GetString());
        Assert.Equal("fDcn4b", calls[1][0].GetString());
        Assert.Equal("2", calls[1][3].GetString());
        Assert.DoesNotContain("&at=", body);
    }

    [Fact]
    public void Body_NeedsAtLeastOneRpc() =>
        Assert.Throws<ArgumentException>(() => BatchExecute.Body([]));

    private const string Answer =
        ")]}'\n\n" +
        "112\n" +
        "[[\"wrb.fr\",\"VrseUb\",\"[[\\\"key\\\",42]]\",null,null,null,\"1\"],[\"wrb.fr\",\"fDcn4b\",null,null,null,[3],\"2\"]]\n" +
        "25\n" +
        "[[\"e\",4,null,null,250]]\n";

    [Fact]
    public void Frames_ReadsEveryWrbFrame_WithItsIndex_AndAnErrorFramesCode()
    {
        var frames = BatchExecute.Frames(Answer, Site);

        Assert.Equal(
            [new BatchFrame("VrseUb", "[[\"key\",42]]", "1", null), new BatchFrame("fDcn4b", null, "2", 3)],
            frames);
    }

    [Fact]
    public void Payload_ParsesTheAnswerOfTheNamedRpc()
    {
        using var payload = BatchExecute.Payload(Answer, "VrseUb", Site);

        Assert.Equal("key", payload.RootElement.Str(0, 0));
        Assert.Equal(42, payload.RootElement.Int(0, 1));
    }

    [Fact]
    public void Payload_OfAnErrorFrame_IsARefusal_NotALayoutChange()
    {
        var e = Assert.Throws<SiteRpcException>(() => BatchExecute.Payload(Answer, "fDcn4b", Site));

        Assert.Equal(("fDcn4b", 3, Site), (e.RpcId, e.ErrorCode, e.Site));
    }

    [Fact]
    public void Payload_OfAnRpcNotInTheAnswer_IsALayoutChange() =>
        Assert.Throws<SiteLayoutChangedException>(() => BatchExecute.Payload(Answer, "E1Cajb", Site));

    [Theory]
    [InlineData("<html>Sign in</html>")]
    [InlineData("")]
    public void Frames_WithoutTheGuard_IsALayoutChange(string body) =>
        Assert.Throws<SiteLayoutChangedException>(() => BatchExecute.Frames(body, Site));

    [Fact]
    public void Frames_WithAFrameLineThatIsNotJson_IsALayoutChange() =>
        Assert.Throws<SiteLayoutChangedException>(() => BatchExecute.Frames(")]}'\n[[\"wrb.fr\",", Site));

    [Fact]
    public void Unguard_ParsesTheJsonAfterTheGuard()
    {
        using var json = BatchExecute.Unguard(")]}'\n[1,[\"x\"]]", Site);

        Assert.Equal("x", json.RootElement.Str(1, 0));
    }

    [Fact]
    public void PageTokens_ReadsAtFSidAndBl_FromWizGlobalData()
    {
        const string html = "<script>window.WIZ_global_data = {\"FdrFJe\":\"-1234567890123456789\",\"SNlM0e\":\"AbCdEfGh:1700000000000\",\"cfb2h\":\"boq_photosuiserver_20261210.03_p0\"};</script>";

        Assert.Equal(new PageTokens("AbCdEfGh:1700000000000", "-1234567890123456789", "boq_photosuiserver_20261210.03_p0"), PageTokens.Read(html));
    }

    [Fact]
    public void PageTokens_OnASignedOutPage_AreNull() =>
        Assert.Equal(new PageTokens(null, null, null), PageTokens.Read("<html>no tokens</html>"));

    [Fact]
    public void Positional_ReadsLongs_AndTreatsMissingOrWrongKindsAsNull()
    {
        using var doc = JsonDocument.Parse("[1733900000000,\"s\",null,[2.5]]");
        var root = doc.RootElement;

        Assert.Equal(1733900000000, root.Long(0));
        Assert.Null(root.Int(0)); // does not fit in 32 bits
        Assert.Null(root.Long(1));
        Assert.Null(root.Str(2));
        Assert.Equal(2.5, root.Double(3, 0));
        Assert.Null(root.At(9));
        Assert.Single(root.Items(3));
    }
}
