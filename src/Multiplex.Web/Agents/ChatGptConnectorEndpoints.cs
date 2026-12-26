using Microsoft.AspNetCore.Antiforgery;
using Multiplex.Agents.ChatGpt;
using Multiplex.Secrets;
using Multiplex.Server;
using Multiplex.Server.Auth;
using Multiplex.Server.Identity;
using Multiplex.Server.SignIn;
using Multiplex.Web.Pages;

namespace Multiplex.Web.Agents;

/// <summary>
/// What the home page's "Add to ChatGPT" button calls (#316). With the person's ChatGPT sign-in stored
/// (<see cref="ChatGptSessions"/>), it creates the "&lt;Service&gt; (Multiplex)" connector with the service's icon and
/// returns the address where the person signs in to it; it also reports which services are connected. Every
/// failure answers 409 with <c>fallback: true</c>, a reason and a plain message, and the page then falls back to
/// opening ChatGPT's own page with the address copied. It never sends a chat message.
/// </summary>
public static class ChatGptConnectorEndpoints
{
    public const string HttpClientName = "chatgpt-agent";
    public const string Base = "/agents/chatgpt/connectors";

    public static IServiceCollection AddChatGptAgent(this IServiceCollection services)
    {
        services.AddPersonalSecret(ChatGptSessions.Secret);
        services.AddSingleton<ChatGptSessions>();
        services.AddSingleton<ChatGptPendingSignIns>();
        services.AddHttpClient(HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        return services;
    }

    /// <summary>
    /// Wraps the authorization completer so a sign-in Add to ChatGPT started is finished with ChatGPT by Multiplex
    /// (<see cref="ChatGptSignInCompleter"/>, #360). Call after <c>AddMultiplexServer</c>, which registers the completer.
    /// </summary>
    public static IServiceCollection AddChatGptSignInCompletion(this IServiceCollection services)
    {
        var inner = services.Last(d => d.ServiceType == typeof(Multiplex.Server.Sites.IAuthorizationCompleter));
        services.Remove(inner);
        services.AddSingleton<Multiplex.Server.Sites.IAuthorizationCompleter>(sp => new ChatGptSignInCompleter(
            (Multiplex.Server.Sites.IAuthorizationCompleter)(inner.ImplementationFactory?.Invoke(sp)
                ?? inner.ImplementationInstance
                ?? ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!)),
            sp.GetRequiredService<ChatGptPendingSignIns>(),
            sp.GetRequiredService<ChatGptSessions>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IMultiplexAddress>(),
            sp.GetRequiredService<ILogger<ChatGptSignInCompleter>>()));
        return services;
    }

    public static IEndpointRouteBuilder MapChatGptAgent(this IEndpointRouteBuilder app)
    {
        var connectors = app.MapGroup(Base).AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (SecretVaultException ex)
            {
                // The sign-in is in the person's Bitwarden, which did not answer (#550). The message is written for them.
                return Fallback("bitwarden", ex.Message);
            }
        });
        connectors.MapGet("", ListAsync);
        connectors.MapGet("/{slug}", StatusAsync);
        // Antiforgery is checked inside, against the token the home page carries, so a failure is JSON too.
        connectors.MapPost("/{slug}", AddAsync).DisableAntiforgery();
        return app;
    }

    /// <summary>Every service's connector name, and whether it is added and connected on the person's ChatGPT account.</summary>
    private static async Task<IResult> ListAsync(HttpContext context, AuthenticatedEndpoints endpoints, CancellationToken ct)
    {
        var (client, refused) = await ClientAsync(context, ct);
        if (client is null) return refused!;
        return await GuardAsync(context, async () =>
        {
            var connectors = await client.ListConnectorsAsync(ct);
            var ended = await EndedAsync(context, ct);
            return Results.Ok(new
            {
                services = endpoints.All.Select(s => StatusOf(s, connectors, ended)).ToList(),
            });
        });
    }

    private static async Task<IResult> StatusAsync(string slug, HttpContext context, AuthenticatedEndpoints endpoints, CancellationToken ct)
    {
        if (ServiceOf(endpoints, slug) is not { } service) return Results.NotFound();
        var (client, refused) = await ClientAsync(context, ct);
        if (client is null) return refused!;
        return await GuardAsync(context, async () => Results.Ok(StatusOf(service, await client.ListConnectorsAsync(ct), await EndedAsync(context, ct))));
    }

    /// <summary>
    /// Adds the service to the person's ChatGPT. A connector of the same name already there is reused rather than
    /// added twice: when it is connected the answer is <c>connected: true</c>; otherwise it carries the sign-in
    /// address. A new connector is created with the service's icon first.
    /// </summary>
    private static async Task<IResult> AddAsync(string slug, HttpContext context, AuthenticatedEndpoints endpoints,
        IWebHostEnvironment environment, ServedServices served, IAntiforgery antiforgery, CancellationToken ct)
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
        // One log line per add (#360, owner's N41): the service, each ChatGPT call's status, and how it ended.
        var steps = new List<string>();
        var (client, refused) = await ClientAsync(context, ct, (step, status) => steps.Add($"{step} {status}"));
        if (client is null)
        {
            LogAdd(context, service.Slug, steps, OutcomeOf(refused!));
            return refused!;
        }

        var result = await GuardAsync(context, async () =>
        {
            var name = IndexModel.ConnectorName(service);
            var existing = (await client.ListConnectorsAsync(ct)).FirstOrDefault(c => c.Name == name);
            if (existing is { Connected: true } && !(await EndedAsync(context, ct)).Contains(service.Slug)) return Results.Ok(new { name, connected = true });

            string connectorId;
            if (existing is not null)
            {
                connectorId = existing.ConnectorId;
            }
            else if (await IconAsync(environment, served, service.Slug, ct) is { } icon)
            {
                connectorId = await client.CreateConnectorAsync(name, service.Resource, icon, ct: ct);
            }
            else
            {
                return Fallback("no-icon", $"{service.DisplayName} has no icon to give ChatGPT.");
            }
            var authorize = await client.GetAuthorizeUrlAsync(connectorId, name, ct);
            // The sign-in is this Multiplex's own OAuth page; any other address is not opened in the person's browser.
            if (!string.Equals(authorize.GetLeftPart(UriPartial.Authority), new Uri(service.Resource).GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                return Fallback("changed", "ChatGPT returned a sign-in address that is not this Multiplex.");
            // ChatGPT's own return page cannot finish a sign-in started here, so Multiplex finishes it (#360).
            if (Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorize.Query).TryGetValue("state", out var state)
                && state.ToString() is { Length: > 0 } stateValue
                && MultiplexIdentity.PersonOf(context.User) is { } person)
            {
                await context.RequestServices.GetRequiredService<ChatGptPendingSignIns>().AddAsync(person.Owner, stateValue, service.Slug, ct);
            }
            return Results.Ok(new { name, connected = false, authorizeUrl = authorize.AbsoluteUri });
        });
        LogAdd(context, service.Slug, steps, OutcomeOf(result));
        return result;
    }

    private static void LogAdd(HttpContext context, string slug, List<string> steps, string outcome) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ChatGptConnectorEndpoints))
            .LogInformation("Add to ChatGPT for {Site}: {Steps}; ended {Outcome}.", slug,
                steps.Count == 0 ? "no ChatGPT calls" : string.Join(", ", steps), outcome);

    /// <summary>How an add ended, from its answer: <c>connected</c>, <c>sign-in opened</c>, or the fallback reason.</summary>
    internal static string OutcomeOf(IResult result) => result switch
    {
        IValueHttpResult { Value: { } value } when value.GetType().GetProperty("reason")?.GetValue(value) is string reason => reason,
        IValueHttpResult { Value: { } value } when value.GetType().GetProperty("authorizeUrl") is not null => "sign-in opened",
        IValueHttpResult { Value: { } value } when value.GetType().GetProperty("connected")?.GetValue(value) is true => "connected",
        _ => "unknown",
    };

    /// <summary>
    /// The services whose ChatGPT sign-in here has ended (#506). ChatGPT goes on reporting such a connector as connected
    /// until it next calls it, so Multiplex's own record decides.
    /// </summary>
    private static async Task<IReadOnlySet<string>> EndedAsync(HttpContext context, CancellationToken ct)
    {
        var agents = await context.RequestServices.GetRequiredService<ConnectedAgents>()
            .ForPersonAsync(MultiplexIdentity.PersonOf(context.User)!.Owner, ct);
        return agents.Where(s => s.Value.Any(a => !a.Connected && string.Equals(a.Name, IndexModel.ChatGpt, StringComparison.OrdinalIgnoreCase)))
            .Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static object StatusOf(AuthenticatedEndpoint service, IReadOnlyList<ChatGptConnector> connectors, IReadOnlySet<string> ended)
    {
        var name = IndexModel.ConnectorName(service);
        var match = connectors.FirstOrDefault(c => c.Name == name);
        return new { slug = service.Slug, name, added = match is not null, connected = match is { Connected: true } && !ended.Contains(service.Slug) };
    }

    private static AuthenticatedEndpoint? ServiceOf(AuthenticatedEndpoints endpoints, string slug) =>
        endpoints.All.FirstOrDefault(s => string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase));

    /// <summary>A client on the signed-in person's stored session, or the answer that says why there is none.</summary>
    private static async Task<(ChatGptAgentClient? Client, IResult? Refused)> ClientAsync(HttpContext context, CancellationToken ct,
        Action<string, int>? onStep = null)
    {
        if (MultiplexIdentity.PersonOf(context.User) is not { } person)
            return (null, Fallback("not-signed-in", "Sign in to Multiplex to add services to ChatGPT for you.", StatusCodes.Status401Unauthorized));
        var sessions = context.RequestServices.GetRequiredService<ChatGptSessions>();
        var session = await sessions.GetAsync(person.Owner, ct);
        if (session is null)
            return (null, Fallback("no-session", "Connect your ChatGPT account to Multiplex once, and this button adds services for you."));
        if (session.IsExpired(context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow()))
        {
            await sessions.RemoveAsync(person.Owner);
            return (null, Fallback("signed-out", "Your ChatGPT sign-in in Multiplex has expired. Connect ChatGPT again."));
        }
        var http = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
        return (new ChatGptAgentClient(http, session, onStep), null);
    }

    /// <summary>Runs a ChatGPT call; a failure becomes the fallback answer. A session ChatGPT refuses is forgotten.</summary>
    private static async Task<IResult> GuardAsync(HttpContext context, Func<Task<IResult>> call)
    {
        try
        {
            return await call();
        }
        catch (ChatGptException ex)
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ChatGptConnectorEndpoints));
            logger.LogWarning("A ChatGPT connector call failed: {Failure}.", ex.Failure);
            if (ex.Failure == ChatGptFailure.SignedOut && MultiplexIdentity.PersonOf(context.User) is { } person)
                await context.RequestServices.GetRequiredService<ChatGptSessions>().RemoveAsync(person.Owner);
            return ex.Failure switch
            {
                ChatGptFailure.SignedOut => Fallback("signed-out", "ChatGPT no longer accepts your saved sign-in. Connect ChatGPT again."),
                ChatGptFailure.Blocked => Fallback("blocked", "ChatGPT asked for a bot check, which Multiplex does not answer."),
                ChatGptFailure.Changed => Fallback("changed", "ChatGPT answered in a way Multiplex does not know; it may have changed."),
                _ => Fallback("failed", "ChatGPT could not do it just now."),
            };
        }
    }

    private static IResult Fallback(string reason, string message, int status = StatusCodes.Status409Conflict) =>
        Results.Json(new { fallback = true, reason, message }, statusCode: status);

    /// <summary>The service's icon: the file its provider names, else <c>wwwroot/icons/{slug}.png</c>.</summary>
    private static async Task<byte[]?> IconAsync(IWebHostEnvironment environment, ServedServices served, string slug, CancellationToken ct)
    {
        if (served.IconFileOf(slug) is { } file && File.Exists(file)) return await File.ReadAllBytesAsync(file, ct);
        var info = environment.WebRootFileProvider.GetFileInfo($"icons/{slug}.png");
        if (!info.Exists) return null;
        await using var stream = info.CreateReadStream();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }
}
