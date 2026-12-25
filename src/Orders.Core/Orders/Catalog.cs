namespace Orders.Core.Orders;

/// <summary>
/// Products and prices. Prices are always taken from here, never from the client.
/// A real system would read this from a product service; a fixed list keeps the sample self-contained.
/// </summary>
public static class Catalog
{
    private static readonly Dictionary<string, Product> Products = new(StringComparer.Ordinal)
    {
        ["BEANS-HOUSE-250G"] = new("BEANS-HOUSE-250G", "House blend beans, 250 g", 850),
        ["BEANS-DECAF-250G"] = new("BEANS-DECAF-250G", "Decaf beans, 250 g", 900),
        ["BEANS-ESPRESSO-1KG"] = new("BEANS-ESPRESSO-1KG", "Espresso beans, 1 kg", 2800),
        ["GRINDER-HAND"] = new("GRINDER-HAND", "Hand grinder", 4500),
        ["FILTER-PAPERS-100"] = new("FILTER-PAPERS-100", "Filter papers, pack of 100", 450),
    };

    public static IReadOnlyCollection<Product> All => Products.Values;

    public static bool TryFind(string sku, out Product product) => Products.TryGetValue(sku, out product!);
}

public sealed record Product(string Sku, string Name, int UnitPricePence);
