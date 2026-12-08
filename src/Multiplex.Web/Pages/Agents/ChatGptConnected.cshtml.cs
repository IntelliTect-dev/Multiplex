using Microsoft.AspNetCore.Mvc.RazorPages;
using Multiplex.Server.Auth;

namespace Multiplex.Web.Pages.Agents;

/// <summary>
/// Where the person lands after signing in to a service that Add to ChatGPT started (#360): Multiplex finished the
/// sign-in with ChatGPT itself and says here how it went. The query says only which service and the outcome.
/// </summary>
public class ChatGptConnectedModel(AuthenticatedEndpoints endpoints) : PageModel
{
    public string Title { get; private set; } = "";
    public string Message { get; private set; } = "";

    public void OnGet(string? service, string? outcome)
    {
        var known = endpoints.All.FirstOrDefault(s => string.Equals(s.Slug, service, StringComparison.OrdinalIgnoreCase));
        var name = known is null ? "The service" : IndexModel.ConnectorName(known);
        (Title, Message) = outcome switch
        {
            "connected" => ("Connected to ChatGPT", $"{name} is connected to your ChatGPT account. You can close this tab."),
            "signed-out" => ("Not connected", $"ChatGPT no longer accepts your saved sign-in, so {name} was not connected. Connect ChatGPT again on Multiplex, then click Add to ChatGPT again."),
            "no-session" => ("Not connected", $"Multiplex no longer holds your ChatGPT sign-in, so {name} was not connected. Connect ChatGPT again on Multiplex, then click Add to ChatGPT again."),
            "blocked" => ("Not connected", $"ChatGPT asked for a bot check, which Multiplex does not answer. Open {name} in ChatGPT's Settings, Apps, and click Connect there."),
            _ => ("Not connected", $"ChatGPT did not finish connecting {name}. Open it in ChatGPT's Settings, Apps, and click Connect there, or click Add to ChatGPT again."),
        };
    }
}
