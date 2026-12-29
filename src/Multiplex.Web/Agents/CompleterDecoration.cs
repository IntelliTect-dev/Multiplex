using Multiplex.Server.Sites;

namespace Multiplex.Web.Agents;

/// <summary>Wraps the authorization completer, so a sign-in that an "Add to" button started is finished with the agent by Multiplex.</summary>
internal static class CompleterDecoration
{
    /// <summary>Call after <c>AddMultiplexServer</c>, which registers the completer; the one added last sees a sign-in first.</summary>
    public static IServiceCollection WrapCompleter(this IServiceCollection services, Func<IServiceProvider, IAuthorizationCompleter, IAuthorizationCompleter> wrap)
    {
        var inner = services.Last(d => d.ServiceType == typeof(IAuthorizationCompleter));
        services.Remove(inner);
        services.AddSingleton(sp => wrap(sp, (IAuthorizationCompleter)(inner.ImplementationFactory?.Invoke(sp)
            ?? inner.ImplementationInstance
            ?? ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!))));
        return services;
    }
}
