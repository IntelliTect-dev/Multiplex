using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.GoogleRecorder;

namespace Multiplex.Web.Services.GoogleRecorder;

/// <summary>
/// Google Recorder (#532), as the person's own Google account: its tools list the person's recordings and read their
/// transcripts. They change nothing.
/// </summary>
public sealed class GoogleRecorderProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
        [
            new(GoogleRecorderServiceRegistration.Slug, GoogleRecorderServiceRegistration.DisplayName, "https://recorder.google.com/")
            {
                SignIn = typeof(GoogleRecorderSignInDefinition),
                Stage = ServiceStage.Beta,
                Warning = "Unproven until the owner signs in once. It uses Google Recorder's own web calls, which can change without notice. "
                          + "Google may refuse a browser sign-in it thinks is automated, and the saved sign-in covers your whole Google account.",
            },
        ];

    public void Register(IServiceCollection services, IConfiguration configuration) => services.AddGoogleRecorderService();
}

public static class GoogleRecorderServiceRegistration
{
    public const string Slug = "googlerecorder";

    public const string DisplayName = "Google Recorder";

    /// <summary>One client, and so one gate, for the whole host: Google sees one address, however many people use Multiplex.</summary>
    public static IServiceCollection AddGoogleRecorderService(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            return new GoogleRecorderClient(new HttpClient(GoogleRecorderClient.CreateHandler()), GoogleRecorderClient.CreateGate(time), time,
                sp.GetRequiredService<ILogger<GoogleRecorderClient>>());
        });
        services.TryAddSingleton<GoogleRecorderRenewals>();
        services.TryAddScoped<GoogleRecorderAccount>();
        return services;
    }
}
