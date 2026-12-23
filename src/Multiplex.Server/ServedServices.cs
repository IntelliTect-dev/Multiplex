namespace Multiplex.Server;

/// <summary>
/// The services this server serves, each an MCP server at <c>/{slug}/mcp</c>, in the order they were added with
/// <see cref="MultiplexServerBuilder.AddService"/>, and the icons kept outside <c>wwwroot</c>
/// (<see cref="MultiplexServerBuilder.UseIconFile"/>). Filled while the app is built; read-only once it runs.
/// </summary>
public sealed class ServedServices
{
    private readonly List<MultiplexService> _services = [];
    private readonly Dictionary<string, string> _iconFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every service served, in the order added.</summary>
    public IReadOnlyList<MultiplexService> All => _services.AsReadOnly();

    /// <summary>The MCP address of every service: <c>/{slug}/mcp</c>.</summary>
    public IReadOnlyList<string> EndpointPaths => [.. _services.Select(s => $"/{s.Slug}/mcp")];

    /// <summary>The served service at <paramref name="slug"/> (any case), or null.</summary>
    public MultiplexService? Find(string slug) => _services.FirstOrDefault(s => string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase));

    /// <summary>The full path of a service's icon kept outside <c>wwwroot</c>; null when its icon is <c>wwwroot/icons/{slug}.png</c>.</summary>
    public string? IconFileOf(string slug) => _iconFiles.GetValueOrDefault(slug);

    /// <summary>The icons kept outside <c>wwwroot</c>, by slug.</summary>
    public IReadOnlyDictionary<string, string> IconFiles => _iconFiles.AsReadOnly();

    internal void Add(MultiplexService service)
    {
        if (_services.Any(s => string.Equals(s.Slug, service.Slug, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"'{service.Slug}' is served twice. Add each service once.");
        }
        _services.Add(service);
    }

    internal void AddIconFile(string slug, string file)
    {
        if (!_services.Any(s => string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"'{slug}' is not a service this server serves; add it before its icon.");
        }
        _iconFiles[slug] = file;
    }
}
