using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace RussianMetadata;

internal static class TmdbPeopleLocalization
{
    private const string WikidataSparqlEndpoint =
        "https://query.wikidata.org/sparql";
    private const int LookupChunkSize = 25;
    private const int MaxLookupAttempts = 3;
    internal const int MaxRussianNameCacheEntries = 50_000;
    internal const int MaxMissingNameCacheEntries = 50_000;
    internal static readonly TimeSpan MaxRetryAfterDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MissingLabelLifetime = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<int, (string Name, DateTimeOffset CachedUtc)>
        RussianNameCache = new();
    private static readonly ConcurrentDictionary<int, DateTimeOffset>
        MissingNameCache = new();
    private static readonly SemaphoreSlim LookupGate = new(1, 1);

    public static async Task AddLocalizedPeople<TItem>(
        TmdbCredits credits,
        MetadataResult<TItem> result,
        CompanionHttpClientFactory httpClients,
        ILogger logger,
        CancellationToken cancellationToken)
        where TItem : BaseItem
    {
        var cast = credits.Cast?
            .Where(person =>
                person.Id > 0
                && !string.IsNullOrWhiteSpace(person.Name))
            .OrderBy(person => person.Order)
            .Take(50)
            .ToArray() ?? [];
        var crew = credits.Crew?
            .Where(person =>
                person.Id > 0
                && !string.IsNullOrWhiteSpace(person.Name)
                && MovieTextLocalization.MapCrewJob(person.Job) is not null)
            .ToArray() ?? [];
        var ids = cast.Select(person => person.Id)
            .Concat(crew.Select(person => person.Id))
            .Distinct()
            .ToArray();
        var russianNames = await FetchRussianLabels(
            ids,
            httpClients,
            logger,
            cancellationToken).ConfigureAwait(false);

        foreach (var person in CreateLocalizedPeople(
            new TmdbCredits
            {
                Cast = [.. cast],
                Crew = [.. crew]
            },
            russianNames))
        {
            result.AddPerson(person);
        }
    }

    internal static IReadOnlyList<PersonInfo> CreateLocalizedPeople(
        TmdbCredits credits,
        IReadOnlyDictionary<int, string> russianNames)
    {
        var people = new List<PersonInfo>();
        foreach (var actor in credits.Cast?
            .Where(person =>
                person.Id > 0
                && !string.IsNullOrWhiteSpace(person.Name))
            .OrderBy(person => person.Order)
            .Take(50) ?? [])
        {
            var person = new PersonInfo
            {
                Name = russianNames.GetValueOrDefault(actor.Id)
                    ?? actor.Name!.Trim(),
                Role = actor.Character?.Trim() ?? string.Empty,
                Type = PersonKind.Actor,
                SortOrder = actor.Order,
                ImageUrl = BuildProfileUrl(actor.ProfilePath)
            };
            person.SetProviderId(
                "Tmdb",
                actor.Id.ToString(CultureInfo.InvariantCulture));
            people.Add(person);
        }

        foreach (var member in credits.Crew?
            .Where(person =>
                person.Id > 0
                && !string.IsNullOrWhiteSpace(person.Name)
                && MovieTextLocalization.MapCrewJob(person.Job) is not null)
            ?? [])
        {
            var kind = MovieTextLocalization.MapCrewJob(member.Job);
            if (kind is null)
            {
                continue;
            }

            var person = new PersonInfo
            {
                Name = russianNames.GetValueOrDefault(member.Id)
                    ?? member.Name!.Trim(),
                Role = member.Job?.Trim() ?? string.Empty,
                Type = kind.Value,
                ImageUrl = BuildProfileUrl(member.ProfilePath)
            };
            person.SetProviderId(
                "Tmdb",
                member.Id.ToString(CultureInfo.InvariantCulture));
            people.Add(person);
        }

        return people;
    }

    private static async Task<Dictionary<int, string>> FetchRussianLabels(
        IReadOnlyCollection<int> ids,
        CompanionHttpClientFactory httpClients,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var pendingIds = PendingIds(ids);
        if (pendingIds.Length == 0)
        {
            return CachedRussianNames(ids);
        }

        await LookupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            pendingIds = PendingIds(ids);
            if (pendingIds.Length == 0)
            {
                return CachedRussianNames(ids);
            }

            var httpClient = httpClients.GetDirectClient();
            var localizedCount = 0;
            foreach (var chunk in pendingIds.Chunk(LookupChunkSize))
            {
                var fetched = await FetchChunk(
                    chunk,
                    httpClient,
                    logger,
                    cancellationToken).ConfigureAwait(false);
                if (fetched is null)
                {
                    continue;
                }

                var now = DateTimeOffset.UtcNow;
                TrimRussianNameCache();
                foreach (var pair in fetched)
                {
                    RussianNameCache[pair.Key] = (pair.Value, now);
                    MissingNameCache.TryRemove(pair.Key, out _);
                    localizedCount++;
                }

                TrimMissingNameCache(now);
                var missingUntil = now + MissingLabelLifetime;
                foreach (var id in chunk.Where(id => !fetched.ContainsKey(id)))
                {
                    MissingNameCache[id] = missingUntil;
                }
            }

            logger.LogInformation(
                "ChooseYourMeta: Russian person lookup completed — requested {Requested}, localized {Localized}, cached total {Cached}",
                pendingIds.Length,
                localizedCount,
                RussianNameCache.Count);
            return CachedRussianNames(ids);
        }
        // Optional translation must not discard TMDB credits or movie metadata
        // when Wikidata times out. A real refresh cancellation still propagates.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "ChooseYourMeta: Russian person label lookup failed");
            return CachedRussianNames(ids);
        }
        finally
        {
            LookupGate.Release();
        }
    }

    private static async Task<Dictionary<int, string>?> FetchChunk(
        IReadOnlyCollection<int> ids,
        HttpClient httpClient,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var values = string.Join(
            " ",
            ids.Select(id =>
                $"\"{id.ToString(CultureInfo.InvariantCulture)}\""));
        var query = $@"
SELECT ?externalId ?ruLabel WHERE {{
  VALUES ?externalId {{ {values} }}
  ?item wdt:P4985 ?externalId.
  ?item rdfs:label ?ruLabel.
  FILTER(LANG(?ruLabel) = ""ru"")
}}";
        var url =
            $"{WikidataSparqlEndpoint}?format=json&query={Uri.EscapeDataString(query)}";

        for (var attempt = 1; attempt <= MaxLookupAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", "ChooseYourMeta/1.4.1");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(LookupTimeout);

            using var response = await httpClient.SendAsync(
                request,
                timeoutCts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(
                    timeoutCts.Token).ConfigureAwait(false);
                var data = JsonSerializer.Deserialize<SparqlResult>(
                    json,
                    JsonOptions.Default);
                return data?.Results?.Bindings?
                    .Where(binding =>
                        int.TryParse(
                            binding.ExternalId?.Value,
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out _)
                        && !string.IsNullOrWhiteSpace(
                            binding.RuLabel?.Value))
                    .GroupBy(binding => binding.ExternalId!.Value!)
                    .ToDictionary(
                        group => int.Parse(
                            group.Key,
                            CultureInfo.InvariantCulture),
                        group => group.First().RuLabel!.Value!)
                    ?? [];
            }

            if (!ShouldRetry(response.StatusCode)
                || attempt == MaxLookupAttempts)
            {
                logger.LogWarning(
                    "ChooseYourMeta: Russian person lookup returned HTTP {StatusCode} for {Count} people",
                    (int)response.StatusCode,
                    ids.Count);
                return null;
            }

            var delay = GetRetryDelay(response, attempt);
            logger.LogWarning(
                "ChooseYourMeta: Russian person lookup returned HTTP {StatusCode}; retry {Attempt}/{MaxAttempts} in {DelayMs} ms",
                (int)response.StatusCode,
                attempt + 1,
                MaxLookupAttempts,
                delay.TotalMilliseconds);
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    internal static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt) =>
        CompanionHttpClientFactory.ComputeRetryDelay(
            response,
            attempt,
            TimeSpan.FromSeconds(1),
            MaxRetryAfterDelay);

    internal static bool ShouldRetry(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;
    }

    private static void TrimRussianNameCache()
    {
        if (RussianNameCache.Count < MaxRussianNameCacheEntries)
        {
            return;
        }

        var toRemove = RussianNameCache
            .OrderBy(pair => pair.Value.CachedUtc)
            .Take(Math.Max(1, RussianNameCache.Count / 4))
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in toRemove)
        {
            RussianNameCache.TryRemove(key, out _);
        }
    }

    private static void TrimMissingNameCache(DateTimeOffset now)
    {
        if (MissingNameCache.Count < MaxMissingNameCacheEntries)
        {
            return;
        }

        foreach (var pair in MissingNameCache.Where(entry => entry.Value <= now).ToArray())
        {
            MissingNameCache.TryRemove(pair.Key, out _);
        }

        if (MissingNameCache.Count < MaxMissingNameCacheEntries)
        {
            return;
        }

        var toRemove = MissingNameCache
            .OrderBy(pair => pair.Value)
            .Take(Math.Max(1, MissingNameCache.Count / 4))
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in toRemove)
        {
            MissingNameCache.TryRemove(key, out _);
        }
    }

    private static int[] PendingIds(IEnumerable<int> ids)
    {
        var now = DateTimeOffset.UtcNow;
        return ids
            .Distinct()
            .Where(id => !RussianNameCache.ContainsKey(id))
            .Where(id =>
            {
                if (!MissingNameCache.TryGetValue(
                    id,
                    out var missingUntil))
                {
                    return true;
                }

                if (missingUntil > now)
                {
                    return false;
                }

                MissingNameCache.TryRemove(id, out _);
                return true;
            })
            .ToArray();
    }

    private static Dictionary<int, string> CachedRussianNames(
        IEnumerable<int> ids)
    {
        var result = new Dictionary<int, string>();
        foreach (var id in ids.Distinct())
        {
            if (RussianNameCache.TryGetValue(id, out var entry)
                && !string.IsNullOrWhiteSpace(entry.Name))
            {
                result[id] = entry.Name;
            }
        }

        return result;
    }

    private static string? BuildProfileUrl(string? profilePath)
    {
        return string.IsNullOrWhiteSpace(profilePath)
            ? null
            : $"https://image.tmdb.org/t/p/original{profilePath}";
    }
}
