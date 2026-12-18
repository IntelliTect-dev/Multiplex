namespace Multiplex.Sites.GooglePhotos;

/// <summary>Builds image URLs from an item's base URL (api-surface.md, "Image URLs").</summary>
public static class GooglePhotosUrls
{
    /// <summary>A thumbnail at most <paramref name="width"/> x <paramref name="height"/> pixels (<c>=w&lt;W&gt;-h&lt;H&gt;-no</c>).</summary>
    public static string Thumbnail(string baseUrl, int width, int height)
    {
        ArgumentException.ThrowIfNullOrEmpty(baseUrl);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return $"{StripOptions(baseUrl)}=w{width}-h{height}-no";
    }

    /// <summary>The original file's download form of an image URL (<c>=s0-d-I</c>).</summary>
    public static string Original(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrEmpty(baseUrl);
        return StripOptions(baseUrl) + "=s0-d-I";
    }

    /// <summary>The URL without any <c>=options</c> suffix already on it.</summary>
    private static string StripOptions(string url)
    {
        var slash = url.LastIndexOf('/');
        var equals = url.IndexOf('=', slash + 1);
        return equals < 0 ? url : url[..equals];
    }
}
