using System.Text.Json;

namespace Multiplex.Web.Services.GoogleTakeout;

/// <summary>
/// A notice on the server owner's phone, through Pushover, with the application token and user key that the server's
/// scheduled jobs already use (<c>~/multiplex/pushover.env</c>, #396).
/// </summary>
public sealed class OwnerNotice(HttpClient http, IConfiguration configuration, ILogger<OwnerNotice> log)
{
    public static readonly Uri Messages = new("https://api.pushover.net/1/messages.json");

    private string? Token => Setting("PUSHOVER_APP_TOKEN");
    private string? User => Setting("PUSHOVER_USER_KEY");

    /// <summary>Whether the server has what it needs to send one.</summary>
    public bool IsSetUp => Token is not null && User is not null;

    /// <summary>Whether Pushover accepted the notice. It never throws for a failed one, and never logs the keys or the text.</summary>
    public async Task<bool> SendAsync(string title, string message, Uri link, CancellationToken ct)
    {
        if (Token is not { } token || User is not { } user) return false;
        try
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = token,
                ["user"] = user,
                ["title"] = title,
                ["message"] = message.Length <= 1024 ? message : message[..1023] + "…",
                ["url"] = link.AbsoluteUri,
            });
            using var response = await http.PostAsync(Messages, form, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (answer.RootElement.TryGetProperty("status", out var status) && status.TryGetInt32(out var value) && value == 1) return true;
            }
            log.LogWarning("Pushover did not take a notice (HTTP {Status}).", (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning("Pushover did not take a notice ({Error}).", ex.GetType().Name);
        }
        return false;
    }

    private string? Setting(string name) => configuration[name]?.Trim() is { Length: > 0 } value ? value : null;
}
