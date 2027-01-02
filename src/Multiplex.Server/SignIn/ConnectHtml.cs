using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Multiplex.Server.Sites;

namespace Multiplex.Server.SignIn;

/// <summary>A form's antiforgery field, rendered into every POST form.</summary>
public sealed record FormToken(string FieldName, string Value)
{
    public string Html => $"""<input type="hidden" name="{E(FieldName)}" value="{E(Value)}">""";

    private static string E(string s) => WebUtility.HtmlEncode(s);
}

/// <summary>A site that the service being connected uses (#367), and the person's accounts there that have a session.</summary>
public sealed record UsedSite(string Slug, string DisplayName, IReadOnlyList<SiteAccount> Accounts);

/// <summary>
/// The connect pages' HTML. Self-contained (no CDNs, fonts or external files), phone-first,
/// dark-mode aware; scripts and styles carry a per-response CSP nonce. Every dynamic value is
/// HTML-encoded; the live page's settings travel as JSON in a non-executable script block.
/// </summary>
public static class ConnectHtml
{
    public static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>
    /// For a service that acts on a person's site account: who is asking, for whom, and the ways on: "Continue as"
    /// one of this person's own saved accounts (#259), with the live sign-in folded under "Use a different account" (#547), or,
    /// with no saved account, the live sign-in alone. Only the person's own saved
    /// accounts are passed in; another person's are never shown.
    /// </summary>
    public static string SignIn(string nonce, ISiteSignInDefinition site, PendingAuthorization pending, string personEmail, FormToken token,
        IReadOnlyList<SiteAccount> savedAccounts, string? stageNotice = null, bool inBitwarden = false, bool optional = false)
    {
        var p = Uri.EscapeDataString(pending.Id);
        var continueForm = savedAccounts.Count == 0 ? "" : $"""
            <form method="post" action="/connect/{E(site.Slug)}/continue?p={p}" data-busy="Checking your {E(site.DisplayName)} session…">
              {token.Html}
              {string.Concat(savedAccounts.Select(a => $"""<button type="submit" name="account" value="{E(a.AccountId)}">Continue as {E(Label(a, savedAccounts))}</button>"""))}
            </form>
            """;
        var liveSignIn = $"""
            <form method="post" action="/connect/{E(site.Slug)}/start?p={p}" data-busy="Opening {E(site.DisplayName)}…">
              {token.Html}
              <button type="submit" class="{(savedAccounts.Count == 0 ? "" : "secondary")}">{E(savedAccounts.Count == 0 ? $"Sign in to {site.DisplayName}" : "Sign in with a different account")}</button>
            </form>
            <p class="muted">You sign in on {E(site.DisplayName)}'s own page, shown live here.</p>
            <p class="warning">What you type there, including your password, goes through this Multiplex server on its way to {E(site.DisplayName)}. This server never logs it.</p>
            """;
        // Already signed in, here or on another site of the sign-in group: that sign-in is the way on, and the live one is folded away (#547).
        var ways = savedAccounts.Count == 0 ? liveSignIn : $"""
            <p>Multiplex already has your {E(site.DisplayName)} sign-in, so you should not need to sign in again.</p>
            {continueForm}
            <details>
              <summary>Use a different account</summary>
              {liveSignIn}
            </details>
            """;
        return Page(nonce, $"Connect to {site.DisplayName}", $"""
            {Asking(site, pending, personEmail, savedAccounts.Count > 0)}
            {StageWarning(stageNotice)}
            {ways}
            {(optional ? SharedSignIn(site) : "")}
            {(optional && !DirectSignIn.IsDirect(pending.Id) && !IsUsed(site, pending) ? WithoutSignIn(site, pending, token) : "")}
            {KeptWhere(inBitwarden, browser: true)}
            {CancelForm(site.Slug, token, "p", pending.Id, IsUsed(site, pending) ? $"Back to {pending.ServiceName}" : "Cancel")}
            """, BusyScript);
    }

    /// <summary>
    /// A service with an optional sign-in acts on the person's account for every app they connected to it, also one
    /// connected before without signing in, so the page says so before they sign in (#579).
    /// </summary>
    private static string SharedSignIn(ISiteSignInDefinition site) => $"""
        <p>Once you sign in, every app you connected to {E(site.DisplayName)} on this Multiplex server can use this account, also one you connected earlier without signing in. To end an app's connection, use the <a href="/" target="_blank" rel="noopener">home page</a>.</p>
        """;

    /// <summary>The way on without the site's sign-in, for a service that also works without one (#579).</summary>
    private static string WithoutSignIn(ISiteSignInDefinition site, PendingAuthorization pending, FormToken token) => $"""
        <form method="post" action="/connect/{E(site.Slug)}/allow?p={Uri.EscapeDataString(pending.Id)}">
          {token.Html}
          <button type="submit" class="secondary">Use without signing in</button>
        </form>
        <p class="muted">Tools that need your {E(site.DisplayName)} account then give you a link to sign in.</p>
        """;

    /// <summary>
    /// For a site that signs in with a plain form (<see cref="ISiteFormSignIn"/>, #406): "Continue as" a saved account, or
    /// the site's own fields, posted to this server, which signs in to the site over HTTPS with no browser. Only an
    /// e-mail is ever written back into the page (<paramref name="values"/>); a password or code never is.
    /// </summary>
    public static string FormSignIn(string nonce, ISiteFormSignIn site, PendingAuthorization pending, string personEmail, FormToken token,
        IReadOnlyList<SiteAccount> savedAccounts, IReadOnlyList<SiteFormField> fields, string? message = null,
        IReadOnlyDictionary<string, string>? values = null, string? stageNotice = null, bool inBitwarden = false)
    {
        var p = Uri.EscapeDataString(pending.Id);
        var continueForm = savedAccounts.Count == 0 ? "" : $"""
            <form method="post" action="/connect/{E(site.Slug)}/continue?p={p}" data-busy="Checking your {E(site.DisplayName)} session…">
              {token.Html}
              {string.Concat(savedAccounts.Select(a => $"""<button type="submit" name="account" value="{E(a.AccountId)}">Continue as {E(Label(a, savedAccounts))}</button>"""))}
            </form>
            <p class="muted">Or sign in with another account:</p>
            """;
        var inputs = string.Concat(fields.Select(f =>
        {
            var (type, auto, mode) = f.Kind switch
            {
                SiteFormFieldKind.Email => ("email", "username", "email"),
                SiteFormFieldKind.Password => ("password", "current-password", "text"),
                _ => ("text", "one-time-code", "numeric"),
            };
            var value = f.Kind == SiteFormFieldKind.Email && values?.GetValueOrDefault(f.Name) is { } v ? $""" value="{E(v)}" """ : " ";
            return $"""
                <label>{E(f.Label)}
                  <input type="{type}" name="{E(f.Name)}" autocomplete="{auto}" inputmode="{mode}" autocapitalize="none" spellcheck="false" maxlength="200" required{value}>
                </label>
                """;
        }));
        var hint = site.SignInHint is { } h ? $"""<p class="hint muted">{E(h)}</p>""" : "";
        return Page(nonce, $"Connect to {site.DisplayName}", $"""
            {Asking(site, pending, personEmail)}
            {StageWarning(stageNotice)}
            {continueForm}
            {(message is null ? "" : $"""<p class="notice" role="alert">{E(message)}</p>""")}
            <form method="post" action="/connect/{E(site.Slug)}/form?p={p}" data-busy="Signing in to {E(site.DisplayName)}…" class="fields">
              {token.Html}
              {inputs}
              <button type="submit">Sign in to {E(site.DisplayName)}</button>
            </form>
            {TypedWarning(site.DisplayName, fields)}
            {hint}
            {KeptWhere(inBitwarden, browser: false)}
            {CancelForm(site.Slug, token, "p", pending.Id, IsUsed(site, pending) ? $"Back to {pending.ServiceName}" : "Cancel")}
            """, BusyScript);
    }

    /// <summary>
    /// Where the session of this sign-in is kept, and the way to change it (#563). The link opens in a new tab, so the
    /// connection in progress is not lost. Only the saved session goes to Bitwarden: the profile of a
    /// <paramref name="browser"/> sign-in stays on this server.
    /// </summary>
    private static string KeptWhere(bool inBitwarden, bool browser)
    {
        var (where, link) = inBitwarden
            ? ("in your Bitwarden Secrets Manager project" + (browser ? ". The data of the sign-in's browser stays on this server" : ""), "Bitwarden settings")
            : ("encrypted on this server", "Keep it in Bitwarden instead");
        return $"""<p class="muted">Multiplex keeps the saved session {where}. <a href="{BitwardenEndpoints.Path}" target="_blank" rel="noopener">{link}</a></p>""";
    }

    /// <summary>
    /// The warning that what is typed goes through this server, only when there is something to type (#504): a site that
    /// signs in elsewhere, such as Trakt's device flow, has no fields, and its password never reaches this server.
    /// </summary>
    private static string TypedWarning(string displayName, IReadOnlyList<SiteFormField> fields)
    {
        if (fields.Count == 0) return "";
        var site = E(displayName);
        return fields.Any(f => f.Kind == SiteFormFieldKind.Password)
            ? $"""<p class="warning">What you type here, including your password, goes through this Multiplex server on its way to {site}. This server never logs it, and keeps only {site}'s session, not your password.</p>"""
            : $"""<p class="warning">What you type here goes through this Multiplex server on its way to {site}. This server never logs it, and keeps only {site}'s session.</p>""";
    }

    /// <summary>
    /// What a saved account is called on its button: its name, else its first email, else its id; a name two
    /// accounts share gets its email too, so the buttons can be told apart.
    /// </summary>
    private static string Label(SiteAccount account, IReadOnlyList<SiteAccount> all)
    {
        if (string.IsNullOrWhiteSpace(account.DisplayName)) return account.Emails.FirstOrDefault() ?? account.AccountId;
        var shared = all.Count(a => a.DisplayName == account.DisplayName) > 1;
        return shared && account.Emails.FirstOrDefault() is { } email ? $"{account.DisplayName} ({email})" : account.DisplayName;
    }

    /// <summary>For a service that uses no site account: allowing the app is all there is to connecting it.</summary>
    public static string Consent(string nonce, PendingAuthorization pending, string personEmail, FormToken token, string? stageNotice = null,
        string moreHtml = "") =>
        Page(nonce, $"Connect to {pending.ServiceName}", $"""
            <h1>Connect {E(pending.ClientName)} to {E(pending.ServiceName)}</h1>
            <p><strong>{E(pending.ClientName)}</strong> wants to use <strong>{E(pending.ServiceName)}</strong> on this Multiplex server, for <strong>{E(personEmail)}</strong>.</p>
            {moreHtml}
            {ReturnsTo(pending)}
            {StageWarning(stageNotice)}
            <form method="post" action="/connect/{E(pending.Site)}/allow?p={Uri.EscapeDataString(pending.Id)}">
              {token.Html}
              <button type="submit">Allow</button>
            </form>
            {CancelForm(pending.Site, token, "p", pending.Id, "Cancel")}
            """);

    /// <summary>
    /// For the combined connection (#580): allowing it gives the app every service that is on, now or later, so the page says
    /// so and names the ones on now.
    /// </summary>
    public static string CombinedConsent(string nonce, PendingAuthorization pending, string personEmail, FormToken token,
        IReadOnlyList<MultiplexService> on, string? stageNotice = null) =>
        Consent(nonce, pending, personEmail, token, stageNotice, $"""
            <p>This gives it every service you have on, now or later, and it acts as you on their sites. {(on.Count == 0
                ? "No service is on yet."
                : $"On now: <strong>{string.Join("</strong>, <strong>", on.Select(s => E(s.DisplayName)))}</strong>.")}</p>
            {string.Concat(on.Where(s => s.Warning is not null).Select(s => StageWarning($"{s.DisplayName} (Beta): {s.Warning}")))}
            <p class="muted">You turn services on and off, and sign in to their sites, on the Multiplex <a href="/" target="_blank" rel="noopener">home page</a>.</p>
            """);

    /// <summary>
    /// For a service that uses other services' sites (#367): each site with the accounts the person is signed in to there,
    /// and a link to that site's own connect page. Allowing the app comes only when every site has one.
    /// </summary>
    public static string UsedSites(string nonce, PendingAuthorization pending, string personEmail, FormToken token,
        IReadOnlyList<UsedSite> sites, string? stageNotice = null)
    {
        var p = Uri.EscapeDataString(pending.Id);
        var rows = string.Concat(sites.Select(s => s.Accounts.Count == 0
            ? $"""
               <h2>{E(s.DisplayName)}</h2>
               <p>Not signed in yet.</p>
               <a class="button" href="/connect/{E(s.Slug)}?p={p}">Sign in to {E(s.DisplayName)}</a>
               """
            : $"""
               <h2>{E(s.DisplayName)}</h2>
               <p>Signed in as <strong>{string.Join("</strong>, <strong>", s.Accounts.Select(a => E(Label(a, s.Accounts))))}</strong>. <a href="/connect/{E(s.Slug)}?p={p}">Sign in again or use another account</a></p>
               """));
        var allow = sites.All(s => s.Accounts.Count > 0)
            ? $"""
               <form method="post" action="/connect/{E(pending.Site)}/allow?p={p}">
                 {token.Html}
                 <button type="submit">Allow</button>
               </form>
               """
            : """<p class="muted">You can allow the connection once you are signed in to every site above. If this link expires first, connect again from the app: the sign-ins you made are kept.</p>""";
        return Page(nonce, $"Connect to {pending.ServiceName}", $"""
            <h1>Connect {E(pending.ClientName)} to {E(pending.ServiceName)}</h1>
            <p><strong>{E(pending.ClientName)}</strong> wants to use <strong>{E(pending.ServiceName)}</strong> on this Multiplex server, for <strong>{E(personEmail)}</strong>.</p>
            {ReturnsTo(pending)}
            {StageWarning(stageNotice)}
            <p>{E(pending.ServiceName)} acts on your accounts on these sites:</p>
            {rows}
            {allow}
            {CancelForm(pending.Site, token, "p", pending.Id, "Cancel")}
            """);
    }

    /// <summary>
    /// What a site's sign-in page says first: who is asking, for whom. For a site another service uses (#367), that the
    /// sign-in is for that service, and that the person comes back to it.
    /// </summary>
    private static string Asking(ISiteSignInDefinition site, PendingAuthorization pending, string personEmail, bool signedIn = false) => DirectSignIn.IsDirect(pending.Id)
        ? $"""
           <h1>{(signedIn ? "Choose your" : "Sign in to")} {E(site.DisplayName)}{(signedIn ? " account" : "")}</h1>
           <p>For <strong>{E(personEmail)}</strong>. Multiplex uses this account when a connected assistant's connection names no {E(site.DisplayName)} account of its own.</p>
           """
        : IsUsed(site, pending)
        ? $"""
           <h1>{(signedIn ? "Use your" : "Sign in to")} {E(site.DisplayName)}{(signedIn ? " account" : "")} for {E(pending.ServiceName)}</h1>
           <p><strong>{E(pending.ServiceName)}</strong>, which <strong>{E(pending.ClientName)}</strong> is connecting to, uses your <strong>{E(site.DisplayName)}</strong> account, for <strong>{E(personEmail)}</strong>. You come back to {E(pending.ServiceName)} afterwards.</p>
           """
        : $"""
           <h1>Connect {E(pending.ClientName)} to {E(site.DisplayName)}</h1>
           <p><strong>{E(pending.ClientName)}</strong> wants to use your <strong>{E(site.DisplayName)}</strong> account, for <strong>{E(personEmail)}</strong>.</p>
           {ReturnsTo(pending)}
           """;

    private static bool IsUsed(ISiteSignInDefinition site, PendingAuthorization pending) =>
        !string.Equals(site.Slug, pending.Site, StringComparison.OrdinalIgnoreCase);

    /// <summary>A Beta service's warning (#172), shown above the button that goes on; nothing for a Production one.</summary>
    private static string StageWarning(string? notice) => notice is null ? "" : $"""<p class="warning beta">{E(notice)}</p>""";

    private static string ReturnsTo(PendingAuthorization pending) => pending.ReturnsTo is { } back
        ? $"<p>Afterwards you go back to <strong>{E(back)}</strong>. Continue only if that is the app you are connecting.</p>"
        : "";

    public static string Live(string nonce, LiveSignInAttempt attempt, FormToken token, string? notice = null)
    {
        var site = attempt.Definition;
        var config = JsonSerializer.Serialize(new
        {
            ws = $"/connect/{site.Slug}/live?a={Uri.EscapeDataString(attempt.Id)}",
            site = site.DisplayName,
        });
        var hint = site.SignInHint is { } h ? $"""<p class="hint muted">{E(h)}</p>""" : "";
        return Page(nonce, $"Sign in to {site.DisplayName}", $"""
            <div id="bar" class="bar">
              <div class="row top">
                <span id="host" class="host" title="The site shown below">{E(site.DisplayName)}</span>
                {CancelForm(site.Slug, token, "a", attempt.Id, "Cancel", "cancel-inline")}
              </div>
              <p id="status" class="status" role="status" aria-live="polite">{E(attempt.StatusMessage)}</p>
              {(notice is null ? "" : $"""<p class="notice" role="status">{E(notice)}</p>""")}
              <div id="fallback" class="fallback" hidden>
                <div class="row type">
                  <input id="txt" type="password" maxlength="500" autocomplete="off" autocapitalize="none" autocorrect="off" spellcheck="false" enterkeyhint="send" placeholder="Tap the picture, then type here" aria-label="Text to type into the {E(site.DisplayName)} page" aria-describedby="type-warning">
                  <button id="show" type="button" aria-pressed="false">Show</button>
                  <button id="send" type="button">Send</button>
                </div>
                <div class="row keys">
                  <button type="button" data-key="Enter" aria-label="Press Enter">Enter</button>
                  <button type="button" data-key="Backspace" aria-label="Delete one character">Delete</button>
                  <button type="button" data-key="Tab" aria-label="Press Tab">Tab</button>
                </div>
              </div>
              <p id="type-warning" class="warning">Anything you type here, passwords included, goes through this Multiplex server. It is never logged.</p>
              <div class="row keys">
                <button type="button" id="kbd" aria-expanded="false" aria-controls="fallback">Keyboard</button>
                <button type="button" id="back">Back</button>
                <button type="button" id="reload">Reload</button>
              </div>
              <div id="toast" class="toast" role="alert" hidden></div>
            </div>
            <div id="stage" class="stage"><div id="shot" class="shot"><img id="screen" alt="Live view of the {E(site.DisplayName)} sign-in page" draggable="false"><form id="fields" method="post" autocomplete="on" novalidate></form></div><span class="loading">Loading {E(site.DisplayName)}…</span></div>
            <div id="end" class="card" hidden>
              <p id="end-msg"></p>
              <a id="end-return" class="button" hidden>Return to the app</a>
              <form id="end-restart" method="post" action="/connect/{E(site.Slug)}/start?p={Uri.EscapeDataString(attempt.PendingId)}" hidden>
                {token.Html}
                <button type="submit">Start again</button>
              </form>
            </div>
            {hint}
            <p id="passkey-hint" class="hint muted">If {E(site.DisplayName)} asks for a passkey or security key, choose another way to sign in (on Google, “Try another way”) and use your password with a phone prompt or authenticator code.</p>
            <script type="application/json" id="cfg">{config}</script>
            """, LiveScript, bodyClass: "live");
    }

    /// <summary>
    /// A website's robot check, handed to a person: the one thing to do (press a button, or type
    /// the characters in the site's picture), and nothing that answers for them.
    /// </summary>
    public static string RobotCheck(string nonce, string slug, string site, HandOverView check, FormToken token, string? note)
    {
        var action = $"/check/{E(slug)}/{E(check.Id)}";
        var noteHtml = note is null ? "" : $"""<p class="warning">{E(note)}</p>""";
        var ask = check.NeedsTyping
            ? $"""
               <p>Type the characters you see in {E(site)}'s picture.</p>
               <p><img src="{action}/picture" alt="{E(site)}'s picture of the characters to type" width="300"></p>
               <input type="text" name="answer" autocomplete="off" autocapitalize="off" autocorrect="off" spellcheck="false" maxlength="12" required aria-label="The characters in the picture">
               <button type="submit">Send to {E(site)}</button>
               """
            : $"""
               <p>{E(site)} asks only that a person presses a button to carry on.</p>
               <button type="submit">I'm a person: carry on</button>
               """;
        return Page(nonce, $"{site} wants to know you're a person", $"""
            <h1>{E(site)} wants to know you're a person</h1>
            <p>{E(site)} stopped answering Multiplex and asked for a person. Multiplex does not answer that for you: it passes on what you do here, and nothing else.</p>
            {noteHtml}
            <form method="post" action="{action}" data-busy="Sending to {E(site)}…">
              {token.Html}
              {ask}
            </form>
            <p class="muted">What you send here goes through this Multiplex server to {E(site)}. This link works until {check.ExpiresAt:HH:mm} UTC.</p>
            """, BusyScript);
    }

    public static string Message(string nonce, string title, string message, string? linkUrl = null, string? linkText = null)
    {
        var link = linkUrl is null ? "" : $"""<a class="button" href="{E(linkUrl)}">{E(linkText ?? "Return to the app")}</a>""";
        return Page(nonce, title, $"""
            <h1>{E(title)}</h1>
            <p>{E(message)}</p>
            {link}
            """);
    }

    public static string Busy(string nonce, ISiteSignInDefinition site, string pendingId, FormToken token) =>
        Page(nonce, "Server busy", $"""
            <h1>Please try again in a minute</h1>
            <p>This server is already helping other people sign in. Try again shortly.</p>
            <form method="post" action="/connect/{E(site.Slug)}/start?p={Uri.EscapeDataString(pendingId)}">
              {token.Html}
              <button type="submit">Try again</button>
            </form>
            {CancelForm(site.Slug, token, "p", pendingId, "Cancel")}
            """);

    private static string CancelForm(string slug, FormToken token, string key, string value, string label, string cssClass = "") => $"""
        <form method="post" action="/connect/{E(slug)}/cancel?{key}={Uri.EscapeDataString(value)}" class="cancel {cssClass}">
          {token.Html}
          <button type="submit" class="link">{E(label)}</button>
        </form>
        """;

    internal static string Page(string nonce, string title, string body, string? script = null, string bodyClass = "")
    {
        var html = new StringBuilder();
        html.Append($"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
            <meta name="color-scheme" content="light dark">
            <meta name="referrer" content="no-referrer">
            <title>{E(title)} · Multiplex</title>
            <style nonce="{nonce}">{Css}</style>
            </head>
            <body class="{bodyClass}">
            <main>
            {body}
            </main>
            """);
        if (script is not null) html.Append($"""<script nonce="{nonce}">{script}</script>""");
        html.Append("</body></html>");
        return html.ToString();
    }

    private const string Css = """
        :root{--bg:#f6f7f9;--fg:#14171a;--muted:#59626e;--card:#fff;--border:#d4d9e0;--accent:#1f5fd6;--accent-fg:#fff;--danger:#b42318;--notice:#7a4b00}
        @media (prefers-color-scheme:dark){:root{--bg:#0f1115;--fg:#e8eaed;--muted:#a0a8b3;--card:#191c22;--border:#2c313a;--accent:#5b95ff;--accent-fg:#0b0d10;--danger:#ff8a80;--notice:#f0c36d}}
        *{box-sizing:border-box}
        [hidden]{display:none!important}
        html,body{margin:0;padding:0;background:var(--bg);color:var(--fg);font:16px/1.45 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;-webkit-text-size-adjust:100%}
        body{overflow-x:hidden}
        main{max-width:34rem;margin:0 auto;padding:max(16px,env(safe-area-inset-top)) 16px max(24px,env(safe-area-inset-bottom))}
        h1{font-size:1.35rem;line-height:1.25;margin:.5rem 0 1rem}
        p{margin:.5rem 0}
        .muted{color:var(--muted)}
        .card{background:var(--card);border:1px solid var(--border);border-radius:14px;padding:16px;margin:12px 0}
        label{display:block;font-weight:600;margin:0 0 6px}
        input[type=password],input[type=text]{width:100%;font-size:18px;padding:11px 12px;border-radius:10px;border:1px solid var(--border);background:var(--bg);color:var(--fg);min-height:48px}
        button,.button{display:block;width:100%;min-height:48px;font:inherit;font-size:17px;font-weight:600;border-radius:10px;border:1px solid transparent;padding:11px 14px;margin:10px 0 0;cursor:pointer;background:var(--accent);color:var(--accent-fg);text-align:center;text-decoration:none;touch-action:manipulation}
        button.link{background:transparent;color:var(--accent);border:0;font-weight:500;width:auto;margin:6px auto 0;min-height:44px}
        button[disabled]{opacity:.6}
        .cancel{text-align:center}
        .error{color:var(--danger);font-weight:600}
        details{margin:22px 0 0}
        summary{min-height:44px;line-height:44px;cursor:pointer}
        button.secondary{background:transparent;color:var(--fg);border-color:var(--border)}
        .notice{color:var(--notice);font-weight:600}
        .warning{border-left:3px solid var(--danger);padding:2px 0 2px 10px;font-size:14px}
        .warning.beta{font-size:15px;font-weight:600;margin:1rem 0}
        .bar .warning{margin:6px 2px 0;line-height:1.35}
        body.live main{max-width:none;padding:0}
        .bar{position:sticky;top:0;z-index:2;background:var(--bg);padding:max(8px,env(safe-area-inset-top)) 10px 6px;border-bottom:1px solid var(--border)}
        .row{display:flex;gap:6px;align-items:center}
        .row.top{justify-content:space-between}
        .host{font-weight:600;font-size:15px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;padding:2px 10px;border:1px solid var(--border);border-radius:999px;max-width:70%}
        .host.insecure{border-color:var(--danger);color:var(--danger)}
        .cancel-inline{margin:0}
        .cancel-inline button.link{margin:0;padding:6px 10px;min-height:40px}
        .status{margin:4px 2px;font-size:15px}
        .fallback{margin-top:6px}
        .row.type input{flex:1;min-width:0}
        .row.type button{width:auto;margin:0;min-width:4.5rem}
        .row.type #show{background:var(--card);color:var(--fg);border-color:var(--border)}
        .row.keys{flex-wrap:wrap;margin-top:6px}
        .row.keys button{flex:1 1 30%;width:auto;margin:0;min-height:44px;font-size:15px;padding:8px 6px;background:var(--card);color:var(--fg);border-color:var(--border)}
        .row.keys button[aria-expanded=true]{background:var(--accent);color:var(--accent-fg)}
        .toast{margin-top:6px;padding:8px 10px;border-radius:8px;background:var(--card);border:1px solid var(--danger);color:var(--danger);font-size:14px}
        .stage{position:relative;width:100%;min-height:240px;background:var(--card);touch-action:none;user-select:none;-webkit-user-select:none}
        .shot{position:relative;margin:0 auto;max-width:100%}
        .stage img{display:block;width:100%;max-width:100%;height:auto;margin:0;touch-action:none;-webkit-touch-callout:none}
        #fields{position:absolute;left:0;top:0;width:100%;height:100%;margin:0;pointer-events:none}
        .stage:not(.has-frame) #fields{display:none}
        #fields input{position:absolute;pointer-events:auto;margin:0;padding:0 6px;box-sizing:border-box;border:2px solid var(--accent);border-radius:4px;background:transparent;color:transparent;caret-color:transparent;opacity:.75;font:16px/1.2 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;outline:none;-webkit-appearance:none;appearance:none;min-height:0;user-select:text;-webkit-user-select:text}
        #fields input:focus{opacity:1;background:var(--card);color:var(--fg);caret-color:auto;min-height:44px;z-index:3;box-shadow:0 2px 12px rgba(0,0,0,.35)}
        .stage .loading{position:absolute;inset:0;display:flex;align-items:center;justify-content:center;color:var(--muted)}
        .stage.has-frame .loading{display:none}
        body.live #end,body.live .hint{margin:12px 10px}
        """;

    private const string BusyScript = """
        document.querySelectorAll('form[data-busy]').forEach(function (f) {
          f.addEventListener('submit', function (e) {
            var b = e.submitter || f.querySelector('button');
            if (!b) return;
            setTimeout(function () { f.querySelectorAll('button').forEach(function (x) { x.disabled = true; }); b.textContent = f.dataset.busy; }, 0);
          });
        });
        """;

    /// <summary>
    /// The live page's script. The picture is a screencast of the sign-in browser; taps and swipes
    /// on it are replayed there. Over the picture lie real text boxes, one over each of the page's own
    /// (#224): tapping one opens the phone's keyboard, its password manager can fill it, and what it
    /// holds is replayed into the page's box as key presses. The separate type-here box, behind
    /// "Keyboard", is for anything that is not a real text box; it is masked whenever the page's
    /// focused box is a password (#110), and Send keeps what it could not send (#60).
    /// </summary>
    private const string LiveScript = """
        (function () {
          var cfg = JSON.parse(document.getElementById('cfg').textContent);
          var img = document.getElementById('screen'), stage = document.getElementById('stage'), shot = document.getElementById('shot');
          var statusEl = document.getElementById('status'), hostEl = document.getElementById('host');
          var txt = document.getElementById('txt'), toastEl = document.getElementById('toast');
          var form = document.getElementById('fields');
          var ws = null, finished = false, lastUrl = null, sentW = 0, sentH = 0, retry = 0, toastTimer = null, reconnectTimer = null;
          var heardAt = 0, aliveTimer = null;

          // Sends one message; false when there is no open connection to send it on.
          function send(m) { if (ws && ws.readyState === 1) { ws.send(JSON.stringify(m)); return true; } return false; }
          function toast(text) {
            toastEl.textContent = text; toastEl.hidden = false;
            clearTimeout(toastTimer); toastTimer = setTimeout(function () { toastEl.hidden = true; }, 5000);
          }
          function area() {
            var top = document.getElementById('bar').getBoundingClientRect().bottom;
            return { w: Math.round(stage.clientWidth), h: Math.round(window.innerHeight - Math.max(0, top) - 4) };
          }
          // Only a new width (the phone was turned) is a new size. The height also changes with this page's own
          // rows and messages and with the phone's keyboard: a connection that comes back tells the size told
          // before, or the site's page would shrink as the person taps, and the tap could miss its box (#463).
          function reportSize(reconnected) {
            var s = area(), turned = Math.abs(s.w - sentW) > 4;
            if (turned) { sentW = s.w; sentH = s.h; }
            if (turned || reconnected) send({ t: 'viewport', w: sentW, h: sentH });
          }
          function connect() {
            var sock = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + cfg.ws);
            ws = sock;
            sock.binaryType = 'blob';
            sock.onopen = function () {
              retry = 0; heardAt = Date.now(); reportSize(true);
              // Typing into one of the page's boxes when the connection went: start that box again.
              if (active) focusBox(active);
            };
            sock.onmessage = function (e) {
              heardAt = Date.now();
              if (typeof e.data !== 'string') {
                var u = URL.createObjectURL(e.data);
                img.onload = function () { if (lastUrl) URL.revokeObjectURL(lastUrl); lastUrl = u; stage.classList.add('has-frame'); };
                img.src = u;
                return;
              }
              var m; try { m = JSON.parse(e.data); } catch (_) { return; }
              if (m.t === 'status') onStatus(m);
              else if (m.t === 'url') { hostEl.textContent = (m.secure ? '' : 'Not secure: ') + m.host; hostEl.classList.toggle('insecure', !m.secure); }
              else if (m.t === 'viewport') shot.style.width = m.w + 'px';
              else if (m.t === 'blocked') toast('Blocked a link to ' + m.host + '. Only ' + cfg.site + ' sign-in pages open here.');
              else if (m.t === 'fields') { boxes = m.f || []; render(); followFocus(m.fk || null); }
              else if (m.t === 'lost') { toast(m.msg); if (active) leave(active); }
              else if (m.t === 'emptied') emptied(m);
            };
            sock.onclose = function (e) {
              if (finished || ws !== sock) return;
              if (e.code === 4000) { finished = true; statusEl.textContent = 'This sign-in is now showing in another tab or window.'; return; }
              statusEl.textContent = 'Reconnecting…';
              clearTimeout(reconnectTimer);
              reconnectTimer = setTimeout(connect, Math.min(10000, 1000 * (++retry)));
            };
          }
          // A connection can die without closing (a phone back from another app, a network change):
          // it is asked, and one that does not answer is replaced.
          function replaceSocket() {
            var old = ws; ws = null;
            if (old) { old.onopen = null; old.onclose = null; old.onmessage = null; try { old.close(); } catch (_) { } }
            clearTimeout(reconnectTimer);
            statusEl.textContent = 'Reconnecting…';
            connect();
          }
          function checkAlive() {
            if (finished || aliveTimer || !ws || ws.readyState !== 1) return;
            var asked = Date.now(), sock = ws;
            send({ t: 'ping' });
            aliveTimer = setTimeout(function () {
              aliveTimer = null;
              if (!finished && ws === sock && heardAt < asked) replaceSocket();
            }, 5000);
          }
          // Back from another app (e.g. after reading a code): reconnect, or check the connection still works.
          document.addEventListener('visibilitychange', function () {
            if (document.visibilityState !== 'visible' || finished) return;
            if (!ws || ws.readyState === 3) { clearTimeout(reconnectTimer); connect(); }
            else checkAlive();
          });
          window.addEventListener('online', checkAlive);
          setInterval(function () { if (document.visibilityState === 'visible') checkAlive(); }, 20000);

          function onStatus(m) {
            statusEl.textContent = m.msg;
            if (m.s !== 'live' && m.s !== 'starting') { boxes = []; render(); }
            if ((m.s === 'ready' || m.s === 'cancelled') && m.next) { finished = true; location.replace(m.next); return; }
            if (m.s === 'timeout' || m.s === 'failed' || m.s === 'cancelled') {
              // A cancellation's way back to the app may follow a moment later; keep listening for it.
              var waitForLink = m.s === 'cancelled' && !m.next;
              finished = !waitForLink;
              document.getElementById('end-msg').textContent = m.msg;
              var ret = document.getElementById('end-return');
              if (m.next) { ret.href = m.next; ret.hidden = false; }
              if (m.s === 'timeout' || m.s === 'failed') document.getElementById('end-restart').hidden = false;
              document.getElementById('end').hidden = false;
              stage.hidden = true;
              document.querySelectorAll('#fallback, .row.keys, #type-warning').forEach(function (r) { r.hidden = true; });
              if (!waitForLink) { try { ws.close(); } catch (_) { } }
            }
          }

          function frac(e) {
            var r = img.getBoundingClientRect();
            return { x: Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)), y: Math.min(1, Math.max(0, (e.clientY - r.top) / r.height)), r: r };
          }
          var start = null, lastX = 0, lastY = 0, moved = false, pdx = 0, pdy = 0, flush = null, onBox = false;
          stage.addEventListener('pointerdown', function (e) {
            if (!e.isPrimary || !stage.classList.contains('has-frame')) return;
            start = frac(e); lastX = e.clientX; lastY = e.clientY; moved = false;
            // A tap on one of the page's boxes is a tap on a real text box: the phone focuses it and
            // opens its keyboard (its focus tells the page). Only a swipe that starts there is ours.
            onBox = !!e.target && e.target.parentNode === form;
            if (onBox) return;
            try { stage.setPointerCapture(e.pointerId); } catch (_) { }
            e.preventDefault();
          });
          stage.addEventListener('pointermove', function (e) {
            if (!start || !e.isPrimary) return;
            var r = start.r;
            if (!moved && Math.hypot(e.clientX - (r.left + start.x * r.width), e.clientY - (r.top + start.y * r.height)) > 10) moved = true;
            if (!moved) return;
            pdx += (lastX - e.clientX) / r.width; pdy += (lastY - e.clientY) / r.height;
            lastX = e.clientX; lastY = e.clientY;
            if (!flush) flush = setTimeout(function () {
              send({ t: 'scroll', x: start ? start.x : 0.5, y: start ? start.y : 0.5, dx: pdx, dy: pdy });
              pdx = pdy = 0; flush = null;
            }, 50);
          });
          stage.addEventListener('pointerup', function (e) {
            if (!start) return;
            if (!moved && !onBox) { var f = frac(e); settleBoxes(); maskFor(f); send({ t: 'tap', x: f.x, y: f.y }); }
            start = null; onBox = false;
          });
          stage.addEventListener('pointercancel', function () { start = null; onBox = false; });
          stage.addEventListener('wheel', function (e) {
            e.preventDefault();
            var f = frac(e);
            send({ t: 'scroll', x: f.x, y: f.y, dx: e.deltaX / f.r.width, dy: e.deltaY / f.r.height });
          }, { passive: false });

          // ---- THE FALLBACK: a separate box for anything that is not a real text box.
          var kbd = document.getElementById('kbd'), fallback = document.getElementById('fallback');
          kbd.addEventListener('click', function () {
            fallback.hidden = !fallback.hidden;
            kbd.setAttribute('aria-expanded', fallback.hidden ? 'false' : 'true');
            if (!fallback.hidden) txt.focus();
          });
          // Cleared only once it has gone; otherwise kept, and the person told (#60).
          function sendText() {
            if (!txt.value) return true;
            if (send({ t: 'text', v: txt.value })) { txt.value = ''; return true; }
            toast('Not connected. What you typed is kept: tap Send again once it has reconnected.');
            return false;
          }
          var sendBtn = document.getElementById('send');
          // Keep the text field focused (and the phone keyboard open) when Send is tapped.
          sendBtn.addEventListener('pointerdown', function (e) { e.preventDefault(); });
          // The page's box being typed in is left first: what is sent goes into the page's box as it
          // is, and a reconnect later does not start that box again, clearing what was sent (#60).
          sendBtn.addEventListener('click', function () { if (active) active.blur(); sendText(); });
          txt.addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); sendText(); } });
          document.querySelectorAll('[data-key]').forEach(function (b) {
            b.addEventListener('pointerdown', function (e) { if (document.activeElement === txt) e.preventDefault(); });
            b.addEventListener('click', function () { settleBoxes(); if (sendText()) send({ t: 'key', k: b.dataset.key }); });
          });
          // MASKED while the page's focused box is a password, shown for any other (#110); it starts
          // masked. "Show" / "Hide" overrides it until the page's focus moves again.
          var show = document.getElementById('show'), focusKind;
          function setMasked(masked) {
            txt.type = masked ? 'password' : 'text';
            show.setAttribute('aria-pressed', masked ? 'false' : 'true');
            show.textContent = masked ? 'Show' : 'Hide';
          }
          show.addEventListener('pointerdown', function (e) { e.preventDefault(); });
          show.addEventListener('click', function () { setMasked(txt.type !== 'password'); });
          function followFocus(kind) {
            if (kind === focusKind) return;
            focusKind = kind;
            if (kind) setMasked(kind === 'password');
          }
          // A tap on the picture of a listed box: masked at once for a password, before the page says so.
          function maskFor(f) {
            var hit = boxes.filter(function (b) { return f.x >= b.x && f.x <= b.x + b.w && f.y >= b.y && f.y <= b.y + b.h; })[0];
            if (hit) setMasked(hit.k === 'password');
          }

          // ---- THE PAGE'S OWN TEXT BOXES, as real ones over the picture (#224).
          // One phone box for each of the page's elements, by the id the server gives it (#230): an element
          // keeps its phone box wherever it moves in the list and whatever its label says, and another
          // element, even in the same place, gets a new one.
          var boxes = [], active = null, focusSent = false, sendTimer = null, lastSent = null, enterAt = 0, caughtUpTimer = null;
          // How many "emptied" messages have been heard; a focus says so (#230).
          var emptiedHeard = 0;
          function pct(v) { return (v * 100).toFixed(3) + '%'; }
          // The phone box's whole text, when it changed; the server types only the difference.
          function sendValue() {
            if (sendTimer) { clearTimeout(sendTimer); sendTimer = null; }
            if (active && focusSent && active.value !== lastSent && send({ t: 'value', v: active.value })) {
              lastSent = active.value; active.sent = active.value; active.sentAt = Date.now();
              // Once it has had time to catch up, the box shows what the page's holds, even when no
              // list comes after it: a page that emptied it a moment after sends none (#226).
              clearTimeout(caughtUpTimer); caughtUpTimer = setTimeout(render, 3100);
            }
          }
          // Stops typing into a box without telling the page: it already knows.
          function leave(el) {
            active = null; el.blur();
            var b = boxFor(el);
            if (b) place(el, b);
          }
          function boxFor(el) { return boxes.filter(function (b) { return b.id === el.dataset.id; })[0] || null; }
          function elFor(id) { return Array.prototype.filter.call(form.elements, function (el) { return el.dataset.id === id; })[0] || null; }
          // The page emptied a box typed into from here (a failed sign-in empties its password box):
          // this one empties too, or what is typed next would be added to what was there. It is left,
          // as the page's box may no longer have the focus, and a tap starts it again (#226).
          function emptied(m) {
            // Each is acted on once: the server says it again to a tap made before the phone heard it,
            // and what was typed after hearing it the first time stays (#230).
            if (!((m.n || 0) > emptiedHeard)) return;
            emptiedHeard = m.n;
            var el = elFor(m.id);
            if (!el) return;
            // Tapped with nothing in it (a phone page opened again has heard none of them): there is no
            // old text to take back, so the tap is sent again, now that it has been heard.
            if (el === active && !el.value) { focusBox(el); return; }
            toast(m.msg);
            if (el === active) leave(el);
            el.value = ''; el.sent = ''; el.sentAt = 0;
          }
          // The page's box is cleared on focus; this box's whole text follows.
          function focusBox(el) {
            lastSent = '';
            focusSent = send({ t: 'focus', id: el.dataset.id, e: emptiedHeard });
            if (focusSent) sendValue();
          }
          // A box whose text the page has not been sent: one a password manager filled while another
          // box was being typed in.
          function dirty(el) { return !!el.value && el.value !== el.sent; }
          // Typed in a moment ago, and the list does not show it yet.
          function catchingUp(el, b) { return !!el.sentAt && Date.now() - el.sentAt < 3000 && shown(el, b) !== el.sent; }
          // What the page's box holds, as far as the phone can know: its text, or for a password, what
          // this box sent while the page's holds that many characters (a password never comes back).
          function shown(el, b) {
            // Holding what the page cannot read out (a number box's "-"): what was sent, as far as is known.
            if (b.n < 0) return el.sent || '';
            if (b.k !== 'password') return b.v || '';
            return el.sent && el.sent.length === b.n ? el.sent : '';
          }
          // BEFORE ANYTHING ELSE REACHES THE PAGE (a tap, Back, a key): every box a password manager
          // filled is sent, and the box being typed in is left, so what was typed is there first.
          function settleBoxes() {
            Array.prototype.slice.call(form.elements).forEach(function (o) { if (o !== active && dirty(o)) o.focus(); });
            if (active) active.blur();
          }
          function next(el) {
            var i = boxes.indexOf(boxFor(el));
            return i >= 0 && boxes[i + 1] ? elFor(boxes[i + 1].id) : null;
          }
          function place(el, b) {
            el.style.left = pct(b.x); el.style.top = pct(b.y);
            el.style.width = pct(b.w); el.style.height = pct(b.h);
          }
          function render() {
            // A box whose element left the page goes with it, the one being typed in too: what it held was
            // for that element (a sign-in's next step puts its password box where the email box was).
            // Left without a word: the server, which read the page, lets go of it too.
            Array.prototype.slice.call(form.elements).forEach(function (el) {
              if (boxFor(el)) return;
              if (el === active) leave(el);
              form.removeChild(el);
            });
            boxes.forEach(function (b, i) {
              var el = elFor(b.id);
              if (!el) { el = document.createElement('input'); el.dataset.id = b.id; form.appendChild(el); wire(el); }
              if (el !== active) {
                if (el.type !== b.t) el.type = b.t;
                if (!dirty(el) && !catchingUp(el, b)) { el.value = shown(el, b); el.sent = el.value; }
              } else if (b.t === 'password' && el.type !== 'password') {
                // The box being typed in stays as it is (replacing it would close the keyboard), but one
                // the page now takes for a password shows dots from here on.
                el.type = 'password';
              }
              el.setAttribute('autocomplete', b.ac);
              el.name = { password: 'password', username: 'username', otp: 'one-time-code', email: 'email' }[b.k] || ('field' + i);
              el.maxLength = b.ml || 512;
              if (b.im) el.setAttribute('inputmode', b.im); else el.removeAttribute('inputmode');
              el.setAttribute('aria-label', b.l || b.k);
              el.setAttribute('aria-describedby', 'type-warning');
              el.setAttribute('autocapitalize', 'none'); el.setAttribute('autocorrect', 'off'); el.spellcheck = false;
              var after = boxes.slice(i + 1).some(function (o) { return o.k === 'password'; });
              el.enterKeyHint = (b.k === 'username' || b.k === 'email') && after ? 'next'
                : (b.k === 'password' || b.k === 'otp' || b.k === 'username') ? 'go' : 'enter';
              if (el !== active) place(el, b);
            });
            // In the list's order, for the phone keyboard's own next and previous. The box being typed in
            // is never moved, which would close the keyboard: the others are put around it.
            var at = form.firstElementChild;
            boxes.forEach(function (b) {
              var el = elFor(b.id);
              if (el === active) at = el.nextElementSibling;
              else if (el === at) at = el.nextElementSibling;
              else form.insertBefore(el, at);
            });
          }
          function wire(el) {
            el.addEventListener('focus', function () {
              active = el;
              // Wide enough to see what is typed, and inside the picture.
              var b = boxFor(el);
              if (b) { var w = Math.max(b.w, 0.6); el.style.width = pct(w); el.style.left = pct(Math.min(b.x, 1 - w)); }
              focusBox(el);
            });
            el.addEventListener('input', function () {
              if (el !== active) return;   // filled by a password manager: sent when it is focused, or before Enter
              if (sendTimer) clearTimeout(sendTimer);
              sendTimer = setTimeout(sendValue, 120);
            });
            el.addEventListener('blur', function () {
              if (active !== el) return;
              sendValue();
              active = null;
              send({ t: 'blur' });
              var b = boxFor(el);
              if (b) place(el, b);
            });
            el.addEventListener('keydown', function (e) {
              if (e.key !== 'Enter') return;
              e.preventDefault();
              enterAt = Date.now();
              sendValue();
              var n = next(el);
              if (el.enterKeyHint === 'next' && n) { n.focus(); return; }
              submit();
            });
          }
          // ENTER SUBMITS, after any box a password manager filled is sent too: focusing it sends its
          // text, and the Enter then goes to the page's form.
          function submit() {
            Array.prototype.slice.call(form.elements).forEach(function (o) { if (o !== active && dirty(o)) o.focus(); });
            send({ t: 'key', k: 'Enter' });
          }
          // The keyboard's "Go" can arrive as a submit rather than an Enter key.
          form.addEventListener('submit', function (e) {
            e.preventDefault();
            if (Date.now() - enterAt < 500 || !active) return;
            sendValue();
            submit();
          });

          document.getElementById('back').addEventListener('click', function () { settleBoxes(); send({ t: 'back' }); });
          document.getElementById('reload').addEventListener('click', function () { settleBoxes(); send({ t: 'reload' }); });
          window.addEventListener('resize', function () { reportSize(false); });
          connect();
        })();
        """;
}
