using System.Runtime.CompilerServices;
using Multiplex.Hosting;

// These types moved to Multiplex.Core (#473), so a site's client can use them without ASP.NET Core. Forwarding keeps
// a provider built against Multiplex.Hosting 1.3 or earlier working: it finds them here, and the runtime sends it on.
[assembly: TypeForwardedTo(typeof(CircuitBreaker))]
[assembly: TypeForwardedTo(typeof(RobotsRules))]
[assembly: TypeForwardedTo(typeof(SiteException))]
[assembly: TypeForwardedTo(typeof(SiteBlockedException))]
[assembly: TypeForwardedTo(typeof(SiteHandOverException))]
[assembly: TypeForwardedTo(typeof(SiteLayoutChangedException))]
[assembly: TypeForwardedTo(typeof(SiteBusyException))]
[assembly: TypeForwardedTo(typeof(SiteNotFoundException))]
[assembly: TypeForwardedTo(typeof(SiteUnavailableException))]
[assembly: TypeForwardedTo(typeof(SiteRequestKind))]
[assembly: TypeForwardedTo(typeof(SiteGateOptions))]
[assembly: TypeForwardedTo(typeof(SiteGate))]
[assembly: TypeForwardedTo(typeof(HandOverView))]
[assembly: TypeForwardedTo(typeof(HandOverPicture))]
[assembly: TypeForwardedTo(typeof(HandOverOutcome))]
[assembly: TypeForwardedTo(typeof(HandOverResult))]
[assembly: TypeForwardedTo(typeof(ISiteHandOver))]
