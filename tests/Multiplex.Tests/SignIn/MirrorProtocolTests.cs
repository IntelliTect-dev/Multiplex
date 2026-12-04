using System.Text;
using Multiplex.Server.SignIn;

namespace Multiplex.Tests.SignIn;

public sealed class MirrorProtocolTests
{
    private static MirrorInput? Parse(string json) => MirrorProtocol.Parse(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Parses_each_input_kind()
    {
        Assert.Equal(new TapInput(0.25, 0.5), Parse("""{"t":"tap","x":0.25,"y":0.5}"""));
        Assert.Equal(new ScrollInput(0.5, 0.5, 0, 0.3), Parse("""{"t":"scroll","x":0.5,"y":0.5,"dy":0.3}"""));
        Assert.Equal(new TextInput("hello"), Parse("""{"t":"text","v":"hello"}"""));
        Assert.Equal(new KeyInput("Enter"), Parse("""{"t":"key","k":"Enter"}"""));
        Assert.IsType<BackInput>(Parse("""{"t":"back"}"""));
        Assert.IsType<ReloadInput>(Parse("""{"t":"reload"}"""));
        Assert.Equal(new ViewportInput(390, 600), Parse("""{"t":"viewport","w":390,"h":600}"""));
        Assert.Equal(new FocusInput("k3x9-1", 2), Parse("""{"t":"focus","id":"k3x9-1","e":2}"""));
        // A phone that says nothing of what it has heard has heard of no box emptied.
        Assert.Equal(new FocusInput("k3x9-1", 0), Parse("""{"t":"focus","id":"k3x9-1"}"""));
        Assert.Equal(new ValueInput("tester@example.test"), Parse("""{"t":"value","v":"tester@example.test"}"""));
        Assert.IsType<BlurInput>(Parse("""{"t":"blur"}"""));
        Assert.IsType<PingInput>(Parse("""{"t":"ping"}"""));
    }

    [Fact]
    public void A_box_emptied_on_the_phone_is_a_value_too()
    {
        // The phone sends its box's whole text; deleting everything in it must reach the page.
        Assert.Equal(new ValueInput(""), Parse("""{"t":"value","v":""}"""));
        Assert.Equal(new ValueInput("ab"), Parse("""{"t":"value","v":"a\nb"}"""));
        Assert.Equal(new ValueInput(new string('a', MirrorProtocol.MaxTextLength)),
            Parse($$"""{"t":"value","v":"{{new string('a', MirrorProtocol.MaxTextLength)}}"}"""));
        Assert.Null(Parse($$"""{"t":"value","v":"{{new string('a', MirrorProtocol.MaxTextLength + 1)}}"}"""));
    }

    [Theory]
    [InlineData("""{"t":"focus","g":1,"i":0}""")]                                   // a place in a list: not a box
    [InlineData("""{"t":"focus","id":""}""")]
    [InlineData("""{"t":"focus","id":5}""")]
    [InlineData("""{"t":"focus","id":"k3x9-123456789012345678901234567890123456"}""")]    // longer than any box id
    [InlineData("""{"t":"focus","id":"k3x9-1","e":-1}""")]
    [InlineData("""{"t":"focus","id":"k3x9-1","e":"1"}""")]
    [InlineData("""{"t":"focus"}""")]
    [InlineData("""{"t":"value","v":5}""")]
    [InlineData("""{"t":"value"}""")]
    public void Rejects_a_focus_or_value_that_names_nothing(string json)
    {
        Assert.Null(Parse(json));
    }

    [Fact]
    public void Tells_the_phone_the_boxes_without_a_password_value()
    {
        var fields = MirrorProtocol.Fields(
        [
            new PhoneField { Id = "k3x9-1", I = 0, X = 0.1, Y = 0.2, W = 0.8, H = 0.05, K = "username", T = "email", Ac = "username", V = "me@example.test", N = 15, Ml = 512, L = "Email" },
            new PhoneField { Id = "k3x9-2", I = 1, X = 0.1, Y = 0.3, W = 0.8, H = 0.05, K = "password", T = "password", Ac = "current-password", N = 8, Ml = 512, L = "Password" },
        ], focusedKind: "password");

        using var doc = System.Text.Json.JsonDocument.Parse(fields);
        var root = doc.RootElement;
        Assert.Equal("fields", root.GetProperty("t").GetString());
        Assert.False(root.TryGetProperty("g", out _));
        Assert.Equal("password", root.GetProperty("fk").GetString());
        var boxes = root.GetProperty("f").EnumerateArray().ToArray();
        Assert.Equal(("k3x9-1", "k3x9-2"), (boxes[0].GetProperty("id").GetString(), boxes[1].GetProperty("id").GetString()));
        Assert.Equal("me@example.test", boxes[0].GetProperty("v").GetString());
        Assert.False(boxes[1].TryGetProperty("v", out _));
        Assert.False(boxes[1].TryGetProperty("im", out _));
        Assert.Equal(8, boxes[1].GetProperty("n").GetInt32());

        Assert.Equal("""{"t":"pong"}""", MirrorProtocol.Pong());
        using var lost = System.Text.Json.JsonDocument.Parse(MirrorProtocol.Lost());
        Assert.Equal("lost", lost.RootElement.GetProperty("t").GetString());
        Assert.False(string.IsNullOrWhiteSpace(lost.RootElement.GetProperty("msg").GetString()));
    }

    [Fact]
    public void Tells_the_phone_which_box_the_page_emptied()
    {
        using var emptied = System.Text.Json.JsonDocument.Parse(MirrorProtocol.Emptied("k3x9-2", 3));

        var root = emptied.RootElement;
        Assert.Equal(("emptied", "k3x9-2", 3), (root.GetProperty("t").GetString(), root.GetProperty("id").GetString(), root.GetProperty("n").GetInt32()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("msg").GetString()));
    }

    [Theory]
    [InlineData("""{"t":"tap","x":1.5,"y":0.5}""")]       // outside the frame
    [InlineData("""{"t":"tap","x":"0.5","y":0.5}""")]     // not a number
    [InlineData("""{"t":"key","k":"F12"}""")]             // not an allowed key
    [InlineData("""{"t":"key","k":"Control+w"}""")]
    [InlineData("""{"t":"text","v":""}""")]
    [InlineData("""{"t":"navigate","url":"https://evil.example"}""")]
    [InlineData("""{"t":"eval","js":"alert(1)"}""")]
    [InlineData("not json")]
    [InlineData("[]")]
    // Half a surrogate pair is not text: it cannot be typed, and must not break the connection.
    [InlineData("""{"t":"value","v":"a\ud800"}""")]
    [InlineData("""{"t":"text","v":"\udc00b"}""")]
    public void Rejects_anything_else(string json)
    {
        Assert.Null(Parse(json));
    }

    [Fact]
    public void Text_drops_line_breaks_tabs_and_other_control_characters()
    {
        // Replayed as key presses, a line break or a tab would press Enter or Tab part-way through the text.
        Assert.Equal(new TextInput("abc"), Parse("""{"t":"text","v":"a\nb\r\tc"}"""));
        Assert.Equal(new TextInput("pässwörd-€-😀"), Parse("""{"t":"text","v":"pässwörd-€-😀"}"""));
        Assert.Null(Parse("""{"t":"text","v":"\n\t"}"""));
    }

    [Fact]
    public void Rejects_overlong_text_and_clamps_scrolls()
    {
        Assert.Null(Parse($$"""{"t":"text","v":"{{new string('a', MirrorProtocol.MaxTextLength + 1)}}"}"""));
        Assert.Equal(new ScrollInput(0, 0, 0, 2), Parse("""{"t":"scroll","x":0,"y":0,"dy":99}"""));
    }
}
