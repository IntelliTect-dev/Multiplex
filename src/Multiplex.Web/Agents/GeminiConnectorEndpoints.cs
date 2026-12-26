using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Agents.Gemini;
using Multiplex.Secrets;
using Multiplex.Server;
using Multiplex.Server.Auth;
using Multiplex.Server.Identity;
using Multiplex.Web.Pages;

namespace Multiplex.Web.Agents;

/// <summary>
/// What the home page's "Add to Gemini" button calls (#316). With the person's Google sign-in stored, it starts linking the
/// service to their Gemini and returns the page that shows Google's own notice; once they agree and sign in to the service,
/// <see cref="GeminiSignInCompleter"/> saves the app as "&lt;Service&gt; (Multiplex)". It also reports which services Gemini's own
/// list has. Every failure answers 409 with <c>fallback: true</c>, a reason and a plain message, and the page then opens
/// Gemini's own page with the address copied. It never sends a chat.
/// </summary>
public static class GeminiConnectorEndpoints
{
    public const string Base = "/agents/gemini/connectors";

    /// <summary>The page that shows Google's notice (<c>?id=</c>).</summary>
    public const string NoticePath = "/agents/gemini/link";

    public static IServiceCollection AddGeminiAgent(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISiteSignInDefinition, GeminiSignInDefinition>());
        services.AddSingleton<GeminiPageTokens>();
        services.AddSingleton<GeminiAccounts>();
        services.AddSingleton<GeminiPendingLinks>();
        services.AddHttpClient(GeminiAccounts.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(GeminiAgentClient.CreateHandler);
        return services;
    }

    /// <summary>A sign-in Add to Gemini started is finished with Gemini by Multiplex. Call after <c>AddMultiplexServer</c>.</summary>
    public static IServiceCollection AddGeminiSignInCompletion(this IServiceCollection services) =>
        services.WrapCompleter((sp, inner) => ActivatorUtilities.CreateInstance<GeminiSignInCompleter>(sp, inner));

    public static IEndpointRouteBuilder MapGeminiAgent(this IEndpointRouteBuilder app)
    {
        var connectors = app.MapGroup(Base).AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (SecretVaultException ex)
            {
                // The sign-in is in the person's Bitwarden, which did not answer. The message is written for them.
                return Fallback("bitwarden", ex.Message);
            }
            catch (GeminiException ex)
            {
                context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GeminiConnectorEndpoints))
                    .LogWarning("A Gemini call failed: {Failure}.", ex.Failure);
                return Fallback(ReasonOf(ex.Failure), MessageOf(ex.Failure));
            }
        });
        connectors.MapGet("", ListAsync);
        connectors.MapGet("/{slug}", StatusAsync);
        // Antiforgery is checked inside, against the token the home page carries, so a failure is JSON too.
        connectors.MapPost("/{slug}", AddAsync).DisableAntiforgery();
        return app;
    }

    /// <summary>Whether Gemini's own list has each service, and whether its sign-in here works.</summary>
    private static async Task<IResult> ListAsync(HttpContext context, AuthenticatedEndpoints endpoints, CancellationToken ct)
    {
        var (owner, refused) = await OwnerAsync(context, ct);
        if (owner is null) return refused!;
        var apps = await AppsAsync(context, owner, ct);
        var connected = await ConnectedAsync(context, owner, ct);
        return Results.Ok(new { services = endpoints.All.Select(s => StatusOf(s, apps, connected)).ToList() });
    }

    /// <summary>
    /// How the add under way is going, for the row that follows it. It comes from Multiplex's own record, never from Google:
    /// only Multiplex finishes the add, and a row that waits would ask Google every few seconds.
    /// </summary>
    private static async Task<IResult> StatusAsync(string slug, HttpContext context, AuthenticatedEndpoints endpoints, GeminiPendingLinks pending,
        CancellationToken ct)
    {
        if (ServiceOf(endpoints, slug) is not { } service) return Results.NotFound();
        if (MultiplexIdentity.PersonOf(context.User) is not { } person)
            return Fallback("not-signed-in", "Sign in to Multiplex to add services to Gemini for you.", StatusCodes.Status401Unauthorized);
        var links = await pending.ForServiceAsync(person.Owner, service.Slug, ct);
        var name = IndexModel.ConnectorName(service);
        if (links.Any(l => l.Outcome == Connected)) return Results.Ok(new { slug = service.Slug, name, connected = true });
        // One of several tabs may still go on, so only when every one has ended is the add over.
        return links.Count > 0 && links.All(l => l.Outcome is not (null or GeminiPendingLinks.Finishing))
            ? Fallback(links[^1].Outcome!, $"Not added. {MessageOf(links[^1].Outcome!)}")
            : Results.Ok(new { slug = service.Slug, name, connected = false });
    }

    /// <summary>
    /// Starts adding the service to the person's Gemini. One that Gemini has and that is signed in here is left alone
    /// (<c>connected: true</c>); otherwise the answer carries the page with Google's notice, where the person goes on.
    /// </summary>
    private static async Task<IResult> AddAsync(string slug, HttpContext context, AuthenticatedEndpoints endpoints, IAntiforgery antiforgery,
        GeminiAccounts accounts, GeminiPendingLinks pending, ILoggerFactory loggers, CancellationToken ct)
    {
        if (ServiceOf(endpoints, slug) is not { } service) return Results.NotFound();
        try
        {
            await antiforgery.ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            return Fallback("expired", "This page expired. Reload it and try again.", StatusCodes.Status400BadRequest);
        }
        var (owner, refused) = await OwnerAsync(context, ct);
        if (owner is null) return refused!;

        // One log line per add, as for ChatGPT: the service, each call's status, and how it ended.
        var steps = new List<string>();
        var ended = "failed";
        try
        {
            var name = IndexModel.ConnectorName(service);
            var connected = (await ConnectedAsync(context, owner, ct)).Contains(service.Slug);
            var account = "";
            var link = await accounts.RunAsync(owner, async client =>
            {
                account = client.Email;
                return connected && (await client.ListAppsAsync(ct)).Any(a => IsFor(a, service)) ? null : await client.StartLinkAsync(service.Resource, ct);
            }, (step, status) => steps.Add($"{step} {status}"), ct);
            if (link is null)
            {
                ended = "connected";
                return Results.Ok(new { name, connected = true });
            }
            // The sign-in is this Multiplex's own OAuth page; any other address is not opened in the person's browser.
            if (!Uri.TryCreate(link.AuthorizeUrl, UriKind.Absolute, out var authorize)
                || !string.Equals(authorize.GetLeftPart(UriPartial.Authority), new Uri(service.Resource).GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
                || QueryHelpers.ParseQuery(authorize.Query).GetValueOrDefault("state").ToString() is not { Length: > 0 } state)
                throw new GeminiException(GeminiFailure.Changed, "Google returned a sign-in address that is not this Multiplex.");
            var id = await pending.AddAsync(owner, service.Slug, state, account, link, ct);
            ended = "notice opened";
            return Results.Ok(new { name, connected = false, authorizeUrl = $"{NoticePath}?id={id}" });
        }
        catch (GeminiException ex)
        {
            ended = ReasonOf(ex.Failure);
            throw;
        }
        finally
        {
            loggers.CreateLogger(typeof(GeminiConnectorEndpoints)).LogInformation("Add to Gemini for {Site}: {Steps}; ended {Outcome}.", service.Slug,
                steps.Count == 0 ? "no Gemini calls" : string.Join(", ", steps), ended);
        }
    }

    internal static bool IsFor(GeminiApp app, AuthenticatedEndpoint service) => string.Equals(app.Url, service.Resource, StringComparison.OrdinalIgnoreCase);

    private static Task<IReadOnlyList<GeminiApp>> AppsAsync(HttpContext context, string owner, CancellationToken ct) =>
        context.RequestServices.GetRequiredService<GeminiAccounts>().RunAsync(owner, client => client.ListAppsAsync(ct), null, ct);

    /// <summary>The services Gemini holds a working sign-in to here, from Multiplex's own record.</summary>
    private static async Task<IReadOnlySet<string>> ConnectedAsync(HttpContext context, string owner, CancellationToken ct) =>
        (await context.RequestServices.GetRequiredService<ConnectedAgents>().ForPersonAsync(owner, ct))
            .Where(s => s.Value.Any(a => a.Connected && a.Name == IndexModel.Gemini)).Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static object StatusOf(AuthenticatedEndpoint service, IReadOnlyList<GeminiApp> apps, IReadOnlySet<string> connected)
    {
        var added = apps.Any(a => IsFor(a, service));
        return new { slug = service.Slug, name = IndexModel.ConnectorName(service), added, connected = added && connected.Contains(service.Slug) };
    }

    private static AuthenticatedEndpoint? ServiceOf(AuthenticatedEndpoints endpoints, string slug) =>
        endpoints.All.FirstOrDefault(s => string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase));

    /// <summary>The signed-in person, when they have a Google sign-in for Gemini, or the answer that says what is missing.</summary>
    private static async Task<(string? Owner, IResult? Refused)> OwnerAsync(HttpContext context, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(context.User) is not { } person)
            return (null, Fallback("not-signed-in", "Sign in to Multiplex to add services to Gemini for you.", StatusCodes.Status401Unauthorized));
        return await context.RequestServices.GetRequiredService<GeminiAccounts>().AccountAsync(person.Owner, ct) is null
            ? (null, Fallback("no-session", "Sign in to Google for Gemini once, and this button adds services for you."))
            : (person.Owner, null);
    }

    /// <summary>The outcome of an add that worked.</summary>
    internal const string Connected = "connected";

    internal static string ReasonOf(GeminiFailure failure) => failure switch
    {
        GeminiFailure.SignedOut => "signed-out",
        GeminiFailure.Blocked => "blocked",
        GeminiFailure.Refused => "refused",
        GeminiFailure.Changed => "changed",
        _ => "failed",
    };

    internal static string MessageOf(GeminiFailure failure) => MessageOf(ReasonOf(failure));

    private static string MessageOf(string reason) => reason switch
    {
        "signed-out" => "Google no longer accepts your saved sign-in for Gemini. Sign in to Google again.",
        "blocked" => "Google asked for a check that only you can answer. Open Gemini yourself, then try again later.",
        "refused" => "Gemini refused it. Custom apps need a personal Google account, not a work or school one.",
        "changed" => "Gemini answered in a way Multiplex does not know; it may have changed.",
        _ => "Gemini could not do it just now.",
    };

    private static IResult Fallback(string reason, string message, int status = StatusCodes.Status409Conflict) =>
        Results.Json(new { fallback = true, reason, message }, statusCode: status);
}
