using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellio.Helpers;

namespace Jellyfin.Plugin.Jellio.Arr;

/// <summary>A quality profile and the quality ids it allows, ranked worst to best.</summary>
/// <param name="Id">Profile id.</param>
/// <param name="Name">Profile name.</param>
/// <param name="QualityRank">Allowed quality id to rank (higher is better).</param>
internal sealed record ArrProfile(int Id, string Name, IReadOnlyDictionary<int, int> QualityRank);

/// <summary>A release found by an interactive search.</summary>
/// <param name="Guid">Release guid used to grab it.</param>
/// <param name="IndexerId">Indexer id used to grab it.</param>
/// <param name="Title">Release title.</param>
/// <param name="QualityId">Quality id.</param>
/// <param name="QualityName">Quality name.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Seeders">Seeder count.</param>
/// <param name="CustomFormatScore">Custom format score.</param>
/// <param name="FullSeason">Whether this is a season pack.</param>
/// <param name="Rejections">Rejection reasons.</param>
internal sealed record ArrRelease(
    string Guid,
    int IndexerId,
    string Title,
    int QualityId,
    string QualityName,
    long Size,
    int Seeders,
    int CustomFormatScore,
    bool FullSeason,
    IReadOnlyList<string> Rejections);

/// <summary>A torrent download in the Radarr/Sonarr queue.</summary>
/// <param name="Hash">Torrent hash.</param>
/// <param name="Title">Release title.</param>
/// <param name="Percent">Downloaded percentage.</param>
internal sealed record QueuedDownload(string Hash, string Title, int Percent);

/// <summary>Minimal Radarr / Sonarr v3 API client.</summary>
internal sealed class ArrClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    private readonly string _baseUrl;
    private readonly string _apiKey;

    public ArrClient(string baseUrl, string apiKey, bool isSonarr)
    {
        _baseUrl = baseUrl.TrimEnd('/') + "/api/v3/";
        _apiKey = apiKey;
        IsSonarr = isSonarr;
    }

    public bool IsSonarr { get; }

    public string Name => IsSonarr ? "Sonarr" : "Radarr";

    public async Task<IReadOnlyList<ArrProfile>> GetProfilesAsync(CancellationToken ct)
    {
        var arr = await GetAsync("qualityprofile", ct).ConfigureAwait(false) as JsonArray ?? [];
        var result = new List<ArrProfile>();
        foreach (var p in arr.OfType<JsonObject>())
        {
            var rank = new Dictionary<int, int>();
            var i = 0;
            foreach (var item in (p["items"] as JsonArray ?? []).OfType<JsonObject>())
            {
                i++;
                if (item["allowed"]?.GetValue<bool>() != true)
                {
                    continue;
                }

                if (item["quality"] is JsonObject q)
                {
                    rank[q["id"]!.GetValue<int>()] = i;
                }

                foreach (var inner in (item["items"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (inner["quality"] is JsonObject iq)
                    {
                        rank[iq["id"]!.GetValue<int>()] = i;
                    }
                }
            }

            result.Add(new ArrProfile(p["id"]!.GetValue<int>(), p["name"]!.GetValue<string>(), rank));
        }

        return result;
    }

    /// <summary>Returns the Radarr movie id for an IMDb id, adding the movie (not searched) if needed.</summary>
    public async Task<int> EnsureMovieAsync(string imdbId, int profileId, CancellationToken ct)
    {
        if (await FindMovieIdAsync(imdbId, ct).ConfigureAwait(false) is int id)
        {
            return id;
        }

        var movie = await GetAsync($"movie/lookup/imdb?imdbId={imdbId}", ct).ConfigureAwait(false) as JsonObject
            ?? throw new InvalidOperationException($"Radarr could not find {imdbId}");
        movie["qualityProfileId"] = profileId;
        movie["rootFolderPath"] = await PickRootFolderAsync("movie", Plugin.Instance?.Configuration.RadarrRootFolder, ct).ConfigureAwait(false);
        movie["monitored"] = true;
        movie["minimumAvailability"] = "released";
        movie["addOptions"] = new JsonObject { ["searchForMovie"] = false };
        var added = await SendAsync(HttpMethod.Post, "movie", movie, ct).ConfigureAwait(false) as JsonObject;
        return added!["id"]!.GetValue<int>();
    }

    /// <summary>Returns the Sonarr episode id for an IMDb series id and episode, adding the series (unmonitored) if needed.</summary>
    public async Task<int> EnsureEpisodeAsync(string imdbId, int season, int episode, int profileId, CancellationToken ct)
    {
        var all = await GetAsync("series", ct).ConfigureAwait(false) as JsonArray ?? [];
        var series = all.OfType<JsonObject>().FirstOrDefault(s => string.Equals(s["imdbId"]?.GetValue<string>(), imdbId, StringComparison.OrdinalIgnoreCase));
        if (series == null)
        {
            var lookup = await GetAsync($"series/lookup?term={Uri.EscapeDataString("imdb:" + imdbId)}", ct).ConfigureAwait(false) as JsonArray;
            var found = lookup?.FirstOrDefault() as JsonObject ?? throw new InvalidOperationException($"Sonarr could not find {imdbId}");
            found["qualityProfileId"] = profileId;
            var anime = IsAnime(found);
            var config = Plugin.Instance?.Configuration;
            found["rootFolderPath"] = await PickRootFolderAsync(anime ? "anime" : "series", anime ? config?.SonarrAnimeRootFolder : config?.SonarrRootFolder, ct).ConfigureAwait(false);
            if (anime)
            {
                found["seriesType"] = "anime";
            }

            found["monitored"] = true;
            found["seasonFolder"] = true;
            found["addOptions"] = new JsonObject
            {
                ["monitor"] = "none",
                ["searchForMissingEpisodes"] = false,
                ["searchForCutoffUnmetEpisodes"] = false,
            };
            series = await SendAsync(HttpMethod.Post, "series", found, ct).ConfigureAwait(false) as JsonObject;
        }

        var seriesId = series!["id"]!.GetValue<int>();
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var episodes = await GetAsync($"episode?seriesId={seriesId}", ct).ConfigureAwait(false) as JsonArray ?? [];
            var ep = episodes.OfType<JsonObject>().FirstOrDefault(e =>
                e["seasonNumber"]?.GetValue<int>() == season && e["episodeNumber"]?.GetValue<int>() == episode);
            if (ep != null)
            {
                var id = ep["id"]!.GetValue<int>();
                await SendAsync(HttpMethod.Put, "episode/monitor", new JsonObject { ["episodeIds"] = new JsonArray(id), ["monitored"] = true }, ct).ConfigureAwait(false);
                return id;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"Sonarr has no S{season:00}E{episode:00} for {imdbId}");
    }

    public async Task<IReadOnlyList<ArrRelease>> SearchAsync(int id, CancellationToken ct)
    {
        var path = IsSonarr ? $"release?episodeId={id}" : $"release?movieId={id}";
        var arr = await GetAsync(path, ct).ConfigureAwait(false) as JsonArray ?? [];
        return arr.OfType<JsonObject>()
            .Where(r => r["protocol"]?.GetValue<string>() == "torrent")
            .Select(r => new ArrRelease(
                r["guid"]!.GetValue<string>(),
                r["indexerId"]!.GetValue<int>(),
                r["title"]?.GetValue<string>() ?? string.Empty,
                r["quality"]?["quality"]?["id"]?.GetValue<int>() ?? 0,
                r["quality"]?["quality"]?["name"]?.GetValue<string>() ?? "?",
                r["size"]?.GetValue<long>() ?? 0,
                r["seeders"]?.GetValue<int>() ?? 0,
                r["customFormatScore"]?.GetValue<int>() ?? 0,
                r["fullSeason"]?.GetValue<bool>() ?? false,
                (r["rejections"] as JsonArray ?? []).Select(x => x?.ToString() ?? string.Empty).ToList()))
            .ToList();
    }

    public Task GrabAsync(ArrRelease release, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "release", new JsonObject { ["guid"] = release.Guid, ["indexerId"] = release.IndexerId }, ct);

    /// <summary>Returns the download id (torrent hash) of a queued download for the movie or episode, if any.</summary>
    public async Task<string?> FindQueuedDownloadAsync(int id, CancellationToken ct) =>
        (await FindQueuedAsync(id, ct).ConfigureAwait(false))?.Hash;

    /// <summary>Returns the queued torrent download for the movie or episode, if any.</summary>
    public async Task<QueuedDownload?> FindQueuedAsync(int id, CancellationToken ct)
    {
        var page = await GetAsync("queue?pageSize=500&includeUnknownMovieItems=false&includeUnknownSeriesItems=false", ct).ConfigureAwait(false) as JsonObject;
        var key = IsSonarr ? "episodeId" : "movieId";
        return (page?["records"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(r => r[key]?.GetValue<int>() == id && r["protocol"]?.GetValue<string>() == "torrent" && !string.IsNullOrEmpty(r["downloadId"]?.GetValue<string>()))
            .Select(r =>
            {
                var size = r["size"]?.GetValue<double>() ?? 0;
                var left = r["sizeleft"]?.GetValue<double>() ?? size;
                var pct = size > 0 ? (int)Math.Round((size - left) * 100 / size) : 0;
                return new QueuedDownload(r["downloadId"]!.GetValue<string>(), r["title"]?.GetValue<string>() ?? string.Empty, pct);
            })
            .FirstOrDefault();
    }

    /// <summary>Returns the Radarr movie id for an IMDb id without adding anything.</summary>
    public async Task<int?> FindMovieIdAsync(string imdbId, CancellationToken ct)
    {
        var all = await GetAsync("movie", ct).ConfigureAwait(false) as JsonArray ?? [];
        return all.OfType<JsonObject>()
            .FirstOrDefault(m => string.Equals(m["imdbId"]?.GetValue<string>(), imdbId, StringComparison.OrdinalIgnoreCase))?["id"]?.GetValue<int>();
    }

    /// <summary>Returns the Sonarr episode id for an IMDb series id and episode without adding anything.</summary>
    public async Task<int?> FindEpisodeIdAsync(string imdbId, int season, int episode, CancellationToken ct)
    {
        var all = await GetAsync("series", ct).ConfigureAwait(false) as JsonArray ?? [];
        var series = all.OfType<JsonObject>().FirstOrDefault(s => string.Equals(s["imdbId"]?.GetValue<string>(), imdbId, StringComparison.OrdinalIgnoreCase));
        if (series == null)
        {
            return null;
        }

        var episodes = await GetAsync($"episode?seriesId={series["id"]!.GetValue<int>()}", ct).ConfigureAwait(false) as JsonArray ?? [];
        return (episodes.OfType<JsonObject>().FirstOrDefault(e =>
            e["seasonNumber"]?.GetValue<int>() == season && e["episodeNumber"]?.GetValue<int>() == episode))?["id"]?.GetValue<int>();
    }

    /// <summary>Returns the root folder paths configured in Radarr / Sonarr.</summary>
    public async Task<IReadOnlyList<string>> GetRootFoldersAsync(CancellationToken ct) =>
        (await GetAsync("rootfolder", ct).ConfigureAwait(false) as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(r => r["path"]!.GetValue<string>())
            .ToList();

    /// <summary>Treats a Sonarr series as anime when it carries the Anime genre or is originally Japanese.</summary>
    private static bool IsAnime(JsonObject series) =>
        (series["genres"] as JsonArray ?? []).Any(g => string.Equals(g?.GetValue<string>(), "Anime", StringComparison.OrdinalIgnoreCase))
        || string.Equals((series["originalLanguage"] as JsonObject)?["name"]?.GetValue<string>(), "Japanese", StringComparison.OrdinalIgnoreCase);

    private async Task<string> PickRootFolderAsync(string kind, string? preferred, CancellationToken ct)
    {
        var roots = (await GetAsync("rootfolder", ct).ConfigureAwait(false) as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(r => r["path"]!.GetValue<string>())
            .ToList();
        var wanted = preferred?.Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(wanted))
        {
            var match = roots.FirstOrDefault(r => string.Equals(r.TrimEnd('/'), wanted, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                return match;
            }

            LogBuffer.AddLog($"[Arr] {Name} has no root folder {wanted}, picking one automatically", LogLevel.Warning);
        }

        return roots.FirstOrDefault(r => r.Contains(kind, StringComparison.OrdinalIgnoreCase))
            ?? roots.FirstOrDefault(r => r.Contains("media", StringComparison.OrdinalIgnoreCase))
            ?? roots.FirstOrDefault()
            ?? throw new InvalidOperationException($"{Name} has no root folder");
    }

    private Task<JsonNode?> GetAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Get, path, null, ct);

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, _baseUrl + path);
        req.Headers.Add("X-Api-Key", _apiKey);
        if (body != null)
        {
            req.Content = JsonContent.Create(body);
        }

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException(string.Create(CultureInfo.InvariantCulture, $"{Name} {method} {path.Split('?')[0]}: {(int)resp.StatusCode} {text[..Math.Min(text.Length, 200)]}"));
        }

        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }
}
