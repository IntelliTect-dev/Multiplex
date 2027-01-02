using System.Reflection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Multiplex.Server.Mcp;

public static class McpEndpointRouting
{
    /// <summary>
    /// Fails startup when a served MCP endpoint is not registered as requiring sign-in. The access gate already
    /// refuses such an endpoint (404); this makes the mistake loud instead of a silent 404.
    /// <see cref="MultiplexServerBuilder.AddService"/> registers both at once, so this guards that wiring.
    /// </summary>
    public static void EnsureEveryEndpointRequiresSignIn(IEnumerable<MultiplexService> services, IOptions<Auth.AuthenticatedEndpointOptions> registrations)
    {
        // Two different registrations of one slug stop startup here too, without needing the public address
        // (--check-providers runs where none is configured).
        var registered = Auth.AuthenticatedEndpoints.Distinct(registrations.Value.Endpoints).Select(e => e.Slug)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = services.Select(s => s.Slug).Where(slug => !registered.Contains(slug)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Every MCP endpoint must require sign-in; register {string.Join(", ", missing)} with RequireAuthFor.");
        }
    }

    /// <summary>Maps an MCP endpoint at each of the <see cref="ServedServices.EndpointPaths"/>, and the combined connection's (#580).</summary>
    public static void MapMcpEndpoints(this IEndpointRouteBuilder app)
    {
        foreach (var path in app.ServiceProvider.GetRequiredService<ServedServices>().EndpointPaths)
        {
            app.MapMcp(path);
        }
        if (app.ServiceProvider.GetService<CombinedConnection>() is { } combined) app.MapMcp($"/{combined.Slug}/mcp");
    }

    /// <summary>
    /// Serves each icon kept outside <c>wwwroot</c> (<see cref="MultiplexServerBuilder.UseIconFile"/>), such as an
    /// installed provider's, at <c>/icons/{slug}.png</c>. Any other service's icon is the static file
    /// <c>wwwroot/icons/{slug}.png</c>. <c>/icons</c> is open to anyone (<see cref="Identity.AccessGate"/>).
    /// </summary>
    public static void MapServiceIcons(this IEndpointRouteBuilder app)
    {
        foreach (var (slug, file) in app.ServiceProvider.GetRequiredService<ServedServices>().IconFiles)
        {
            app.MapGet($"{ServiceIdentity.IconsPath}/{slug}.png", () => Results.File(file, "image/png"));
        }
    }

    /// <summary>
    /// Makes a session the service at the endpoint the request arrived on: only that service's tools, and its
    /// own name, website and icon in <c>serverInfo</c> (<see cref="ServiceIdentity"/>).
    /// </summary>
    public static async Task ConfigureForEndpoint(HttpContext context, McpServerOptions options, CancellationToken ct)
    {
        var path = context.Request.Path.Value!.TrimEnd('/');
        var slug = path[..^"/mcp".Length].Trim('/');

        var identity = context.RequestServices.GetRequiredService<ServiceIdentity>();
        if (identity.ServerInfo(slug) is { } serverInfo)
        {
            options.ServerInfo = serverInfo;
        }
        if (identity.Instructions(slug) is { } instructions)
        {
            options.ServerInstructions = instructions;
        }

        if (context.RequestServices.GetService<CombinedConnection>() is { } combined && combined.IsAt(slug))
        {
            await combined.ConfigureAsync(context, options, ct);
            return;
        }
        options.ToolCollection = ToolsFor(options.ToolCollection, slug);
    }

    /// <summary>
    /// Notes each tool call's outcome for the agent that made it (<see cref="Auth.AgentCallNotes"/>). A call the agent
    /// itself gave up on says nothing about the connection, so it is not noted.
    /// </summary>
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> NoteCall(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, ct) =>
        {
            var notes = request.Services?.GetService<Auth.AgentCallNotes>();
            CallToolResult result;
            try
            {
                result = await next(request, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                if (notes is not null) await notes.NoteAsync(request.User, succeeded: false);
                throw;
            }
            if (notes is not null) await notes.NoteAsync(request.User, succeeded: result.IsError is not true);
            return result;
        };

    /// <summary>
    /// The tools of the service at <c>/{slug}/mcp</c>: those whose class carries <c>[McpEndpoint("&lt;slug&gt;")]</c>.
    /// Every caller that shows or runs a service's tools (an MCP session, the tools page) takes them from here, so they
    /// all see the same list.
    /// </summary>
    public static McpServerPrimitiveCollection<McpServerTool> ToolsFor(IEnumerable<McpServerTool>? tools, string slug)
    {
        var scoped = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var tool in tools ?? [])
        {
            if (SlugOf(tool) == slug) scoped.Add(tool);
        }
        return scoped;
    }

    /// <summary>The slug of the service <paramref name="tool"/> belongs to: its class's <c>[McpEndpoint]</c>; null for none.</summary>
    internal static string? SlugOf(McpServerTool tool) =>
        tool.Metadata.OfType<MethodInfo>().FirstOrDefault()?.DeclaringType?.GetCustomAttribute<McpEndpointAttribute>()?.Slug;
}
