using Microsoft.AspNetCore.DataProtection;
using Multiplex.Agents.ChatGpt;
using Multiplex.Server.SignIn;

namespace Multiplex.Web.Agents;

/// <summary>
/// Each person's ChatGPT sign-in (#316), kept the way a site session is: one Data Protection-encrypted file at
/// <c>DataPath\users\{owner}\agents\chatgpt\session.bin</c>, bound to its owner so it does not decrypt in another
/// person's folder. The token reads the whole ChatGPT account, so it is never logged and never shown back.
/// </summary>
public sealed class ChatGptSessions(IDataProtectionProvider provider, SignInPaths paths, ILogger<ChatGptSessions> logger)
{
    private readonly IDataProtector _protector = provider.CreateProtector("Multiplex.Agents.ChatGpt.Session.v1");

    private IDataProtector ProtectorFor(string owner) => _protector.CreateProtector(SignInPaths.CheckOwner(owner));

    private string FileOf(string owner) => Path.Combine(paths.UserDirectory(owner), "agents", "chatgpt", "session.bin");

    /// <summary>The person's stored ChatGPT session, or null when none is stored or it cannot be read.</summary>
    public async Task<ChatGptSession?> GetAsync(string owner, CancellationToken ct)
    {
        var file = FileOf(owner);
        if (!File.Exists(file)) return null;
        try
        {
            var json = System.Text.Encoding.UTF8.GetString(ProtectorFor(owner).Unprotect(await File.ReadAllBytesAsync(file, ct)));
            return ChatGptSession.FromJson(json);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException
            or FormatException or System.Text.Json.JsonException)
        {
            logger.LogError("A stored ChatGPT session could not be read ({Error}); treating it as missing.", ex.GetType().Name);
            return null;
        }
    }

    public async Task SetAsync(string owner, ChatGptSession session, CancellationToken ct)
    {
        var file = FileOf(owner);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, ProtectorFor(owner).Protect(System.Text.Encoding.UTF8.GetBytes(session.ToJson())), ct);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public Task RemoveAsync(string owner)
    {
        var file = FileOf(owner);
        if (File.Exists(file)) File.Delete(file);
        return Task.CompletedTask;
    }
}
