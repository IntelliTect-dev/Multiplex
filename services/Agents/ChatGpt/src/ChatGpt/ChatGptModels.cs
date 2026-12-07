using System.Text.Json;
using System.Text.Json.Serialization;

namespace Multiplex.Agents.ChatGpt;

// The wire shapes of chatgpt.com's connector calls, trimmed by hand from the models web-api-discovery generated
// from the 2026-12-06 recording (#316): only the fields this client reads or sends. Unknown fields are ignored on
// the way in, so a field ChatGPT adds later breaks nothing.

/// <summary>One custom app (connector) on the person's account, from the "Personal" list.</summary>
/// <param name="ConnectorId">The connector id, <c>asdk_app_...</c>: what <see cref="ChatGptAgentClient.DeleteConnectorAsync"/> and <see cref="ChatGptAgentClient.GetAuthorizeUrlAsync"/> take.</param>
/// <param name="Name">The name the person sees, for example "Amazon (Multiplex)".</param>
/// <param name="Connected">Whether the account has a working sign-in to it (a link whose status is ACTIVE).</param>
public sealed record ChatGptConnector(string ConnectorId, string Name, bool Connected);

internal sealed record PluginList([property: JsonPropertyName("plugins")] IReadOnlyList<PluginEntry>? Plugins);

internal sealed record PluginEntry(
    [property: JsonPropertyName("connector_id")] string? ConnectorId,
    [property: JsonPropertyName("release")] PluginRelease? Release);

internal sealed record PluginRelease([property: JsonPropertyName("display_name")] string? DisplayName);

internal sealed record LinkList([property: JsonPropertyName("links")] IReadOnlyList<LinkEntry>? Links);

internal sealed record LinkEntry(
    [property: JsonPropertyName("connector_id")] string? ConnectorId,
    [property: JsonPropertyName("auth_status")] string? AuthStatus);

/// <summary><c>POST /backend-api/aip/connectors/mcp/oauth_config</c>: ChatGPT's reading of the MCP server's OAuth metadata, sent back unchanged on create.</summary>
internal sealed record OAuthConfigResponse([property: JsonPropertyName("oauth_config")] JsonElement OAuthConfig);

internal sealed record CreateConnectorResponse([property: JsonPropertyName("connector")] CreatedConnector? Connector);

internal sealed record CreatedConnector(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string? Name);

internal sealed record AuthorizeResponse(
    [property: JsonPropertyName("redirect_url")] string? RedirectUrl,
    [property: JsonPropertyName("oauth_state_id")] string? OAuthStateId);

internal sealed record CallbackResponse([property: JsonPropertyName("link")] LinkEntry? Link);
