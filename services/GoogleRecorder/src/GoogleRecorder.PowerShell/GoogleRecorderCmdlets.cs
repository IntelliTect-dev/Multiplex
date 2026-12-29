using System.ComponentModel;
using System.Management.Automation;
using System.Net;
using System.Security;
using System.Text;
using Multiplex.Hosting;
using Multiplex.PowerShell;
using Multiplex.Secrets;
using Docs = Multiplex.Sites.GoogleRecorder.GoogleRecorderDocs;

namespace Multiplex.Sites.GoogleRecorder.PowerShell;

/// <summary>The commands' shared plumbing: one client for the process, the session holder, and a failed call as a PowerShell error.</summary>
public abstract class GoogleRecorderCmdlet : PSCmdlet, IDisposable
{
    private static readonly Lock s_clientLock = new();
    private static GoogleRecorderClient? s_client;
    private readonly CancellationTokenSource _stopping = new();
    private GoogleRecorderSession? _session;

    /// <summary>
    /// Where the session lives: the one shared through Bitwarden Secrets Manager, which the Multiplex server keeps signed
    /// in, when this machine has Bitwarden access (#485), else this process only.
    /// </summary>
    internal static ISessionHolder Sessions { get; set; } = SessionHolders.ForSite("googlerecorder");

    /// <summary>Makes the process's client; tests replace it.</summary>
    internal static Func<GoogleRecorderClient> ClientFactory { get; set; } = () =>
        new GoogleRecorderClient(new HttpClient(GoogleRecorderClient.CreateHandler()), GoogleRecorderClient.CreateGate(TimeProvider.System), TimeProvider.System);

    /// <summary>Forgets the client, so the next command makes a new one.</summary>
    internal static void ResetClient()
    {
        lock (s_clientLock) s_client = null;
    }

    /// <summary>One client for every runspace of the process (ForEach-Object -Parallel included), so one gate paces them all.</summary>
    protected static GoogleRecorderClient Client
    {
        get
        {
            lock (s_clientLock) return s_client ??= ClientFactory();
        }
    }

    protected override void StopProcessing() => _stopping.Cancel();

    public void Dispose()
    {
        _stopping.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Runs one call. A failure about one recording is an error, and the pipeline goes on. A failure that every later
    /// recording would meet too (no sign-in, a pause, a cap) ends the command.
    /// </summary>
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
        catch (GoogleRecorderSignedOutException e)
        {
            ThrowTerminatingError(SignedOut(e));
        }
        catch (SiteException e)
        {
            var (id, category) = e switch
            {
                GoogleRecorderInputException => ("InvalidArgument", ErrorCategory.InvalidArgument),
                SiteNotFoundException => ("NotFound", ErrorCategory.ObjectNotFound),
                SiteLayoutChangedException => ("LayoutChanged", ErrorCategory.InvalidResult),
                SiteBlockedException => ("Paused", ErrorCategory.LimitsExceeded),
                SiteBusyException => ("Busy", ErrorCategory.LimitsExceeded),
                SiteUnavailableException => ("Unavailable", ErrorCategory.ResourceUnavailable),
                _ => ("Failed", ErrorCategory.InvalidResult),
            };
            var error = new ErrorRecord(e, "GoogleRecorder." + id, category, target);
            if (e is SiteBlockedException or SiteBusyException) ThrowTerminatingError(error);
            WriteError(error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            WriteError(new ErrorRecord(e, "GoogleRecorder.WriteFailed", ErrorCategory.WriteError, target));
        }
        catch (SecretVaultException e)
        {
            ThrowTerminatingError(new ErrorRecord(e, "GoogleRecorder.SharedSignIn", ErrorCategory.ResourceUnavailable, null));
        }
        return null;
    }

    /// <summary>As <see cref="Run{T}"/>, with the signed-in session, which is read once for each command.</summary>
    protected T? RunSignedIn<T>(Func<GoogleRecorderSession, CancellationToken, Task<T>> call, object? target) where T : class =>
        Run(async ct =>
        {
            _session ??= GoogleRecorderSession.FromJson(await Sessions.LoadAsync(ct).ConfigureAwait(false))
                         ?? throw new GoogleRecorderSignedOutException("Not signed in to Google Recorder.");
            return await call(_session, ct).ConfigureAwait(false);
        }, target);

    /// <summary>
    /// A refused session is not removed: the server may still be able to renew the shared one, and removing it would sign
    /// out the server and every other machine.
    /// </summary>
    private static ErrorRecord SignedOut(GoogleRecorderSignedOutException e) =>
        new(e, "GoogleRecorder.NotSignedIn", ErrorCategory.AuthenticationError, null)
        {
            ErrorDetails = new ErrorDetails(e.Message + (Sessions.IsShared
                ? " This computer uses the sign-in that Multiplex keeps. Use the Google Recorder connector once, which renews it, or connect it again, then run the command again."
                : " Run Connect-GoogleRecorder first.")),
        };

    /// <summary>The recordings whose title matches, as they are read; a title that matches none is an error.</summary>
    protected IEnumerable<GoogleRecording> WithTitle(string title)
    {
        var pattern = WildcardPattern.Get(title, WildcardOptions.IgnoreCase);
        var any = false;
        // A title can hold a wildcard character itself, such as "[Draft] Plan".
        foreach (var recording in Recordings(GoogleRecorderClient.DefaultPageSize, null)
                     .Where(r => pattern.IsMatch(r.Title) || r.Title.Equals(title, StringComparison.OrdinalIgnoreCase)))
        {
            any = true;
            yield return recording;
        }
        if (!any) WriteError(new ErrorRecord(new ItemNotFoundException($"No recording has a title like '{title}'."), "GoogleRecorder.NotFound", ErrorCategory.ObjectNotFound, title));
    }

    protected IEnumerable<GoogleRecording> Recordings(int pageSize, int? maxPages)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? token = null;
        for (var pages = 0; maxPages is null || pages < maxPages; pages++)
        {
            var before = token;
            if (RunSignedIn((s, ct) => Client.ListPageAsync(s, pageSize, before, ct), null) is not { } page) yield break;
            // A recording at a page's edge may be given twice.
            foreach (var recording in page.Recordings.Where(r => seen.Add(r.RecordingId))) yield return recording;
            if ((token = page.NextPageToken) is null) yield break;
        }
    }
}

/// <summary>Who <c>Connect-GoogleRecorder</c> signed in as. Never the cookie.</summary>
public sealed record GoogleRecorderSignedIn(string Email);

[Cmdlet(VerbsCommunications.Connect, "GoogleRecorder")]
[OutputType(typeof(GoogleRecorderSignedIn))]
[Description(Docs.ConnectCommand)]
public sealed class ConnectGoogleRecorderCommand : GoogleRecorderCmdlet
{
    [Parameter(Mandatory = true, HelpMessage = Docs.CookieHeader)]
    public SecureString CookieHeader { get; set; } = new();

    protected override void ProcessRecord()
    {
        var cookie = new NetworkCredential("", CookieHeader).Password;
        if (Run(async ct =>
            {
                var session = await Client.SignInAsync(cookie, ct).ConfigureAwait(false);
                // Once Google has accepted it, the sign-in is kept even when the command is stopped.
                await Sessions.SaveSignInAsync(session.ToJson(), session.Email, CancellationToken.None).ConfigureAwait(false);
                return session;
            }, null) is { } session)
            WriteObject(new GoogleRecorderSignedIn(session.Email));
    }
}

[Cmdlet(VerbsCommunications.Disconnect, "GoogleRecorder")]
[Description(Docs.DisconnectCommand)]
public sealed class DisconnectGoogleRecorderCommand : GoogleRecorderCmdlet
{
    protected override void ProcessRecord() =>
        Run<object>(async ct =>
        {
            await Sessions.RemoveAsync(ct).ConfigureAwait(false);
            return Sessions;
        }, null);
}

[Cmdlet(VerbsCommon.Get, "GoogleRecording", DefaultParameterSetName = ListSet)]
[OutputType(typeof(GoogleRecording))]
[Description(Docs.GetRecordingCommand)]
public sealed class GetGoogleRecordingCommand : GoogleRecorderCmdlet
{
    private const string ListSet = "List";

    [Parameter(Mandatory = true, ParameterSetName = "ById", ValueFromPipelineByPropertyName = true, HelpMessage = Docs.RecordingIdCommand)]
    [ValidateNotNullOrEmpty]
    public string RecordingId { get; set; } = "";

    [Parameter(Mandatory = true, ParameterSetName = "ByTitle", Position = 0, HelpMessage = Docs.TitleCommand)]
    [Alias("Name")]
    [SupportsWildcards]
    [ValidateNotNullOrEmpty]
    public string Title { get; set; } = "";

    [Parameter(ParameterSetName = ListSet, HelpMessage = Docs.PageSize)]
    [ValidateRange(1, GoogleRecorderClient.MaxPageSize)]
    public int PageSize { get; set; } = GoogleRecorderClient.DefaultPageSize;

    [Parameter(ParameterSetName = ListSet, HelpMessage = Docs.MaxPages)]
    [ValidateRange(1, 10000)]
    public int? MaxPages { get; set; }

    [Parameter(ParameterSetName = ListSet, HelpMessage = Docs.First)]
    [ValidateRange(1, int.MaxValue)]
    public int? First { get; set; }

    protected override void ProcessRecord()
    {
        switch (ParameterSetName)
        {
            case "ById":
                if (RunSignedIn((s, ct) => Client.GetRecordingAsync(s, RecordingId, ct), RecordingId) is { } one) WriteObject(one);
                break;
            case "ByTitle":
                foreach (var recording in WithTitle(Title)) WriteObject(recording);
                break;
            default:
                foreach (var recording in Recordings(PageSize, MaxPages).Take(First ?? int.MaxValue)) WriteObject(recording);
                break;
        }
    }
}

[Cmdlet(VerbsCommon.Get, "GoogleRecordingTranscript", DefaultParameterSetName = "ById", SupportsShouldProcess = true)]
[OutputType(typeof(GoogleRecordingTurn), typeof(string), typeof(FileInfo))]
[Description(Docs.GetTranscriptCommand)]
public sealed class GetGoogleRecordingTranscriptCommand : GoogleRecorderCmdlet
{
    private readonly OutputFiles _files = new(".txt");

    [Parameter(Mandatory = true, ParameterSetName = "ById", ValueFromPipelineByPropertyName = true, HelpMessage = Docs.RecordingIdCommand)]
    [Parameter(Mandatory = true, ParameterSetName = "ByIdSave", ValueFromPipelineByPropertyName = true, HelpMessage = Docs.RecordingIdCommand)]
    [ValidateNotNullOrEmpty]
    public string RecordingId { get; set; } = "";

    [Parameter(Mandatory = true, ParameterSetName = "ByTitle", Position = 0, HelpMessage = Docs.TitleCommand)]
    [Parameter(Mandatory = true, ParameterSetName = "ByTitleSave", Position = 0, HelpMessage = Docs.TitleCommand)]
    [Alias("Name")]
    [SupportsWildcards]
    [ValidateNotNullOrEmpty]
    public string Title { get; set; } = "";

    [Parameter(ParameterSetName = "ById", HelpMessage = Docs.AsText)]
    [Parameter(ParameterSetName = "ByTitle", HelpMessage = Docs.AsText)]
    public SwitchParameter AsText { get; set; }

    [Parameter(Mandatory = true, ParameterSetName = "ByIdSave", HelpMessage = Docs.OutputPath)]
    [Parameter(Mandatory = true, ParameterSetName = "ByTitleSave", HelpMessage = Docs.OutputPath)]
    [ValidateNotNullOrEmpty]
    public string? OutputPath { get; set; }

    [Parameter(ParameterSetName = "ByIdSave", HelpMessage = Docs.Force)]
    [Parameter(ParameterSetName = "ByTitleSave", HelpMessage = Docs.Force)]
    public SwitchParameter Force { get; set; }

    protected override void ProcessRecord()
    {
        if (ParameterSetName.StartsWith("ByTitle", StringComparison.Ordinal))
        {
            foreach (var recording in WithTitle(Title)) Handle(recording);
        }
        else if (RunSignedIn((s, ct) => Client.GetRecordingAsync(s, RecordingId, ct), RecordingId) is { } recording)
        {
            Handle(recording);
        }
    }

    private void Handle(GoogleRecording recording)
    {
        string? path = null;
        if (OutputPath is not null)
        {
            path = _files.PathFor(GetUnresolvedProviderPathFromPSPath(OutputPath), recording);
            if (_files.Problem(path, Force) is { } problem)
            {
                WriteError(problem);
                return;
            }
            if (!ShouldProcess(path, "Save transcript")) return;
        }

        if (RunSignedIn((s, ct) => Client.GetTranscriptAsync(s, recording, ct), recording.RecordingId) is not { } transcript) return;
        if (transcript.Turns.Count == 0)
            WriteWarning($"The recording '{recording.Title}' ({recording.RecordingId}) has no transcript.");
        else if (path is not null)
        {
            if (Run(ct => _files.WriteAsync(path, Force, stream => stream.WriteAsync(Encoding.UTF8.GetBytes(transcript.ToText()), ct).AsTask()), path) is { } file)
                WriteObject(file);
        }
        else if (AsText) WriteObject(transcript.ToText());
        else WriteObject(transcript.Turns, true);
    }
}

[Cmdlet(VerbsData.Save, "GoogleRecordingAudio", DefaultParameterSetName = "ById", SupportsShouldProcess = true)]
[OutputType(typeof(FileInfo))]
[Description(Docs.SaveAudioCommand)]
public sealed class SaveGoogleRecordingAudioCommand : GoogleRecorderCmdlet
{
    private readonly OutputFiles _files = new(".m4a");

    [Parameter(Mandatory = true, ParameterSetName = "ById", ValueFromPipelineByPropertyName = true, HelpMessage = Docs.RecordingIdCommand)]
    [ValidateNotNullOrEmpty]
    public string RecordingId { get; set; } = "";

    [Parameter(Mandatory = true, ParameterSetName = "ByTitle", Position = 0, HelpMessage = Docs.TitleCommand)]
    [Alias("Name")]
    [SupportsWildcards]
    [ValidateNotNullOrEmpty]
    public string Title { get; set; } = "";

    [Parameter(Mandatory = true, HelpMessage = Docs.OutputPath)]
    [ValidateNotNullOrEmpty]
    public string OutputPath { get; set; } = "";

    [Parameter(HelpMessage = Docs.Force)]
    public SwitchParameter Force { get; set; }

    protected override void ProcessRecord()
    {
        if (ParameterSetName == "ByTitle")
        {
            foreach (var recording in WithTitle(Title)) Save(recording);
        }
        else if (RunSignedIn((s, ct) => Client.GetRecordingAsync(s, RecordingId, ct), RecordingId) is { } recording)
        {
            Save(recording);
        }
    }

    private void Save(GoogleRecording recording)
    {
        var path = _files.PathFor(GetUnresolvedProviderPathFromPSPath(OutputPath), recording);
        if (_files.Problem(path, Force) is { } problem)
        {
            WriteError(problem);
            return;
        }
        if (!ShouldProcess(path, "Download audio")) return;
        if (RunSignedIn((s, ct) => _files.WriteAsync(path, Force, stream => Client.DownloadAudioAsync(s, recording.RecordingId, stream, ct)), recording.RecordingId) is { } file)
            WriteObject(file);
    }
}
