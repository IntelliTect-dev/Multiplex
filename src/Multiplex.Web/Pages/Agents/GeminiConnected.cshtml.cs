using Microsoft.AspNetCore.Mvc.RazorPages;
using Multiplex.Server.Auth;

namespace Multiplex.Web.Pages.Agents;

/// <summary>
/// Where the person lands after the sign-in that Add to Gemini started (#316): Multiplex finished it with Gemini itself and
/// says here how it went. The query says only which service and the outcome.
/// </summary>
public class GeminiConnectedModel(AuthenticatedEndpoints endpoints) : PageModel
{
    public string Title { get; private set; } = "";
    public string Message { get; private set; } = "";

    public void OnGet(string? service, string? outcome)
    {
        var known = endpoints.All.FirstOrDefault(s => string.Equals(s.Slug, service, StringComparison.OrdinalIgnoreCase));
        var name = known is null ? "The service" : IndexModel.ConnectorName(known);
        (Title, Message) = outcome switch
        {
            "connected" => ("Added to Gemini", $"{name} is in your Gemini. You can close this tab."),
            "signed-out" => ("Not added", $"Google no longer accepts your saved sign-in, so {name} was not added. Sign in to Google again on Multiplex, then click Add to Gemini again."),
            "blocked" => ("Not added", $"Google asked for a check that only you can answer, so {name} was not added. Open Gemini yourself, then click Add to Gemini again later."),
            "refused" => ("Not added", $"Gemini refused to add {name}. Custom apps need a personal Google account, not a work or school one."),
            _ => ("Not added", $"Gemini did not finish adding {name}. Click Add to Gemini again, or add it in Gemini's Developer Mode."),
        };
    }
}
