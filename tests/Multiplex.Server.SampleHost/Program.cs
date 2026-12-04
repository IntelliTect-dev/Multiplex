using System.Net;
using Multiplex.Hosting;
using Multiplex.Server;
using Multiplex.Server.Identity;
using Multiplex.Server.SignIn;
using Multiplex.Server.SampleHost;

var builder = WebApplication.CreateBuilder(args);

// The server, and the one service it serves at /sample/mcp: connecting it signs in to the sample site.
builder.AddMultiplexServer()
    .AddService(new MultiplexService("sample", "Sample", "https://www.example.com/") { SignIn = typeof(SampleSignIn) },
        typeof(SampleTools));

var app = builder.Build();

app.MapMultiplexServer();

// The app's one page, behind the server's sign-in: who is signed in, and which sample accounts they have connected.
app.MapGet("/", async (HttpContext context, SiteAccountIndex accounts) =>
{
    var person = MultiplexIdentity.PersonOf(context.User);
    var connected = await accounts.ListAsync(context.User, "sample", context.RequestAborted);
    var items = string.Concat(connected.Select(a =>
        $"<li>{WebUtility.HtmlEncode(a.DisplayName)} ({WebUtility.HtmlEncode(string.Join(", ", a.Emails))})</li>"));
    var who = person is null ? "this PC" : WebUtility.HtmlEncode(person.Email);
    return Results.Content(
        $"<!doctype html><title>Sample</title><h1>Signed in as {who}</h1><h2>Sample accounts</h2><ul>{items}</ul>",
        "text/html; charset=utf-8");
});

app.Run();

// Exposed so WebApplicationFactory<Program> can start the sample from Multiplex.Server.Tests.
public partial class Program;
