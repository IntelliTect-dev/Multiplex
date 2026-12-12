using System.Globalization;
using System.Text;

namespace Multiplex.Server.Auth;

/// <summary>
/// The one Information line every request to <c>/oauth/authorize</c> leaves (#407), whether it is sent on to the
/// Microsoft sign-in, refused, or starts an authorization. Without it, a sign-in that stops at the Microsoft redirect
/// leaves no trace. Only the client, the service asked for and the outcome are logged: never
/// <c>code_challenge</c>, <c>state</c>, codes, tokens or cookies.
/// </summary>
public static partial class AuthorizeRequestLog
{
    internal const string UnknownClient = "unknown client";
    private const int MaxValueLength = 200;

    /// <summary>
    /// Writes the line for one request; <paramref name="clientName"/> is null when the server does not know the client.
    /// <paramref name="outcome"/> is the server's own text; any caller value in it must already be made safe.
    /// </summary>
    public static void Write(ILogger logger, IQueryCollection query, string? clientName, string outcome) =>
        LogRequested(logger,
            Value(query, "client_id"),
            clientName is null ? UnknownClient : Quoted(clientName),
            Value(query, "resource"),
            Value(query, "scope"),
            Clean(outcome));

    /// <summary>A query value as it may be logged: "(none)", "(repeated)", or the value made safe, in quotes.</summary>
    private static string Value(IQueryCollection query, string name) => query[name].Count switch
    {
        0 => "(none)",
        1 => Quoted(query[name].ToString()),
        _ => "(repeated)",
    };

    /// <summary>A caller-controlled value made safe and put in quotes, so text in it cannot read as the outcome.</summary>
    private static string Quoted(string value) =>
        "\"" + Clean(value).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// A value made safe for a log line: control characters, Unicode line and paragraph separators and format characters
    /// (a line break could forge a line; a direction mark could make it read differently) become '?', and it is cut to
    /// <see cref="MaxValueLength"/> characters.
    /// </summary>
    internal static string Clean(string value)
    {
        var text = new StringBuilder(Math.Min(value.Length, MaxValueLength + 1));
        foreach (var c in value)
        {
            if (text.Length == MaxValueLength)
            {
                text.Append('…');
                break;
            }
            text.Append(IsUnsafe(c) ? '?' : c);
        }
        return text.ToString();
    }

    private static bool IsUnsafe(char c) =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Format or UnicodeCategory.Surrogate;

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Sign-in start page requested: client {ClientId} ({ClientName}), resource {Resource}, scope {Scope}: {Outcome}.")]
    private static partial void LogRequested(ILogger logger, string clientId, string clientName, string resource, string scope, string outcome);
}
