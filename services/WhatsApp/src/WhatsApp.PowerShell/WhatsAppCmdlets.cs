using System.ComponentModel;
using System.Management.Automation;
using System.Security.Cryptography;
using System.Text;
using Multiplex.Hosting;
using Multiplex.PowerShell;
using Docs = Multiplex.Sites.WhatsApp.WhatsAppDocs;

namespace Multiplex.Sites.WhatsApp.PowerShell;

/// <summary>The commands' shared plumbing: one browser for the process, finding a chat by name, and a failed call as a PowerShell error.</summary>
public abstract class WhatsAppCmdlet : PSCmdlet, IDisposable
{
    private static ILocalWhatsApp? s_local;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>One browser for every runspace of the process, because Chrome allows one process on a profile; tests replace it.</summary>
    internal static ILocalWhatsApp Local
    {
        get
        {
            if (s_local is not null) return s_local;
            var created = new LocalWhatsApp(LocalWhatsApp.DefaultProfile);
            if (Interlocked.CompareExchange(ref s_local, created, null) is { } other) return other;
            // Chrome would otherwise stay, and keep the sign-in in use.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => created.CloseAsync().Wait(TimeSpan.FromSeconds(30));
            return created;
        }
        set => s_local = value;
    }

    internal static bool IsStarted => s_local is not null;

    protected override void StopProcessing() => _stopping.Cancel();

    public void Dispose()
    {
        _stopping.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Runs one call. A failure about one chat or message is an error, and the pipeline goes on; one that every later call would meet too ends the command.</summary>
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target) where T : class
    {
        try
        {
            return call(_stopping.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            throw new PipelineStoppedException();
        }
        catch (WhatsAppSignedOutException e)
        {
            ThrowTerminatingError(new ErrorRecord(e, "WhatsApp.NotSignedIn", ErrorCategory.AuthenticationError, null)
            {
                ErrorDetails = new ErrorDetails(e.Message + " Run Connect-WhatsApp first."),
            });
        }
        catch (SiteException e)
        {
            var (id, category) = e switch
            {
                WhatsAppInputException => ("InvalidArgument", ErrorCategory.InvalidArgument),
                WhatsAppSendUncheckedException => ("SendUnchecked", ErrorCategory.InvalidResult),
                SiteNotFoundException => ("NotFound", ErrorCategory.ObjectNotFound),
                SiteLayoutChangedException => ("LayoutChanged", ErrorCategory.InvalidResult),
                SiteBusyException => ("Busy", ErrorCategory.ResourceBusy),
                _ => ("Unavailable", ErrorCategory.ResourceUnavailable),
            };
            var error = new ErrorRecord(e, "WhatsApp." + id, category, target);
            if (e is SiteBusyException or SiteUnavailableException) ThrowTerminatingError(error);
            WriteError(error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            WriteError(new ErrorRecord(e, "WhatsApp.WriteFailed", ErrorCategory.WriteError, target));
        }
        return null;
    }

    protected T? Ask<T>(Func<WhatsAppClient, CancellationToken, Task<T>> call, object? target) where T : class =>
        Run(ct => Local.UseAsync(w => call(w, ct), ct), target);

    /// <summary>Every chat with <paramref name="name"/> in its name, as they are read.</summary>
    private protected IEnumerable<WhatsAppChat> Chats(string? name, bool unread, bool archived)
    {
        for (var offset = 0; ; offset += WhatsAppClient.MaxChats)
        {
            var from = offset;
            if (Ask((w, ct) => w.ListChatsAsync(name, unread, archived, from, WhatsAppClient.MaxChats, ct), name) is not { } page) yield break;
            foreach (var chat in page.Chats) yield return chat;
            if (offset + WhatsAppClient.MaxChats >= page.Total) yield break;
        }
    }

    /// <summary>The one chat a name means: the one with exactly that name, or else the only one that contains it. Otherwise an error.</summary>
    private protected WhatsAppChat? TheChat(string name, bool exact = false)
    {
        var found = Chats(name, false, false).Concat(Chats(name, false, true)).ToList();
        var same = found.Where(c => string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (same.Count == 1) return same[0];
        if (same.Count == 0 && found.Count == 1 && !exact) return found[0];
        var message = (same.Count, found.Count) switch
        {
            (0, 0) => $"No chat has a name like '{name}'.",
            (0, _) when exact => $"No chat has exactly the name '{name}'. Like it: {Names(found)}.",
            (0, _) => $"{found.Count} chats have a name like '{name}': {Names(found)}. Give the whole name, or -ChatId from Get-WhatsAppChat.",
            _ => $"{same.Count} chats have the name '{name}'. Give -ChatId from Get-WhatsAppChat.",
        };
        WriteError(new ErrorRecord(new ItemNotFoundException(message), found.Count == 0 ? "WhatsApp.NotFound" : "WhatsApp.AmbiguousChat", ErrorCategory.ObjectNotFound, name));
        return null;

        static string Names(List<WhatsAppChat> chats) => string.Join(", ", chats.Take(5).Select(c => $"'{c.Name}'")) + (chats.Count > 5 ? ", ..." : "");
    }
}

/// <summary>Closes the browser when the module is removed.</summary>
public sealed class WhatsAppModule : IModuleAssemblyCleanup
{
    public void OnRemove(PSModuleInfo psModuleInfo)
    {
        if (WhatsAppCmdlet.IsStarted) WhatsAppCmdlet.Local.CloseAsync().GetAwaiter().GetResult();
    }
}

/// <summary>Who <c>Connect-WhatsApp</c> signed in as.</summary>
public sealed record WhatsAppSignedIn(string? Phone);

[Cmdlet(VerbsCommunications.Connect, "WhatsApp")]
[OutputType(typeof(WhatsAppSignedIn))]
[Description(Docs.ConnectCommand)]
public sealed class ConnectWhatsAppCommand : WhatsAppCmdlet
{
    protected override void ProcessRecord()
    {
        if (Run(Local.ConnectAsync, null) is { } state) WriteObject(new WhatsAppSignedIn(state.Phone));
    }
}

[Cmdlet(VerbsCommunications.Disconnect, "WhatsApp")]
[Description(Docs.DisconnectCommand)]
public sealed class DisconnectWhatsAppCommand : WhatsAppCmdlet
{
    protected override void ProcessRecord() =>
        Run<object>(async ct =>
        {
            await Local.DisconnectAsync(ct).ConfigureAwait(false);
            return Local;
        }, null);
}

[Cmdlet(VerbsCommon.Get, "WhatsAppChat", DefaultParameterSetName = "List")]
[OutputType(typeof(WhatsAppChat))]
[Description(Docs.GetChatCommand)]
public sealed class GetWhatsAppChatCommand : WhatsAppCmdlet
{
    [Parameter(Position = 0, ParameterSetName = "List", HelpMessage = Docs.ChatName)]
    public string? Name { get; set; }

    [Parameter(ParameterSetName = "List", HelpMessage = Docs.UnreadCommand)]
    public SwitchParameter Unread { get; set; }

    [Parameter(ParameterSetName = "List", HelpMessage = Docs.ArchivedCommand)]
    public SwitchParameter Archived { get; set; }

    [Parameter(ParameterSetName = "List", HelpMessage = Docs.FirstChats)]
    [ValidateRange(1, int.MaxValue)]
    public int First { get; set; } = int.MaxValue;

    [Parameter(Mandatory = true, ParameterSetName = "ById", ValueFromPipelineByPropertyName = true, HelpMessage = Docs.ChatIdCommand)]
    [ValidateNotNullOrEmpty]
    public string ChatId { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (ParameterSetName == "ById")
        {
            if (Ask((w, ct) => w.GetChatAsync(ChatId, ct), ChatId) is { } one) WriteObject(one);
            return;
        }
        foreach (var chat in Chats(Name, Unread, Archived).Take(First)) WriteObject(chat);
    }
}

[Cmdlet(VerbsCommon.Get, "WhatsAppMessage", DefaultParameterSetName = "ByName")]
[OutputType(typeof(WhatsAppMessage))]
[Description(Docs.GetMessageCommand)]
public sealed class GetWhatsAppMessageCommand : WhatsAppCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ParameterSetName = "ByName", HelpMessage = Docs.ChatName)]
    [ValidateNotNullOrEmpty]
    public string ChatName { get; set; } = "";

    [Parameter(Mandatory = true, ParameterSetName = "ById", ValueFromPipelineByPropertyName = true, HelpMessage = Docs.ChatIdCommand)]
    [ValidateNotNullOrEmpty]
    public string ChatId { get; set; } = "";

    [Parameter(HelpMessage = Docs.FirstMessages)]
    [ValidateRange(1, 10000)]
    public int First { get; set; } = 30;

    protected override void ProcessRecord()
    {
        if ((ParameterSetName == "ById" ? ChatId : TheChat(ChatName)?.ChatId) is not { } id) return;
        var messages = new List<WhatsAppMessage>();
        while (messages.Count < First)
        {
            var before = messages.Count == 0 ? null : messages[0].MessageId;
            var limit = Math.Min(WhatsAppClient.MaxMessages, First - messages.Count);
            // What was read before a failure is still given, after the error.
            if (Ask((w, ct) => w.ReadMessagesAsync(id, before, limit, ct), id) is not { } page) break;
            messages.InsertRange(0, page.Messages);
            if (!page.HasEarlier || page.Messages.Count == 0) break;
        }
        WriteObject(messages, true);
    }
}

[Cmdlet(VerbsCommon.Find, "WhatsAppMessage", DefaultParameterSetName = "All")]
[OutputType(typeof(WhatsAppMessage))]
[Description(Docs.FindMessageCommand)]
public sealed class FindWhatsAppMessageCommand : WhatsAppCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = Docs.SearchQuery)]
    [ValidateNotNullOrEmpty]
    public string Query { get; set; } = "";

    [Parameter(Mandatory = true, ParameterSetName = "ByName", HelpMessage = Docs.ChatName)]
    [ValidateNotNullOrEmpty]
    public string ChatName { get; set; } = "";

    [Parameter(Mandatory = true, ParameterSetName = "ById", ValueFromPipelineByPropertyName = true, HelpMessage = Docs.ChatIdCommand)]
    [ValidateNotNullOrEmpty]
    public string ChatId { get; set; } = "";

    [Parameter(HelpMessage = Docs.FirstResults)]
    [ValidateRange(1, 10000)]
    public int First { get; set; } = 50;

    protected override void ProcessRecord()
    {
        string? id = null;
        if (ParameterSetName != "All" && (id = ParameterSetName == "ById" ? ChatId : TheChat(ChatName)?.ChatId) is null) return;
        foreach (var message in Results(id).Take(First)) WriteObject(message);
    }

    private IEnumerable<WhatsAppMessage> Results(string? chatId)
    {
        for (var number = 1; number <= WhatsAppClient.MaxPage; number++)
        {
            var at = number;
            if (Ask((w, ct) => w.SearchMessagesAsync(Query, chatId, at, WhatsAppClient.MaxResults, ct), Query) is not { } page) yield break;
            foreach (var message in page.Messages) yield return message;
            if (!page.HasMore) yield break;
        }
    }
}

[Cmdlet(VerbsData.Save, "WhatsAppMedia", SupportsShouldProcess = true)]
[OutputType(typeof(FileInfo))]
[Description(Docs.SaveMediaCommand)]
public sealed class SaveWhatsAppMediaCommand : WhatsAppCmdlet
{
    private const long MaxBytes = 64 * 1024 * 1024;

    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.MessageIdCommand)]
    [ValidateNotNullOrEmpty]
    public string MessageId { get; set; } = "";

    [Parameter(HelpMessage = Docs.OutputPath)]
    [ValidateNotNullOrEmpty]
    public string OutputPath { get; set; } = ".";

    protected override void BeginProcessing()
    {
        OutputPath = GetUnresolvedProviderPathFromPSPath(OutputPath);
        if (!Directory.Exists(OutputPath))
            ThrowTerminatingError(new ErrorRecord(new DirectoryNotFoundException($"The folder '{OutputPath}' does not exist. Create it first."),
                "WhatsApp.FolderNotFound", ErrorCategory.ObjectNotFound, OutputPath));
    }

    protected override void ProcessRecord()
    {
        if (!ShouldProcess(MessageId, $"Save media in {OutputPath}")) return;
        if (Ask((w, ct) => w.GetMediaAsync(MessageId, MaxBytes, ct), MessageId) is not { } media) return;
        var path = Path.Combine(OutputPath, FileNameOf(media));
        if (Run(ct => WriteAsync(path, media.Data, ct), path) is { } file) WriteObject(file);
    }

    /// <summary>When it was sent, its own name or kind, and a mark from its id, so that the same message has the same name in every run.</summary>
    internal static string FileNameOf(WhatsAppMedia media)
    {
        var m = media.Message;
        var extension = Path.GetExtension(m.FileName) is { Length: > 1 and <= 10 } own && own.Skip(1).All(char.IsAsciiLetterOrDigit) ? own : media.MimeType switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "video/mp4" => ".mp4",
            "video/3gpp" => ".3gp",
            "audio/ogg" => ".ogg",
            "audio/mpeg" => ".mp3",
            "audio/mp4" or "audio/aac" => ".m4a",
            "application/pdf" => ".pdf",
            _ => ".bin",
        };
        var name = m.FileName is { Length: > 0 } given ? Path.GetFileNameWithoutExtension(FileNames.Safe(given)) : m.Kind;
        var mark = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(m.MessageId)))[..8];
        var time = m.Time?.LocalDateTime.ToString("yyyy-MM-dd HHmmss ", System.Globalization.CultureInfo.InvariantCulture);
        return $"{time}{name} ({mark}){extension}";
    }

    /// <summary>Writes through a temporary file, so that a broken write leaves no half file, and replaces none.</summary>
    private static async Task<FileInfo> WriteAsync(string path, byte[] data, CancellationToken ct)
    {
        if (File.Exists(path)) throw new IOException($"'{path}' exists already.");
        var partial = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.partial");
        try
        {
            await File.WriteAllBytesAsync(partial, data, ct).ConfigureAwait(false);
            File.Move(partial, path);
        }
        finally
        {
            File.Delete(partial);
        }
        return new FileInfo(path);
    }
}

[Cmdlet(VerbsCommunications.Send, "WhatsAppMessage", DefaultParameterSetName = "ByName", SupportsShouldProcess = true, ConfirmImpact = ConfirmImpact.High)]
[OutputType(typeof(WhatsAppMessage))]
[Description(Docs.SendMessageCommand)]
public sealed class SendWhatsAppMessageCommand : WhatsAppCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ParameterSetName = "ByName", HelpMessage = Docs.ExactChatName)]
    [ValidateNotNullOrEmpty]
    public string ChatName { get; set; } = "";

    [Parameter(Mandatory = true, ParameterSetName = "ById", ValueFromPipelineByPropertyName = true, HelpMessage = Docs.ChatIdCommand)]
    [ValidateNotNullOrEmpty]
    public string ChatId { get; set; } = "";

    [Parameter(Mandatory = true, Position = 1, HelpMessage = Docs.Text)]
    [ValidateNotNullOrEmpty]
    public string Text { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (Run(_ => Task.FromResult(WhatsAppClient.CheckText(Text)), null) is not { } text) return;
        // A part of a name could mean another person than the one in mind.
        if ((ParameterSetName == "ById" ? Ask((w, ct) => w.GetChatAsync(ChatId, ct), ChatId) : TheChat(ChatName, exact: true)) is not { } chat) return;
        if (!ShouldProcess($"{chat.Name} ({chat.Phone ?? chat.ChatId})", $"Send WhatsApp message \"{text}\"")) return;
        if (Ask((w, ct) => w.SendTextAsync(chat.ChatId, text, ct), chat.ChatId) is { } sent) WriteObject(sent);
    }
}
