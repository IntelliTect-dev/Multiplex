namespace Multiplex.Sites.GoogleTakeout;

/// <summary>A Google product whose data the account can export.</summary>
/// <param name="ProductId">Google's own id for it, such as <c>photos</c>.</param>
/// <param name="SelectedByDefault">Whether Takeout's page ticks it until the person changes the selection.</param>
public sealed record TakeoutProduct(string ProductId, string Name, bool SelectedByDefault);

/// <summary>A part of a product that can be exported on its own, such as one Google Photos album or one calendar.</summary>
public sealed record TakeoutChoice(string ChoiceId, string Name);

/// <summary>The parts of one product.</summary>
/// <param name="Complete">False when Google was still preparing the list, so parts can be missing.</param>
public sealed record TakeoutChoices(TakeoutProduct Product, IReadOnlyList<TakeoutChoice> Choices, bool Complete);

/// <summary>What has become of an export.</summary>
public enum TakeoutExportStatus
{
    /// <summary>Google's record fits none of the others, such as an export that ended without a file.</summary>
    Unknown,
    InProgress,
    Ready,
    Canceled,
    Expired,
}

/// <summary>One file of an export, as Takeout's page lists it.</summary>
/// <param name="Downloads">How many of its <paramref name="MaxDownloads"/> downloads are used.</param>
/// <param name="IsReport">Google's own small report on the export, not the person's data.</param>
public sealed record TakeoutFile(string Name, long Bytes, int Downloads, int? MaxDownloads, bool IsReport);

/// <summary>One product in an export, with how much data it held.</summary>
public sealed record TakeoutExportedProduct(string ProductId, string Name, long Bytes);

/// <summary>One export the account asked for.</summary>
public sealed record TakeoutExport(
    string ExportId,
    TakeoutExportStatus Status,
    int? ProgressPercent,
    DateTimeOffset? Created,
    DateTimeOffset? Finished,
    DateTimeOffset? Expires,
    long TotalBytes,
    long? MaxFileBytes,
    int? DestinationCode,
    IReadOnlyList<TakeoutExportedProduct> Products,
    IReadOnlyList<TakeoutFile> Files)
{
    /// <summary>Where the export's files are sent, or null for a destination not seen yet.</summary>
    public string? Destination => DestinationCode switch
    {
        1 => "Google Drive",
        3 => "Dropbox",
        5 => "Download link by email",
        6 => "Box",
        _ => null,
    };
}

/// <summary>An export that Google repeats by itself.</summary>
/// <param name="NextDate">As Google writes it, such as <c>December 27, 2026</c>.</param>
public sealed record TakeoutSchedule(string ScheduleId, string? NextDate);

/// <summary>What Takeout's own page lists: the exports of about the last 30 days, newest first, and the schedules.</summary>
public sealed record TakeoutHistory(IReadOnlyList<TakeoutExport> Exports, IReadOnlyList<TakeoutSchedule> Schedules);
