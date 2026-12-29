using System.Net;
using Multiplex.Secrets;

namespace Multiplex.Server.SignIn;

/// <summary>
/// <c>/account/bitwarden</c>: a person signed in to Multiplex links their own Bitwarden Secrets Manager project, so their
/// site sessions live there and their PowerShell modules share them (#472), or unlinks it. The access gate lets only a
/// signed-in person reach these pages; each acts on that person alone. The access token is never shown back or logged.
/// </summary>
public static class BitwardenEndpoints
{
    public const string Path = "/account/bitwarden";

    public static IEndpointRouteBuilder MapBitwardenPages(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, ShowAsync);
        endpoints.MapPost(Path + "/link", LinkAsync);
        endpoints.MapPost(Path + "/unlink", UnlinkAsync);
        return endpoints;
    }

    private static async Task ShowAsync(HttpContext context)
    {
        if (Person(context) is not { } person)
        {
            await SignInFirstAsync(context);
            return;
        }
        BitwardenAccess? access;
        try
        {
            access = await context.RequestServices.GetRequiredService<BitwardenLinks>().GetAccessAsync(person.Owner, context.RequestAborted);
        }
        catch (SecretVaultException ex)
        {
            await WriteAsync(context, 200, nonce => BitwardenHtml.Linked(nonce, person.Email, null, ConnectEndpoints.Token(context), ex.Message));
            return;
        }
        await WriteAsync(context, 200, nonce => access is null
            ? BitwardenHtml.NotLinked(nonce, person.Email, ConnectEndpoints.Token(context))
            : BitwardenHtml.Linked(nonce, person.Email, access, ConnectEndpoints.Token(context)));
    }

    private static async Task LinkAsync(HttpContext context)
    {
        if (Person(context) is not { } person)
        {
            await SignInFirstAsync(context);
            return;
        }
        if (!await ConnectEndpoints.ValidAntiforgeryAsync(context)) return;
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var token = form["token"].ToString();
        var scope = form["scope"].ToString();
        if (string.IsNullOrWhiteSpace(token) || !BitwardenAccess.TryParseScope(scope, out var organization, out var project))
        {
            await WriteAsync(context, 400, nonce => BitwardenHtml.NotLinked(nonce, person.Email, ConnectEndpoints.Token(context),
                "Enter the access token, and the organization id (or organization id/project id)."));
            return;
        }

        var access = new BitwardenAccess(token, organization, project);
        try
        {
            var result = await context.RequestServices.GetRequiredService<BitwardenLinking>().LinkAsync(person.Owner, access, context.RequestAborted);
            var kept = result.KeptOnServer == 0 ? ""
                : $" {Sessions(result.KeptOnServer)} too large for Secrets Manager stayed on this server.";
            await WriteAsync(context, 200, nonce => ConnectHtml.Message(nonce, "Bitwarden linked",
                $"Your site sessions and assistant sign-ins are now kept in your Bitwarden Secrets Manager project. {Sessions(result.Moved)} moved there from this server.{kept}",
                Path, "Back to Bitwarden settings"));
        }
        catch (Exception ex) when (ex is SecretVaultException or InvalidOperationException)
        {
            // Both messages are written for the person and hold no token or value.
            await WriteAsync(context, 400, nonce => BitwardenHtml.NotLinked(nonce, person.Email, ConnectEndpoints.Token(context),
                "Bitwarden was not linked, and nothing changed on this server. " + ex.Message));
        }
    }

    private static async Task UnlinkAsync(HttpContext context)
    {
        if (Person(context) is not { } person)
        {
            await SignInFirstAsync(context);
            return;
        }
        if (!await ConnectEndpoints.ValidAntiforgeryAsync(context)) return;
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var copy = form["force"].ToString() != "1";
        try
        {
            var copied = await context.RequestServices.GetRequiredService<BitwardenLinking>().UnlinkAsync(person.Owner, copy, context.RequestAborted);
            await WriteAsync(context, 200, nonce => ConnectHtml.Message(nonce, "Bitwarden unlinked", copy
                    ? $"This server keeps your site sessions again. {Sessions(copied)} copied back. Site sessions are still in Bitwarden too, for your PCs."
                    : "This server keeps your site sessions again. Nothing was copied back, so sign in to each site, and connect ChatGPT, again when you use it.",
                Path, "Back to Bitwarden settings"));
        }
        catch (SecretVaultException ex)
        {
            await WriteAsync(context, 502, nonce => BitwardenHtml.UnlinkFailed(nonce, ConnectEndpoints.Token(context), ex.Message));
        }
    }

    private static string Sessions(int count) => count == 1 ? "1 session" : $"{count} sessions";

    private static Identity.MultiplexPerson? Person(HttpContext context) => Identity.MultiplexIdentity.PersonOf(context.User);

    private static Task SignInFirstAsync(HttpContext context) =>
        WriteAsync(context, 403, nonce => ConnectHtml.Message(nonce, "Sign in first", "Sign in to Multiplex to change where your site sessions are kept."));

    private static Task WriteAsync(HttpContext context, int status, Func<string, string> render) =>
        ConnectEndpoints.WriteHtmlAsync(context, status, render);
}

/// <summary>The Bitwarden settings pages.</summary>
internal static class BitwardenHtml
{
    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    public static string NotLinked(string nonce, string email, FormToken token, string? error = null) =>
        ConnectHtml.Page(nonce, "Bitwarden", $"""
            <h1>Keep your sessions in Bitwarden</h1>
            <p>This server keeps the site sessions and assistant sign-ins (such as ChatGPT's) of <strong>{E(email)}</strong>. Link your own Bitwarden Secrets Manager project to keep them there instead. Your PowerShell modules then use the same sessions, so you sign in to each site once.</p>
            {(error is null ? "" : $"""<p class="warning" role="alert">{E(error)}</p>""")}
            <ol>
              <li>In your own Bitwarden organization, open Secrets Manager and make a project, such as <em>sessions</em>.</li>
              <li>Make a machine account with read and write access to that project only, and make an access token for it.</li>
              <li>Enter the token and your organization id here. Your current sessions move to Bitwarden, so you do not sign in again.</li>
            </ol>
            <form method="post" action="{BitwardenEndpoints.Path}/link" autocomplete="off">
              {token.Html}
              <label>Access token <input name="token" type="password" required autocomplete="off" spellcheck="false"></label>
              <label>Organization id, or organization id/project id <input name="scope" required autocomplete="off" spellcheck="false" placeholder="00000000-0000-0000-0000-000000000000"></label>
              <button type="submit">Link Bitwarden</button>
            </form>
            <p class="muted">Only sessions and tokens go to Secrets Manager. Your passwords stay in your own vault. Bitwarden's US cloud only.</p>
            """);

    public static string Linked(string nonce, string email, BitwardenAccess? access, FormToken token, string? error = null) =>
        ConnectHtml.Page(nonce, "Bitwarden", $"""
            <h1>Your sessions are in Bitwarden</h1>
            <p>The site sessions and assistant sign-ins of <strong>{E(email)}</strong> are kept in your Bitwarden Secrets Manager project{(access is null ? "" : $" (organization {E(access.OrganizationId.ToString())}{(access.ProjectId is { } p ? $", project {E(p.ToString())}" : "")})")}.</p>
            {(error is null ? "" : $"""<p class="warning" role="alert">{E(error)}</p>""")}
            <form method="post" action="{BitwardenEndpoints.Path}/unlink">
              {token.Html}
              <button type="submit">Unlink Bitwarden</button>
            </form>
            <p class="muted">Unlinking copies them back to this server. Your site sessions also stay in Bitwarden for your PCs.</p>
            """);

    public static string UnlinkFailed(string nonce, FormToken token, string error) =>
        ConnectHtml.Page(nonce, "Bitwarden", $"""
            <h1>Bitwarden is still linked</h1>
            <p class="warning" role="alert">{E(error)}</p>
            <p>Your sessions could not be copied back, so nothing changed. You can unlink anyway. Then sign in to each site again when you use it.</p>
            <form method="post" action="{BitwardenEndpoints.Path}/unlink">
              {token.Html}
              <input type="hidden" name="force" value="1">
              <button type="submit">Unlink without copying</button>
            </form>
            <a href="{BitwardenEndpoints.Path}">Keep Bitwarden linked</a>
            """);
}
