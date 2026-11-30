using Multiplex.Web.Providers;

namespace Multiplex.Tests.Providers;

/// <summary>
/// The version rule (#186): a provider loads only into a Multiplex whose shared libraries have its major version
/// and are at least as new, because the host's copy is the one the provider runs with.
/// </summary>
public sealed class ProviderRulesTests
{
    [Theory]
    [InlineData("1.0.0.0", "1.0.0.0")]
    [InlineData("1.4.0.0", "1.2.0.0")]
    [InlineData("25.0.0.0", "25.0.0.0")]
    public void A_provider_built_against_the_same_major_version_or_older_fits(string host, string provider) =>
        Assert.Null(ProviderRules.VersionProblem("Multiplex.Hosting", Version.Parse(host), Version.Parse(provider)));

    [Fact]
    public void A_provider_built_against_a_newer_version_than_the_host_does_not_fit()
    {
        var problem = ProviderRules.VersionProblem("ModelContextProtocol.Core", new Version(2, 4, 0, 0), new Version(2, 5, 0, 0));

        Assert.Equal("it needs ModelContextProtocol.Core 2.5.0.0, newer than this Multiplex's 2.4.0.0", problem);
    }

    [Theory]
    [InlineData("2.4.0.0", "1.9.0.0")]
    [InlineData("2.4.0.0", "3.0.0.0")]
    public void A_provider_built_against_another_major_version_does_not_fit(string host, string provider)
    {
        var problem = ProviderRules.VersionProblem("PuppeteerSharp", Version.Parse(host), Version.Parse(provider));

        Assert.Equal($"it was built for PuppeteerSharp {Version.Parse(provider).Major}.x, and this Multiplex has {host}", problem);
    }

    [Fact]
    public void Only_the_libraries_a_provider_shares_with_the_host_are_checked()
    {
        Assert.True(ProviderRules.IsShared("Multiplex.Hosting"));
        Assert.True(ProviderRules.IsShared("ModelContextProtocol"));
        Assert.True(ProviderRules.IsShared("ModelContextProtocol.Core"));
        Assert.True(ProviderRules.IsShared("PuppeteerSharp"));
        Assert.False(ProviderRules.IsShared("CodiwomplerSocialMedia.Polarsteps"));
    }
}
