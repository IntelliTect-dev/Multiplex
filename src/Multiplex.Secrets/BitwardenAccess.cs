namespace Multiplex.Secrets;

/// <summary>
/// What a holder needs to reach one Bitwarden Secrets Manager project: a machine account's access token, the
/// organization the account belongs to, and, when the account can see more than one project, the project to use.
/// </summary>
/// <remarks><see cref="ToString"/> never prints the access token.</remarks>
public sealed record BitwardenAccess
{
    /// <summary>Bitwarden's US cloud, which a free organization uses unless it was made in the EU cloud.</summary>
    public const string DefaultApiUrl = "https://api.bitwarden.com";

    /// <inheritdoc cref="DefaultApiUrl"/>
    public const string DefaultIdentityUrl = "https://identity.bitwarden.com";

    public BitwardenAccess(string accessToken, Guid organizationId, Guid? projectId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (organizationId == Guid.Empty) throw new ArgumentException("The organization id is empty.", nameof(organizationId));
        AccessToken = accessToken.Trim();
        OrganizationId = organizationId;
        ProjectId = projectId == Guid.Empty ? null : projectId;
    }

    /// <summary>The machine account's access token, as Bitwarden shows it once when it is made.</summary>
    public string AccessToken { get; }

    public Guid OrganizationId { get; }

    /// <summary>The project secrets are written to; null to use the one project the machine account can see.</summary>
    public Guid? ProjectId { get; }

    public string ApiUrl { get; init; } = DefaultApiUrl;

    public string IdentityUrl { get; init; } = DefaultIdentityUrl;

    /// <summary>
    /// Reads the organization and optional project from one text: <c>&lt;organization id&gt;</c> or
    /// <c>&lt;organization id&gt;/&lt;project id&gt;</c>. This is the user name of the machine's Credential Manager entry
    /// (<see cref="MachineBitwardenAccess"/>).
    /// </summary>
    public static bool TryParseScope(string? text, out Guid organizationId, out Guid? projectId)
    {
        organizationId = Guid.Empty;
        projectId = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split('/');
        if (parts.Length is < 1 or > 2 || !Guid.TryParse(parts[0], out organizationId) || organizationId == Guid.Empty) return false;
        if (parts.Length == 2)
        {
            if (!Guid.TryParse(parts[1], out var project) || project == Guid.Empty) return false;
            projectId = project;
        }
        return true;
    }

    /// <summary>The text <see cref="TryParseScope"/> reads.</summary>
    public string Scope => ProjectId is { } project ? $"{OrganizationId}/{project}" : OrganizationId.ToString();

    public override string ToString() => $"BitwardenAccess {{ Organization = {OrganizationId}, Project = {ProjectId?.ToString() ?? "(the only one)"} }}";
}
