using System.ComponentModel;
using Multiplex.Hosting;
using ModelContextProtocol.Server;

namespace Multiplex.Server.SampleHost;

/// <summary>The sample service's tools, served at <c>/sample/mcp</c> only.</summary>
[McpServerToolType]
[McpEndpoint("sample")]
public static class SampleTools
{
    [McpServerTool(Name = "sample_echo"), Description("Says back what it is given.")]
    public static string Echo([Description("What to say back.")] string text) => text;
}
