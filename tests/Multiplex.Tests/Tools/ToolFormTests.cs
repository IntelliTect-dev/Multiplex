using System.Text.Json;
using Microsoft.Extensions.Primitives;
using Multiplex.Web.Tools;

namespace Multiplex.Tests.Tools;

/// <summary>The tools page's form comes from a tool's input schema, and the posted form goes back as its arguments (#410).</summary>
public class ToolFormTests
{
    private static IReadOnlyList<ToolField> Fields(string schema) => ToolForm.FieldsOf(JsonDocument.Parse(schema).RootElement);

    private static (Dictionary<string, JsonElement> Arguments, IReadOnlyList<string> Errors) Read(string schema, params (string Name, string Value)[] posted) =>
        ToolForm.Read(Fields(schema), name => new StringValues([.. posted.Where(p => p.Name == name).Select(p => p.Value)]));

    [Fact]
    public void A_nullable_type_is_asked_for_as_its_own_type_and_a_null_enum_value_is_not_offered()
    {
        var fields = Fields("""
            {"type":"object","properties":{
              "when":{"type":["string","null"]},
              "mode":{"type":["string","null"],"enum":["fast","slow",null]}}}
            """);

        Assert.Equal(ToolFieldKind.Text, fields[0].Kind);
        Assert.Equal(ToolFieldKind.Choice, fields[1].Kind);
        Assert.Equal(["fast", "slow"], fields[1].Options);
    }

    [Fact]
    public void The_schemas_default_fills_the_field()
    {
        var fields = Fields("""{"type":"object","properties":{"n":{"type":"integer","default":30},"s":{"type":"string","default":"x"}}}""");

        Assert.Equal("30", fields[0].Default);
        Assert.Equal("x", fields[1].Default);
    }

    [Fact]
    public void A_field_left_empty_is_not_sent_so_the_tool_uses_its_own_default()
    {
        var (arguments, errors) = Read("""{"type":"object","properties":{"n":{"type":"integer"},"s":{"type":"string"}}}""", ("arg.n", ""));

        Assert.Empty(errors);
        Assert.Empty(arguments);
    }

    [Theory]
    [InlineData("""{"type":"integer"}""", "1.5", "n must be a whole number.")]
    [InlineData("""{"type":"number"}""", "lots", "n must be a number.")]
    [InlineData("""{"type":"object"}""", "{not json", "n must be JSON.")]
    [InlineData("""{"type":"string","enum":["a","b"]}""", "c", "n must be one of: a, b.")]
    public void A_value_the_schema_does_not_allow_is_an_error(string property, string value, string error)
    {
        var (arguments, errors) = Read("""{"type":"object","properties":{"n":""" + property + "}}", ("arg.n", value));

        Assert.Equal([error], errors);
        Assert.Empty(arguments);
    }

    [Fact]
    public void A_required_check_box_left_unticked_is_sent_as_false()
    {
        var (arguments, errors) = Read("""{"type":"object","properties":{"b":{"type":"boolean"}},"required":["b"]}""");

        Assert.Empty(errors);
        Assert.False(arguments["b"].GetBoolean());
    }

    [Fact]
    public void A_choice_of_numbers_is_sent_as_numbers()
    {
        var (arguments, _) = Read("""{"type":"object","properties":{"n":{"type":"integer","enum":[1,2,3]}}}""", ("arg.n", "2"));

        Assert.Equal(JsonValueKind.Number, arguments["n"].ValueKind);
        Assert.Equal(2, arguments["n"].GetInt32());
    }
}
