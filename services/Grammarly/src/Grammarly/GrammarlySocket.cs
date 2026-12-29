using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace Multiplex.Web.Services.Grammarly;

/// <summary>One open connection to Grammarly's checker: whole text messages in, whole text messages out.</summary>
public interface IGrammarlySocket : IAsyncDisposable
{
    Task SendAsync(string message, CancellationToken ct);

    /// <summary>The next whole message, or null once Grammarly has closed the connection.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
}

/// <summary>Opens connections to Grammarly's checker; tests replace it with a scripted Grammarly.</summary>
public interface IGrammarlySocketFactory
{
    /// <exception cref="GrammarlyConnectException">The connection was refused or could not be made.</exception>
    Task<IGrammarlySocket> ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
}

/// <summary>Grammarly would not open the connection; <see cref="Status"/> is its HTTP answer when it gave one.</summary>
public sealed class GrammarlyConnectException(HttpStatusCode? status, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>The real connection: a <see cref="ClientWebSocket"/> with the page's Origin and user agent.</summary>
public sealed class ClientWebSocketFactory : IGrammarlySocketFactory
{
    public async Task<IGrammarlySocket> ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        foreach (var (name, value) in headers) socket.Options.SetRequestHeader(name, value);
        try
        {
            await socket.ConnectAsync(url, ct).ConfigureAwait(false);
            return new Connection(socket);
        }
        catch (WebSocketException e)
        {
            var status = socket.HttpStatusCode == 0 ? (HttpStatusCode?)null : socket.HttpStatusCode;
            socket.Dispose();
            throw new GrammarlyConnectException(status, "Grammarly's checker did not open the connection.", e);
        }
        catch (HttpRequestException e)
        {
            socket.Dispose();
            throw new GrammarlyConnectException(e.StatusCode, "Grammarly's checker could not be reached.", e);
        }
    }

    private sealed class Connection(ClientWebSocket socket) : IGrammarlySocket
    {
        // Grammarly says its largest message is 1.5 MB; anything far past that is not an answer this client reads.
        private const int MaxMessageBytes = 4 * 1024 * 1024;

        public Task SendAsync(string message, CancellationToken ct) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage: true, ct);

        public async Task<string?> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            while (true)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                }
                catch (WebSocketException)
                {
                    return null;
                }
                if (result.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes) throw new InvalidDataException("Grammarly sent a message larger than any answer it gives.");
                if (result.EndOfMessage)
                {
                    // Grammarly sends JSON as text; a binary message is not part of the checker's conversation.
                    if (result.MessageType != WebSocketMessageType.Text) { message.SetLength(0); continue; }
                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", closing.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException)
            {
                // Closing is a courtesy; the answer is already read.
            }
            socket.Dispose();
        }
    }
}
