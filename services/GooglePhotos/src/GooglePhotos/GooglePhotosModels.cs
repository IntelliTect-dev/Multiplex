namespace Multiplex.Sites.GooglePhotos;

/// <summary>One photo or video in a search or listing.</summary>
/// <param name="MediaKey">Google's key for the item (about 44 characters); every other call takes it.</param>
/// <param name="BaseUrl">The image's base URL. Add options with <see cref="GooglePhotosUrls"/>; it is short-lived.</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="TakenAt">When it was taken, with the time-zone offset Google holds for it.</param>
/// <param name="DedupKey">Google's per-item id (usually 27 characters), the same across search, detail and info panel.</param>
/// <param name="ChangedAt">A second time Google holds, at or after <paramref name="TakenAt"/>; probably the upload or last change.</param>
public sealed record GooglePhotosItem(
    string MediaKey,
    string? BaseUrl,
    int? Width,
    int? Height,
    DateTimeOffset? TakenAt,
    string? DedupKey,
    DateTimeOffset? ChangedAt);

/// <summary>A page of items, and the token for the next page (null on the last page).</summary>
public sealed record GooglePhotosPage(IReadOnlyList<GooglePhotosItem> Items, string? NextPageToken);

/// <summary>One range of the library's date index: the items taken from <paramref name="Start"/> to <paramref name="End"/>.</summary>
public sealed record GooglePhotosDateRange(DateTimeOffset Start, DateTimeOffset End, int Count);

/// <summary>The library's date index, and the token for the next part of it (null when there is none).</summary>
public sealed record GooglePhotosDateIndex(IReadOnlyList<GooglePhotosDateRange> Ranges, string? NextToken);

/// <summary>An item as the photo viewer opens it.</summary>
/// <param name="Item">The item.</param>
/// <param name="OriginalUrl">Where the original file downloads (<c>=s0-d-I</c>); short-lived, needs the session's cookies.</param>
/// <param name="Camera">The camera block, when Google has one.</param>
public sealed record GooglePhotosDetail(GooglePhotosItem Item, string? OriginalUrl, GooglePhotosCamera? Camera);

/// <summary>Camera settings Google read from the file.</summary>
public sealed record GooglePhotosCamera(string? Make, string? Model, double? FNumber, double? FocalLength, int? Iso, double? ExposureSeconds);

/// <summary>A location, in degrees.</summary>
public sealed record GooglePhotosLocation(double Latitude, double Longitude);

/// <summary>What the info panel shows for an item: Google's own values, which may differ from the file's.</summary>
/// <param name="MediaKey">The item's key.</param>
/// <param name="Description">The description (caption), or null when there is none.</param>
/// <param name="FileName">The file name it was uploaded with.</param>
/// <param name="TakenAt">When it was taken, with its time-zone offset.</param>
/// <param name="SizeBytes">The file size in bytes, when Google gives it.</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Location">The location Google holds (from the file, or set or estimated in Google), or null.</param>
/// <param name="Camera">The camera block, or null.</param>
/// <param name="DedupKey">Google's per-item id.</param>
public sealed record GooglePhotosInfo(
    string MediaKey,
    string? Description,
    string? FileName,
    DateTimeOffset? TakenAt,
    long? SizeBytes,
    int? Width,
    int? Height,
    GooglePhotosLocation? Location,
    GooglePhotosCamera? Camera,
    string? DedupKey);

/// <summary>A kind of item for <see cref="GooglePhotosClient.SearchMediaTypeAsync"/>.</summary>
public enum GooglePhotosMediaType
{
    /// <summary>Videos (the only kind the recording proved).</summary>
    Videos = 1,
}
