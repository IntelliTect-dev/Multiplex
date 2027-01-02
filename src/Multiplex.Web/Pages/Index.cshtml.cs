using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Multiplex.Server.Auth;
using Multiplex.Server.Identity;
using Multiplex.Server.Mcp;
using Multiplex.Server.SignIn;
using Multiplex.Web.Agents;

namespace Multiplex.Web.Pages;

/// <summary>
/// The home page: each service's MCP address, with a way to add it to Claude, ChatGPT or Gemini from the browser,
/// on a phone or a laptop alike (#114). A connector added on the account also appears in the phone apps.
/// </summary>
public class IndexModel(AuthenticatedEndpoints endpoints, ConnectedAgents connected, TimeProvider time, CombinedConnection combined) : PageModel
{
    /// <summary>
    /// For the signed-in person, the agents they connected to each service, by slug (#398), with whether each still is
    /// and how its last call went (#506). Null when nobody is signed in (the page opened on the host itself), so no status shows.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<AgentStatus>>? Connections { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return;
        Connections = await ConnectionStatusEndpoint.ForPersonAsync(connected, person.Owner, time.GetUtcNow(), ct);
        Combined = (await combined.ServicesAsync(person.Owner, ct)).ToDictionary(s => s.Service.Slug, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// For the signed-in person, each service as their combined connection (#580) sees it, by slug. Null when nobody is
    /// signed in, so no switch shows.
    /// </summary>
    public IReadOnlyDictionary<string, CombinedService>? Combined { get; private set; }

    /// <summary>The name of the combined connection, which the switches are for.</summary>
    public string CombinedName => combined.DisplayName;

    public bool IsCombined(AuthenticatedEndpoint service) => combined.IsAt(service.Slug);

    /// <summary>Turns a service on or off in the person's combined connection.</summary>
    public async Task<IActionResult> OnPostSwitchAsync([FromForm] string? slug, [FromForm] bool on, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Unauthorized();
        // The slug is known to be a service's once it is found, so it is safe in the address.
        return await combined.SwitchAsync(person.Owner, slug ?? "", on, ct)
            ? LocalRedirect(DirectSignIn.ReturnPathFor(slug!.ToLowerInvariant()))
            : NotFound();
    }

    /// <summary>What an account is called on its row: its name, else its email, else its id.</summary>
    public static string NameOf(SiteAccount account) =>
        string.IsNullOrWhiteSpace(account.DisplayName) ? account.Emails.FirstOrDefault() ?? account.AccountId : account.DisplayName;

    /// <summary>The agents the person connected to <paramref name="service"/>, or none.</summary>
    public IReadOnlyList<AgentStatus> AgentsOn(AuthenticatedEndpoint service) =>
        Connections?.GetValueOrDefault(service.Slug) ?? [];

    /// <summary>
    /// ChatGPT's page for adding a custom MCP server. It takes no prefilled address, so the button that
    /// opens it also copies the address.
    /// </summary>
    public const string ChatGptAddPage = "https://chatgpt.com/plugins";

    /// <summary>
    /// The row's button for <paramref name="agent"/>: it adds the service, or, once the agent has it, manages or
    /// reconnects it on the agent's own page (#506). Claude refuses an address it already has, so its add dialog is no use then.
    /// </summary>
    public AgentButton ButtonFor(AuthenticatedEndpoint service, string agent)
    {
        var (addPage, ownPage) = agent switch
        {
            Claude => (ClaudeAddLink(service), ClaudeConnectorsPage),
            Gemini => (GeminiAddPage, GeminiAppsPage),
            _ => (ChatGptAddPage, ChatGptAddPage),
        };
        return AgentsOn(service).FirstOrDefault(a => string.Equals(a.Name, agent, StringComparison.OrdinalIgnoreCase)) switch
        {
            null => new(agent, "add", $"Add to {agent}", addPage, addPage, ownPage),
            { Connected: true } => new(agent, "connected", $"Manage in {agent}", ownPage, addPage, ownPage),
            _ => new(agent, "ended", $"Reconnect in {agent}", ownPage, addPage, ownPage),
        };
    }

    public const string Claude = "Claude";
    public const string ChatGpt = "ChatGPT";
    public const string Gemini = ConnectedAgents.Gemini;

    /// <summary>Gemini's Developer Mode, where a custom app is added by hand. It takes no prefilled address.</summary>
    public const string GeminiAddPage = "https://gemini.google.com/devmode";

    /// <summary>Gemini's list of the person's connectors, where a custom app is disconnected or deleted.</summary>
    public const string GeminiAppsPage = "https://gemini.google.com/customize/connectors";

    /// <summary>Claude's list of the person's connectors, where one is managed or connected again.</summary>
    public const string ClaudeConnectorsPage = "https://claude.ai/customize/connectors";

    /// <summary>The combined connection, then every service, in registration order, each with its full public address.</summary>
    public IReadOnlyList<AuthenticatedEndpoint> Services => [.. endpoints.All.OrderBy(e => !IsCombined(e))];

    /// <summary>The name a connector is given in Claude, ChatGPT or Gemini: the service's name with "(Multiplex)" after it, so it is told apart from a site's own connector (#331).</summary>
    public static string ConnectorName(AuthenticatedEndpoint service) => $"{service.DisplayName} (Multiplex)";

    /// <summary>Claude's own "Add custom connector" dialog, with the connector's name and the service's address filled in (as #99 found).</summary>
    public static string ClaudeAddLink(AuthenticatedEndpoint service) =>
        $"{ClaudeConnectorsPage}?modal=add-custom-connector&connectorName={Uri.EscapeDataString(ConnectorName(service))}&connectorUrl={Uri.EscapeDataString(service.Resource)}";
}

/// <summary>An agent's button on a service row. connections.js switches it between <paramref name="AddPage"/> and <paramref name="OwnPage"/> as the row's state changes.</summary>
public sealed record AgentButton(string Agent, string State, string Text, string Href, string AddPage, string OwnPage);
