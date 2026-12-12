namespace Multiplex.Sites.Pushover;

/// <summary>Every description an AI or a person reads for the Pushover service: its MCP tools and their parameters.</summary>
public static class PushoverDocs
{
    public const string GetAccount =
        "Lists the signed-in Pushover account's devices (name, status, client, last seen) and applications (name and the pushover.net page that shows its API token). Shows no token or key.";

    public const string RegisterDevice =
        "Registers a desktop (web browser) device on the signed-in Pushover account, as pushover.net/clients/desktop does, and returns its one-time sign-in link. Open the link in the browser that should become the device; anyone who opens it first gets that device, so do not share it. Desktop devices are free for 30 days, then need a one-time Pushover license.";

    public const string DeviceName =
        "The device name: 1 to 25 letters, digits, '-' or '_', for example Globetrotter. Pushover refuses a name the account already uses.";

    public const string CreateApplication =
        "Creates a Pushover application (an API token for sending notifications) on the signed-in account, as pushover.net/apps/build does. Creating one accepts Pushover's Terms of Service (https://pushover.net/terms) for it: set accept_terms only when the person has said they accept them. Returns the application's pushover.net page, which shows its token; the token itself is never returned here. Pushover creates applications only once the account's e-mail address is verified.";

    /// <summary>The client method behind <see cref="CreateApplication"/>: unlike the tool, it returns the token.</summary>
    public const string CreateApplicationWithToken =
        "Creates a Pushover application on the signed-in account, as pushover.net/apps/build does, and returns its API token. acceptTerms must be true: it states that the account's owner accepts Pushover's Terms of Service (https://pushover.net/terms) for this application. The token lets anyone send in the application's name: store it like a password.";

    public const string ApplicationName = "The application's name, 1 to 50 characters; notifications without a title show it.";

    public const string AcceptTerms = "True only when the person has accepted Pushover's Terms of Service for this application.";

    public const string ApplicationDescription = "Optional description.";

    public const string ApplicationUrl = "Optional website address, such as https://example.com.";
}
