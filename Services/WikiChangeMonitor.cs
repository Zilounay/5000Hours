using _5000Hours.Data;
using Microsoft.EntityFrameworkCore;

namespace _5000Hours.Services;

public sealed class WikiChangeMonitor(
    IDbContextFactory<CatalogDbContext> dbContextFactory,
    WikiRecentChangesClient recentChangesClient,
    ILogger<WikiChangeMonitor> logger)
{
    private const string SyncStateKey = "tarkov-wiki-recent-changes";

    public async Task CheckForChangesAsync(CancellationToken cancellationToken)
    {
        var scanStartedAtUtc = DateTimeOffset.UtcNow;

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var sourcePages = await dbContext.WikiSourcePages
            .ToDictionaryAsync(page => page.PageId, cancellationToken);
        var syncState = await dbContext.WikiSyncStates
            .SingleOrDefaultAsync(state => state.Key == SyncStateKey, cancellationToken);

        if (sourcePages.Count == 0)
        {
            SaveSuccessfulRun(syncState, scanStartedAtUtc, dbContext);
            await dbContext.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Wiki change scan skipped because no source pages are tracked yet.");
            return;
        }

        var startAtUtc = syncState?.LastSuccessfulRunAtUtc?.AddMinutes(-2)
            ?? scanStartedAtUtc.AddDays(-1);
        var changes = await recentChangesClient.GetChangesAsync(
            startAtUtc,
            scanStartedAtUtc,
            cancellationToken);

        var updatedPageIds = new HashSet<long>();
        foreach (var change in changes)
        {
            if (!sourcePages.TryGetValue(change.PageId, out var sourcePage))
            {
                continue;
            }

            var lastKnownRevisionId = sourcePage.PendingRevisionId ?? sourcePage.ImportedRevisionId;
            if (change.RevisionId <= lastKnownRevisionId)
            {
                continue;
            }

            sourcePage.PendingRevisionId = change.RevisionId;
            sourcePage.PendingRevisionAtUtc = change.Timestamp;
            sourcePage.Title = change.Title;
            sourcePage.NamespaceId = change.NamespaceId;
            updatedPageIds.Add(change.PageId);
        }

        SaveSuccessfulRun(syncState, scanStartedAtUtc, dbContext);
        await dbContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Wiki change scan checked {ChangeCount} recent edits and marked {UpdatedPageCount} tracked pages for refresh. Page contents were not fetched.",
            changes.Count,
            updatedPageIds.Count);
    }

    private static void SaveSuccessfulRun(
        WikiSyncState? state,
        DateTimeOffset completedAtUtc,
        CatalogDbContext dbContext)
    {
        if (state is null)
        {
            dbContext.WikiSyncStates.Add(new WikiSyncState
            {
                Key = SyncStateKey,
                LastSuccessfulRunAtUtc = completedAtUtc
            });
        }
        else
        {
            state.LastSuccessfulRunAtUtc = completedAtUtc;
        }
    }
}
