using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using _5000Hours.Data;
using Microsoft.EntityFrameworkCore;

namespace _5000Hours.Services;

public sealed partial class WikiCatalogImporter(
    WikiCatalogApiClient apiClient,
    IDbContextFactory<CatalogDbContext> dbContextFactory,
    QuizQuestionGenerator questionGenerator,
    TarkovTraderPriceSyncClient traderPriceSyncClient,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    IWebHostEnvironment environment,
    ILogger<WikiCatalogImporter> logger)
{
    private const int PageBatchSize = 50;

    private static readonly CategoryRoot[] CategoryRoots =
    [
        new("Items", "item", 0),
        new("Weapons", "weapon", 10),
        new("Ammunition", "ammunition", 10),
        new("Weapon parts & mods", "weapon_mod", 10),
        new("Medical supplies", "medical", 10),
        new("Medical treatment", "medical", 10),
        new("Food", "food", 10),
        new("Armor vests", "armor", 10),
        new("Armor plates", "armor", 10),
        new("Headwear", "gear", 10),
        new("Backpacks", "gear", 10),
        new("Gear", "gear", 10),
        new("Gear mods", "gear", 10),
        new("Quests", "quest", 100)
    ];

    private readonly string _imageDirectory = Path.GetFullPath(
        configuration["Catalog:ImageDirectory"] ?? Path.Combine("App_Data", "images"),
        environment.ContentRootPath);

    public async Task ImportInitialCatalogAsync(CancellationToken cancellationToken)
    {
        var discoveredPages = await DiscoverPagesAsync(cancellationToken);
        logger.LogInformation(
            "Discovered {ItemCount} item candidates and {QuestCount} quest candidates on the Tarkov Wiki.",
            discoveredPages.Values.Count(page => page.EntityKind != "quest"),
            discoveredPages.Values.Count(page => page.EntityKind == "quest"));

        await ImportPagesAsync(discoveredPages, cancellationToken);
        await ProcessPendingPagesAsync(cancellationToken);
        await traderPriceSyncClient.SyncPricesAsync(cancellationToken);
    }

    public async Task DiscoverAndImportNewPagesAsync(CancellationToken cancellationToken)
    {
        var discoveredPages = await DiscoverPagesAsync(cancellationToken);
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var trackedIds = await dbContext.WikiSourcePages
            .Select(page => page.PageId)
            .ToHashSetAsync(cancellationToken);
        var newPages = discoveredPages
            .Where(page => !trackedIds.Contains(page.Key))
            .ToDictionary(page => page.Key, page => page.Value);

        if (newPages.Count > 0)
        {
            logger.LogInformation("Importing {PageCount} newly discovered Tarkov Wiki pages.", newPages.Count);
            await ImportPagesAsync(newPages, cancellationToken);
        }
    }

    public async Task ProcessPendingPagesAsync(CancellationToken cancellationToken)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var pendingPages = await dbContext.WikiSourcePages
            .Where(page => page.PendingRevisionId != null)
            .ToListAsync(cancellationToken);
        if (pendingPages.Count == 0)
        {
            return;
        }

        var pendingPageIds = pendingPages.Select(page => page.PageId).ToArray();
        var itemCategories = await dbContext.CatalogItems
            .Where(item => pendingPageIds.Contains(item.PageId))
            .ToDictionaryAsync(item => item.PageId, item => item.CategoryKey, cancellationToken);
        var targets = pendingPages.ToDictionary(
            page => page.PageId,
            page => new PageTarget(
                page.EntityKind,
                itemCategories.TryGetValue(page.PageId, out var category) ? category : "item"));

        logger.LogInformation("Refreshing {PageCount} changed Tarkov Wiki pages.", targets.Count);
        await ImportPagesAsync(targets, cancellationToken);
    }

    private async Task<Dictionary<long, PageTarget>> DiscoverPagesAsync(CancellationToken cancellationToken)
    {
        var discovered = new Dictionary<long, PageTarget>();
        var processedCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categories = new Queue<CategoryRoot>();

        foreach (var root in CategoryRoots)
        {
            categories.Enqueue(root);
        }

        while (categories.TryDequeue(out var category))
        {
            if (!processedCategories.Add(category.Title))
            {
                continue;
            }

            var members = await apiClient.GetCategoryMembersAsync(category.Title, cancellationToken);
            foreach (var member in members)
            {
                if (member.NamespaceId == 14)
                {
                    categories.Enqueue(new CategoryRoot(
                        member.Title["Category:".Length..],
                        category.EntityKind,
                        category.Priority));
                    continue;
                }

                if (!discovered.TryGetValue(member.PageId, out var current)
                    || category.Priority > current.Priority)
                {
                    discovered[member.PageId] = new PageTarget(
                        category.EntityKind,
                        category.EntityKind == "quest" ? "quest" : category.EntityKind,
                        category.Priority);
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        return discovered;
    }

    private async Task ImportPagesAsync(
        IReadOnlyDictionary<long, PageTarget> targets,
        CancellationToken cancellationToken)
    {
        var pageIds = targets.Keys.ToArray();
        var importedCount = 0;

        for (var offset = 0; offset < pageIds.Length; offset += PageBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batchIds = pageIds.Skip(offset).Take(PageBatchSize).ToArray();
            var pageContents = await apiClient.GetPageContentsAsync(batchIds, cancellationToken);
            var images = new List<(long PageId, string Url, bool ForceRefresh)>();
            var itemPageIdsToReplace = new List<long>();

            await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var trackedPages = await dbContext.WikiSourcePages
                .Where(page => batchIds.Contains(page.PageId))
                .ToDictionaryAsync(page => page.PageId, cancellationToken);
            var itemRows = await dbContext.CatalogItems
                .Where(item => batchIds.Contains(item.PageId))
                .ToDictionaryAsync(item => item.PageId, cancellationToken);
            var questRows = await dbContext.QuestRecords
                .Where(quest => batchIds.Contains(quest.PageId))
                .ToDictionaryAsync(quest => quest.PageId, cancellationToken);
            var statCategories = await dbContext.StatCategories
                .ToDictionaryAsync(category => category.Key, cancellationToken);

            foreach (var page in pageContents)
            {
                if (!targets.TryGetValue(page.PageId, out var target))
                {
                    continue;
                }

                var infobox = WikiCatalogParser.ParseInfobox(page.Wikitext);
                var isQuest = target.EntityKind == "quest";
                if (isQuest && !IsQuestPage(page.Wikitext, infobox))
                {
                    continue;
                }

                if (!isQuest && (infobox is null || infobox.TemplateName.Contains("quest", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!trackedPages.TryGetValue(page.PageId, out var sourcePage))
                {
                    sourcePage = new WikiSourcePage { PageId = page.PageId };
                    trackedPages.Add(page.PageId, sourcePage);
                    dbContext.WikiSourcePages.Add(sourcePage);
                }

                var imageNeedsRefresh = sourcePage.ImportedRevisionId != page.RevisionId
                    || !itemRows.TryGetValue(page.PageId, out var existingItem)
                    || !StringComparer.Ordinal.Equals(existingItem.ImageSourceUrl, page.ImageUrl);
                sourcePage.NamespaceId = page.NamespaceId;
                sourcePage.Title = page.Title;
                sourcePage.CanonicalUrl = BuildCanonicalUrl(page.Title);
                sourcePage.EntityKind = target.EntityKind;
                sourcePage.ImportedRevisionId = page.RevisionId;
                sourcePage.ImportedRevisionAtUtc = page.RevisionAtUtc;
                sourcePage.PendingRevisionId = null;
                sourcePage.PendingRevisionAtUtc = null;
                sourcePage.ImportedDataHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(page.Wikitext)));
                sourcePage.LastImportedAtUtc = DateTimeOffset.UtcNow;

                if (isQuest)
                {
                    UpsertQuest(dbContext, page, sourcePage, infobox, questRows);
                }
                else
                {
                    var item = UpsertItem(dbContext, page, sourcePage, target, infobox!, itemRows);
                    itemPageIdsToReplace.Add(page.PageId);

                    foreach (var parsedStat in infobox!.Stats.GroupBy(stat => stat.Key).Select(group => group.First()))
                    {
                        if (!statCategories.TryGetValue(parsedStat.Key, out var statCategory))
                        {
                            statCategory = new StatCategory
                            {
                                Key = parsedStat.Key,
                                DisplayName = parsedStat.DisplayName,
                                ValueKind = parsedStat.NumericValue is null ? "text" : "number",
                                CanonicalUnit = parsedStat.Unit,
                                ComparisonMode = parsedStat.NumericValue is null ? "none" : "numeric",
                                AliasesJson = "[]"
                            };
                            statCategories.Add(statCategory.Key, statCategory);
                            dbContext.StatCategories.Add(statCategory);
                        }
                        else if (parsedStat.NumericValue is not null
                            && statCategory.ComparisonMode != "numeric")
                        {
                            statCategory.DisplayName = parsedStat.DisplayName;
                            statCategory.ValueKind = "number";
                            statCategory.CanonicalUnit = parsedStat.Unit;
                            statCategory.ComparisonMode = "numeric";
                        }

                        dbContext.ItemStats.Add(new ItemStat
                        {
                            ItemPageId = page.PageId,
                            Item = item,
                            StatCategoryKey = statCategory.Key,
                            StatCategory = statCategory,
                            NumericValue = parsedStat.NumericValue,
                            TextValue = parsedStat.TextValue,
                            Unit = parsedStat.Unit ?? statCategory.CanonicalUnit,
                            ContextKey = string.Empty,
                            ContextJson = "{}",
                            OriginalValue = parsedStat.OriginalValue
                        });
                    }

                    if (page.ImageUrl is not null)
                    {
                        images.Add((page.PageId, page.ImageUrl, imageNeedsRefresh));
                    }
                }

                importedCount++;
            }

            if (itemPageIdsToReplace.Count > 0)
            {
                await dbContext.ItemStats
                    .Where(stat => itemPageIdsToReplace.Contains(stat.ItemPageId))
                    .ExecuteDeleteAsync(cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await DownloadImagesAsync(images, itemRows, cancellationToken);
            logger.LogInformation(
                "Imported {ImportedCount} of {CandidateCount} Tarkov Wiki pages.",
                Math.Min(offset + batchIds.Length, importedCount),
                pageIds.Length);
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
        }

        questionGenerator.RefreshCatalog();
        logger.LogInformation("Tarkov Wiki import finished; {PageCount} pages were imported.", importedCount);
    }

    private static CatalogItem UpsertItem(
        CatalogDbContext dbContext,
        WikiPageContent page,
        WikiSourcePage sourcePage,
        PageTarget target,
        ParsedInfobox infobox,
        IDictionary<long, CatalogItem> existingItems)
    {
        if (!existingItems.TryGetValue(page.PageId, out var item))
        {
            item = new CatalogItem { PageId = page.PageId, SourcePage = sourcePage };
            existingItems.Add(page.PageId, item);
            dbContext.CatalogItems.Add(item);
        }

        item.SourcePage = sourcePage;
        item.Name = page.Title;
        item.CategoryKey = target.CategoryKey;
        item.GameItemId = infobox.Fields.TryGetValue("node", out var gameItemId)
            ? WikiCatalogParser.CleanMarkup(gameItemId)
            : null;
        item.ImageSourceUrl = page.ImageUrl;
        item.RequirementsJson = BuildRequirements(infobox.Fields);
        return item;
    }

    private static void UpsertQuest(
        CatalogDbContext dbContext,
        WikiPageContent page,
        WikiSourcePage sourcePage,
        ParsedInfobox? infobox,
        IDictionary<long, QuestRecord> existingQuests)
    {
        if (!existingQuests.TryGetValue(page.PageId, out var quest))
        {
            quest = new QuestRecord { PageId = page.PageId, SourcePage = sourcePage };
            existingQuests.Add(page.PageId, quest);
            dbContext.QuestRecords.Add(quest);
        }

        quest.SourcePage = sourcePage;
        quest.Name = page.Title;
        quest.Description = GetDescription(page.Wikitext);
        quest.RequirementsJson = BuildRequirements(infobox?.Fields);
        quest.ObjectivesJson = SerializeSection(page.Wikitext, "Objectives");
        quest.RewardsJson = SerializeSection(page.Wikitext, "Rewards");
    }

    private async Task DownloadImagesAsync(
        IReadOnlyCollection<(long PageId, string Url, bool ForceRefresh)> images,
        IReadOnlyDictionary<long, CatalogItem> itemRows,
        CancellationToken cancellationToken)
    {
        if (images.Count == 0)
        {
            return;
        }

        Directory.CreateDirectory(_imageDirectory);
        using var concurrencyLimit = new SemaphoreSlim(4);
        var downloadTasks = images.Select(async image =>
        {
            await concurrencyLimit.WaitAsync(cancellationToken);
            try
            {
                if (!image.ForceRefresh
                    && itemRows.TryGetValue(image.PageId, out var existingItem)
                    && existingItem.ImageStorageKey is { } existingKey
                    && File.Exists(Path.Combine(_imageDirectory, Path.GetFileName(existingKey))))
                {
                    return;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, image.Url);
                request.Headers.Referrer = new Uri("https://escapefromtarkov.fandom.com/");
                using var response = await httpClientFactory
                    .CreateClient("tarkov-wiki")
                    .SendAsync(request, cancellationToken);
                response.EnsureSuccessStatusCode();

                var extension = GetImageExtension(response.Content.Headers.ContentType?.MediaType, image.Url);
                var storageKey = $"{image.PageId}{extension}";
                var imagePath = Path.Combine(_imageDirectory, storageKey);
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                await File.WriteAllBytesAsync(imagePath, bytes, cancellationToken);

                if (itemRows.TryGetValue(image.PageId, out var item))
                {
                    item.ImageStorageKey = Path.Combine("images", storageKey).Replace('\\', '/');
                }
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Could not download the Tarkov Wiki image for page {PageId}.", image.PageId);
            }
            finally
            {
                concurrencyLimit.Release();
            }
        });

        await Task.WhenAll(downloadTasks);
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        foreach (var (pageId, _, _) in images)
        {
            if (itemRows.TryGetValue(pageId, out var item) && item.ImageStorageKey is not null)
            {
                dbContext.CatalogItems.Attach(item);
                dbContext.Entry(item).Property(row => row.ImageStorageKey).IsModified = true;
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static string GetImageExtension(string? mediaType, string imageUrl)
    {
        var extension = mediaType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "image/svg+xml" => ".svg",
            _ => null
        };

        if (extension is not null)
        {
            return extension;
        }

        var extensionMatch = ImageExtensionRegex().Match(new Uri(imageUrl).AbsolutePath);
        if (!extensionMatch.Success)
        {
            throw new InvalidDataException($"The wiki returned an unsupported image URL: {imageUrl}");
        }

        return $".{extensionMatch.Groups[1].Value.ToLowerInvariant()}";
    }

    private static bool IsQuestPage(string wikitext, ParsedInfobox? infobox) =>
        infobox?.TemplateName.Contains("quest", StringComparison.OrdinalIgnoreCase) == true
        || wikitext.Contains("==Objectives==", StringComparison.OrdinalIgnoreCase)
        || wikitext.Contains("==Rewards==", StringComparison.OrdinalIgnoreCase);

    private static string BuildRequirements(IReadOnlyDictionary<string, string>? fields)
    {
        if (fields is null)
        {
            return "[]";
        }

        var requirements = fields
            .Where(field =>
                field.Key.Contains("require", StringComparison.OrdinalIgnoreCase)
                || field.Key.Equals("trader", StringComparison.OrdinalIgnoreCase)
                || field.Key.Equals("given by", StringComparison.OrdinalIgnoreCase)
                || field.Key.Equals("previous", StringComparison.OrdinalIgnoreCase))
            .Select(field => new
            {
                kind = WikiCatalogParser.NormalizeStatKey(field.Key),
                sourceText = WikiCatalogParser.CleanMarkup(field.Value)
            })
            .Where(requirement => !string.IsNullOrWhiteSpace(requirement.sourceText));

        return JsonSerializer.Serialize(requirements);
    }

    private static string SerializeSection(string wikitext, string sectionName)
    {
        var lines = WikiCatalogParser.GetSectionLines(wikitext, sectionName)
            .Where(line => line.StartsWith('*') || line.StartsWith('#'))
            .Select(line => new
            {
                kind = "text",
                sourceText = WikiCatalogParser.CleanMarkup(line.TrimStart('*', '#', ' '))
            })
            .Where(objective => !string.IsNullOrWhiteSpace(objective.sourceText));
        return JsonSerializer.Serialize(lines);
    }

    private static string? GetDescription(string wikitext)
    {
        var lines = WikiCatalogParser.GetSectionLines(wikitext, "Description");
        var paragraph = lines.FirstOrDefault(line => !line.StartsWith('*') && !line.StartsWith('#'));
        if (paragraph is null)
        {
            return null;
        }

        var cleaned = WikiCatalogParser.CleanMarkup(paragraph);
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string BuildCanonicalUrl(string title) =>
        $"https://escapefromtarkov.fandom.com/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}";

    private sealed record CategoryRoot(string Title, string EntityKind, int Priority);

    private sealed record PageTarget(string EntityKind, string CategoryKey, int Priority = 0);

    [GeneratedRegex(@"\.(png|jpe?g|gif|webp|svg)(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImageExtensionRegex();
}
