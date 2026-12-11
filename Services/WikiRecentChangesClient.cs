using System.Text.Json;
using System.Text.Json.Serialization;
using _5000Hours.Configuration;
using Microsoft.Extensions.Options;

namespace _5000Hours.Services;

public sealed record WikiRecentChange(
    long ChangeId,
    long PageId,
    long RevisionId,
    int NamespaceId,
    string Title,
    DateTimeOffset Timestamp);

public sealed class WikiRecentChangesClient(
    IHttpClientFactory httpClientFactory,
    IOptions<WikiSyncOptions> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<WikiRecentChange>> GetChangesAsync(
        DateTimeOffset startAtUtc,
        DateTimeOffset endAtUtc,
        CancellationToken cancellationToken)
    {
        var changes = new List<WikiRecentChange>();
        string? rcContinue = null;
        string? continueToken = null;
        var seenContinuationTokens = new HashSet<string>(StringComparer.Ordinal);

        do
        {
            var query = new Dictionary<string, string>
            {
                ["action"] = "query",
                ["list"] = "recentchanges",
                ["rcprop"] = "title|timestamp|ids|sizes",
                ["rctype"] = "edit|new",
                ["rcstart"] = FormatTimestamp(startAtUtc),
                ["rcend"] = FormatTimestamp(endAtUtc),
                ["rcdir"] = "newer",
                ["rclimit"] = "500",
                ["format"] = "json",
                ["formatversion"] = "2"
            };

            if (rcContinue is not null)
            {
                query["rccontinue"] = rcContinue;
                query["continue"] = continueToken ?? "-||";
            }

            using var response = await httpClientFactory
                .CreateClient("tarkov-wiki")
                .GetAsync(BuildRequestUri(query), cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync<RecentChangesResponse>(
                responseStream,
                JsonOptions,
                cancellationToken);

            if (result?.Query?.Changes is null)
            {
                throw new JsonException("The wiki Recent Changes response did not contain a changes list.");
            }

            foreach (var change in result.Query.Changes)
            {
                if (change.ChangeId is long changeId
                    && change.PageId is long pageId
                    && change.RevisionId is long revisionId
                    && change.NamespaceId is int namespaceId
                    && change.Title is not null
                    && change.Timestamp is DateTimeOffset timestamp)
                {
                    changes.Add(new WikiRecentChange(
                        changeId,
                        pageId,
                        revisionId,
                        namespaceId,
                        change.Title,
                        timestamp));
                }
            }

            rcContinue = result.Continuation?.RecentChangesContinue;
            continueToken = result.Continuation?.Continue;

            if (rcContinue is not null
                && !seenContinuationTokens.Add($"{rcContinue}|{continueToken}"))
            {
                throw new JsonException("The wiki Recent Changes API repeated a continuation token.");
            }
        }
        while (rcContinue is not null);

        return changes;
    }

    private Uri BuildRequestUri(IReadOnlyDictionary<string, string> query)
    {
        var queryString = string.Join(
            "&",
            query.Select(parameter =>
                $"{Uri.EscapeDataString(parameter.Key)}={Uri.EscapeDataString(parameter.Value)}"));

        return new UriBuilder(options.Value.ApiUrl)
        {
            Query = queryString
        }.Uri;
    }

    private static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    private sealed class RecentChangesResponse
    {
        [JsonPropertyName("query")]
        public RecentChangesQuery? Query { get; set; }

        [JsonPropertyName("continue")]
        public RecentChangesContinuation? Continuation { get; set; }
    }

    private sealed class RecentChangesQuery
    {
        [JsonPropertyName("recentchanges")]
        public List<RecentChangeEntry>? Changes { get; set; }
    }

    private sealed class RecentChangesContinuation
    {
        [JsonPropertyName("rccontinue")]
        public string? RecentChangesContinue { get; set; }

        [JsonPropertyName("continue")]
        public string? Continue { get; set; }
    }

    private sealed class RecentChangeEntry
    {
        [JsonPropertyName("rcid")]
        public long? ChangeId { get; set; }

        [JsonPropertyName("pageid")]
        public long? PageId { get; set; }

        [JsonPropertyName("revid")]
        public long? RevisionId { get; set; }

        [JsonPropertyName("ns")]
        public int? NamespaceId { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("timestamp")]
        public DateTimeOffset? Timestamp { get; set; }
    }
}
