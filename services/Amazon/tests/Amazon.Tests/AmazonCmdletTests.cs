using System.Management.Automation;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Hosting;
using Multiplex.PowerShell;
using Multiplex.Sites.Amazon.PowerShell;
using Multiplex.Web.Services.Amazon;
using PS = System.Management.Automation.PowerShell;

namespace Multiplex.Sites.Amazon.Tests;

/// <summary>The commands share one process-wide client, so they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CmdletCollection
{
    public const string Name = "Amazon cmdlets";
}

/// <summary>
/// The PowerShell commands (#473), run in-process against a stand-in www.amazon.com that serves the saved pages: the
/// same client the MCP tools use.
/// </summary>
[Collection(CmdletCollection.Name)]
public sealed class AmazonCmdletTests : IDisposable
{
    private readonly FakeAmazon _site = new();

    public AmazonCmdletTests()
    {
        // No waits between requests: the gate's pause is the client's business, not these tests'.
        var gate = new AmazonGate(new SiteGate(new SiteGateOptions { Site = "Amazon" }, TimeProvider.System, () => 0, (_, _) => Task.CompletedTask));
        AmazonCmdlet.ClientFactory = () => new AmazonClient(_site, gate, new AmazonLinks(() => "https://mcp.example.test"),
            TimeProvider.System, NullLogger<AmazonClient>.Instance);
        AmazonCmdlet.ResetClient();
    }

    public void Dispose() => AmazonCmdlet.ResetClient();

    private static (List<PSObject> Output, List<ErrorRecord> Errors, List<WarningRecord> Warnings, List<InformationRecord> Information) Run(string script)
    {
        using var ps = PS.Create();
        ps.AddScript($"Import-Module '{typeof(AmazonCmdlet).Assembly.Location}'\n" + script);
        var output = ps.Invoke().ToList();
        return (output, ps.Streams.Error.ToList(), ps.Streams.Warning.ToList(), ps.Streams.Information.ToList());
    }

    private static void NoErrors(List<ErrorRecord> errors) =>
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.FullyQualifiedErrorId}: {e.ErrorDetails?.Message ?? e.Exception.Message}")));

    [Fact]
    public void Find_writes_each_product_and_names_the_page_to_continue_from()
    {
        var (output, errors, _, information) = Run("Find-AmazonProduct 'usb c charging cable'");

        NoErrors(errors);
        var results = output.Select(o => Assert.IsType<AmazonSearchResult>(o.BaseObject)).ToList();
        Assert.Contains(results, r => r.Asin == "B088NRLMPV" && r.Price is > 0);
        Assert.Contains(information, i => i.MessageData.ToString() == "More results: run again with -StartPage 2.");
    }

    [Fact]
    public void Find_passes_its_sort_and_price_to_Amazon()
    {
        var (_, errors, _, _) = Run("Find-AmazonProduct cable -Sort Price -MaxPrice 20");

        NoErrors(errors);
        var search = Assert.Single(_site.Requested, u => u.AbsolutePath == "/s");
        Assert.Contains("s=price-asc-rank", search.Query);
        Assert.Contains("p_36", search.Query);
    }

    [Fact]
    public void A_query_out_of_range_is_refused_before_any_request()
    {
        var (output, errors, _, _) = Run($"Find-AmazonProduct '{new string('a', 201)}'");

        Assert.Empty(output);
        var error = Assert.Single(errors);
        Assert.Equal(ErrorCategory.InvalidArgument, error.CategoryInfo.Category);
        Assert.Equal("query must be 1 to 200 characters.", error.Exception.Message);
        Assert.DoesNotContain(_site.Requested, u => u.AbsolutePath == "/s");
    }

    [Fact]
    public void Search_filters_come_with_their_group_and_code()
    {
        var (output, errors, _, _) = Run("Get-AmazonSearchFilter 'usb c charging cable'");

        NoErrors(errors);
        var filters = output.Select(o => Assert.IsType<AmazonSearchFilter>(o.BaseObject)).ToList();
        Assert.NotEmpty(filters);
        Assert.All(filters, f => Assert.Matches("^p_[A-Za-z0-9_-]+:", f.Code));
        Assert.All(filters, f => Assert.False(string.IsNullOrWhiteSpace(f.Group)));
    }

    [Fact]
    public void Get_reads_one_product_in_full()
    {
        var (output, errors, _, _) = Run("Get-AmazonProduct B088NRLMPV");

        NoErrors(errors);
        var product = Assert.IsType<AmazonProduct>(Assert.Single(output).BaseObject);
        Assert.Equal("B088NRLMPV", product.Asin);
        Assert.False(string.IsNullOrWhiteSpace(product.Title));
    }

    [Fact]
    public void Found_products_pipe_into_Get_by_their_asin()
    {
        var (output, errors, _, _) = Run("Find-AmazonProduct cable | Select-Object -First 2 | Get-AmazonProduct");

        NoErrors(errors);
        Assert.Equal(2, output.Count);
        var asked = _site.Requested.Where(u => u.AbsolutePath.StartsWith("/dp/", StringComparison.Ordinal)).Select(u => u.AbsolutePath[4..]).ToList();
        Assert.Equal(2, asked.Distinct().Count());
    }

    [Fact]
    public void Something_that_is_not_a_product_is_refused()
    {
        var (_, errors, _, _) = Run("Get-AmazonProduct headphones");

        var error = Assert.Single(errors);
        Assert.Equal(ErrorCategory.InvalidArgument, error.CategoryInfo.Category);
        Assert.Contains("is not an Amazon product", error.Exception.Message);
    }

    [Fact]
    public void An_unknown_product_is_not_found()
    {
        _site.Product = () => FakeAmazon.Page("not-found.html", HttpStatusCode.NotFound);

        var (_, errors, _, _) = Run("Get-AmazonProduct B000000000");

        var error = Assert.Single(errors);
        Assert.Equal(ErrorCategory.ObjectNotFound, error.CategoryInfo.Category);
        Assert.Contains("B000000000", error.Exception.Message);
    }

    [Fact]
    public void A_robot_check_says_when_to_try_again_and_never_shows_a_server_link()
    {
        _site.Product = () => FakeAmazon.Page("blocked-continue-shopping.html", HttpStatusCode.OK);

        var (_, errors, _, _) = Run("Get-AmazonProduct B088NRLMPV");

        var error = Assert.Single(errors);
        Assert.Equal("Amazon.RobotCheck", error.FullyQualifiedErrorId.Split(',')[0]);
        Assert.Contains("This module cannot show that check", error.Exception.Message);
        Assert.DoesNotContain("http", error.Exception.Message);
        Assert.Null(error.ErrorDetails);
    }

    [Fact]
    public void A_search_that_meets_a_check_part_way_still_writes_what_it_read()
    {
        _site.SearchPage = page => page == 2 ? FakeAmazon.Page("blocked-continue-shopping.html", HttpStatusCode.OK) : null;

        var (output, errors, warnings, information) = Run("Find-AmazonProduct cable -Pages 3");

        NoErrors(errors);
        Assert.NotEmpty(output);
        var warning = Assert.Single(warnings, w => w.Message.StartsWith("Page 2 was not read", StringComparison.Ordinal));
        Assert.Contains("This module cannot show that check", warning.Message);
        Assert.DoesNotContain("http", warning.Message);
        Assert.Contains(information, i => i.MessageData.ToString() == "More results: run again with -StartPage 2.");
    }

    [Fact]
    public void Committed_help_is_what_the_module_generates()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Amazon.PowerShell", "en-US", AmazonHelp.FileName);
        Assert.True(File.Exists(path), $"Generate the help first: {path}");
        Assert.Equal(AmazonHelp.Generate(), File.ReadAllText(path));
    }

    [Fact]
    public void Every_command_has_a_description_and_the_manifest_exports_them_all()
    {
        var commands = MamlHelp.Commands(typeof(AmazonCmdlet).Assembly).ToList();
        var manifestPath = Path.Combine(Path.GetDirectoryName(typeof(AmazonCmdlet).Assembly.Location)!, "Amazon.psd1");
        var state = System.Management.Automation.Runspaces.InitialSessionState.CreateDefault2();
        // Windows runs the format file only under a policy that allows it; elsewhere there is no policy to set.
        if (OperatingSystem.IsWindows()) state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var ps = PS.Create(state);
        ps.AddScript($"Import-Module '{manifestPath}' -PassThru | Out-Null; (Get-Command -Module Amazon).Name");
        var output = ps.Invoke().ToList();
        NoErrors(ps.Streams.Error.ToList());

        Assert.Equal(commands.Count, output.Count);
        Assert.All(commands, c => Assert.False(string.IsNullOrWhiteSpace(
            ((System.ComponentModel.DescriptionAttribute?)Attribute.GetCustomAttribute(c, typeof(System.ComponentModel.DescriptionAttribute)))?.Description)));
    }
}

/// <summary>A stand-in www.amazon.com: robots.txt, the saved search pages and the saved product page; any picture is a tiny JPEG.</summary>
public sealed class FakeAmazon : HttpMessageHandler, IHttpClientFactory
{
    private readonly Lock _lock = new();
    private readonly List<Uri> _requested = [];

    public IReadOnlyList<Uri> Requested { get { lock (_lock) return [.. _requested]; } }

    /// <summary>What a search page answers; null keeps the saved page.</summary>
    public Func<int, HttpResponseMessage?> SearchPage { get; set; } = _ => null;

    public Func<HttpResponseMessage> Product { get; set; } = () => Page("product-popular.html", HttpStatusCode.OK);

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    public static HttpResponseMessage Page(string fixture, HttpStatusCode status) => new(status)
    {
        Content = new StringContent(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture)), Encoding.UTF8,
            fixture.EndsWith(".txt", StringComparison.Ordinal) ? "text/plain" : "text/html"),
    };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!;
        lock (_lock) _requested.Add(url);
        if (url.AbsolutePath == "/robots.txt")
            return Task.FromResult(url.Host == "www.amazon.com" ? Page("robots.txt", HttpStatusCode.OK) : new HttpResponseMessage(HttpStatusCode.NotFound));
        if (url.Host != "www.amazon.com")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]) { Headers = { ContentType = new("image/jpeg") } },
            });
        if (url.AbsolutePath == "/s")
        {
            var page = int.TryParse(System.Web.HttpUtility.ParseQueryString(url.Query)["page"], out var n) ? n : 1;
            return Task.FromResult(SearchPage(page) ?? Page(page == 1 ? "search-results.html" : "search-page-2.html", HttpStatusCode.OK));
        }
        if (url.AbsolutePath.StartsWith("/dp/", StringComparison.Ordinal)) return Task.FromResult(Product());
        return Task.FromResult(Page("not-found.html", HttpStatusCode.NotFound));
    }
}
