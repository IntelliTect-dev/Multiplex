using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>The Grammarly service's own <see cref="SiteGate"/>: one for the whole host.</summary>
public sealed record GrammarlyGate(SiteGate Gate);

/// <summary>
/// Checks text with Grammarly's own checker, as its free grammar-check page does: a guest token from Grammarly's
/// sign-in service, then one WebSocket per check that is given the text and answers with an alert per suggestion and
/// a <c>finished</c>. No browser, no cookies, no Grammarly account. Each check goes through the
/// <see cref="GrammarlyGate"/>; a refusal (HTTP 403 or 429) pauses every check for a while, doubling with each refusal
/// in a row, and nothing is retried at once. The guest token and the pause belong to the process, never to an MCP
/// session.
/// </summary>
public sealed class GrammarlyClient(
    IHttpClientFactory http,
    IGrammarlySocketFactory sockets,
    GrammarlyGate gate,
    TimeProvider time,
    ILogger<GrammarlyClient> log)
{
    public const string HttpClientName = "grammarly";
    public const string InfoUrl = "https://github.com/IntelliTect-dev/Multiplex/tree/main/services/Grammarly";
    public const int MaxTextLength = 20_000;
    public static readonly Uri TokenUrl = new("https://auth.grammarly.com/v4/api/oauth2/token");
    public static readonly Uri GuestSocketUrl = new("wss://capi.grammarly.com/fpws");
    public const string GuestOrigin = "https://www.grammarly.com";
    public static readonly Uri SignedInSocketUrl = new("wss://capi.grammarly.com/freews");
    public const string SignedInOrigin = "https://app.grammarly.com";
    public static readonly Uri UserUrl = new("https://auth.grammarly.com/auth/v3/user");
    public static readonly Uri SubscriptionUrl = new("https://subscription.grammarly.com/api/v1/subscription");

    /// <summary>How long an account's email and plan are kept, and how long until an answer without both is asked for again.</summary>
    public static readonly TimeSpan AccountLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan IncompleteAccountLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan AccountTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CallDeadline = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LongestPause = TimeSpan.FromHours(6);

    /// <summary>A guest token is used until this long before Grammarly says it expires.</summary>
    public static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(5);

    /// <summary>Chrome's form, then this service's name and link in the conventional <c>(compatible; ...)</c> comment.</summary>
    public static string UserAgent { get; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 "
        + $"(compatible; Multiplex-Grammarly/{typeof(GrammarlyClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0"}; +{InfoUrl})";

    private readonly CircuitBreaker _breaker = new(time, FirstPause, LongestPause);
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (string Grauth, GrammarlyAccount? Account, DateTimeOffset Until)> _accounts = new(StringComparer.Ordinal);
    private (string Token, DateTimeOffset ExpiresAt)? _guestToken;

    /// <summary>Checks <paramref name="text"/> as a guest and returns every suggestion Grammarly shows a guest.</summary>
    [Description(GrammarlyDocs.Check)]
    public async Task<GrammarlyCheckAnswer> CheckAsync(string text, CancellationToken ct)
    {
        RequireText(text);
        ThrowIfPaused();
        var answer = await gate.Gate.RunAsync(SiteRequestKind.Page, null, time.GetUtcNow() + CallDeadline,
            // Checked again at the front of the queue: the check ahead may have met a refusal.
            ThrowIfPaused,
            async token =>
            {
                try
                {
                    return await CheckOnceAsync(text, Guest(await GuestTokenAsync(renew: false, token).ConfigureAwait(false)), token).ConfigureAwait(false);
                }
                catch (TokenRejectedException)
                {
                    // A guest token can be withdrawn before it expires; one new one, then give up.
                    log.LogInformation("Grammarly refused its guest token; asking for a new one.");
                    try
                    {
                        return await CheckOnceAsync(text, Guest(await GuestTokenAsync(renew: true, token).ConfigureAwait(false)), token).ConfigureAwait(false);
                    }
                    catch (TokenRejectedException)
                    {
                        throw new SiteUnavailableException("Grammarly refused a new guest token as well; try again later.");
                    }
                }
            }, ct).ConfigureAwait(false);
        _breaker.Succeeded();
        return answer;
    }

    /// <summary>
    /// Checks <paramref name="text"/> as the signed-in account <paramref name="session"/> holds, with its plan's
    /// suggestions. When Grammarly refuses the session, <paramref name="renew"/> is asked once for a renewed one (null:
    /// there is none, the person must sign in again); a refused renewal ends the check too. It never falls back to a
    /// guest check: a person who signed in asked for their own account's suggestions.
    /// <para>
    /// A first refusal of the session (HTTP 401 or 403 on the handshake, or <c>not_authorized</c>) is taken as the
    /// session ending, not as a block, so one person's expiry does not pause everyone; only a 403 to the renewed
    /// session pauses. The renewal (which can start a browser) runs between two turns of the gate, not inside one, so
    /// other checks are not held up by it.
    /// </para>
    /// </summary>
    [Description(GrammarlyDocs.CheckSignedIn)]
    public async Task<GrammarlyCheckAnswer> CheckSignedInAsync(string text, GrammarlyProSession session,
        Func<GrammarlyProSession, CancellationToken, Task<GrammarlyProSession?>> renew, CancellationToken ct)
    {
        RequireText(text);
        bool forbidden;
        try
        {
            return await CheckSignedInOnceAsync(text, session, forbiddenEndsSession: true, ct).ConfigureAwait(false);
        }
        catch (TokenRejectedException e)
        {
            forbidden = e is ForbiddenException;
            log.LogInformation("Grammarly refused the session of account {Account}; renewing it.", session.AccountId);
        }
        GrammarlyProSession? renewed;
        try
        {
            renewed = await renew(session, ct).ConfigureAwait(false);
        }
        catch (SiteUnavailableException) when (forbidden)
        {
            // No other session to try (the same cookies, a renewal moments ago, a failed refresh): the 403 was not the
            // session ending, so it is a refusal like any other, and every check pauses.
            throw Pause("it refused the connection to its checker (HTTP 403)");
        }
        if (renewed is null) throw new GrammarlySignInNeededException();
        try
        {
            return await CheckSignedInOnceAsync(text, renewed, forbiddenEndsSession: false, ct).ConfigureAwait(false);
        }
        catch (TokenRejectedException)
        {
            throw new GrammarlySignInNeededException();
        }
    }

    private async Task<GrammarlyCheckAnswer> CheckSignedInOnceAsync(string text, GrammarlyProSession session, bool forbiddenEndsSession, CancellationToken ct)
    {
        ThrowIfPaused();
        var answer = await gate.Gate.RunAsync(SiteRequestKind.Page, null, time.GetUtcNow() + CallDeadline, ThrowIfPaused,
            token => CheckOnceAsync(text, SignedIn(session), token, forbiddenEndsSession), ct).ConfigureAwait(false);
        _breaker.Succeeded();
        return answer with { Account = await AccountAsync(session, ct).ConfigureAwait(false) };
    }

    /// <summary>
    /// Whose account <paramref name="session"/> is and whether its plan is paid, asked as Grammarly's editor asks and
    /// kept for <see cref="AccountLifetime"/>. It only explains a check, so a refusal or no answer leaves it out, is
    /// asked again only after <see cref="IncompleteAccountLifetime"/>, and never fails the check.
    /// </summary>
    private async Task<GrammarlyAccount?> AccountAsync(GrammarlyProSession session, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_accounts.TryGetValue(session.AccountId, out var held) && held.Grauth == session.Grauth && now < held.Until) return held.Account;

        var answers = await Task.WhenAll(AskAsync(UserUrl, session, ct), AskAsync(SubscriptionUrl, session, ct)).ConfigureAwait(false);
        var email = answers[0] is { } user ? GrammarlyProtocol.Str(user, "email") : null;
        var plan = answers[1] is { } subscription && subscription.TryGetProperty("isPremium", out var premium)
            ? premium.ValueKind switch
            {
                JsonValueKind.True => GrammarlyAccount.PaidPlan,
                JsonValueKind.False => GrammarlyAccount.FreePlan,
                _ => null,
            }
            : null;
        var account = email is null && plan is null ? null : new GrammarlyAccount(email, plan);
        _accounts[session.AccountId] = (session.Grauth, account, now + (email is null || plan is null ? IncompleteAccountLifetime : AccountLifetime));
        return account;
    }

    /// <summary>One of the editor's own account requests: its JSON object, or null for any other answer or none.</summary>
    private async Task<JsonElement?> AskAsync(Uri url, GrammarlyProSession session, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(AccountTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Origin", SignedInOrigin);
            request.Headers.TryAddWithoutValidation("Referer", SignedInOrigin + "/");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("Cookie", session.CookieHeader);
            request.Headers.TryAddWithoutValidation("x-csrf-token", session.CsrfToken);
            request.Headers.TryAddWithoutValidation("x-client-type", GrammarlyProtocol.EditorClient);
            request.Headers.TryAddWithoutValidation("x-client-version", GrammarlyProtocol.EditorClientVersion);
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, linked.Token).ConfigureAwait(false);
            log.LogInformation("Grammarly {Host}: {Status}.", url.Host, (int)response.StatusCode);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(linked.Token).ConfigureAwait(false);
            return body.ValueKind == JsonValueKind.Object ? body : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or NotSupportedException
                                  || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning("Grammarly {Host}: no usable answer ({Reason}).", url.Host, e.GetType().Name);
            return null;
        }
    }

    /// <summary>Checks <paramref name="text"/> as a guest and applies every correction that has a replacement.</summary>
    [Description(GrammarlyDocs.ApplyAll)]
    public Task<GrammarlyApplyAnswer> ApplyAllAsync(string text, CancellationToken ct) =>
        ApplyAllAsync(text, CheckAsync(text, ct));

    /// <summary>Applies every correction of <paramref name="checking"/> (a check of <paramref name="text"/>) that has a replacement.</summary>
    [Description(GrammarlyDocs.ApplyAllChecked)]
    public static async Task<GrammarlyApplyAnswer> ApplyAllAsync(string text, Task<GrammarlyCheckAnswer> checking,
        string checkTool = GrammarlyEdits.GuestCheckTool)
    {
        var check = await checking.ConfigureAwait(false);
        var applied = GrammarlyEdits.Apply(text, check.Corrections.Where(c => c.Id is not null).Select(c => c.Id!), checkTool);
        var noReplacement = check.Corrections.Where(c => c.Id is null)
            .Select(c => new GrammarlySkipped(null, c.Begin, c.End, $"Grammarly offered no replacement ({c.Title})."));
        return applied with { Skipped = [.. applied.Skipped, .. noReplacement] };
    }

    public static void RequireText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new SiteException("Give the text to check.");
        if (text.Length > MaxTextLength)
            throw new SiteException($"The text is {text.Length:N0} characters; Grammarly is asked about at most {MaxTextLength:N0} at a time. Check it in parts.");
    }

    /// <summary>One way into Grammarly's checker: its address, the handshake's headers, the <c>start</c> it is sent, and who checks.</summary>
    private sealed record Checker(Uri Url, Dictionary<string, string> Headers, Func<string, string> Start, string Mode);

    private static Checker Guest(string guestToken) => new(
        new Uri($"{GuestSocketUrl}?accessToken={Uri.EscapeDataString(guestToken)}"),
        new Dictionary<string, string> { ["Origin"] = GuestOrigin, ["User-Agent"] = UserAgent },
        GrammarlyProtocol.Start,
        "guest");

    /// <summary>The signed-in editor's checker: the account's two cookies on the handshake, and nothing else of the session.</summary>
    private static Checker SignedIn(GrammarlyProSession session) => new(
        SignedInSocketUrl,
        new Dictionary<string, string> { ["Origin"] = SignedInOrigin, ["User-Agent"] = UserAgent, ["Cookie"] = session.CookieHeader },
        GrammarlyProtocol.StartSignedIn,
        "account");

    private async Task<GrammarlyCheckAnswer> CheckOnceAsync(string text, Checker checker, CancellationToken ct, bool forbiddenEndsSession = false)
    {
        using var deadline = new CancellationTokenSource(CheckTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        IGrammarlySocket socket;
        try
        {
            socket = await sockets.ConnectAsync(checker.Url, checker.Headers, token).ConfigureAwait(false);
        }
        catch (GrammarlyConnectException e)
        {
            log.LogWarning("Grammarly's checker did not open the connection ({Status}).", e.Status is { } s ? (int)s : 0);
            throw e.Status switch
            {
                HttpStatusCode.Unauthorized => new TokenRejectedException(),
                HttpStatusCode.Forbidden when forbiddenEndsSession => new ForbiddenException(),
                HttpStatusCode.Forbidden => Pause("it refused the connection to its checker (HTTP 403)"),
                HttpStatusCode.TooManyRequests => Pause("it said there were too many requests (HTTP 429)"),
                _ => new SiteUnavailableException("Grammarly's checker could not be reached; try again in a few minutes."),
            };
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new SiteUnavailableException("Grammarly's checker did not answer; try again in a few minutes.");
        }

        await using (socket.ConfigureAwait(false))
        {
            try
            {
                return await ConverseAsync(socket, text, checker, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or IOException or InvalidDataException)
            {
                log.LogWarning("Grammarly's checker connection failed ({Reason}).", e.GetType().Name);
                throw new SiteUnavailableException("The connection to Grammarly's checker failed; try again in a few minutes.");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new SiteUnavailableException($"Grammarly did not finish checking within {CheckTimeout.TotalSeconds:0} seconds; try again, or check a shorter text.");
            }
        }
    }

    /// <summary>
    /// <c>start</c>, then the text once Grammarly has answered it, then alerts (an alert may be sent again with the same
    /// id to update it, or withdrawn with <c>remove</c>) until <c>finished</c>.
    /// </summary>
    private async Task<GrammarlyCheckAnswer> ConverseAsync(IGrammarlySocket socket, string text, Checker checker, CancellationToken ct)
    {
        await socket.SendAsync(checker.Start(Guid.NewGuid().ToString()), ct).ConfigureAwait(false);
        var alerts = new Dictionary<long, JsonElement>();
        var submitted = false;
        while (true)
        {
            var message = await socket.ReceiveAsync(ct).ConfigureAwait(false)
                ?? throw new SiteUnavailableException("Grammarly closed the connection before it finished checking; try again in a few minutes.");
            JsonElement root;
            try
            {
                root = JsonDocument.Parse(message).RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            switch (GrammarlyProtocol.Action(root))
            {
                case "start" when !submitted:
                    await socket.SendAsync(GrammarlyProtocol.Submit(text), ct).ConfigureAwait(false);
                    submitted = true;
                    break;
                case "alert" when GrammarlyProtocol.Id(root) is { } id:
                    alerts[id] = root;
                    break;
                case "remove" when GrammarlyProtocol.Id(root) is { } id:
                    alerts.Remove(id);
                    break;
                case "finished" when submitted:
                    return Answer(text, alerts.Values, root, checker.Mode);
                case "error":
                    var error = GrammarlyProtocol.Str(root, "error");
                    if (error == "not_authorized") throw new TokenRejectedException();
                    // A warning answers one message the checker did not take; the check itself goes on.
                    if (GrammarlyProtocol.Str(root, "severity") == "warn") break;
                    // Grammarly's own words, cut to a short plain name before they reach a log or an answer.
                    error = error is null ? null : new string([.. error.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.').Take(60)]);
                    log.LogWarning("Grammarly's checker answered with error '{Error}'.", error);
                    throw new SiteUnavailableException($"Grammarly's checker answered with an error ({error ?? "unnamed"}); try again in a few minutes.");
            }
        }
    }

    private GrammarlyCheckAnswer Answer(string text, IReadOnlyCollection<JsonElement> alerts, JsonElement finished, string mode)
    {
        var shown = alerts.Where(a => !GrammarlyProtocol.IsWithheld(a)).ToList();
        var corrections = shown.Select(a => GrammarlyProtocol.Correction(a, text)).OfType<GrammarlyCorrection>()
            .OrderBy(c => c.Begin).ThenBy(c => c.End).ToList();
        var (overall, byOutcome, premiumAlerts) = GrammarlyProtocol.Finished(finished);
        var withheld = GrammarlyProtocol.Withheld(alerts, premiumAlerts);
        var unplaced = shown.Count - corrections.Count;
        log.LogInformation("Grammarly checked {Length} characters ({Mode}): {Count} suggestions, {Dropped} it could not place, {Hidden} paid ones not shown.",
            text.Length, mode, corrections.Count, unplaced, withheld);
        return new GrammarlyCheckAnswer(mode, corrections, overall, byOutcome, withheld, unplaced);
    }

    /// <summary>A guest token: the one in hand while it is good for <see cref="TokenMargin"/> more, else a new one.</summary>
    private async Task<string> GuestTokenAsync(bool renew, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!renew && _guestToken is { } held && held.ExpiresAt - time.GetUtcNow() > TokenMargin) return held.Token;
            _guestToken = null;

            using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
            {
                // The free checker's own request for a guest token.
                Content = JsonContent.Create(new { client_id = "funnel", grant_type = "urn:ietf:params:oauth:grant-type:origin" }),
            };
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Origin", GuestOrigin);
            request.Headers.TryAddWithoutValidation("Referer", GuestOrigin + "/");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            HttpResponseMessage response;
            try
            {
                response = await http.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException
                                      || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                log.LogWarning("Grammarly's guest token: no answer ({Reason}).", e.GetType().Name);
                throw new SiteUnavailableException("Grammarly could not be reached; try again in a few minutes.");
            }

            using (response)
            {
                log.LogInformation("Grammarly guest token: {Status}.", (int)response.StatusCode);
                switch (response.StatusCode)
                {
                    case HttpStatusCode.OK:
                        break;
                    case HttpStatusCode.Forbidden:
                        throw Pause("it refused a guest token (HTTP 403)");
                    case HttpStatusCode.TooManyRequests:
                        throw Pause("it said there were too many requests (HTTP 429)");
                    case >= HttpStatusCode.InternalServerError:
                        throw new SiteUnavailableException($"Grammarly had a server error (HTTP {(int)response.StatusCode}); try again in a few minutes.");
                    default:
                        throw new SiteUnavailableException($"Grammarly answered HTTP {(int)response.StatusCode} where a guest token was expected.");
                }

                GuestTokenResponse? body;
                try
                {
                    body = await response.Content.ReadFromJsonAsync<GuestTokenResponse>(ct).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    body = null;
                }
                catch (Exception e) when (e is HttpRequestException or IOException
                                          || (e is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    log.LogWarning("Grammarly's guest token: the answer was cut off ({Reason}).", e.GetType().Name);
                    throw new SiteUnavailableException("Grammarly could not be reached; try again in a few minutes.");
                }
                if (string.IsNullOrEmpty(body?.access_token))
                    throw new SiteUnavailableException("Grammarly's answer had no guest token in it; its sign-in service may have changed.");
                _guestToken = (body.access_token, time.GetUtcNow() + TimeSpan.FromSeconds(Math.Max(body.expires_in, 0)));
                return body.access_token;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private SiteBlockedException Pause(string reason)
    {
        var until = _breaker.Trip(reason);
        log.LogWarning("Grammarly checks are paused until {Until:HH:mm} UTC: {Reason}.", until, reason);
        return new SiteBlockedException(PausedMessage(_breaker.Pause!.Value.Reason, until));
    }

    private void ThrowIfPaused()
    {
        if (_breaker.Pause is { } pause) throw new SiteBlockedException(PausedMessage(pause.Reason, pause.Until));
    }

    private static string PausedMessage(string reason, DateTimeOffset until) =>
        $"Grammarly refused this service's requests ({reason}). Grammarly checks are paused until {until:HH:mm} UTC, so this network is not blocked for longer.";

    // The token service's own field names.
#pragma warning disable IDE1006
    private sealed record GuestTokenResponse(string? access_token, int expires_in);
#pragma warning restore IDE1006

    private class TokenRejectedException : Exception;

    /// <summary>The signed-in checker answered HTTP 403: the session ending, or a block of this network.</summary>
    private sealed class ForbiddenException : TokenRejectedException;
}
