using Multiplex.Web.Auth;
using Multiplex.Web.HtmlSites;
using Multiplex.Web.Identity;
using Multiplex.Web.Mcp;
using Multiplex.Web.Providers;
using Multiplex.Web.SignIn;

// --check-providers (#186): load and check every provider, say what was found, and exit without serving.
// Add-MultiplexProvider.ps1 and every deploy run it against the new build before they change the running server.
const string CheckProviders = "--check-providers";
var checkOnly = args.Contains(CheckProviders);
var builder = WebApplication.CreateBuilder([.. args.Where(a => a != CheckProviders)]);

builder.Services.AddRazorPages();
builder.Services.AddHealthChecks();
builder.Services.AddSingleton(TimeProvider.System);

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

// Every service needs sign-in (#80). The ones that act on a person's site account connect by signing in to that
// site; the ones that act for no one connect through a consent page. Each names the website it wraps, and shows
// that site's icon, in its serverInfo (#135).
var auth = builder.Services.AddMultiplexAuth(builder.Configuration);
var signIn = builder.Services.AddSiteSignIn(builder.Configuration);

// Stateless Streamable HTTP: no Mcp-Session-Id, safe behind a load balancer without sticky sessions.
var mcp = builder.Services
    .AddMcpServer()
    .WithHttpTransport(options =>
    {
        options.Stateless = true;
        options.ConfigureSessionOptions = McpEndpointRouting.ConfigureForEndpoint;
    });
catalog.Register(builder.Services, builder.Configuration, auth, signIn, mcp);
builder.Services.AddSingleton<ServiceIdentity>();

var app = builder.Build();

// A service served without sign-in would be open to the internet once a tunnel publishes the server.
McpEndpointRouting.EnsureEveryEndpointRequiresSignIn(catalog,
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

app.UseWebSockets();

app.UseRouting();

app.UseMultiplexAuth();
app.UseAuthorization();

app.MapStaticAssets();
app.MapRazorPages()
   .WithStaticAssets();
app.MapHealthChecks("/healthz");
app.MapMultiplexAuth();
app.MapMultiplexSignOut();
app.MapMcpEndpoints();
app.MapProviderIcons();
app.MapConnectPages();
app.MapSiteHandOverPages();

app.Run();

// Exposed so WebApplicationFactory<Program> can reach the entry point from the test project.
public partial class Program;
