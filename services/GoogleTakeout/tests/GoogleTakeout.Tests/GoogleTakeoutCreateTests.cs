using System.Text.Json;
using Multiplex.Hosting;
using Multiplex.Sites.Google.Web;
using Xunit;

namespace Multiplex.Sites.GoogleTakeout.Tests;

public sealed class GoogleTakeoutCreateTests
{
    private static readonly object[] s_tasks = ["tasks"];

    /// <summary>The form with which Takeout's page starts an export, as recorded, with a made-up bot-check token.</summary>
    private static string Form(object[]? products = null, object? type = null, object? destination = null, object? bytes = null,
        string rpc = "U5lrKc", string kind = "ac.t.st", object?[]? rest = null, object? extra = null,
        object? second = null, object? fourth = null, bool longer = false) =>
        BatchExecute.Body(rpc, JsonSerializer.Serialize(new object?[]
        {
            kind,
            new[] { products ?? [s_tasks], type ?? "ZIP", second, destination ?? 5, fourth, bytes ?? 53687091200 }.Concat(rest ?? [1, null, 1, null, "0"]).ToArray(),
            extra,
            "fake-bot-check-token",
        }.Concat(longer ? [1] : Array.Empty<object?>())), "fake-at");

    private static TakeoutExportRequest Asked(params string[] ids) => TakeoutExportRequest.Of(ids.Length == 0 ? ["tasks"] : ids, 50);

    [Fact]
    public void The_request_the_person_confirmed_may_leave()
    {
        Assert.True(GoogleTakeoutCreate.IsWhatWasAsked(Form(), Asked()));
        Assert.True(GoogleTakeoutCreate.IsWhatWasAsked(Form([new object[] { "tasks" }, new object[] { "photos" }]), Asked("photos", "tasks")));
    }

    public static TheoryData<string, string?> Others() => new()
    {
        { "another product", Form([new object[] { "photos" }]) },
        { "one product more", Form([new object[] { "tasks" }, new object[] { "photos" }]) },
        { "no product", Form([]) },
        { "only a part of the product", Form([new object?[] { "tasks", null, new object[] { "one-list" } }]) },
        { "another format", Form([new object[] { "tasks", new object[] { new object?[] { "ac.t.c.ec", "text", null, "application/json" } } }]) },
        { "another number in an unknown position", Form(rest: [6, null, 1, null, "0"]) },
        { "only new and updated items", Form(rest: [1, null, 2, null, "0"]) },
        { "an option more", Form(rest: [1, null, 1, null, "0", 1]) },
        { "a value in the third position", Form(second: "x") },
        { "a value in the fifth position", Form(fourth: "x") },
        { "something after the token", Form(longer: true) },
        { "something beside the options", Form(extra: "x") },
        { "Drive instead of a link", Form(destination: 1) },
        { "no destination", Form(destination: "") },
        { "another file size", Form(bytes: 2147483648) },
        { "another file type", Form(type: "TGZ") },
        { "a schedule", Form(rpc: "hrIifb") },
        { "another kind of request", Form(kind: "ac.t.other") },
        { "two calls in one request", BatchExecute.Body([new BatchRpc("U5lrKc", "[]"), new BatchRpc("U5lrKc", "[]")], "fake-at") },
        { "text that is no request", "f.req=nonsense" },
        { "no body", null },
    };

    [Theory]
    [MemberData(nameof(Others))]
    public void Any_other_request_may_not(string what, string? form) =>
        Assert.False(GoogleTakeoutCreate.IsWhatWasAsked(form, Asked()), what);

    [Theory]
    [InlineData("?rpcids=U5lrKc", "", true, false)]
    [InlineData("?rpcids=hrIifb&rt=c", "", true, false)]
    [InlineData("?rpcids=newId1", "f.req=%5B%5B%5B%22newId1%22%2C%22%5B%5C%22ac.t.st%5C%22", true, false)]
    [InlineData("?rpcids=jODH4c", "f.req=[[[\"jODH4c\",\"[]\"]]]", false, true)]
    [InlineData("?rpcids=RN3tcc%2CzKAP2e", "f.req=[[[\"RN3tcc\",\"[]\"],[\"zKAP2e\",\"[]\"]]]", false, true)]
    [InlineData("?rpcids=jODH4c", "f.req=[[[\"newId1\",\"[]\"]]]", false, false)]
    [InlineData("?rpcids=jODH4c", "f.req=[[]]", false, false)]
    [InlineData("?rpcids=jODH4c", "f.req=no-json", false, false)]
    [InlineData("?rpcids=jODH4c", "", false, false)]
    [InlineData("?rpcids=jODH4c,newId1", "f.req=[[[\"jODH4c\",\"[]\"]]]", false, false)]
    [InlineData("?rt=c", "", false, false)]
    public void A_call_that_can_start_an_export_is_told_from_a_read(string query, string form, bool mayStart, bool knownRead)
    {
        var url = "https://takeout.google.com/_/TakeoutUi/data/batchexecute" + query;

        Assert.Equal((mayStart, knownRead), (GoogleTakeoutCreate.MayStart(url, form), GoogleTakeoutCreate.IsKnownRead(url, form)));
    }

    [Fact]
    public async Task Googles_answer_names_the_export_it_started()
    {
        var started = FakeGoogleTakeout.Export(FakeGoogleTakeout.Running, progress: 0, running: true, finished: null, bytes: 0);
        var body = await FakeGoogleTakeout.Answer("U5lrKc", JsonSerializer.Serialize(new object[] { "ac.t.star", started })).Content.ReadAsStringAsync();

        var export = GoogleTakeoutCreate.ParseAnswer(body, FakeGoogleTakeout.Made);

        Assert.Equal((FakeGoogleTakeout.Running, TakeoutExportStatus.InProgress), (export.ExportId, export.Status));
    }

    [Fact]
    public async Task A_refusal_or_another_answer_is_not_an_export()
    {
        var refused = await FakeGoogleTakeout.Answer("U5lrKc", null).Content.ReadAsStringAsync();
        var other = await FakeGoogleTakeout.Answer("U5lrKc", """["ac.t.other"]""").Content.ReadAsStringAsync();

        Assert.Throws<SiteRpcException>(() => GoogleTakeoutCreate.ParseAnswer(refused, FakeGoogleTakeout.Made));
        Assert.Throws<SiteLayoutChangedException>(() => GoogleTakeoutCreate.ParseAnswer(other, FakeGoogleTakeout.Made));
    }

    [Fact]
    public void The_products_are_kept_once_sorted_and_in_lower_case() =>
        Assert.Equal(["photos", "tasks"], TakeoutExportRequest.Of([" Tasks", "photos", "tasks"], 2).ProductIds);

    [Theory]
    [InlineData(null, 50, "Name each product")]
    [InlineData("", 50, "not a product id")]
    [InlineData("tasks/../x", 50, "not a product id")]
    [InlineData("tasks,photos", 50, "not a product id")]
    [InlineData("tasks", 3, "1, 2, 4, 10, 50 GB")]
    public void An_input_Takeout_does_not_have_is_refused(string? id, int gb, string said) =>
        Assert.Contains(said, Assert.Throws<GoogleTakeoutInputException>(() => TakeoutExportRequest.Of(id is null ? [] : [id], gb)).Message);
}
