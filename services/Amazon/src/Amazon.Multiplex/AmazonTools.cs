using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Docs = Multiplex.Web.Services.Amazon.AmazonDocs;

namespace Multiplex.Web.Services.Amazon;

[McpServerToolType]
[McpEndpoint("amazon")]
public static class AmazonTools
{
    [McpServerTool(Name = "amazon_search"), Description(Docs.Search)]
    public static async Task<CallToolResult> Search(
        AmazonClient amazon,
        [Description(Docs.Query)] string query,
        [Description(Docs.Sort)] AmazonSort sort = AmazonSort.Relevance,
        [Description(Docs.Pages)] int pages = 1,
        [Description(Docs.StartPage)] int startPage = 1,
        [Description(Docs.MinPrice)] decimal? minPrice = null,
        [Description(Docs.MaxPrice)] decimal? maxPrice = null,
        [Description(Docs.MinRating)] double? minRating = null,
        [Description(Docs.MinRatingsCount)] int? minRatingsCount = null,
        [Description(Docs.Filters)] string[]? filters = null,
        CancellationToken ct = default)
    {
        try
        {
            var answer = await amazon.SearchAsync(
                new AmazonSearchRequest(query, sort, pages, startPage, minPrice, maxPrice, minRating, minRatingsCount, filters), ct);
            return Text(answer);
        }
        catch (Exception ex) when (ex is SiteException or AmazonInputException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "amazon_get_product"), Description(Docs.GetProduct)]
    public static async Task<CallToolResult> GetProduct(
        AmazonClient amazon,
        [Description(Docs.Product)] string product,
        CancellationToken ct = default)
    {
        try
        {
            var (found, image) = await amazon.GetProductAsync(product, ct);
            var result = Text(found);
            if (image is not null) result.Content.Add(ImageContentBlock.FromBytes(image.Data, image.MimeType));
            return result;
        }
        catch (Exception ex) when (ex is SiteException or AmazonInputException)
        {
            throw new McpException(ex.Message);
        }
    }

    private static CallToolResult Text<T>(T answer) => new()
    {
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(answer, AmazonJson.Options) }],
    };
}
