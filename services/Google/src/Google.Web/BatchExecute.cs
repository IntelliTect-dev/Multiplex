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
    /// Every <c>wrb.fr</c> frame in <paramref name="body"/>, in order, read as they are enumerated (a caller that stops at
    /// the frame it wants never reads a damaged tail). Reads both answer shapes: with <c>rt=c</c> in the URL, length-prefixed
    /// lines that are each a JSON array of frames; without it, one JSON array after the guard. Throws
    /// <see cref="SiteLayoutChangedException"/> naming <paramref name="site"/> when the guard is missing (at once) or a frame
    /// line is not JSON (when reached).
    /// </summary>
    public static IEnumerable<BatchFrame> Frames(string body, string site)
    {
        RequireGuard(body, site);
        return Read(body, site).Where(f => f.Kind == "wrb.fr").Select(f => f.Frame);
    }

    /// <summary>
    /// The payload answering <paramref name="rpcId"/> (and <paramref name="index"/>, in a batch), parsed. Throws
    /// <see cref="SiteRpcException"/> when Google refused that RPC, or the whole request (an <c>er</c> frame, such as for an
    /// expired <c>at</c> token); <see cref="SiteLayoutChangedException"/> when nothing answers it or the payload is not JSON.
    /// The caller disposes the document.
    /// </summary>
    public static JsonDocument Payload(string body, string rpcId, string site, string? index = null)
    {
        RequireGuard(body, site);
        int? requestError = null;
        var refused = false;
        foreach (var (kind, frame) in Read(body, site))
        {
            if (kind == "er")
            {
                refused = true;
                requestError ??= frame.ErrorCode;
                continue;
            }
            if (frame.RpcId != rpcId || (index is not null && frame.Index != index)) continue;
            if (frame.Payload is null) throw new SiteRpcException(site, rpcId, frame.ErrorCode);
            return Parse(frame.Payload, site, $"the {rpcId} payload");
        }
        if (refused) throw new SiteRpcException(site, rpcId, requestError);
        throw new SiteLayoutChangedException(site, $"the batchexecute ({rpcId}) frame");
    }

    private static void RequireGuard(string body, string site)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!body.StartsWith(Guard, StringComparison.Ordinal)) throw new SiteLayoutChangedException(site, "the batchexecute answer's )]}' guard");
    }

    /// <summary>The <c>wrb.fr</c> and <c>er</c> items, in order; an <c>er</c> item's code is in <see cref="BatchFrame.ErrorCode"/>.</summary>
    private static IEnumerable<(string Kind, BatchFrame Frame)> Read(string body, string site)
    {
        var text = body[Guard.Length..];
        var lines = text.Split('\n').Where(l => l.StartsWith("[[", StringComparison.Ordinal)).ToList();
        // Without rt=c the answer is one array spread over lines, so no single line is complete JSON.
        var chunks = lines.Count > 0 && LooksComplete(lines[0]) ? lines : [text.Trim()];
        foreach (var chunk in chunks)
        {
            using var document = Parse(chunk, site, "a batchexecute frame");
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw new SiteLayoutChangedException(site, "a batchexecute frame");
            foreach (var item in document.RootElement.EnumerateArray())
            {
                switch (item.Raw(0))
                {
                    case "wrb.fr" when item.Raw(1) is { } rpcId:
                        var payload = item.Raw(2);
                        // A refused RPC has no payload at [2]; its status block at [5] holds the code at [5][0].
                        yield return ("wrb.fr", new BatchFrame(rpcId, payload, item.Raw(6), payload is null ? item.Int(5, 0) : null));
                        break;
                    case "er":
                        yield return ("er", new BatchFrame("", null, null, item.Int(5)));
                        break;
                }
            }
        }
    }

    private static bool LooksComplete(string line)
    {
        try
        {
            using var _ = JsonDocument.Parse(line);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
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

/// <summary>Google answered an RPC, or the whole request, with an error instead of a payload. Its message is for the person.</summary>
public sealed class SiteRpcException(string site, string rpcId, int? errorCode)
    : SiteException($"{site} refused the {rpcId} call{(errorCode is { } c ? $" (error {c})" : "")}. If this keeps happening, sign in again.")
{
    /// <summary>The site that refused.</summary>
    public string Site { get; } = site;

    /// <summary>The RPC id.</summary>
    public string RpcId { get; } = rpcId;

    /// <summary>Google's error code, when the frame carried one.</summary>
    public int? ErrorCode { get; } = errorCode;
}
