using Multiplex.PowerShell;

namespace Multiplex.Sites.Amazon.PowerShell;

/// <summary>The module's MAML help: the commands' own descriptions (from AmazonDocs) and these examples.</summary>
public static class AmazonHelp
{
    public static string FileName => MamlHelp.FileName(typeof(AmazonHelp).Assembly);

    public static readonly IReadOnlyDictionary<string, (string Code, string Remarks)[]> Examples = new Dictionary<string, (string, string)[]>
    {
        ["Find-AmazonProduct"] = [("Find-AmazonProduct 'usb c charging cable' -Sort Rating", "The best-rated cables with 20 or more ratings."),
            ("Find-AmazonProduct 'desk lamp' -Sort Price -MaxPrice 40 -Pages 3", "The cheapest well-rated desk lamps under 40 US dollars, from three result pages.")],
        ["Get-AmazonSearchFilter"] = [("Get-AmazonSearchFilter 'running shoes' | Where-Object Group -eq Brands", "The brand filters for a search, with the code to pass to Find-AmazonProduct -Filter.")],
        ["Get-AmazonProduct"] = [("Get-AmazonProduct B088NRLMPV", "One product in full."),
            ("Find-AmazonProduct 'air fryer' -Sort Rating | Select-Object -First 3 | Get-AmazonProduct", "The three best-rated air fryers in full.")],
    };

    public static string Generate() => MamlHelp.Generate(typeof(AmazonHelp).Assembly, Examples);
}
