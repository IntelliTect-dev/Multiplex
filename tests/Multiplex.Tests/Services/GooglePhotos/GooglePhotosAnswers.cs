using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Tests.Services.GooglePhotos;

/// <summary>
/// Synthetic Google Photos answers, built from the positions in services/GooglePhotos/docs/api-surface.md. No value comes
/// from a real account: keys, URLs and places are made up.
/// </summary>
internal static class GooglePhotosAnswers
{
    public const string Key1 = "AF1QipKeyOne000000000000000000000000000000AA";
    public const string Key2 = "AF1QipKeyTwo000000000000000000000000000000BB";

    /// <summary>2024-06-01 10:15:32 at UTC-7 (Pacific daylight time).</summary>
    public const long TakenMs = 1717262132000;
    public const long PacificMs = -7 * 3_600_000;

    /// <summary>A batchexecute answer (rt=c) carrying <paramref name="payload"/> for <paramref name="rpcId"/>.</summary>
    public static string Frame(string rpcId, JsonNode? payload)
    {
        var frame = new JsonArray(new JsonArray("wrb.fr", rpcId, payload?.ToJsonString(), null, null, null, "generic")).ToJsonString();
        return $")]}}'\n\n{frame.Length}\n{frame}\n25\n[[\"di\",42],[\"af.httprm\",41,\"1\",2]]\n";
    }

    /// <summary>An item in the search layout.</summary>
    public static JsonArray Item(string key, long takenMs = TakenMs, long offsetMs = PacificMs, string dedup = "dedupid0000000000000000001") =>
        new(key, new JsonArray($"https://photos.fife.usercontent.google.com/pw/AP1GczTOKEN{key[^2..]}", 4032, 3024), takenMs, dedup, offsetMs,
            takenMs + 60_000, new JsonArray("owner00000000000000000000000000"));

    public static JsonArray Camera() => new("Google", "Pixel 8", null, 1.68, 6.9, 49, 0.008);

    public static string Search(string? next, params JsonNode[] items) =>
        Frame("EzkLib", new JsonArray(new JsonArray(items), next ?? ""));

    public static string Info(string key) => Frame("fDcn4b", new JsonArray(new JsonArray(
        key, "Sunset at the lake", "PXL_20240601_101532.jpg", TakenMs, PacificMs, 3_456_789, 4032, 3024, null,
        new JsonArray(new JsonArray(476_577_000, -1_174_200_000), null, null, 1), null, "dedupid0000000000000000001",
        null, null, null, null, null, null, null, null, null, null, null, Camera())));

    public static string Page(string at = "AT-token:1700000000000") =>
        $"<html><script>window.WIZ_global_data = {{\"FdrFJe\":\"-123456789\",\"SNlM0e\":\"{at}\",\"cfb2h\":\"boq_photosuiserver_20261210.03_p0\"}};</script></html>";

    public static JsonElement Args(string body)
    {
        var freq = Uri.UnescapeDataString(body.Split('&')[0]["f.req=".Length..]);
        using var outer = JsonDocument.Parse(freq);
        using var args = JsonDocument.Parse(outer.RootElement[0][0][1].GetString()!);
        return args.RootElement.Clone();
    }
}
