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

    /// <summary>Writes the line for one request; <paramref name="clientName"/> is null when the server does not know the client.</summary>
    public static void Write(ILogger logger, IQueryCollection query, string? clientName, string outcome) =>
        LogRequested(logger,
            Value(query, "client_id"),
            clientName is null ? UnknownClient : Clean(clientName),
            Value(query, "resource"),
            Value(query, "scope"),
            Clean(outcome));

    /// <summary>A query value as it may be logged: "(none)", "(repeated)", or the value made safe.</summary>
    private static string Value(IQueryCollection query, string name) => query[name].Count switch
    {
        0 => "(none)",
        1 => Clean(query[name].ToString()),
        _ => "(repeated)",
    };

    /// <summary>
    /// A caller-controlled value made safe for a log line: control characters (a line break could forge a line) become
    /// '?', and it is cut to <see cref="MaxValueLength"/> characters.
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
            text.Append(char.IsControl(c) ? '?' : c);
        }
        return text.Length == 0 ? "(empty)" : text.ToString();
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Sign-in start page requested: client {ClientId} ({ClientName}), resource {Resource}, scope {Scope}: {Outcome}.")]
    private static partial void LogRequested(ILogger logger, string clientId, string clientName, string resource, string scope, string outcome);
}
