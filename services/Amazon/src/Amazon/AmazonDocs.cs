namespace Multiplex.Web.Services.Amazon;

/// <summary>
/// Every description an AI reads for the Amazon service: the MCP tools and their parameters, and the
/// <see cref="AmazonClient"/> methods behind them (#305, #311). Amazon.Multiplex and the Amazon PowerShell module both read
/// it from this client library. Edit the text here, never at the tool or the cmdlet.
/// </summary>
public static class AmazonDocs
{
    private const string Public =
        "It reads amazon.com (US) signed out, as any visitor would: no Amazon account, cart, orders or personal data " +
        "are involved, and nothing is changed. ";

    private const string RobotCheck =
        "If the tool fails saying a person must prove they're human, give the person that link and call again only " +
        "after they say it is done: a refused call is not retried by itself.";

    // ── amazon_search ─────────────────────────────────────────────────────────

    public const string Search =
        "Searches amazon.com for products and returns each one's ASIN, title, link, price, stars, number of ratings, " +
        "weightedRating and more. Use it to find or compare products; to read one product in full (reviews summary, " +
        "features, details), pass its asin to amazon_get_product. " + Public +
        "Sponsored results are dropped, and nothing rated below 3 stars is returned. " +
        "sort: 'relevance' is Amazon's own order and also keeps products with no rating yet; 'price' is cheapest first " +
        "among products with 4+ stars and 20+ ratings (pair it with minPrice or filters when the person wants better " +
        "than the very cheapest); 'rating' is best first by weightedRating (stars weighted by how many people rated), " +
        "among products with 20+ ratings. " +
        "pages reads up to 10 result pages in one call (about 4 seconds each); nextPage is the page to pass as " +
        "startPage to continue, and is null when there are no more. If a later page fails, the pages already read are " +
        "still returned, with a warning. " +
        "An empty results list means nothing on the pages read matched (continue with nextPage when it is not null); " +
        "when the minimums removed everything, note says which minimums were in force. " +
        "availableFilters lists Amazon's own filters for this search (brand, size and so on): pass a code back in " +
        "filters on the next call, one code per group. Every sortable value is a plain number. " +
        "If the answer has handOver, give the person its link and call again only after they say it is done. " +
        RobotCheck;

    public const string Query = "What to search for, as typed into Amazon's search box. 1 to 200 characters.";

    public const string Sort = "relevance (default), price or rating. See the tool description for what each does.";

    public const string Pages = "How many result pages to read in this call, 1 to 10. Default 1.";

    public const string StartPage =
        "The first page to read, 1 to 20 (Amazon shows no more than 20). Default 1. Pass an earlier answer's nextPage " +
        "to continue.";

    public const string MinPrice = "Lowest price in US dollars, 0 to 100,000. Default: no lower limit.";

    public const string MaxPrice = "Highest price in US dollars, 0 to 100,000. Default: no upper limit.";

    public const string MinRating =
        "Lowest star rating, 3 to 5. Default 3 (4 for sort 'price'). When given, products with no rating are dropped.";

    public const string MinRatingsCount =
        "Fewest ratings a product may have, 0 or more. Default 20 for sort 'price' and 'rating', none for 'relevance'. " +
        "Sorts 'price' and 'rating' never return a product with no rating, even at 0.";

    public const string Filters =
        "Filter codes from availableFilters in an earlier answer, e.g. [\"p_123:3271\"]. At most 10, one per group. " +
        "Price and stars are set with minPrice, maxPrice and minRating, not here.";

    // ── amazon_get_product ────────────────────────────────────────────────────

    public const string GetProduct =
        "Reads one amazon.com product page: price, list price and deal, availability and seller, stars, number of " +
        "ratings and the star breakdown, Amazon's AI 'Customers say' summary with each aspect's positive and negative " +
        "counts and short review quotes, features, description, details, Best Sellers Rank, variations and image " +
        "links. The main image is also returned as an image. Use it after amazon_search, with a result's asin, or " +
        "with a product link the person gave. " + Public +
        "Individual reviews are not included: Amazon shows them only to signed-in visitors. fetchedAt says when the " +
        "page was read; prices change often. An unknown ASIN fails saying Amazon has no such product. " + RobotCheck;

    public const string Product =
        "A 10-character ASIN such as B088NRLMPV (the asin of an amazon_search result), or a www.amazon.com product link.";

    // ── PowerShell commands (#473) ────────────────────────────────────────────

    private const string ModuleRobotCheck =
        "If Amazon shows a robot check, the command fails: this module cannot show the check to a person, so wait until " +
        "the time the error gives and run the command again.";

    public const string FindProductCommand =
        "Searches amazon.com and writes each product found: its ASIN, title, link, price, stars, number of ratings and " +
        "weightedRating. " + Public + "Sponsored results are dropped, and nothing rated below 3 stars is written. " +
        "When more pages are left, an information message names the -StartPage to continue from; Amazon's notes and " +
        "warnings are written as warnings. Pipe the products to Get-AmazonProduct to read each one in full. " +
        ModuleRobotCheck;

    public const string GetSearchFilterCommand =
        "Lists Amazon's own filters for a search (brand, size and so on), each with its group and code. Pass a code to " +
        "Find-AmazonProduct -Filter, one code per group. " + Public + ModuleRobotCheck;

    public const string GetProductCommand =
        "Reads one amazon.com product page: price, list price and deal, availability and seller, stars, number of " +
        "ratings and the star breakdown, Amazon's AI 'Customers say' summary, features, description, details, Best " +
        "Sellers Rank, variations and image links. " + Public +
        "Individual reviews are not included: Amazon shows them only to signed-in visitors. FetchedAt says when the " +
        "page was read; prices change often. " + ModuleRobotCheck;

    public const string SortCommand =
        "Relevance (default) is Amazon's own order and keeps products with no rating yet. Price is cheapest first among " +
        "products with 4+ stars and 20+ ratings. Rating is best first by weightedRating, among products with 20+ ratings.";

    public const string FiltersCommand =
        "Filter codes from Get-AmazonSearchFilter, such as p_123:3271. At most 10, one per group. Price and stars are " +
        "set with -MinPrice, -MaxPrice and -MinRating, not here.";

    public const string ProductCommand =
        "A 10-character ASIN such as B088NRLMPV, or a www.amazon.com product link. Find-AmazonProduct results can be " +
        "piped in.";
}
