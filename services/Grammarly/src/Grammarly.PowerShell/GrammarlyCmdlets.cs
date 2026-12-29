using System.ComponentModel;
using System.Management.Automation;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Hosting;
using Multiplex.Web.Services.Grammarly;
using Docs = Multiplex.Web.Services.Grammarly.GrammarlyDocs;

namespace Multiplex.Sites.Grammarly.PowerShell;

/// <summary>
/// The commands' shared plumbing: one guest client for the process (so its token, gate and pause hold across
/// commands), and a failed check as a PowerShell error.
/// </summary>
public abstract class GrammarlyCmdlet : PSCmdlet
{
    private static readonly Lock s_clientLock = new();
    private static GrammarlyClient? s_client;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>Makes the process's client; tests replace it.</summary>
    internal static Func<GrammarlyClient> ClientFactory { get; set; } = Create;

    /// <summary>Forgets the client, so the next command makes a new one.</summary>
    internal static void ResetClient()
    {
        lock (s_clientLock) s_client = null;
    }

    /// <summary>One client for every runspace of the process (ForEach-Object -Parallel included), so one gate paces them all.</summary>
    protected static GrammarlyClient Client
    {
        get
        {
            lock (s_clientLock) return s_client ??= ClientFactory();
        }
    }

    protected CancellationToken Cancellation => _stopping.Token;

    protected override void StopProcessing() => _stopping.Cancel();

    private static GrammarlyClient Create()
    {
        var time = TimeProvider.System;
        return new GrammarlyClient(new OneHandler(), new ClientWebSocketFactory(), GrammarlyHttp.CreateGate(time), time,
            NullLogger<GrammarlyClient>.Instance);
    }

    /// <summary>Runs one call on the pipeline thread; a refusal becomes an error that says why.</summary>
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target) where T : class
    {
        try
        {
            return call(Cancellation).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
        }
        catch (SiteException e)
        {
            var (id, category) = e switch
            {
                SiteBlockedException or SiteBusyException => ("Grammarly.Paused", ErrorCategory.LimitsExceeded),
                SiteUnavailableException => ("Grammarly.Unavailable", ErrorCategory.ResourceUnavailable),
                // The client's own refusals of the text itself are plain site errors.
                _ when e.GetType() == typeof(SiteException) => ("Grammarly.InvalidText", ErrorCategory.InvalidArgument),
                _ => ("Grammarly.Failed", ErrorCategory.InvalidResult),
            };
            WriteError(new ErrorRecord(e, id, category, target));
        }
        return null;
    }

    /// <summary>One handler for the process, set up as the server sets up its own.</summary>
    private sealed class OneHandler : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler = GrammarlyHttp.CreateHandler();

        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(_handler, disposeHandler: false);
            GrammarlyHttp.Configure(client);
            return client;
        }
    }
}

[Cmdlet(VerbsCommon.Get, "GrammarlySuggestion")]
[OutputType(typeof(GrammarlyCheckAnswer))]
[Description(Docs.GetSuggestionCommand)]
public sealed class GetGrammarlySuggestionCommand : GrammarlyCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, HelpMessage = Docs.TextCommand)]
    [AllowEmptyString]
    public string Text { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (Run(ct => Client.CheckAsync(Text, ct), Text) is { } answer) WriteObject(answer);
    }
}

[Cmdlet(VerbsDiagnostic.Repair, "GrammarlyText")]
[OutputType(typeof(GrammarlyApplyAnswer))]
[Description(Docs.RepairTextCommand)]
public sealed class RepairGrammarlyTextCommand : GrammarlyCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, HelpMessage = Docs.TextCommand)]
    [AllowEmptyString]
    public string Text { get; set; } = "";

    [Parameter(Position = 1, HelpMessage = Docs.IdsCommand)]
    [ValidateCount(1, 2_000)]
    public string[]? Id { get; set; }

    protected override void ProcessRecord()
    {
        var answer = Id is { } ids
            ? Run(_ =>
            {
                GrammarlyClient.RequireText(Text);
                return Task.FromResult(GrammarlyEdits.Apply(Text, ids, GrammarlyEdits.ModuleCheckCommand));
            }, Text)
            : Run(ct => GrammarlyClient.ApplyAllAsync(Text, Client.CheckAsync(Text, ct), GrammarlyEdits.ModuleCheckCommand), Text);
        if (answer is not null) WriteObject(answer);
    }
}
