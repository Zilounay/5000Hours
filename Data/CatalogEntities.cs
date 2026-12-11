namespace _5000Hours.Data;

public sealed class WikiSourcePage
{
    public long PageId { get; set; }
    public int NamespaceId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string CanonicalUrl { get; set; } = string.Empty;
    public string EntityKind { get; set; } = string.Empty;
    public long ImportedRevisionId { get; set; }
    public DateTimeOffset? ImportedRevisionAtUtc { get; set; }
    public long? PendingRevisionId { get; set; }
    public DateTimeOffset? PendingRevisionAtUtc { get; set; }
    public string? ImportedDataHash { get; set; }
    public DateTimeOffset? LastImportedAtUtc { get; set; }
}

public sealed class CatalogItem
{
    public long PageId { get; set; }
    public WikiSourcePage SourcePage { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public string CategoryKey { get; set; } = string.Empty;
    public string? GameItemId { get; set; }
    public string? ImageSourceUrl { get; set; }
    public string? ImageStorageKey { get; set; }
    public string RequirementsJson { get; set; } = "[]";
}

public sealed class StatCategory
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ValueKind { get; set; } = "number";
    public string? CanonicalUnit { get; set; }
    public string ComparisonMode { get; set; } = "numeric";
    public string AliasesJson { get; set; } = "[]";
}

public sealed class ItemStat
{
    public long Id { get; set; }
    public long ItemPageId { get; set; }
    public CatalogItem Item { get; set; } = null!;
    public string StatCategoryKey { get; set; } = string.Empty;
    public StatCategory StatCategory { get; set; } = null!;
    public double? NumericValue { get; set; }
    public string? TextValue { get; set; }
    public string? Unit { get; set; }
    public string ContextKey { get; set; } = string.Empty;
    public string ContextJson { get; set; } = "{}";
    public string? OriginalValue { get; set; }
}

public sealed class QuestRecord
{
    public long PageId { get; set; }
    public WikiSourcePage SourcePage { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string RequirementsJson { get; set; } = "[]";
    public string ObjectivesJson { get; set; } = "[]";
    public string RewardsJson { get; set; } = "[]";
}

public sealed class WikiSyncState
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset? LastSuccessfulRunAtUtc { get; set; }
}
