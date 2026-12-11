using System.Text.Json;
using _5000Hours.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace _5000Hours.Services;

public sealed class DailyWikiSyncService(
    WikiChangeMonitor changeMonitor,
    WikiCatalogImporter catalogImporter,
    TarkovTraderPriceSyncClient traderPriceSyncClient,
    IOptions<WikiSyncOptions> options,
    ILogger<DailyWikiSyncService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var runHourUtc = options.Value.DailyRunHourUtc;
        if (runHourUtc is < 0 or > 23)
        {
            throw new InvalidOperationException("WikiSync:DailyRunHourUtc must be between 0 and 23.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            var nextRun = new DateTimeOffset(
                now.UtcDateTime.Date.AddHours(runHourUtc),
                TimeSpan.Zero);

            if (nextRun <= now)
            {
                nextRun = nextRun.AddDays(1);
            }

            logger.LogInformation("Next Tarkov wiki update check is scheduled for {NextRunUtc}.", nextRun);
            await Task.Delay(nextRun - now, stoppingToken);

            try
            {
                await changeMonitor.CheckForChangesAsync(stoppingToken);
                await catalogImporter.ProcessPendingPagesAsync(stoppingToken);
                await catalogImporter.DiscoverAndImportNewPagesAsync(stoppingToken);
                await traderPriceSyncClient.SyncPricesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException exception)
            {
                logger.LogError(exception, "The Tarkov wiki update check timed out.");
            }
            catch (HttpRequestException exception)
            {
                logger.LogError(exception, "The Tarkov wiki update check could not reach the wiki.");
            }
            catch (JsonException exception)
            {
                logger.LogError(exception, "The Tarkov wiki returned an invalid Recent Changes response.");
            }
            catch (InvalidDataException exception)
            {
                logger.LogError(exception, "The Tarkov trader price source returned invalid data.");
            }
            catch (DbUpdateException exception)
            {
                logger.LogError(exception, "The Tarkov wiki update check could not save its results.");
            }
            catch (SqliteException exception)
            {
                logger.LogError(exception, "The catalog database failed during the Tarkov wiki update check.");
            }
            catch (IOException exception)
            {
                logger.LogError(exception, "The Tarkov Wiki catalog could not be written to local storage.");
            }
        }
    }
}
