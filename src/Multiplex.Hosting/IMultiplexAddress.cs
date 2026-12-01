namespace Multiplex.Hosting;

/// <summary>
/// This Multiplex's public address (<c>Multiplex:PublicBaseUrl</c>, no trailing slash), for a service that puts a
/// link to one of its own pages in a tool's answer, such as a robot-check hand-over page (#83).
/// </summary>
public interface IMultiplexAddress
{
    /// <summary>The origin, e.g. <c>https://pc.tailnet.ts.net</c>.</summary>
    string BaseUrl { get; }
}