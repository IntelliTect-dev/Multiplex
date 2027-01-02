using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Multiplex.Server.Sites;

namespace Multiplex.Server.SignIn;

public static class SignInServiceCollectionExtensions
{
    /// <summary>
    /// Registers the connect pages' services: live sign-in browsers, encrypted per-person
    /// site sessions (<see cref="ISiteSessionStore"/>) and their refresher
    /// (<see cref="ISiteSessionRefresher"/>). Add each site with <see cref="SiteSignInBuilder.AddSite{T}"/>.
    /// Needs <see cref="IAuthorizationCompleter"/> and <see cref="IGrantRevoker"/> from Auth/ at run
    /// time; without them the connect pages say so instead of failing to start.
    /// </summary>
    public static SiteSignInBuilder AddSiteSignIn(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SignInOptions>().Bind(configuration.GetSection("SignIn"));
        services.AddMultiplexDataProtection();
        services.AddAntiforgery();
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddSingleton<SignInPaths>();
        services.TryAddSingleton<SiteBrowserManager>();
        // A person who links Bitwarden keeps their sessions in their own Secrets Manager project (#472).
        services.TryAddSingleton<ISecretVaultFactory, BitwardenSecretVaultFactory>();
        services.TryAddSingleton<BitwardenLinks>();
        services.TryAddSingleton<BitwardenLinking>();
        services.TryAddSingleton<SiteSessionStore>();
        services.TryAddSingleton<ISiteSessionStore>(sp => sp.GetRequiredService<SiteSessionStore>());
        services.TryAddSingleton<SiteAccountIndex>();
        services.TryAddSingleton<LiveSignInRegistry>();
        services.TryAddSingleton<SiteSessionRefresher>();
        services.TryAddSingleton<ISiteSessionRefresher>(sp => sp.GetRequiredService<SiteSessionRefresher>());
        services.TryAddSingleton<DirectSignIn>();
        services.TryAddSingleton<PersonSiteAccounts>();
        services.TryAddSingleton<OptionalSiteAccount>();
        // What a service that uses other services' sign-ins may read of them (#367).
        services.TryAddSingleton<IUsedSiteSessions, UsedSiteSessions>();
        // First: a renamed service's sign-ins move to its new slug before anything else reads the folders (#371).
        services.AddHostedService<SiteDataMover>();
        // Then a grouped site's own profiles move into its sign-in group's shared folder (#439), before the sweeps look.
        services.AddHostedService<SignInGroupProfileMover>();
        services.AddHostedService<UnownedSiteDataSweeper>();
        services.AddHostedService<StaleProfileSweeper>();
        services.AddHostedService<RetiredAccountListNotice>();
        return new SiteSignInBuilder(services);
    }

    /// <summary>
    /// Adds a secret kept per person beside their site sessions, Bitwarden included (#550); get its store as the keyed
    /// service named <see cref="PersonalSecret.Agent"/>.
    /// </summary>
    public static IServiceCollection AddPersonalSecret(this IServiceCollection services, PersonalSecret secret)
    {
        services.AddKeyedSingleton(secret.Agent, (sp, _) => ActivatorUtilities.CreateInstance<PersonalSecretStore>(sp, secret));
        // Also in the plain list, where linking Bitwarden finds every one of them.
        services.AddSingleton(sp => sp.GetRequiredKeyedService<PersonalSecretStore>(secret.Agent));
        return services;
    }
}

public sealed class SiteSignInBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;

    /// <summary>Adds one site's sign-in definition (resolved from DI, so it may take configuration).</summary>
    public SiteSignInBuilder AddSite<TDefinition>() where TDefinition : class, ISiteSignInDefinition
    {
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISiteSignInDefinition, TDefinition>());
        return this;
    }

    /// <summary>Adds one site's sign-in definition by type, as a provider names it (<see cref="MultiplexService.SignIn"/>).</summary>
    public SiteSignInBuilder AddSite(Type definition)
    {
        if (!typeof(ISiteSignInDefinition).IsAssignableFrom(definition))
            throw new ArgumentException($"{definition.FullName} is not an ISiteSignInDefinition.", nameof(definition));
        Services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(ISiteSignInDefinition), definition));
        return this;
    }
}
