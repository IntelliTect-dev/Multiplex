using System.Text.Json.Serialization;

namespace Multiplex.Sites.Trakt;

/// <summary>What a Trakt list holds: movies or shows. <see cref="All"/> reads both.</summary>
public enum TraktMediaType
{
    Movies,
    Shows,
    All,
}

/// <summary>Trakt's server settings for this deploy: its API app.</summary>
public sealed class TraktClientOptions
{
    /// <summary>The configuration section, e.g. <c>Trakt__ClientId</c> in the environment.</summary>
    public const string Section = "Trakt";

    /// <summary>The Trakt API app's client ID (sent as <c>trakt-api-key</c>).</summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// The Trakt API app's client secret, sent when a device sign-in finishes and when a session is renewed. Optional:
    /// Trakt issues no secret to a newer app that uses PKCE, and such an app signs in with its client ID alone (#504).
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>Renew only a session known to be this app's, not one that does not say whose it is.</summary>
    public bool OnlyOwnSessions { get; set; }

    /// <summary>The redirect URI registered on the Trakt app; Trakt asks for it when a session is renewed.</summary>
    public string RedirectUri { get; set; } = "urn:ietf:wg:oauth:2.0:oob";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId);

    /// <summary>The client ID and, only when there is one, the secret: the fields Trakt's token endpoints take.</summary>
    internal Dictionary<string, string> ClientFields()
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["client_id"] = ClientId! };
        if (!string.IsNullOrWhiteSpace(ClientSecret)) fields["client_secret"] = ClientSecret;
        return fields;
    }
}

/// <summary>A movie or show, with Trakt's community rating (0 to 10) and genres, and, where the list gives them, the person's own facts about it.</summary>
public sealed record TraktTitle
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("year")] public int? Year { get; init; }
    [JsonPropertyName("slug")] public string? Slug { get; init; }
    [JsonPropertyName("trakt_id")] public long? TraktId { get; init; }
    [JsonPropertyName("imdb")] public string? Imdb { get; init; }
    [JsonPropertyName("tmdb")] public long? Tmdb { get; init; }
    [JsonPropertyName("genres")] public IReadOnlyList<string> Genres { get; init; } = [];
    [JsonPropertyName("subgenres")] public IReadOnlyList<string> Subgenres { get; init; } = [];
    [JsonPropertyName("community_rating")] public double? CommunityRating { get; init; }
    [JsonPropertyName("votes")] public long? Votes { get; init; }
    [JsonPropertyName("runtime_minutes")] public int? Runtime { get; init; }
    [JsonPropertyName("certification")] public string? Certification { get; init; }
    [JsonPropertyName("released")] public string? Released { get; init; }
    [JsonPropertyName("overview")] public string? Overview { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }

    // The person's own facts, present only where the list carries them.
    [JsonPropertyName("my_rating")] public int? MyRating { get; init; }
    [JsonPropertyName("rated_at")] public string? RatedAt { get; init; }
    [JsonPropertyName("plays")] public int? Plays { get; init; }
    [JsonPropertyName("last_watched_at")] public string? LastWatchedAt { get; init; }
    [JsonPropertyName("listed_at")] public string? ListedAt { get; init; }
    [JsonPropertyName("rank")] public int? Rank { get; init; }
    [JsonPropertyName("notes")] public string? Notes { get; init; }
    [JsonPropertyName("watchers")] public long? Watchers { get; init; }

    /// <summary>The key two lists share for one title: its type and Trakt id.</summary>
    [JsonIgnore] public string Key => TraktId is { } id ? $"{Type}:{id}" : $"{Type}:{Slug ?? Title}";
}

/// <summary>One of the person's own lists.</summary>
public sealed record TraktList(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("privacy")] string? Privacy,
    [property: JsonPropertyName("item_count")] int ItemCount);

/// <summary>A genre Trakt files titles under.</summary>
public sealed record TraktGenre(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("slug")] string Slug);

/// <summary>The signed-in account and its limits, as <c>/users/settings</c> gives them.</summary>
public sealed record TraktAccount(
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("account_id")] string AccountId,
    [property: JsonPropertyName("vip")] bool Vip,
    [property: JsonPropertyName("watchlist_limit")] int? WatchlistLimit,
    [property: JsonPropertyName("list_limit")] int? ListLimit);

/// <summary>A device sign-in in progress: the code the person enters at the verification address.</summary>
public sealed record TraktDeviceCode(string DeviceCode, string UserCode, string VerificationUrl, DateTimeOffset ExpiresAt, TimeSpan Interval);

/// <summary>How one look at a device sign-in ended.</summary>
public abstract record TraktDevicePoll
{
    private TraktDevicePoll() { }

    public sealed record Approved(TraktSession Session) : TraktDevicePoll;

    /// <summary>The person has not approved it yet (or asked to slow down): look again later.</summary>
    public sealed record Pending : TraktDevicePoll;

    /// <summary>The code expired, was denied, was used already, or is unknown: start again.</summary>
    public sealed record Ended(string Message) : TraktDevicePoll;
}
