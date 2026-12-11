using System.Text.Json;
using _5000Hours.Data;
using Microsoft.EntityFrameworkCore;

namespace _5000Hours.Services;

public sealed class TarkovTraderPriceSyncClient(
    IHttpClientFactory httpClientFactory,
    IDbContextFactory<CatalogDbContext> dbContextFactory,
    QuizQuestionGenerator questionGenerator,
    ILogger<TarkovTraderPriceSyncClient> logger)
{
    private const string ItemsEndpoint = "regular/items";
    private const string TradersEndpoint = "regular/traders_en";
    private const string PriceSourceUrl = "https://json.tarkov.dev/regular/items";
    private const string TraderSellPriceStatKey = "vendor_price";
    private const string TraderBuyPriceStatKey = "trader_buy_price";

    public async Task SyncPricesAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient("tarkov-price-data");
        var itemsTask = GetJsonAsync(client, ItemsEndpoint, cancellationToken);
        var tradersTask = GetJsonAsync(client, TradersEndpoint, cancellationToken);
        await Task.WhenAll(itemsTask, tradersTask);

        using var itemsDocument = await itemsTask;
        using var tradersDocument = await tradersTask;
        var itemsElement = GetDataElement(itemsDocument.RootElement, "items");
        var traderNames = ReadTraderNames(GetDataRoot(tradersDocument.RootElement));
        if (itemsElement.EnumerateObject().MoveNext() is false || traderNames.Count == 0)
        {
            throw new InvalidDataException("The Tarkov price source returned an empty items or traders dataset.");
        }

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var catalogItems = await dbContext.CatalogItems
            .AsNoTracking()
            .Where(item => item.GameItemId != null)
            .Select(item => new { item.PageId, item.GameItemId })
            .ToListAsync(cancellationToken);
        var itemPageIdsByGameId = catalogItems
            .GroupBy(item => item.GameItemId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().PageId, StringComparer.OrdinalIgnoreCase);
        if (itemPageIdsByGameId.Count == 0)
        {
            throw new InvalidOperationException(
                "No Tarkov Wiki items have a game item ID yet. Run --import-tarkov-wiki before syncing prices.");
        }

        var updatedAt = DateTimeOffset.UtcNow;
        var pricesByItemAndOffer = new Dictionary<(long ItemPageId, string StatKey, string ContextKey), ItemStat>();
        foreach (var itemProperty in itemsElement.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!itemPageIdsByGameId.TryGetValue(itemProperty.Name, out var itemPageId))
            {
                continue;
            }

            AddOffers(
                itemProperty.Value,
                "sellToTrader",
                TraderSellPriceStatKey,
                "sell-to-trader",
                itemPageId,
                traderNames,
                updatedAt,
                pricesByItemAndOffer);
            AddOffers(
                itemProperty.Value,
                "buyFromTrader",
                TraderBuyPriceStatKey,
                "buy-from-trader",
                itemPageId,
                traderNames,
                updatedAt,
                pricesByItemAndOffer);
        }

        if (pricesByItemAndOffer.Count == 0)
        {
            throw new InvalidDataException(
                "The Tarkov price dataset had no merchant prices matching the imported Wiki item IDs.");
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var priceCategories = new[]
        {
            (Key: TraderSellPriceStatKey, DisplayName: "merchant sale price"),
            (Key: TraderBuyPriceStatKey, DisplayName: "trader purchase price")
        };
        foreach (var (key, displayName) in priceCategories)
        {
            var category = await dbContext.StatCategories.FindAsync([key], cancellationToken);
            if (category is null)
            {
                category = new StatCategory
                {
                    Key = key,
                    DisplayName = displayName,
                    ValueKind = "number",
                    ComparisonMode = "numeric",
                    AliasesJson = "[]"
                };
                dbContext.StatCategories.Add(category);
            }
            else
            {
                category.DisplayName = displayName;
                category.ValueKind = "number";
                category.CanonicalUnit = null;
                category.ComparisonMode = "numeric";
            }
        }

        await dbContext.ItemStats
            .Where(stat => stat.StatCategoryKey == TraderSellPriceStatKey
                || stat.StatCategoryKey == TraderBuyPriceStatKey)
            .ExecuteDeleteAsync(cancellationToken);
        dbContext.ItemStats.AddRange(pricesByItemAndOffer.Values);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        questionGenerator.RefreshCatalog();
        logger.LogInformation(
            "Synchronized {PriceCount} Tarkov trader offers for {ItemCount} catalog items.",
            pricesByItemAndOffer.Count,
            pricesByItemAndOffer.Values.Select(price => price.ItemPageId).Distinct().Count());
    }

    private static void AddOffers(
        JsonElement item,
        string offersProperty,
        string statCategoryKey,
        string offerDirection,
        long itemPageId,
        IReadOnlyDictionary<string, string> traderNames,
        DateTimeOffset updatedAt,
        IDictionary<(long ItemPageId, string StatKey, string ContextKey), ItemStat> pricesByItemAndOffer)
    {
        if (!item.TryGetProperty(offersProperty, out var offers)
            || offers.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var offer in offers.EnumerateArray())
        {
            if (!offer.TryGetProperty("trader", out var traderIdElement)
                || traderIdElement.ValueKind != JsonValueKind.String
                || !TryReadOfferPrice(offer, out var price, out var currency))
            {
                continue;
            }

            var traderId = traderIdElement.GetString();
            if (string.IsNullOrWhiteSpace(traderId)
                || !traderNames.TryGetValue(traderId, out var traderName))
            {
                continue;
            }

            var traderLevel = offerDirection == "buy-from-trader" ? ReadTraderLevel(offer) : null;
            var levelKey = traderLevel?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "any";
            var contextKey = $"trader:{traderId}:{offerDirection}:{currency}:level:{levelKey}";
            pricesByItemAndOffer[(itemPageId, statCategoryKey, contextKey)] = new ItemStat
            {
                ItemPageId = itemPageId,
                StatCategoryKey = statCategoryKey,
                NumericValue = price,
                Unit = currency,
                ContextKey = contextKey,
                ContextJson = JsonSerializer.Serialize(new
                {
                    traderId,
                    traderName,
                    offerDirection,
                    traderLevel,
                    currency,
                    source = "Tarkov.dev",
                    sourceUrl = PriceSourceUrl,
                    updatedAtUtc = updatedAt
                }),
                OriginalValue = $"{price.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)} {currency}"
            };
        }
    }

    private static bool TryReadOfferPrice(JsonElement offer, out double price, out string currency)
    {
        if (offer.TryGetProperty("price", out var priceElement)
            && TryReadNumber(priceElement, out price)
            && offer.TryGetProperty("currency", out var currencyElement)
            && currencyElement.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(currencyElement.GetString()))
        {
            currency = currencyElement.GetString()!.ToUpperInvariant();
            if (price > 0 && double.IsFinite(price))
            {
                return true;
            }
        }

        if (offer.TryGetProperty("priceRUB", out var rubPriceElement)
            && TryReadNumber(rubPriceElement, out price)
            && price > 0
            && double.IsFinite(price))
        {
            currency = "RUB";
            return true;
        }

        price = 0;
        currency = string.Empty;
        return false;
    }

    private static int? ReadTraderLevel(JsonElement offer) =>
        offer.TryGetProperty("minTraderLevel", out var traderLevel)
        && traderLevel.ValueKind == JsonValueKind.Number
        && traderLevel.TryGetInt32(out var value)
            ? value
            : null;

    private static async Task<JsonDocument> GetJsonAsync(
        HttpClient client,
        string endpoint,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            endpoint,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static JsonElement GetDataRoot(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The Tarkov price source response is missing the data object.");
        }

        return data;
    }

    private static JsonElement GetDataElement(JsonElement root, string propertyName)
    {
        var data = GetDataRoot(root);
        if (!data.TryGetProperty(propertyName, out var result)
            || result.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"The Tarkov price source response is missing the data.{propertyName} object.");
        }

        return result;
    }

    private static Dictionary<string, string> ReadTraderNames(JsonElement traders)
    {
        const string nicknameSuffix = " Nickname";
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in traders.EnumerateObject())
        {
            if (!property.Name.EndsWith(nicknameSuffix, StringComparison.Ordinal)
                || property.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var name = property.Value.GetString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                names[property.Name[..^nicknameSuffix.Length]] = name;
            }
        }

        return names;
    }

    private static bool TryReadNumber(JsonElement element, out double value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetDouble(out value);
        }

        return element.ValueKind == JsonValueKind.String
            && double.TryParse(
                element.GetString(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out value);
    }
}
