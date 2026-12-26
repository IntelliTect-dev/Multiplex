using Multiplex.Agents.ChatGpt;
using Multiplex.Secrets;
using Multiplex.Server.SignIn;

namespace Multiplex.Web.Agents;

/// <summary>
/// Each person's ChatGPT sign-in (#316), kept the way a site session is (<see cref="PersonalSecretStore"/>, #550): in their
/// own Bitwarden project when they linked one, else in one Data Protection-encrypted file at
/// <c>DataPath\users\{owner}\agents\chatgpt\session.bin</c>, bound to its owner so it does not decrypt in another
/// person's folder. The token reads the whole ChatGPT account, so it is never logged and never shown back.
/// </summary>
/// <remarks>A linked Bitwarden that cannot be reached is a <see cref="SecretVaultException"/>, not a missing sign-in.</remarks>
public sealed class ChatGptSessions([FromKeyedServices(ChatGptSessions.Agent)] PersonalSecretStore store, ILogger<ChatGptSessions> logger)
{
    private const string Agent = "chatgpt";

    /// <summary>The purpose and file are the ones sign-ins were stored with before #550, so those still read.</summary>
    internal static readonly PersonalSecret Secret = new(Agent, "Multiplex.Agents.ChatGpt.Session.v1", Path.Combine("agents", "chatgpt", "session.bin"));

    /// <summary>The person's stored ChatGPT session, or null when none is stored or it cannot be read.</summary>
    public async Task<ChatGptSession?> GetAsync(string owner, CancellationToken ct)
    {
        if (await store.GetAsync(owner, ct) is not { } json) return null;
        try
        {
            return ChatGptSession.FromJson(json);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            logger.LogError("A stored ChatGPT session could not be read ({Error}); treating it as missing.", ex.GetType().Name);
            return null;
        }
    }

    public Task SetAsync(string owner, ChatGptSession session, CancellationToken ct) => store.SetAsync(owner, session.ToJson(), ct);

    public Task RemoveAsync(string owner) => store.RemoveAsync(owner, CancellationToken.None);
}
