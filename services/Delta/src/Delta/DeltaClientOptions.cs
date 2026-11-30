using System.Reflection;

namespace Multiplex.Sites.Delta;

/// <summary>Settings for <see cref="DeltaClient"/>.</summary>
public sealed class DeltaClientOptions
{
    /// <summary>Where the client's own documentation lives; it is named in the User-Agent.</summary>
    public const string InfoUrl = "https://github.com/IntelliTect-dev/Multiplex/tree/main/services/Delta";

    /// <summary>delta.com, or a stand-in for tests.</summary>
    public Uri BaseAddress { get; set; } = new("https://www.delta.com/");

    /// <summary>The longest one request may take. Receipt uploads count as one request each.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The clock that dates a submitted request (Delta's form sends the date and time it was submitted).</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// The User-Agent the client sends. It names this project honestly, but carries no link: delta.com's firewall
    /// answers HTTP 444 "Access Denied" to a User-Agent holding a URL, and 200 to the same name without one
    /// (probed 2026-11-30, docs/protocol.md). <see cref="InfoUrl"/> is where the name leads.
    /// </summary>
    public static string UserAgent { get; } = $"Multiplex-Delta/{Version} (personal reimbursement assistant)";

    private static string Version =>
        typeof(DeltaClientOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0";
}
