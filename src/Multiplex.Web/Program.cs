using Multiplex.Server;
using Multiplex.Server.Auth;
using Multiplex.Server.Mcp;
using Multiplex.Web.Agents;
using Multiplex.Web.Providers;
using Multiplex.Web.Services.GoogleTakeout;
using Multiplex.Web.Services.WhatsApp;

// --sync-secrets (#567): keep secrets of the server itself in its owner's Bitwarden, and exit without serving.
if (Multiplex.Server.SignIn.ServerSecretsSync.IsRequested(args))
{
    Environment.ExitCode = await Multiplex.Server.SignIn.ServerSecretsSync.RunAsync(args,
        new ConfigurationBuilder().AddEnvironmentVariables().Build(), Console.In, Console.Out, Console.Error, CancellationToken.None);
    return;
}

// --check-providers (#186): load and check every provider, say what was found, and exit without serving.
// Add-MultiplexProvider.ps1 and every deploy run it against the new build before they change the running server.
const string CheckProviders = "--check-providers";
var checkOnly = args.Contains(CheckProviders);
var builder = WebApplication.CreateBuilder([.. args.Where(a => a != CheckProviders)]);

builder.Services.AddRazorPages();
// Add to ChatGPT (#316): the person's stored ChatGPT sign-in and the calls that add a connector with it.
builder.Services.AddChatGptAgent();
// Add to Gemini (#316): the same, on the person's own Google sign-in.
builder.Services.AddGeminiAgent();

// Every service comes from a provider (#186): the built-in ones (Services/BuiltInProviders.cs) and any installed
// in Multiplex:Providers:Path. One that does not fit stops startup here, naming it and saying why.
ProviderCatalog catalog;
try
{
    catalog = ProviderCatalog.Load(builder.Configuration, typeof(Program).Assembly);
}
catch (ProviderException e) when (checkOnly)
{
    Console.Error.WriteLine(e.Message);
    Environment.Exit(1);
    throw;   // not reached: Exit ends the process
}
builder.Services.AddSingleton(catalog);

// The host machinery (#231): OAuth for MCP clients, sign-in to Multiplex and to each site, and MCP routing.
var server = builder.AddMultiplexServer();
// Starting a Google Takeout export runs in the server's browser (#558), which only the host has.
builder.Services.AddGoogleTakeoutCreatePage();
// WhatsApp is read and written in its own page in the server's browser (#594).
builder.Services.AddWhatsAppPages();
catalog.Register(server);
// The hourly TripIt job (#568), for each person who turned it on.
Multiplex.Web.Jobs.TripItMisfiledJobRegistration.AddTripItMisfiledJob(builder.Services);
// #371: the signed-in Google Maps connector moved from /googlemaps-signedin/mcp to /googlemaps/mcp; its people's stored
// Google sign-ins move with it when the server starts. Connectors added at the old address must be added again.
server.MoveSiteData(Multiplex.Web.Services.GoogleMaps.GoogleMapsServiceRegistration.FormerSignedInSlug,
    Multiplex.Web.Services.GoogleMaps.GoogleMapsServiceRegistration.SignedInSlug);
// #579: Delta SkyMiles became part of Delta. Its address says so, and its people's Delta sign-ins move with it.
server.MoveSiteData(Multiplex.Web.Services.Delta.DeltaServiceRegistration.FormerSkyMilesSlug,
    Multiplex.Web.Services.Delta.DeltaServiceRegistration.Slug);
// #580: one connection that holds every service. Added last, so the services keep their order.
server.AddCombinedConnection();
builder.Services.AddGeminiSignInCompletion();
// Add to ChatGPT (#360): a connector sign-in it started is finished with ChatGPT by Multiplex, not ChatGPT's page.
builder.Services.AddChatGptSignInCompletion();

var app = builder.Build();

// A service served without sign-in would be open to the internet once a tunnel publishes the server.
McpEndpointRouting.EnsureEveryEndpointRequiresSignIn(catalog.Services,
    app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthenticatedEndpointOptions>>());

// What only the built server can show: each sign-in definition and tool can be created, and each definition signs in
// to its own service. The check also creates the background services, as starting would, so a provider it passes
// does not stop the real start.
try
{
    catalog.Verify(app.Services, hostedServices: checkOnly);
}
catch (ProviderException e) when (checkOnly)
{
    Console.Error.WriteLine(e.Message);
    Environment.Exit(1);
}

if (checkOnly)
{
    Console.WriteLine(catalog.Report());
    return;
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();

app.MapMultiplexServer();
app.MapChatGptAgent();
app.MapGeminiAgent();
app.MapConnectionStatus();

app.MapStaticAssets();
app.MapRazorPages()
   .WithStaticAssets();

app.Run();

// Exposed so WebApplicationFactory<Program> can reach the entry point from the test project.
public partial class Program;
