using System.Reflection;
using Multiplex.Hosting;
using Multiplex.Web.Providers;

namespace Multiplex.Tests.Providers;

/// <summary>
/// The client-side pieces moved from Multiplex.Hosting to Multiplex.Core (#473) so a site's client also loads in
/// PowerShell. A provider built against Multiplex.Hosting 1.3 or earlier names them in Multiplex.Hosting: the
/// forwards must send it on, or it would fail to load.
/// </summary>
public sealed class CoreForwardingTests
{
    private static readonly Assembly Hosting = typeof(IMultiplexProvider).Assembly;
    private static readonly Assembly Core = typeof(SiteGate).Assembly;

    [Fact]
    public void Every_public_type_of_Multiplex_Core_is_forwarded_from_Multiplex_Hosting()
    {
        Assert.Equal("Multiplex.Core", Core.GetName().Name);
        var forwarded = Hosting.GetForwardedTypes().ToHashSet();
        Assert.All(Core.GetExportedTypes(), t => Assert.Contains(t, forwarded));
    }

    [Fact]
    public void A_name_resolved_against_Multiplex_Hosting_reaches_the_moved_type()
    {
        var type = Type.GetType("Multiplex.Hosting.SiteGate, Multiplex.Hosting", throwOnError: true);

        Assert.Same(typeof(SiteGate), type);
    }

    [Fact]
    public void Multiplex_Core_needs_no_ASP_NET_Core_so_PowerShell_can_load_it() =>
        Assert.DoesNotContain(Core.GetReferencedAssemblies(), a => a.Name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
            || a.Name.StartsWith("Microsoft.Extensions", StringComparison.Ordinal) || a.Name == "Multiplex.Hosting");

    [Fact]
    public void A_provider_shares_Multiplex_Core_with_the_host() => Assert.True(ProviderRules.IsShared("Multiplex.Core"));
}
