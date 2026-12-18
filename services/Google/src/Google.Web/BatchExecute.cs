using Multiplex.Hosting;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Multiplex.Sites.Google.Web;

/// <summary>One RPC in a batchexecute call: its id and its arguments, as the JSON text Google expects.</summary>
/// <param name="RpcId">The RPC id, such as <c>qv9Egd</c>.</param>
/// <param name="Arguments">The arguments as JSON text (Google sends them as a string inside the outer array).</param>
public sealed record BatchRpc(string RpcId, string Arguments);

/// <summary>One RPC's answer in a batchexecute response.</summary>
/// <param name="RpcId">The RPC id the frame answers.</param>
/// <param name="Payload">The answer's JSON text, or null when Google sent none (an error frame).</param>
/// <param name="Index">The frame's request index (<c>"generic"</c> for a single call, <c>"1"</c>, <c>"2"</c> ... in a batch).</param>
/// <param name="ErrorCode">Google's error code when the RPC failed (from the frame's status block), else null.</param>
public sealed record BatchFrame(string RpcId, string? Payload, string? Index, int? ErrorCode);

/// <summary>
/// Google's batchexecute codec: builds the <c>f.req</c> body for one or many RPCs and reads the answer, a <c>)]}'</c>
/// guard followed by length-prefixed lines of <c>wrb.fr</c> frames.
/// </summary>
public static class BatchExecute
{
    /// <summary>The guard Google puts before every JSON answer so a browser cannot run it as script.</summary>
    public const string Guard = ")]}'";

    /// <summary>
    /// The form body for <paramref name="rpcs"/>: <c>f.req</c>, then <c>at</c> when given. One RPC gets the index
    /// <c>"generic"</c>; a batch gets <c>"1"</c>, <c>"2"</c> and so on, as the web apps send them.
    /// </summary>
    public static string Body(IReadOnlyList<BatchRpc> rpcs, string? at = null)
    {
        ArgumentNullException.ThrowIfNull(rpcs);
        if (rpcs.Count == 0) throw new ArgumentException("A batchexecute call needs at least one RPC.", nameof(rpcs));
        var calls = new JsonArray();
        for (var i = 0; i < rpcs.Count; i++)
        {
            calls.Add(new JsonArray(rpcs[i].RpcId, rpcs[i].Arguments, null, rpcs.Count == 1 ? "generic" : (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        var freq = new JsonArray(calls).ToJsonString();
        return "f.req=" + Uri.EscapeDataString(freq) + (at is null ? "" : "&at=" + Uri.EscapeDataString(at));
    }

    /// <summary>The form body for one RPC.</summary>
    public static string Body(string rpcId, string arguments, string? at = null) => Body([new BatchRpc(rpcId, arguments)], at);

    /// <summary>
    /// Every <c>wrb.fr</c> frame in <paramref name="body"/>, in order. Throws <see cref="SiteLayoutChangedException"/>
    /// naming <paramref name="site"/> when the guard is missing or a frame line is not JSON.
    /// </summary>
    public static IReadOnlyList<BatchFrame> Frames(string body, string site)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!body.StartsWith(Guard, StringComparison.Ordinal)) throw new SiteLayoutChangedException(site, "the batchexecute answer's )]}' guard");
        var frames = new List<BatchFrame>();
        // Each frame line is a JSON array of frames; the lines between them are byte counts, which are not needed here.
        foreach (var line in body.Split('\n'))
        {
            if (!line.StartsWith("[[", StringComparison.Ordinal)) continue;
            using var document = Parse(line, site, "a batchexecute frame");
            foreach (var frame in document.RootElement.EnumerateArray())
            {
                if (frame.Str(0) != "wrb.fr" || frame.Str(1) is not { } rpcId) continue;
                var index = frame.At(6) is { ValueKind: JsonValueKind.String } i ? i.GetString() : null;
                // An error frame has no payload at [2]; its status block at [5] holds the code at [5][0].
                frames.Add(new BatchFrame(rpcId, frame.Str(2), index, frame.Str(2) is null ? frame.Int(5, 0) : null));
            }
        }
        return frames;
    }

    /// <summary>
    /// The payload answering <paramref name="rpcId"/>, parsed. Throws <see cref="SiteLayoutChangedException"/> when no
    /// frame answers it or the payload is not JSON, and <see cref="SiteRpcException"/> when Google answered with an error.
    /// The caller disposes the document.
    /// </summary>
    public static JsonDocument Payload(string body, string rpcId, string site, string? index = null)
    {
        var frame = Frames(body, site).FirstOrDefault(f => f.RpcId == rpcId && (index is null || f.Index == index))
                    ?? throw new SiteLayoutChangedException(site, $"the batchexecute ({rpcId}) frame");
        if (frame.Payload is null) throw new SiteRpcException(site, rpcId, frame.ErrorCode);
        return Parse(frame.Payload, site, $"the {rpcId} payload");
    }

    /// <summary>The JSON after the <c>)]}'</c> guard, for answers that are not batchexecute frames. The caller disposes it.</summary>
    public static JsonDocument Unguard(string body, string site)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!body.StartsWith(Guard, StringComparison.Ordinal)) throw new SiteLayoutChangedException(site, "the answer's )]}' guard");
        return Parse(body[Guard.Length..], site, "the answer's JSON");
    }

    private static JsonDocument Parse(string json, string site, string what)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new SiteLayoutChangedException(site, what);
        }
    }
}

/// <summary>Google answered one RPC with an error frame instead of a payload.</summary>
public sealed class SiteRpcException(string site, string rpcId, int? errorCode)
    : Exception($"{site} refused the {rpcId} call{(errorCode is { } c ? $" (error {c})" : "")}.")
{
    /// <summary>The site that refused.</summary>
    public string Site { get; } = site;

    /// <summary>The RPC id.</summary>
    public string RpcId { get; } = rpcId;

    /// <summary>Google's error code, when the frame carried one.</summary>
    public int? ErrorCode { get; } = errorCode;
}
