namespace Multiplex.Hosting;

/// <summary>
/// How far along a service is (#172). A service that uses a site's private API can break without notice, and the
/// site may lock the account that uses it, sometimes for good. Such a service starts in <see cref="Beta"/>: anyone on
/// the allowlist may still connect it, but it warns them first. Once it has proved itself it moves to
/// <see cref="Production"/>, which is one change to its registration.
/// </summary>
public enum ServiceStage
{
    /// <summary>Proven: it shows no warning.</summary>
    Production,

    /// <summary>
    /// Not yet proven. It says "(Beta)" after its name in its <c>serverInfo</c>, and its warning
    /// (its own one-line warning after "This service is in Beta and may have problems.") wherever a person or their assistant meets it: the connect
    /// page before anything starts, the home page, its <c>initialize</c> instructions and its resource metadata.
    /// </summary>
    Beta,
}
