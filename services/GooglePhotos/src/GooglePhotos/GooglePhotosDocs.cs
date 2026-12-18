namespace Multiplex.Sites.GooglePhotos;

/// <summary>
/// The descriptions of Google Photos' client methods, the one source the MCP tools will also show (the Google Maps
/// pattern, #305). Every read is read-only.
/// </summary>
public static class GooglePhotosDocs
{
    /// <summary>Searches Google Photos for the items taken in one month, a page at a time (up to 100 items a page).</summary>
    public const string SearchMonth = "Searches Google Photos for the items taken in one month, a page at a time (up to 100 items a page). Read-only.";

    /// <summary>Searches Google Photos as its search box does: semantic, so things, places and dates in the photos match.</summary>
    public const string SearchText = "Searches Google Photos as its search box does: semantic, so things, places and dates in the photos match, not only captions. Read-only.";

    /// <summary>Lists one person's photos, by the person key from the People list.</summary>
    public const string SearchPerson = "Lists one person's photos, by the person key from the People list. Read-only.";

    /// <summary>Lists one kind of item, such as all videos.</summary>
    public const string SearchMediaType = "Lists one kind of item, such as all videos. Read-only.";

    /// <summary>Reads the library's date index: ranges of time with an item count each.</summary>
    public const string DateIndex = "Reads the library's date index: ranges of time with an item count each, to see which months hold items. Read-only.";

    /// <summary>Reads an item as the photo viewer opens it, with the original file's download URL and the camera.</summary>
    public const string Detail = "Reads an item as the photo viewer opens it, with the original file's download URL and the camera. Read-only. An unknown media key is an error.";

    /// <summary>Reads an item's info panel: Google's own file name, time and zone, size, dimensions, location, camera and description.</summary>
    public const string Info = "Reads an item's info panel: Google's own file name, taken time and zone, size, dimensions, location, camera and description, which may differ from the file's. Read-only. An unknown media key is an error.";
}
