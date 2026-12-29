using System.ComponentModel;
using System.Management.Automation;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Hosting;
using Multiplex.Web.Services.Amazon;
using Docs = Multiplex.Web.Services.Amazon.AmazonDocs;

namespace Multiplex.Sites.Amazon.PowerShell;

/// <summary>
/// The commands' shared plumbing: one client for the process (so its gate, cache and pause hold across commands), and a
/// failed call as a PowerShell error. Amazon needs no sign-in, so there is no session.
/// </summary>
public abstract class AmazonCmdlet : PSCmdlet
{
    private static readonly Lock s_clientLock = new();
    private static AmazonClient? s_client;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>Makes the process's client; tests replace it.</summary>
    internal static Func<AmazonClient> ClientFactory { get; set; } = Create;

    /// <summary>Forgets the client, so the next command makes a new one.</summary>
    internal static void ResetClient()
    {
        lock (s_clientLock) s_client = null;
    }

    /// <summary>
    /// One client for every runspace of the process (ForEach-Object -Parallel included), so one gate paces them all.
    /// </summary>
    protected static AmazonClient Client
    {
        get
        {
            lock (s_clientLock) return s_client ??= ClientFactory();
        }
    }

    protected CancellationToken Cancellation => _stopping.Token;

    protected override void StopProcessing() => _stopping.Cancel();

    private static AmazonClient Create()
    {
        var time = TimeProvider.System;
        // A robot check's link points at a Multiplex server; the module has none, so the commands never show the link.
        return new AmazonClient(new OneHandler(), AmazonHttp.CreateGate(time), new AmazonLinks(() => "https://localhost"), time,
            NullLogger<AmazonClient>.Instance);
    }

    /// <summary>Runs one call on the pipeline thread; a refusal becomes an error naming what was refused.</summary>
    protected T? Run<T>(Func<CancellationToken, Task<T>> call, object? target) where T : class
    {
        try
        {
            return call(Cancellation).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
        }
        catch (AmazonInputException e)
        {
            WriteError(new ErrorRecord(e, "Amazon.InvalidArgument", ErrorCategory.InvalidArgument, target));
        }
        catch (SiteHandOverException e)
        {
            // The client's own message links a page on a Multiplex server; the module has none to show.
            WriteError(new ErrorRecord(new InvalidOperationException(RobotCheckMessage(e.ExpiresAt)), "Amazon.RobotCheck",
                ErrorCategory.LimitsExceeded, target));
        }
        catch (SiteException e)
        {
            WriteError(new ErrorRecord(e, IdOf(e), CategoryOf(e), target));
        }
        return null;
    }

    internal static string RobotCheckMessage(DateTimeOffset until) =>
        "Amazon wants a person to prove they're human before it answers more requests. This module cannot show that " +
        $"check. Run the command again after {until.ToLocalTime():t}; if Amazon is still paused then, the error says until when.";

    private static string IdOf(SiteException e) => e switch
    {
        SiteNotFoundException => "Amazon.NotFound",
        SiteLayoutChangedException => "Amazon.LayoutChanged",
        SiteBlockedException => "Amazon.Paused",
        SiteBusyException => "Amazon.Busy",
        SiteUnavailableException => "Amazon.Unavailable",
        _ => "Amazon.Failed",
    };

    private static ErrorCategory CategoryOf(SiteException e) => e switch
    {
        SiteNotFoundException => ErrorCategory.ObjectNotFound,
        SiteBlockedException or SiteBusyException => ErrorCategory.LimitsExceeded,
        SiteUnavailableException => ErrorCategory.ResourceUnavailable,
        _ => ErrorCategory.InvalidResult,
    };

    /// <summary>One handler for the process, set up as the server sets up its own.</summary>
    private sealed class OneHandler : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler = AmazonHttp.CreateHandler();

        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(_handler, disposeHandler: false);
            AmazonHttp.Configure(client);
            return client;
        }
    }
}

/// <summary>The search parameters Find-AmazonProduct and Get-AmazonSearchFilter share.</summary>
public abstract class AmazonSearchCmdlet : AmazonCmdlet
{
    [Parameter(Mandatory = true, Position = 0, HelpMessage = Docs.Query)]
    public string Query { get; set; } = "";

    [Parameter(HelpMessage = Docs.FiltersCommand)]
    public string[]? Filter { get; set; }

    [Parameter(HelpMessage = Docs.MinPrice)]
    public decimal? MinPrice { get; set; }

    [Parameter(HelpMessage = Docs.MaxPrice)]
    public decimal? MaxPrice { get; set; }

    [Parameter(HelpMessage = Docs.MinRating)]
    public double? MinRating { get; set; }

    [Parameter(HelpMessage = Docs.MinRatingsCount)]
    public int? MinRatingsCount { get; set; }

    protected AmazonSearchAnswer? Search(AmazonSort sort, int pages, int startPage) =>
        Run(ct => Client.SearchAsync(new AmazonSearchRequest(Query, sort, pages, startPage, MinPrice, MaxPrice, MinRating,
            MinRatingsCount, Filter), ct), Query);

    /// <summary>A search that stopped at a robot check part way still answers; say why it stopped, without the server link.</summary>
    protected void WriteStops(AmazonSearchAnswer answer)
    {
        foreach (var warning in answer.Warnings)
        {
            WriteWarning(answer.HandOver is { } check && warning.Contains(check.Url, StringComparison.Ordinal)
                ? $"Page {answer.NextPage} was not read: {RobotCheckMessage(check.ExpiresAt)}"
                : warning);
        }
    }
}

[Cmdlet(VerbsCommon.Find, "AmazonProduct")]
[OutputType(typeof(AmazonSearchResult))]
[Description(Docs.FindProductCommand)]
public sealed class FindAmazonProductCommand : AmazonSearchCmdlet
{
    [Parameter(HelpMessage = Docs.SortCommand)]
    public AmazonSort Sort { get; set; } = AmazonSort.Relevance;

    [Parameter(HelpMessage = Docs.Pages)]
    public int Pages { get; set; } = 1;

    [Parameter(HelpMessage = Docs.StartPage)]
    public int StartPage { get; set; } = 1;

    protected override void ProcessRecord()
    {
        if (Search(Sort, Pages, StartPage) is not { } answer) return;
        if (answer.Note is { } note) WriteWarning(note);
        WriteStops(answer);
        foreach (var result in answer.Results) WriteObject(result);
        if (answer.NextPage is { } next)
            // Tagged for the host, so it shows whatever $InformationPreference is, as Write-Host's messages do.
            WriteInformation(new HostInformationMessage { Message = $"More results: run again with -StartPage {next}." }, ["PSHOST"]);
    }
}

/// <summary>One of Amazon's filters for a search, with the group it belongs to.</summary>
public sealed record AmazonSearchFilter(string Group, string Label, string Code);

[Cmdlet(VerbsCommon.Get, "AmazonSearchFilter")]
[OutputType(typeof(AmazonSearchFilter))]
[Description(Docs.GetSearchFilterCommand)]
public sealed class GetAmazonSearchFilterCommand : AmazonSearchCmdlet
{
    protected override void ProcessRecord()
    {
        if (Search(AmazonSort.Relevance, pages: 1, startPage: 1) is not { } answer) return;
        WriteStops(answer);
        foreach (var group in answer.AvailableFilters)
        foreach (var option in group.Options)
            WriteObject(new AmazonSearchFilter(group.Name, option.Label, option.Code));
    }
}

[Cmdlet(VerbsCommon.Get, "AmazonProduct")]
[OutputType(typeof(AmazonProduct))]
[Description(Docs.GetProductCommand)]
public sealed class GetAmazonProductCommand : AmazonCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, ValueFromPipelineByPropertyName = true, HelpMessage = Docs.ProductCommand)]
    [Alias("Asin")]
    public string Product { get; set; } = "";

    protected override void ProcessRecord()
    {
        if (Run(async ct => (await Client.GetProductAsync(Product, ct).ConfigureAwait(false)).Product, Product) is { } product)
            WriteObject(product);
    }
}
