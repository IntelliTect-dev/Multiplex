using System.Net;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Sites.Google.Web;
using Docs = Multiplex.Sites.GoogleTakeout.GoogleTakeoutDocs;

namespace Multiplex.Sites.GoogleTakeout;

/// <summary>
/// takeout.google.com's own calls over plain HTTPS, with the person's own Google cookies. Each method opens Takeout's page
/// once, as a person would, which says who is signed in and gives the token the calls need: a session that is not signed
/// in to its own account reads and changes nothing. Every request goes through one <see cref="SiteGate"/>. It never
/// starts an export and never downloads one.
/// </summary>
public sealed class GoogleTakeoutClient(HttpClient http, SiteGate gate, TimeProvider time, ILogger<GoogleTakeoutClient>? logger = null)
{
    public const string WebOrigin = "https://takeout.google.com";

    /// <summary>Where a person sees their exports and downloads them.</summary>
    public const string ManageUrl = WebOrigin + "/manage";

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36";

    /// <summary>How often the products' choices, or a cancellation's effect, are asked for before giving up.</summary>
    internal const int MaxChoiceCalls = 15;
    internal const int MaxCancelChecks = 3;

    private const int MaxRedirects = 3;

    /// <summary>The wait between two askings of the same thing, on top of the gate's own.</summary>
    internal TimeSpan PollDelay { get; init; } = TimeSpan.FromSeconds(1);

    private readonly ILogger _log = logger ?? NullLogger<GoogleTakeoutClient>.Instance;
    private readonly CircuitBreaker _breaker = new(time, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));

    /// <summary>The handler every host uses: a redirect is an answer to read, and each request carries its own Cookie header.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    /// <summary>The gate for one process, at a pace a person could click through the page.</summary>
    public static SiteGate CreateGate(TimeProvider time) => new(new SiteGateOptions
    {
        Site = GoogleTakeoutResponses.Site,
        PageSpacing = TimeSpan.FromMilliseconds(500),
        PageJitter = TimeSpan.FromMilliseconds(500),
        QueueLimit = TimeSpan.FromSeconds(60),
        HourlyCap = 300,
        DailyCap = 2000,
    }, time);

    [Description(Docs.ClientListProducts)]
    public async Task<IReadOnlyList<TakeoutProduct>> ListProductsAsync(GoogleTakeoutSession session, CancellationToken ct) =>
        (await OpenProductsAsync(session, ct).ConfigureAwait(false)).Products;

    [Description(Docs.ClientListChoices)]
    public async Task<TakeoutChoices> ListChoicesAsync(GoogleTakeoutSession session, string productId, CancellationToken ct)
    {
        var id = Required(productId, "a product id, such as photos");
        var page = await OpenProductsAsync(session, ct).ConfigureAwait(false);
        var product = page.Products.FirstOrDefault(p => p.ProductId.Equals(id, StringComparison.OrdinalIgnoreCase))
                      ?? throw new SiteNotFoundException($"This account has no product {id} in Google Takeout. List the products without a productId to see them.");

        var choices = new Dictionary<string, TakeoutChoice>(StringComparer.Ordinal);
        for (var call = 1; ; call++)
        {
            using var answer = await CallAsync(session, page, "OIek4b", new object[] { new object[] { page.ListId! } }, ct).ConfigureAwait(false);
            var (found, done) = GoogleTakeoutResponses.ParseChoices(answer.RootElement);
            foreach (var choice in found.Where(f => f.ProductId == product.ProductId).SelectMany(f => f.Choices)) choices[choice.ChoiceId] = choice;
            if (done || call == MaxChoiceCalls) return new TakeoutChoices(product, [.. choices.Values], done);
            await Task.Delay(PollDelay, time, ct).ConfigureAwait(false);
        }
    }

    [Description(Docs.ClientListExports)]
    public async Task<TakeoutHistory> ListExportsAsync(GoogleTakeoutSession session, CancellationToken ct)
    {
        var page = await OpenAsync(session, ct).ConfigureAwait(false);
        using var answer = await CallAsync(session, page, "fhjYTc", Array.Empty<object>(), ct).ConfigureAwait(false);
        return GoogleTakeoutResponses.ParseHistory(answer.RootElement, time.GetUtcNow());
    }

    [Description(Docs.ClientGetExport)]
    public async Task<TakeoutExport> GetExportAsync(GoogleTakeoutSession session, string exportId, CancellationToken ct)
    {
        var id = RequireExportId(exportId);
        return await StatusAsync(session, await OpenAsync(session, ct).ConfigureAwait(false), id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels an export that is still in progress and returns it as Google then shows it. The cancellation is sent once,
    /// never again. The status can still say in progress when Google is slow to apply it.
    /// </summary>
    [Description(Docs.ClientCancelExport)]
    public async Task<TakeoutExport> CancelExportAsync(GoogleTakeoutSession session, string exportId, CancellationToken ct)
    {
        var id = RequireExportId(exportId);
        var page = await OpenAsync(session, ct).ConfigureAwait(false);
        RequireInProgress(await StatusAsync(session, page, id, ct).ConfigureAwait(false));
        var accepted = false;
        try
        {
            using (var answer = await CallAsync(session, page, "PYuuZe", new object[] { "ac.t.ct", id }, ct).ConfigureAwait(false))
                GoogleTakeoutResponses.RequireCancelAnswer(answer.RootElement);
            accepted = true;

            for (var check = 1; ; check++)
            {
                var export = await StatusAsync(session, page, id, ct).ConfigureAwait(false);
                if (export.Status != TakeoutExportStatus.InProgress || check == MaxCancelChecks) return export;
                await Task.Delay(PollDelay, time, ct).ConfigureAwait(false);
            }
        }
        // From here on every error must say what may have happened. An ended session is one of them: the caller would
        // otherwise renew it and send the cancellation again. Two errors already say it: Google's own refusal, and a gate
        // that never let the cancellation out.
        catch (SiteException ex) when (accepted || ex is not (SiteRpcException or SiteBusyException))
        {
            _log.LogWarning("Google Takeout: a cancellation could not be checked ({Reason}).", ex.GetType().Name);
            throw new GoogleTakeoutCancelUncheckedException(accepted);
        }
    }

    /// <summary>Refuses an export that has already ended, in words the caller can act on.</summary>
    public static void RequireInProgress(TakeoutExport export)
    {
        if (export.Status != TakeoutExportStatus.InProgress)
            throw new GoogleTakeoutInputException("That export is no longer in progress, so there is nothing to cancel. Nothing was changed.");
    }

    private async Task<TakeoutExport> StatusAsync(GoogleTakeoutSession session, GoogleTakeoutPage page, string id, CancellationToken ct)
    {
        using var answer = await CallAsync(session, page, "jODH4c", new object[] { "ac.t.saq", id }, ct).ConfigureAwait(false);
        var export = GoogleTakeoutResponses.ParseExport(answer.RootElement, time.GetUtcNow())
                     ?? throw new SiteNotFoundException($"Google Takeout has no export {id} in this account.");
        return export.ExportId == id ? export : throw GoogleTakeoutResponses.Changed("the export asked for");
    }

    private static string Required(string? value, string what) =>
        value?.Trim() is { Length: > 0 } text ? text : throw new GoogleTakeoutInputException($"Give {what}.");

    private static string RequireExportId(string? value) =>
        Required(value, "an export id") is { Length: <= 100 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? id.ToLowerInvariant()
            : throw new GoogleTakeoutInputException("An export id is a UUID, such as 0a1b2c3d-0000-4000-8000-000000000000. List the exports to find it.");

    private async Task<GoogleTakeoutPage> OpenProductsAsync(GoogleTakeoutSession session, CancellationToken ct) =>
        await OpenAsync(session, ct).ConfigureAwait(false) is { ListId: not null } page ? page : throw GoogleTakeoutResponses.Changed("the list of products");

    /// <summary>Takeout's page, after checking that Google shows the session signed in to its own account.</summary>
    private async Task<GoogleTakeoutPage> OpenAsync(GoogleTakeoutSession session, CancellationToken ct)
    {
        var url = new Uri(WebOrigin + "/?hl=en");
        for (var hop = 0; ; hop++)
        {
            using var response = await SendAsync(HttpMethod.Get, url, null, session.Cookie, ct).ConfigureAwait(false);
            if (response.Headers.Location is { } location && IsRedirect(response))
            {
                url = new Uri(url, location);
                // The person's cookies go to Takeout only.
                if (url.GetLeftPart(UriPartial.Authority) != WebOrigin || hop == MaxRedirects) throw GoogleTakeoutResponses.Changed("its page");
                continue;
            }
            var page = GoogleTakeoutResponses.ParsePage(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (page.Email is null && page.Tokens.At is not null) throw GoogleTakeoutResponses.Changed("the signed-in account");
            if (page.Email != session.Email || page.Tokens.At is null) throw SignedOut();
            return page;
        }
    }

    private async Task<JsonDocument> CallAsync(GoogleTakeoutSession session, GoogleTakeoutPage page, string rpcId, object[] arguments, CancellationToken ct)
    {
        var url = $"{WebOrigin}/_/TakeoutUi/data/batchexecute?rpcids={rpcId}&source-path=%2F&hl=en&rt=c"
                  + (page.Tokens.FSid is { } sid ? "&f.sid=" + Uri.EscapeDataString(sid) : "")
                  + (page.Tokens.Bl is { } bl ? "&bl=" + Uri.EscapeDataString(bl) : "");
        using var response = await SendAsync(HttpMethod.Post, new Uri(url), BatchExecute.Body(rpcId, JsonSerializer.Serialize(arguments), page.Tokens.At), session.Cookie, ct)
            .ConfigureAwait(false);
        if (IsRedirect(response)) throw GoogleTakeoutResponses.Changed($"the {rpcId} call");
        return BatchExecute.Payload(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), rpcId, GoogleTakeoutResponses.Site);
    }

    /// <summary>One request in its turn. It returns a success or a redirect; anything else is thrown.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, string? form, string cookie, CancellationToken ct)
    {
        ThrowIfPaused();
        return await gate.RunAsync(SiteRequestKind.Page, null, null, ThrowIfPaused, async token =>
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (form is null)
            {
                request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            }
            else
            {
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
                request.Headers.TryAddWithoutValidation("Origin", WebOrigin);
                request.Headers.TryAddWithoutValidation("Referer", WebOrigin + "/");
                request.Headers.TryAddWithoutValidation("x-same-domain", "1");
                request.Headers.TryAddWithoutValidation("x-goog-ext-525002608-jspb", "[215]");
                request.Content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");
            }

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                _log.LogWarning("Google Takeout {Method}: no answer ({Reason}).", method, e.GetType().Name);
                throw new SiteUnavailableException("Google Takeout could not be reached; try again in a few minutes.");
            }
            try
            {
                Check(response, url);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    private void Check(HttpResponseMessage response, Uri url)
    {
        var status = (int)response.StatusCode;
        _log.LogInformation("Google Takeout {Path}: {Status}.", url.AbsolutePath, status);
        var location = response.Headers.Location is { } to ? new Uri(url, to) : null;
        if (location?.AbsolutePath.StartsWith("/sorry/", StringComparison.OrdinalIgnoreCase) == true)
            throw Pause("it asked for its \"unusual traffic\" check, which only a person in a browser can clear");
        if (status == 401 || location?.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) == true) throw SignedOut();
        switch (status)
        {
            case >= 200 and < 400:
                _breaker.Succeeded();
                return;
            case 429:
                throw Pause("it said there were too many requests (HTTP 429)");
            case >= 500:
                throw new SiteUnavailableException($"Google Takeout had a server error (HTTP {status}); try again in a few minutes.");
            default:
                throw new SiteException($"Google Takeout refused the request (HTTP {status}).");
        }
    }

    private static bool IsRedirect(HttpResponseMessage response) => (int)response.StatusCode is >= 300 and < 400;

    private static GoogleTakeoutSignedOutException SignedOut() => new("Google Takeout does not show this Google sign-in as signed in.");

    private SiteBlockedException Pause(string reason)
    {
        var until = _breaker.Trip(reason);
        _log.LogWarning("Google Takeout requests are paused until {Until:HH:mm} UTC: {Reason}.", until, reason);
        return Paused(_breaker.Pause!.Value.Reason, until);
    }

    private void ThrowIfPaused()
    {
        if (_breaker.Pause is { } pause) throw Paused(pause.Reason, pause.Until);
    }

    private static SiteBlockedException Paused(string reason, DateTimeOffset until) =>
        new($"Google Takeout refused this service's requests ({reason}). Requests are paused until {until:HH:mm} UTC.");
}
