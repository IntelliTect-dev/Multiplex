using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Multiplex.Agents.ChatGpt;

/// <summary>Why a ChatGPT call failed, so the caller can say what to do next.</summary>
public enum ChatGptFailure
{
    /// <summary>ChatGPT no longer accepts the stored session (401): the person signs in again and pastes a new one.</summary>
    SignedOut,

    /// <summary>A bot check or a block page answered instead of the API (403, or HTML). Multiplex never gets past one.</summary>
    Blocked,

    /// <summary>The answer was not the shape the recording showed: ChatGPT changed its API.</summary>
    Changed,

    /// <summary>Any other failure: a 5xx, a timeout, a network error, or a 4xx the recording did not show.</summary>
    Failed,
}

public sealed class ChatGptException(ChatGptFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public ChatGptFailure Failure { get; } = failure;
}

/// <summary>
/// The connector half of chatgpt.com's own web API, as the 2026-12-06 recording showed it (#316; the findings
/// are on that issue). It adds a custom MCP connector with its icon, gets the address where the person signs in to
/// it, finishes that sign-in from the address ChatGPT returns to, lists the person's connectors and deletes one.
/// It never sends chat messages: those need per-message bot-check answers, which Multiplex does not compute.
/// </summary>
/// <remarks>
/// Each call carries only the bearer token, the account id and a device id, as <see cref="ChatGptSession"/>
/// holds them. The connector calls needed no Sentinel, proof-of-work or CSRF header in the recording. A bot check
/// that answers instead (403 or an HTML page) is reported as <see cref="ChatGptFailure.Blocked"/>, never retried.
/// </remarks>
public sealed class ChatGptAgentClient(HttpClient http, ChatGptSession session, Action<string, int>? onStep = null)
{
    public static readonly Uri BaseAddress = new("https://chatgpt.com/");

    /// <summary>Where ChatGPT sends the person back after they sign in to a connector; its own page finishes the sign-in.</summary>
    public const string CallbackUrl = "https://chatgpt.com/connector_platform_oauth_redirect";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// An honest user agent, as every Multiplex client sends: Chrome's form, then this client's name and link in the
    /// conventional <c>(compatible; ...)</c> comment.
    /// </summary>
    public static string UserAgent { get; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 "
        + "(compatible; Multiplex-ChatGptAgent/1.0; +https://github.com/IntelliTect-dev/Multiplex)";

    /// <summary>
    /// The person's own connectors (ChatGPT's "Personal" list), each marked connected when the account has an
    /// ACTIVE sign-in to it. Two calls: <c>GET /backend-api/ps/plugins/list?scope=USER</c> and
    /// <c>POST /backend-api/aip/connectors/links/list_accessible</c>.
    /// </summary>
    public async Task<IReadOnlyList<ChatGptConnector>> ListConnectorsAsync(CancellationToken ct = default)
    {
        var plugins = await SendAsync<PluginList>(HttpMethod.Get, "backend-api/ps/plugins/list?scope=USER&limit=1000", null, ct);
        var links = await SendAsync<LinkList>(HttpMethod.Post, "backend-api/aip/connectors/links/list_accessible",
            new { principals = Array.Empty<object>(), link_refresh_strategy = "NONE" }, ct);
        var active = (links.Links ?? [])
            .Where(l => l.ConnectorId is not null && string.Equals(l.AuthStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.ConnectorId!)
            .ToHashSet(StringComparer.Ordinal);
        return [.. (plugins.Plugins ?? [])
            .Where(p => p.ConnectorId is { Length: > 0 } && p.Release?.DisplayName is { Length: > 0 })
            .Select(p => new ChatGptConnector(p.ConnectorId!, p.Release!.DisplayName!, active.Contains(p.ConnectorId!)))];
    }

    /// <summary>
    /// Adds a custom MCP connector named <paramref name="name"/> for <paramref name="mcpUrl"/>, with
    /// <paramref name="iconPng"/> as its icon, and returns its connector id. ChatGPT first reads the server's OAuth
    /// metadata (<c>POST .../mcp/oauth_config</c>); the connector is then created with that OAuth setup and the icon
    /// inline as a data URL (<c>POST /backend-api/aip/connectors/mcp</c>). It is not connected yet: see
    /// <see cref="GetAuthorizeUrlAsync"/>.
    /// </summary>
    public async Task<string> CreateConnectorAsync(string name, string mcpUrl, byte[] iconPng, string description = "", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(mcpUrl);
        ArgumentNullException.ThrowIfNull(iconPng);
        var config = await SendAsync<OAuthConfigResponse>(HttpMethod.Post, "backend-api/aip/connectors/mcp/oauth_config",
            new { mcp_url = mcpUrl }, ct);
        if (config.OAuthConfig.ValueKind != JsonValueKind.Object)
            throw new ChatGptException(ChatGptFailure.Changed, "ChatGPT did not return the server's OAuth setup.");
        var created = await SendAsync<CreateConnectorResponse>(HttpMethod.Post, "backend-api/aip/connectors/mcp", new
        {
            name,
            description,
            mcp_url = mcpUrl,
            logo_url = "data:image/png;base64," + Convert.ToBase64String(iconPng),
            auth_request = new { supported_auth = new[] { config.OAuthConfig } },
        }, ct);
        return created.Connector?.Id is { Length: > 0 } id
            ? id
            : throw new ChatGptException(ChatGptFailure.Changed, "ChatGPT did not return the new connector's id.");
    }

    /// <summary>
    /// The address where the person signs in to connector <paramref name="connectorId"/>: the MCP server's own
    /// authorize page, with ChatGPT's client id, PKCE challenge and state (<c>POST .../links/oauth</c>). Open it in
    /// the person's browser. When they finish, the server sends them to <see cref="CallbackUrl"/>, and ChatGPT's page
    /// there completes the sign-in in their own session.
    /// </summary>
    public async Task<Uri> GetAuthorizeUrlAsync(string connectorId, string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorId);
        var response = await SendAsync<AuthorizeResponse>(HttpMethod.Post, "backend-api/aip/connectors/links/oauth", new
        {
            connector_id = connectorId,
            name,
            action_names = (string[]?)null,
            callback_url = CallbackUrl,
            post_auth_url = $"https://chatgpt.com/#settings/Connectors?connector={Uri.EscapeDataString(connectorId)}",
            install_attempt_id = Guid.NewGuid().ToString(),
        }, ct);
        return Uri.TryCreate(response.RedirectUrl, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
            ? url
            : throw new ChatGptException(ChatGptFailure.Changed, "ChatGPT did not return a web sign-in address for the connector.");
    }

    /// <summary>
    /// Finishes a connector sign-in from the full address the person was sent back to (<see cref="CallbackUrl"/>
    /// with <c>code</c>, <c>state</c> and <c>iss</c>): <c>POST .../links/oauth/callback</c>. ChatGPT exchanges the
    /// code itself. Returns whether the link is now ACTIVE. Needed only when ChatGPT's own page did not finish it.
    /// </summary>
    public async Task<bool> CompleteSignInAsync(Uri returnedTo, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(returnedTo);
        if (!string.Equals(returnedTo.GetLeftPart(UriPartial.Path), CallbackUrl, StringComparison.Ordinal))
            throw new ArgumentException("Not ChatGPT's connector sign-in return address.", nameof(returnedTo));
        var response = await SendAsync<CallbackResponse>(HttpMethod.Post, "backend-api/aip/connectors/links/oauth/callback",
            new { full_redirect_url = returnedTo.AbsoluteUri }, ct);
        return string.Equals(response.Link?.AuthStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Deletes connector <paramref name="connectorId"/> from the account (<c>DELETE /backend-api/aip/connectors/{id}</c>),
    /// as Settings, Plugins, the app, "Delete app" does. This is not Uninstall, which only disables it and leaves it
    /// listed.
    /// </summary>
    public async Task DeleteConnectorAsync(string connectorId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorId);
        await SendAsync<JsonElement>(HttpMethod.Delete, $"backend-api/aip/connectors/{Uri.EscapeDataString(connectorId)}", null, ct);
    }

    private static string Step(HttpMethod method, string path) => $"{method} /{path.Split('?')[0]}";

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (session.AccountId is { Length: > 0 } account) request.Headers.TryAddWithoutValidation("chatgpt-account-id", account);
        request.Headers.TryAddWithoutValidation("oai-device-id", session.DeviceId);
        request.Headers.TryAddWithoutValidation("oai-language", "en-US");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            onStep?.Invoke(Step(method, path), 0);
            throw new ChatGptException(ChatGptFailure.Failed, "ChatGPT could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            onStep?.Invoke(Step(method, path), 0);
            throw new ChatGptException(ChatGptFailure.Failed, "ChatGPT did not answer in time.", ex);
        }

        // Each call's method, path (no query, no ids beyond the connector's) and status, for the caller's log. No values.
        onStep?.Invoke(Step(method, path), (int)response.StatusCode);
        using (response)
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new ChatGptException(ChatGptFailure.SignedOut, "ChatGPT no longer accepts the saved sign-in.");
            if (response.StatusCode == HttpStatusCode.Forbidden || mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
                throw new ChatGptException(ChatGptFailure.Blocked, "ChatGPT answered with a block page or bot check, not its API.");
            if (!response.IsSuccessStatusCode)
                throw new ChatGptException(ChatGptFailure.Failed, $"ChatGPT refused the request ({(int)response.StatusCode}).");
            try
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                return JsonSerializer.Deserialize<T>(string.IsNullOrWhiteSpace(text) ? "{}" : text, Json)
                    ?? throw new ChatGptException(ChatGptFailure.Changed, "ChatGPT returned an empty answer.");
            }
            catch (JsonException ex)
            {
                throw new ChatGptException(ChatGptFailure.Changed, "ChatGPT's answer was not the expected JSON.", ex);
            }
        }
    }
}
