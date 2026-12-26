using Multiplex.Server.Auth;
using Multiplex.Server.Identity;
using Multiplex.Web.Pages;

namespace Multiplex.Web.Agents;

/// <summary>
/// An agent on a service row as the home page shows it (#506); connections.js reads the same fields as JSON.
/// <paramref name="Label"/> is the name with what is known of its calls, e.g. "Claude (working, last used 5 minutes ago)".
/// </summary>
public sealed record AgentStatus(string Name, bool Connected, string Label)
{
    public static AgentStatus Of(AgentConnection agent, DateTimeOffset now) => new(agent.Name, agent.Connected, agent switch
    {
        // The later of the two calls is what the connection does now.
        { LastFailureAt: { } failed } when !(agent.LastSuccessAt >= failed) => $"{agent.Name} (last call failed {Ago(now - failed)})",
        { LastSuccessAt: { } worked } => $"{agent.Name} (working, last used {Ago(now - worked)})",
        _ => agent.Name,
    });

    /// <summary>The row's text; connections.js composes the same one when the row changes.</summary>
    public static string Summary(IReadOnlyList<AgentStatus> agents)
    {
        var parts = new List<string>();
        if (agents.Any(a => a.Connected)) parts.Add($"Connected: {string.Join(", ", agents.Where(a => a.Connected).Select(a => a.Label))}");
        if (agents.Any(a => !a.Connected)) parts.Add($"Sign in again: {string.Join(", ", agents.Where(a => !a.Connected).Select(a => a.Label))}");
        return parts.Count == 0 ? "Not added" : string.Join(". ", parts);
    }

    private static string Ago(TimeSpan age) => age switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalHours: < 1 } => Count((int)age.TotalMinutes, "minute"),
        { TotalDays: < 1 } => Count((int)age.TotalHours, "hour"),
        _ => Count((int)age.TotalDays, "day"),
    };

    private static string Count(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")} ago";
}

/// <summary>The signed-in person's agents on every service, for the home page to follow a sign-in as it finishes (#506).</summary>
public static class ConnectionStatusEndpoint
{
    public const string Path = "/agents/connections";

    public static IEndpointRouteBuilder MapConnectionStatus(this IEndpointRouteBuilder app)
    {
        app.MapGet(Path, async (HttpContext context, ConnectedAgents connected, TimeProvider time, CancellationToken ct) =>
        {
            if (MultiplexIdentity.PersonOf(context.User) is not { } person) return Results.Unauthorized();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await ForPersonAsync(connected, person.Owner, time.GetUtcNow(), ct));
        });
        return app;
    }

    /// <summary>Each service's agents, by slug; a service with none is absent.</summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<AgentStatus>>> ForPersonAsync(ConnectedAgents connected, string owner,
        DateTimeOffset now, CancellationToken ct) =>
        (await AgentsAsync(connected, owner, ct)).ToDictionary(s => s.Key,
            s => (IReadOnlyList<AgentStatus>)[.. s.Value.Select(a => AgentStatus.Of(a, now))], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The person's agents by service, each under the name people know it by: Gemini registers with a service as "Google".
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<AgentConnection>>> AgentsAsync(ConnectedAgents connected, string owner, CancellationToken ct) =>
        (await connected.ForPersonAsync(owner, ct)).ToDictionary(s => s.Key,
            s => (IReadOnlyList<AgentConnection>)[.. s.Value
                .Select(a => string.Equals(a.Name, "Google", StringComparison.OrdinalIgnoreCase) ? a with { Name = IndexModel.Gemini } : a)
                .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Select(same => same.OrderByDescending(a => a.Connected).First())
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)],
            StringComparer.OrdinalIgnoreCase);
}
