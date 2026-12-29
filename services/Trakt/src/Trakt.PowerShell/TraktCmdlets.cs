using System.ComponentModel;
using System.Management.Automation;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using Multiplex.PowerShell;
using Multiplex.Secrets;
using Docs = Multiplex.Sites.Trakt.TraktDocs;

namespace Multiplex.Sites.Trakt.PowerShell;

/// <summary>
/// The commands' shared plumbing: the Trakt API app, the session holder, renewal before a call (saved at once, since
/// Trakt's refresh tokens work once), and a failed call as a PowerShell error that never holds a token or secret.
/// </summary>
public abstract class TraktCmdlet : PSCmdlet
{
    public const string ClientIdVariable = "Trakt__ClientId";
    public const string ClientSecretVariable = "Trakt__ClientSecret";

    private static readonly SemaphoreSlim s_renewal = new(1, 1);
    private static readonly Lock s_clientLock = new();
    private static TraktClient? s_client;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The stored session this command is renewing: the one to forget when Trakt refuses the renewal.</summary>
    private string? _renewing;

    /// <summary>
    /// Where the session lives: the session shared through Bitwarden Secrets Manager when this machine has Bitwarden
    /// access (#485), else this process only.
    /// </summary>
    internal static ISessionHolder Sessions { get; set; } = SessionHolders.ForSite("trakt");

    /// <summary>
    /// Where the API app's keys live between commands: Bitwarden too, so another machine can renew a session this one signed
    /// in. Trakt renews a session only for the app it was issued to.
    /// </summary>
    internal static ISessionHolder Apps { get; set; } = SessionHolders.ForApp("trakt");

    /// <summary>Makes the client for an API app; tests replace it.</summary>
    internal static Func<TraktClientOptions, TraktClient> ClientFactory { get; set; } = options => new TraktClient(options);

    /// <summary>The clock renewal reads; tests replace it.</summary>
    internal static TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>The wait between looks at a device sign-in; tests replace it.</summary>
    internal static Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>The API app Connect-Trakt was given; without it, the environment's, else the one kept in Bitwarden.</summary>
    internal static TraktClientOptions? Options { get; set; }

    /// <summary>Forgets the client, so the next command makes one for the current API app.</summary>
    internal static void ResetClient()
    {
        TraktClient? old;
        lock (s_clientLock) (old, s_client) = (s_client, null);
        old?.Dispose();
    }

    /// <summary>One client for every runspace of the process (ForEach-Object -Parallel included).</summary>
    protected static TraktClient Client
    {
        get
        {
            lock (s_clientLock)
            {
                if (s_client is not null) return s_client;
                var options = CurrentApp();
                var client = ClientFactory(options);
                // Without an app it only says so: the next command looks again.
                return options.IsConfigured ? s_client = client : client;
            }
        }
    }

    protected CancellationToken Cancellation => _stopping.Token;

    protected override void StopProcessing() => _stopping.Cancel();

    /// <summary>The API app from the arguments, or else from the environment.</summary>
    internal static TraktClientOptions FromEnvironment(string? clientId, string? clientSecret) => new()
    {
        ClientId = clientId ?? Environment.GetEnvironmentVariable(ClientIdVariable),
        ClientSecret = clientSecret ?? Environment.GetEnvironmentVariable(ClientSecretVariable),
    };

    /// <summary>The API app an earlier Connect-Trakt was given, else the environment's, else the one kept in Bitwarden.</summary>
    protected static TraktClientOptions CurrentApp()
    {
        if (Options is { } given) return given;
        var environment = FromEnvironment(null, null);
        return environment.IsConfigured ? environment : KeptApp() ?? environment;
    }

    private static TraktClientOptions? KeptApp()
    {
        if (Apps.LoadAsync(CancellationToken.None).GetAwaiter().GetResult() is not { } json) return null;
        try
        {
            return JsonSerializer.Deserialize<AppKeys>(json) is { ClientId.Length: > 0 } app
                ? new TraktClientOptions { ClientId = app.ClientId, ClientSecret = app.ClientSecret, OnlyOwnSessions = true }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Keeps the app a sign-in just worked with, when Bitwarden shares it; else it stays in this process as before.</summary>
    protected static async Task KeepAppAsync(TraktClientOptions app)
    {
        if (!Apps.IsShared) return;
        var json = JsonSerializer.Serialize(new AppKeys(app.ClientId!, app.ClientSecret));
        if (await Apps.LoadAsync(CancellationToken.None).ConfigureAwait(false) != json)
            await Apps.SaveAsync(json, CancellationToken.None).ConfigureAwait(false);
    }

    private sealed record AppKeys([property: JsonPropertyName("client_id")] string ClientId, [property: JsonPropertyName("client_secret")] string? ClientSecret);

    /// <summary>A catalogue read, which needs no sign-in.</summary>
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target, string? sessionInUse = null) where T : class?
    {
        try
        {
            return call(Cancellation).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
        }
        catch (TraktException e)
        {
            Fail(e, target, sessionInUse);
        }
        catch (SecretVaultException e)
        {
            FailVault(e);
        }
        return null;
    }

    /// <summary>A read of the signed-in person's account: the session, renewed first when it is about to expire.</summary>
    protected T? RunSignedIn<T>(Func<TraktSession, CancellationToken, Task<T>> call, object? target) where T : class
    {
        HadError = false;
        if (Run(CurrentSessionAsync, target) is not (var session, var held))
        {
            if (!Cancellation.IsCancellationRequested && !HadError)
                WriteError(new ErrorRecord(new InvalidOperationException("Not signed in to Trakt."), "Trakt.NotSignedIn",
                    ErrorCategory.AuthenticationError, null)
                { ErrorDetails = new ErrorDetails("Not signed in to Trakt. Run Connect-Trakt first.") });
            return null;
        }
        return Run(ct => call(session, ct), target, held);
    }

    /// <summary>Whether this command has already written an error, so a second one does not hide it.</summary>
    private bool HadError { get; set; }

    /// <summary>
    /// The held session, renewed when it expires within a day. Neither the renewal nor its save takes the command's
    /// cancellation: once Trakt has issued new tokens the old refresh token is dead, so a cancelled save would lose the
    /// sign-in. A failed renewal while the access token still works is not a failure: the call goes on with it.
    /// </summary>
    private async Task<Tuple<TraktSession, string>?> CurrentSessionAsync(CancellationToken ct)
    {
        await s_renewal.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await Sessions.LoadAsync(ct).ConfigureAwait(false) is not { } held || TraktSession.FromJson(held) is not { } session) return null;
            _renewing = held;
            try
            {
                var (fresh, renewed) = await Client.EnsureFreshAsync(session, CancellationToken.None).ConfigureAwait(false);
                if (renewed)
                {
                    held = fresh.ToJson();
                    await Sessions.SaveAsync(held, CancellationToken.None).ConfigureAwait(false);
                }
                return new(fresh, held);
            }
            catch (TraktException e) when (e.Kind != TraktFailureKind.SignedOut && !session.ExpiresWithin(TimeSpan.Zero, Time.GetUtcNow()))
            {
                return new(session, held);
            }
        }
        finally
        {
            s_renewal.Release();
        }
    }

    /// <summary>Bitwarden did not answer. Its message says why, in words the person can act on.</summary>
    private void FailVault(SecretVaultException e)
    {
        HadError = true;
        WriteError(new ErrorRecord(e, "Trakt.SharedSignIn", ErrorCategory.ResourceUnavailable, null));
    }

    private void Fail(TraktException e, object? target, string? sessionInUse)
    {
        var message = e.Message;
        if (e.Kind == TraktFailureKind.SignedOut)
        {
            // Only the session this command used, and only while it is still the stored one: another machine or the
            // server may already hold a working one, which the next command then uses.
            try
            {
                var used = sessionInUse ?? _renewing;
                if (TraktSession.FromJson(used) is { } theirs && !Client.Owns(theirs))
                {
                    // Trakt may refuse it only because this command calls with another app: it stays for its own.
                    e = new TraktException(TraktFailureKind.OtherApp,
                        "Trakt refused the stored sign-in here. It was made with another Trakt API app, so it is kept for that one. Run Connect-Trakt to sign in with this one.", e);
                    WriteFailure(e, e.Message, target);
                    return;
                }
                var forgotten = used is not { } refused
                    || Sessions.ForgetRefusedAsync(refused, CancellationToken.None).GetAwaiter().GetResult();
                message = forgotten
                    ? "The Trakt sign-in has ended. Run Connect-Trakt to sign in again."
                    : "Trakt refused this sign-in, but a newer one is stored now. Run the command again.";
            }
            catch (SecretVaultException vault)
            {
                // Trakt's refusal is the error to show; that the stored copy could not be checked comes after it.
                message = "The Trakt sign-in has ended. Run Connect-Trakt to sign in again. (The stored sign-in could not be checked: " + vault.Message + ")";
            }
        }
        else if (e.Kind == TraktFailureKind.NotConfigured)
        {
            message = $"Trakt is not set up: pass the Trakt API app's -ClientId (and -ClientSecret, if Trakt issued one) to Connect-Trakt, or set {ClientIdVariable} (and {ClientSecretVariable}). With Bitwarden access, a Connect-Trakt on another computer also gives this one the app.";
        }
        WriteFailure(e, message, target);
    }

    private void WriteFailure(TraktException e, string message, object? target)
    {
        HadError = true;
        WriteError(new ErrorRecord(e, "Trakt." + e.Kind, CategoryOf(e.Kind), target) { ErrorDetails = new ErrorDetails(message) });
    }

    private static ErrorCategory CategoryOf(TraktFailureKind kind) => kind switch
    {
        TraktFailureKind.InvalidArgument => ErrorCategory.InvalidArgument,
        TraktFailureKind.NotConfigured => ErrorCategory.NotSpecified,
        TraktFailureKind.SignedOut or TraktFailureKind.OtherApp => ErrorCategory.AuthenticationError,
        TraktFailureKind.NotFound => ErrorCategory.ObjectNotFound,
        TraktFailureKind.Blocked => ErrorCategory.LimitsExceeded,
        _ => ErrorCategory.InvalidResult,
    };
}

/// <summary>Who <c>Connect-Trakt</c> signed in as. Never a token.</summary>
public sealed record TraktSignedIn(string Username, string? Name, string AccountId);

/// <summary>One title in full, and the titles Trakt says are like it.</summary>
public sealed record TraktTitleDetail(TraktTitle Title, IReadOnlyList<TraktTitle> Related);

[Cmdlet(VerbsCommunications.Connect, "Trakt")]
[OutputType(typeof(TraktSignedIn))]
[Description(Docs.ConnectCommand)]
public sealed class ConnectTraktCommand : TraktCmdlet
{
    [Parameter(HelpMessage = Docs.ClientId)]
    public string? ClientId { get; set; }

    [Parameter(HelpMessage = Docs.ClientSecret)]
    public SecureString? ClientSecret { get; set; }

    protected override void ProcessRecord()
    {
        // The API app given here (with the environment for a half left out), else the one an earlier Connect-Trakt was
        // given, else the environment's. A half given here never pairs with the other half of an earlier app.
        var options = ClientId is not null || ClientSecret is not null
            ? FromEnvironment(ClientId, ClientSecret is null ? null : Plain(ClientSecret))
            : Run(_ => Task.FromResult(CurrentApp()), null);
        if (options is null) return; // Bitwarden did not answer, and the error says so
        if (!options.IsConfigured)
        {
            ThrowTerminatingError(new ErrorRecord(new InvalidOperationException("No Trakt API app."), "Trakt.NotConfigured", ErrorCategory.InvalidArgument, null)
            {
                ErrorDetails = new ErrorDetails($"Trakt needs an API app (https://trakt.tv/oauth/applications/new, redirect URI urn:ietf:wg:oauth:2.0:oob). Pass its -ClientId (and -ClientSecret, if Trakt issued one), or set {ClientIdVariable} (and {ClientSecretVariable})."),
            });
        }
        Options = options;
        ResetClient();

        // A new sign-in replaces a session held only in this process, even when it fails: later commands never act as an
        // account by surprise. A shared session stays until the new sign-in succeeds: removing it would sign out the server and every machine.
        if (!Sessions.IsShared) Sessions.RemoveAsync(CancellationToken.None).GetAwaiter().GetResult();

        if (Run(ct => Client.RequestDeviceCodeAsync(ct), null) is not { } code) return;
        WriteInformation(new HostInformationMessage
        {
            Message = $"Open {code.VerificationUrl} and enter the code {code.UserCode}, then approve it. Waiting until you do (Ctrl+C stops).",
        }, ["PSHOST"]);

        string? lastFailure = null, appNotKept = null;
        var result = Run(async ct =>
        {
            while (Time.GetUtcNow() < code.ExpiresAt)
            {
                await Delay(code.Interval, ct).ConfigureAwait(false);
                TraktDevicePoll poll;
                try
                {
                    poll = await Client.PollDeviceAsync(code.DeviceCode, ct).ConfigureAwait(false);
                }
                catch (TraktException e) when (e.Kind == TraktFailureKind.Blocked)
                {
                    // Trakt down for a moment, or the network: the code still works, so keep waiting for the approval.
                    // No WriteVerbose here: this runs off the pipeline thread, where PowerShell refuses writes.
                    lastFailure = e.Message;
                    continue;
                }
                switch (poll)
                {
                    case TraktDevicePoll.Approved approved:
                        await Sessions.SaveSignInAsync(approved.Session.ToJson(), approved.Session.AccountId, CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            await KeepAppAsync(options).ConfigureAwait(false);
                        }
                        catch (SecretVaultException e)
                        {
                            // Signed in all the same. Written below: this runs off the pipeline thread.
                            appNotKept = e.Message;
                        }
                        return (object)approved.Session;
                    case TraktDevicePoll.Ended ended:
                        return ended.Message;
                }
            }
            return "The sign-in code expired before it was approved. Run Connect-Trakt again."
                   + (lastFailure is null ? "" : " The last look at it failed: " + lastFailure);
        }, code.UserCode);

        switch (result)
        {
            case TraktSession session:
                if (appNotKept is not null)
                    WriteWarning("Signed in, but the Trakt API app could not be kept in Bitwarden, so your other computers cannot renew this sign-in. " + appNotKept);
                WriteObject(new TraktSignedIn(session.Username, session.Name, session.AccountId));
                break;
            case string message:
                WriteError(new ErrorRecord(new InvalidOperationException(message), "Trakt.SignInEnded", ErrorCategory.AuthenticationError, code.UserCode)
                { ErrorDetails = new ErrorDetails(message) });
                break;
        }
    }

    private static string Plain(SecureString secret)
    {
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(secret);
        try { return Marshal.PtrToStringUni(pointer) ?? ""; }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(pointer); }
    }
}

[Cmdlet(VerbsCommunications.Disconnect, "Trakt")]
[Description(Docs.DisconnectCommand)]
public sealed class DisconnectTraktCommand : TraktCmdlet
{
    protected override void ProcessRecord() =>
        Run<object>(async _ =>
        {
            await Sessions.RemoveAsync(CancellationToken.None).ConfigureAwait(false);
            return Sessions;
        }, null);
}

[Cmdlet(VerbsCommon.Get, "TraktAccount")]
[OutputType(typeof(TraktAccount))]
[Description(Docs.GetAccount)]
public sealed class GetTraktAccountCommand : TraktCmdlet
{
    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => Client.GetAccountAsync(s, ct), null) is { } account) WriteObject(account);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktGenre")]
[OutputType(typeof(TraktGenre))]
[Description(Docs.GetGenres)]
public sealed class GetTraktGenreCommand : TraktCmdlet
{
    [Parameter(Position = 0, HelpMessage = Docs.TypeOne)]
    [ValidateSet("movies", "shows")]
    public string Type { get; set; } = "movies";

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.GetGenresAsync(TraktQueries.TypeOf(Type, allowAll: false), ct), Type) is { } genres) WriteObject(genres, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktWatched")]
[OutputType(typeof(TraktTitle))]
[Description(Docs.GetWatchedCommand)]
public sealed class GetTraktWatchedCommand : TraktCmdlet
{
    [Parameter(HelpMessage = Docs.Type)]
    [ValidateSet("movies", "shows", "all")]
    public string Type { get; set; } = "movies";

    [Parameter(HelpMessage = Docs.GenreCommand)]
    public string? Genre { get; set; }

    [Parameter(HelpMessage = Docs.WatchedSort)]
    [ValidateSet("last_watched", "plays", "my_rating", "community_rating")]
    public string Sort { get; set; } = "last_watched";

    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 100)]
    public int Limit { get; set; } = 50;

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => TraktQueries.GetWatchedAsync(Client, s, TraktQueries.TypeOf(Type), Genre, Sort, Limit, ct), null) is { } page)
            WriteObject(page.Titles, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktRating")]
[OutputType(typeof(TraktTitle))]
[Description(Docs.GetRatingCommand)]
public sealed class GetTraktRatingCommand : TraktCmdlet
{
    [Parameter(HelpMessage = Docs.Type)]
    [ValidateSet("movies", "shows", "all")]
    public string Type { get; set; } = "movies";

    [Parameter(HelpMessage = Docs.MinRating)]
    [ValidateRange(1, 10)]
    public int? MinRating { get; set; }

    [Parameter(HelpMessage = Docs.GenreCommand)]
    public string? Genre { get; set; }

    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 100)]
    public int Limit { get; set; } = 50;

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => TraktQueries.GetRatingsAsync(Client, s, TraktQueries.TypeOf(Type), MinRating, Genre, Limit, ct), null) is { } report)
            WriteObject(report.Titles, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktGenreRating")]
[OutputType(typeof(TraktGenreRating))]
[Description(Docs.GetGenreRatingCommand)]
public sealed class GetTraktGenreRatingCommand : TraktCmdlet
{
    [Parameter(HelpMessage = Docs.Type)]
    [ValidateSet("movies", "shows", "all")]
    public string Type { get; set; } = "movies";

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => TraktQueries.GetRatingsAsync(Client, s, TraktQueries.TypeOf(Type), null, null, 1, ct), null) is { } report)
            WriteObject(report.ByGenre, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktFavorite")]
[OutputType(typeof(TraktTitle))]
[Description(Docs.GetFavorites)]
public sealed class GetTraktFavoriteCommand : TraktCmdlet
{
    [Parameter(HelpMessage = Docs.Type)]
    [ValidateSet("movies", "shows", "all")]
    public string Type { get; set; } = "all";

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => Client.GetFavoritesAsync(s, TraktQueries.TypeOf(Type), ct), null) is { } titles) WriteObject(titles, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktWatchlist")]
[OutputType(typeof(TraktTitle))]
[Description(Docs.GetWatchlist)]
public sealed class GetTraktWatchlistCommand : TraktCmdlet
{
    [Parameter(HelpMessage = Docs.Type)]
    [ValidateSet("movies", "shows", "all")]
    public string Type { get; set; } = "all";

    [Parameter(HelpMessage = Docs.GenreCommand)]
    public string? Genre { get; set; }

    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 100)]
    public int Limit { get; set; } = 100;

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => TraktQueries.GetWatchlistAsync(Client, s, TraktQueries.TypeOf(Type), Genre, Limit, ct), null) is { } page)
            WriteObject(page.Titles, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktList")]
[OutputType(typeof(TraktList))]
[Description(Docs.GetListCommand)]
public sealed class GetTraktListCommand : TraktCmdlet
{
    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => Client.GetListsAsync(s, ct), null) is { } lists) WriteObject(lists, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktListItem")]
[OutputType(typeof(TraktTitle))]
[Description(Docs.GetListItemCommand)]
public sealed class GetTraktListItemCommand : TraktCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.ListIdCommand)]
    public string Id { get; set; } = "";

    [Parameter(HelpMessage = Docs.Type)]
    [ValidateSet("movies", "shows", "all")]
    public string Type { get; set; } = "all";

    [Parameter(HelpMessage = Docs.GenreCommand)]
    public string? Genre { get; set; }

    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 100)]
    public int Limit { get; set; } = 100;

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => TraktQueries.GetListItemsAsync(Client, s, Id, TraktQueries.TypeOf(Type), Genre, Limit, ct), Id) is { } page)
            WriteObject(page.Titles, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktNextToWatch")]
[OutputType(typeof(TraktPick))]
[Description(Docs.NextToWatch)]
public sealed class GetTraktNextToWatchCommand : TraktCmdlet
{
    [Parameter(HelpMessage = Docs.Type)]
    [ValidateSet("movies", "shows", "all")]
    public string Type { get; set; } = "movies";

    [Parameter(HelpMessage = Docs.GenreCommand)]
    public string? Genre { get; set; }

    [Parameter(HelpMessage = Docs.SourceCommand)]
    public string Source { get; set; } = "watchlist";

    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 100)]
    public int Limit { get; set; } = 10;

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => TraktQueries.NextToWatchAsync(Client, s, TraktQueries.TypeOf(Type), Genre, Source, Limit, ct), Source) is not { } next) return;
        WriteVerbose($"Picked from {next.Candidates} titles on the {next.Source}.");
        WriteObject(next.Picks, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktCatalog")]
[OutputType(typeof(TraktTitle))]
[Description(Docs.GetCatalogCommand)]
public sealed class GetTraktCatalogCommand : TraktCmdlet
{
    [Parameter(Position = 0, HelpMessage = Docs.DiscoverList)]
    [ValidateSet("trending", "popular", "anticipated", "watched", "played", "collected", "favorited")]
    public string List { get; set; } = "popular";

    [Parameter(HelpMessage = Docs.TypeOne)]
    [ValidateSet("movies", "shows")]
    public string Type { get; set; } = "movies";

    [Parameter(HelpMessage = Docs.GenreCommand)]
    public string? Genre { get; set; }

    [Parameter(HelpMessage = Docs.Years)]
    public string? Years { get; set; }

    [Parameter(HelpMessage = Docs.MinCommunityRating)]
    [ValidateRange(0, 100)]
    public int? MinCommunityRating { get; set; }

    [Parameter(HelpMessage = Docs.IncludeWatched)]
    public SwitchParameter IncludeWatched { get; set; }

    [Parameter(HelpMessage = Docs.Page)]
    [ValidateRange(1, int.MaxValue)]
    public int Page { get; set; } = 1;

    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 100)]
    public int Limit { get; set; } = 20;

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => TraktQueries.DiscoverAsync(Client, s, TraktQueries.TypeOf(Type, allowAll: false), List, Genre, Years,
                MinCommunityRating, !IncludeWatched, Page, Limit, ct), List) is not { } found) return;
        if (found.HiddenAsWatched > 0) WriteVerbose($"Left out {found.HiddenAsWatched} titles already watched.");
        WriteObject(found.Titles, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktRecommendation")]
[OutputType(typeof(TraktTitle))]
[Description(Docs.Recommendations)]
public sealed class GetTraktRecommendationCommand : TraktCmdlet
{
    [Parameter(HelpMessage = Docs.TypeOne)]
    [ValidateSet("movies", "shows")]
    public string Type { get; set; } = "movies";

    [Parameter(HelpMessage = Docs.GenreCommand)]
    public string? Genre { get; set; }

    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 100)]
    public int Limit { get; set; } = 20;

    protected override void ProcessRecord()
    {
        if (RunSignedIn((s, ct) => TraktQueries.GetRecommendationsAsync(Client, s, TraktQueries.TypeOf(Type, allowAll: false), Genre, Limit, ct), null) is { } titles)
            WriteObject(titles, true);
    }
}

[Cmdlet(VerbsCommon.Find, "TraktTitle")]
[OutputType(typeof(TraktTitle))]
[Description(Docs.FindTitleCommand)]
public sealed class FindTraktTitleCommand : TraktCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = Docs.Query)]
    public string Query { get; set; } = "";

    [Parameter(HelpMessage = Docs.Type)]
    [ValidateSet("movies", "shows", "all")]
    public string Type { get; set; } = "all";

    [Parameter(HelpMessage = Docs.Limit)]
    [ValidateRange(1, 50)]
    public int Limit { get; set; } = 10;

    protected override void ProcessRecord()
    {
        if (Run(ct => TraktQueries.SearchAsync(Client, Query, TraktQueries.TypeOf(Type), Limit, ct), Query) is { } titles) WriteObject(titles, true);
    }
}

[Cmdlet(VerbsCommon.Get, "TraktTitle")]
[OutputType(typeof(TraktTitleDetail))]
[Description(Docs.GetTitleCommand)]
public sealed class GetTraktTitleCommand : TraktCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TitleId)]
    [Alias("Slug")]
    public string Id { get; set; } = "";

    [Parameter(ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TypeOne)]
    [ValidateSet("movies", "shows", "movie", "show")]
    public string Type { get; set; } = "movies";

    [Parameter(HelpMessage = Docs.Related)]
    [ValidateRange(0, 30)]
    public int Related { get; set; } = 10;

    protected override void ProcessRecord()
    {
        if (Run(async ct =>
            {
                var (title, related) = await Client.GetTitleAsync(TraktQueries.TypeOf(Type, allowAll: false), Id, Related, ct).ConfigureAwait(false);
                return new TraktTitleDetail(title, related);
            }, Id) is { } detail)
            WriteObject(detail);
    }
}

[Cmdlet(VerbsCommon.Add, "TraktWatched", SupportsShouldProcess = true)]
[OutputType(typeof(TraktChange))]
[Description(Docs.MarkWatchedCommand)]
public sealed class AddTraktWatchedCommand : TraktCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TitleId)]
    [Alias("Slug")]
    public string Id { get; set; } = "";

    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TypeToChange)]
    [ValidateSet("movies", "shows", "movie", "show")]
    public string Type { get; set; } = "";

    [Parameter(HelpMessage = Docs.WatchedAt)]
    public string WatchedAt { get; set; } = "now";

    [Parameter(HelpMessage = Docs.Season)]
    [ValidateRange(0, int.MaxValue)]
    public int? Season { get; set; }

    [Parameter(HelpMessage = Docs.Episode)]
    [ValidateRange(1, int.MaxValue)]
    public int? Episode { get; set; }

    protected override void ProcessRecord()
    {
        if (!ShouldProcess(Id, "Mark watched on Trakt")) return;
        if (RunSignedIn((s, ct) => Client.MarkWatchedAsync(s, TraktQueries.TypeOf(Type, allowAll: false), Id, WatchedAt, Season, Episode, ct), Id) is { } change) WriteObject(change);
    }
}

[Cmdlet(VerbsCommon.Set, "TraktRating", SupportsShouldProcess = true)]
[OutputType(typeof(TraktChange))]
[Description(Docs.RateTitleCommand)]
public sealed class SetTraktRatingCommand : TraktCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TitleId)]
    [Alias("Slug")]
    public string Id { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, HelpMessage = Docs.Rating)]
    [ValidateRange(1, 10)]
    public int Rating { get; set; }

    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TypeToChange)]
    [ValidateSet("movies", "shows", "movie", "show")]
    public string Type { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (!ShouldProcess(Id, "Rate on Trakt")) return;
        if (RunSignedIn((s, ct) => Client.RateAsync(s, TraktQueries.TypeOf(Type, allowAll: false), Id, Rating, ct), Id) is { } change) WriteObject(change);
    }
}

[Cmdlet(VerbsCommon.Add, "TraktWatchlistItem", SupportsShouldProcess = true)]
[OutputType(typeof(TraktChange))]
[Description(Docs.AddToWatchlistCommand)]
public sealed class AddTraktWatchlistItemCommand : TraktCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TitleId)]
    [Alias("Slug")]
    public string Id { get; set; } = "";

    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TypeToChange)]
    [ValidateSet("movies", "shows", "movie", "show")]
    public string Type { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (!ShouldProcess(Id, "Add to the Trakt watchlist")) return;
        if (RunSignedIn((s, ct) => Client.AddToWatchlistAsync(s, TraktQueries.TypeOf(Type, allowAll: false), Id, ct), Id) is { } change) WriteObject(change);
    }
}

[Cmdlet(VerbsCommon.Remove, "TraktWatchlistItem", SupportsShouldProcess = true)]
[OutputType(typeof(TraktChange))]
[Description(Docs.RemoveFromWatchlistCommand)]
public sealed class RemoveTraktWatchlistItemCommand : TraktCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TitleId)]
    [Alias("Slug")]
    public string Id { get; set; } = "";

    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.TypeToChange)]
    [ValidateSet("movies", "shows", "movie", "show")]
    public string Type { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (!ShouldProcess(Id, "Remove from the Trakt watchlist")) return;
        if (RunSignedIn((s, ct) => Client.RemoveFromWatchlistAsync(s, TraktQueries.TypeOf(Type, allowAll: false), Id, ct), Id) is { } change) WriteObject(change);
    }
}
