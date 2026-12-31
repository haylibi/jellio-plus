using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellio.Configuration;
using Jellyfin.Plugin.Jellio.Helpers;

namespace Jellyfin.Plugin.Jellio.Arr;

/// <summary>A download being streamed while it is still downloading.</summary>
/// <param name="Hash">Torrent hash.</param>
/// <param name="Path">Path of the video file as Jellyfin sees it.</param>
/// <param name="Size">File size in bytes.</param>
/// <param name="FileOffset">Byte offset of the file within the torrent.</param>
/// <param name="PieceSize">Torrent piece size in bytes.</param>
/// <param name="Title">Release title.</param>
internal sealed record ActiveDownload(string Hash, string Path, long Size, long FileOffset, long PieceSize, string Title);

/// <summary>
/// Grabs a release through Radarr or Sonarr for a quality profile, switches the torrent to
/// sequential download in qBittorrent and exposes the growing file for streaming.
/// </summary>
public sealed class ArrStreamManager
{
    private static readonly string[] VideoExtensions = [".mkv", ".mp4", ".m4v", ".avi", ".ts", ".m2ts", ".webm", ".mov"];
    private static readonly TimeSpan ProfileCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PieceCacheTtl = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NudgeInterval = TimeSpan.FromSeconds(60);

    /// <summary>Profile id used in stream URLs that only stream an existing download.</summary>
    internal const int QueueOnlyProfileId = 0;

    private static readonly TimeSpan QueueCacheTtl = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, Lazy<Task<ActiveDownload>>> _downloads = new();
    private readonly ConcurrentDictionary<string, (DateTime At, QueuedDownload? Download)> _queued = new();
    private readonly ConcurrentDictionary<string, (DateTime At, byte[] States)> _pieces = new();
    private readonly ConcurrentDictionary<string, DateTime> _nudged = new();
    private readonly ConcurrentDictionary<bool, (DateTime At, IReadOnlyList<ArrProfile> Profiles)> _profiles = new();
    private QbittorrentClient? _qbit;
    private string? _qbitKey;

    internal static PluginConfiguration? Config => Plugin.Instance?.Configuration;

    internal static bool IsEnabled(bool sonarr)
    {
        var c = Config;
        if (c == null || !c.ArrStreamingEnabled || string.IsNullOrWhiteSpace(c.QbittorrentUrl))
        {
            return false;
        }

        return sonarr
            ? !string.IsNullOrWhiteSpace(c.SonarrUrl) && !string.IsNullOrWhiteSpace(c.SonarrApiKey)
            : !string.IsNullOrWhiteSpace(c.RadarrUrl) && !string.IsNullOrWhiteSpace(c.RadarrApiKey);
    }

    /// <summary>Returns the profiles to offer as streams, cached for a few minutes.</summary>
    internal async Task<IReadOnlyList<ArrProfile>> GetOfferedProfilesAsync(bool sonarr, CancellationToken ct)
    {
        if (!_profiles.TryGetValue(sonarr, out var cached) || DateTime.UtcNow - cached.At > ProfileCacheTtl)
        {
            cached = (DateTime.UtcNow, await CreateArr(sonarr).GetProfilesAsync(ct).ConfigureAwait(false));
            _profiles[sonarr] = cached;
        }

        var wanted = Config?.ArrProfiles ?? [];
        return wanted.Count == 0
            ? cached.Profiles
            : cached.Profiles.Where(p => wanted.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Returns the download already in the Radarr/Sonarr queue for a title (e.g. from a Jellyseerr request), if any.</summary>
    internal async Task<QueuedDownload?> FindExistingDownloadAsync(bool sonarr, string imdbId, int season, int episode, CancellationToken ct)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{(sonarr ? "tv" : "movie")}:{imdbId}:{season}:{episode}");
        if (_queued.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < QueueCacheTtl)
        {
            return cached.Download;
        }

        var arr = CreateArr(sonarr);
        var id = sonarr
            ? await arr.FindEpisodeIdAsync(imdbId, season, episode, ct).ConfigureAwait(false)
            : await arr.FindMovieIdAsync(imdbId, ct).ConfigureAwait(false);
        var found = id == null ? null : await arr.FindQueuedAsync(id.Value, ct).ConfigureAwait(false);
        _queued[key] = (DateTime.UtcNow, found);
        return found;
    }

    /// <summary>Starts (or reuses) the download for a movie or episode and waits until its file is known.</summary>
    internal async Task<ActiveDownload> GetOrStartAsync(bool sonarr, string imdbId, int season, int episode, int profileId)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{(sonarr ? "tv" : "movie")}:{imdbId}:{season}:{episode}:{profileId}");
        for (var attempt = 0; ; attempt++)
        {
            var lazy = _downloads.GetOrAdd(key, _ => new Lazy<Task<ActiveDownload>>(() => StartAsync(sonarr, imdbId, season, episode, profileId)));
            var task = lazy.Value;
            var reused = task.IsCompletedSuccessfully;
            ActiveDownload download;
            try
            {
                download = await task.ConfigureAwait(false);
            }
            catch
            {
                _downloads.TryRemove(new KeyValuePair<string, Lazy<Task<ActiveDownload>>>(key, lazy));
                throw;
            }

            if (!reused || attempt > 0)
            {
                return download;
            }

            var torrent = await GetQbit().GetTorrentAsync(download.Hash, CancellationToken.None).ConfigureAwait(false);
            if (torrent != null && ((torrent["progress"]?.GetValue<double>() ?? 0) >= 1
                || (torrent["seq_dl"]?.GetValue<bool>() == true && torrent["f_l_piece_prio"]?.GetValue<bool>() == true)))
            {
                return download;
            }

            LogBuffer.AddLog($"[Arr] Torrent {download.Hash} for {download.Title} was removed or re-added, setting it up again", LogLevel.Info);
            _downloads.TryRemove(new KeyValuePair<string, Lazy<Task<ActiveDownload>>>(key, lazy));
            _pieces.TryRemove(download.Hash, out _);
            ForgetQueued(sonarr, imdbId, season, episode);
        }
    }

    private void ForgetQueued(bool sonarr, string imdbId, int season, int episode) =>
        _queued.TryRemove(string.Create(CultureInfo.InvariantCulture, $"{(sonarr ? "tv" : "movie")}:{imdbId}:{season}:{episode}"), out _);

    /// <summary>Restarts a torrent whose needed piece is not arriving, at most once a minute per torrent.</summary>
    internal async Task NudgeAsync(ActiveDownload d, long position, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_nudged.TryGetValue(d.Hash, out var last) && now - last < NudgeInterval)
        {
            return;
        }

        var piece = (d.FileOffset + position) / d.PieceSize;
        if (_pieces.TryGetValue(d.Hash, out var cached) && piece < cached.States.Length && cached.States[piece] != 0)
        {
            return;
        }

        _nudged[d.Hash] = now;
        LogBuffer.AddLog($"[Arr] {d.Title}: needed piece is stalled, restarting the torrent", LogLevel.Info);
        try
        {
            await GetQbit().RestartAsync(d.Hash, ct).ConfigureAwait(false);
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            LogBuffer.AddLog($"[Arr] Could not restart {d.Title}: {ex.Message}", LogLevel.Warning);
        }
    }

    /// <summary>Returns how many bytes starting at <paramref name="position"/> are already downloaded.</summary>
    internal async Task<long> GetAvailableBytesAsync(ActiveDownload d, long position, CancellationToken ct)
    {
        if (!_pieces.TryGetValue(d.Hash, out var cached) || DateTime.UtcNow - cached.At > PieceCacheTtl)
        {
            byte[] states;
            try
            {
                states = await GetQbit().GetPieceStatesAsync(d.Hash, ct).ConfigureAwait(false);
            }
            catch (System.Net.Http.HttpRequestException) when (File.Exists(d.Path) && new FileInfo(d.Path).Length == d.Size)
            {
                return d.Size - position;
            }

            cached = (DateTime.UtcNow, states);
            _pieces[d.Hash] = cached;
        }

        var pieceStates = cached.States;
        var first = (d.FileOffset + position) / d.PieceSize;
        var piece = first;
        while (piece < pieceStates.Length && pieceStates[piece] == 2)
        {
            piece++;
        }

        if (piece == first)
        {
            return 0;
        }

        var availableEnd = (piece * d.PieceSize) - d.FileOffset;
        return Math.Min(availableEnd, d.Size) - position;
    }

    private async Task<ActiveDownload> StartAsync(bool sonarr, string imdbId, int season, int episode, int profileId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cts.Token;
        var arr = CreateArr(sonarr);
        var label = sonarr ? string.Create(CultureInfo.InvariantCulture, $"{imdbId} S{season:00}E{episode:00}") : imdbId;

        int targetId;
        if (profileId == QueueOnlyProfileId)
        {
            targetId = (sonarr
                ? await arr.FindEpisodeIdAsync(imdbId, season, episode, ct).ConfigureAwait(false)
                : await arr.FindMovieIdAsync(imdbId, ct).ConfigureAwait(false))
                ?? throw new InvalidOperationException($"{arr.Name} does not have {label}");
        }
        else
        {
            targetId = sonarr
                ? await arr.EnsureEpisodeAsync(imdbId, season, episode, profileId, ct).ConfigureAwait(false)
                : await arr.EnsureMovieAsync(imdbId, profileId, ct).ConfigureAwait(false);
        }

        var hash = await arr.FindQueuedDownloadAsync(targetId, ct).ConfigureAwait(false);
        var title = label;
        var grabbedByUs = false;
        if (hash == null && profileId == QueueOnlyProfileId)
        {
            throw new InvalidOperationException($"{label} is no longer downloading in {arr.Name}");
        }

        if (hash == null)
        {
            var profile = (await arr.GetProfilesAsync(ct).ConfigureAwait(false)).FirstOrDefault(p => p.Id == profileId)
                ?? throw new InvalidOperationException($"{arr.Name} profile {profileId} not found");
            LogBuffer.AddLog($"[Arr] Searching {arr.Name} for {label} ({profile.Name})", LogLevel.Info);
            var releases = await arr.SearchAsync(targetId, ct).ConfigureAwait(false);
            var best = releases
                .Where(r => r.Seeders > 0 && profile.QualityRank.ContainsKey(r.QualityId) && !r.FullSeason)
                .Where(r => !r.Rejections.Any(x => x.Contains("blocklist", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(r => profile.QualityRank[r.QualityId])
                .ThenByDescending(r => r.CustomFormatScore)
                .ThenByDescending(r => r.Seeders)
                .FirstOrDefault()
                ?? throw new InvalidOperationException($"No seeded {profile.Name} release for {label} ({releases.Count} found)");
            LogBuffer.AddLog($"[Arr] Grabbing {best.Title} ({best.QualityName}, {best.Size / 1048576} MB, {best.Seeders} seeders)", LogLevel.Info);
            await arr.GrabAsync(best, ct).ConfigureAwait(false);
            title = best.Title;
            grabbedByUs = true;
            for (var i = 0; i < 60 && hash == null; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                hash = await arr.FindQueuedDownloadAsync(targetId, ct).ConfigureAwait(false);
            }

            if (hash == null)
            {
                throw new InvalidOperationException($"{arr.Name} grabbed {best.Title} but it never showed up in the queue");
            }
        }

        var qbit = GetQbit();
        IReadOnlyList<TorrentFile> files = [];
        for (var i = 0; i < 90 && files.Count == 0; i++)
        {
            files = await qbit.GetFilesAsync(hash, ct).ConfigureAwait(false);
            if (files.Count == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
        }

        var video = PickVideoFile(files, sonarr ? season : null, sonarr ? episode : null)
            ?? throw new InvalidOperationException($"No video file in torrent {hash}");
        await qbit.PrepareForStreamingAsync(hash, video.Index, files, grabbedByUs, ct).ConfigureAwait(false);
        _nudged[hash.ToLowerInvariant()] = DateTime.UtcNow;
        var torrent = await qbit.GetTorrentAsync(hash, ct).ConfigureAwait(false);
        var savePath = torrent?["save_path"]?.GetValue<string>() ?? throw new InvalidOperationException($"qBittorrent has no torrent {hash}");
        var pieceSize = await qbit.GetPieceSizeAsync(hash, ct).ConfigureAwait(false);
        if (pieceSize <= 0)
        {
            throw new InvalidOperationException($"Unknown piece size for {hash}");
        }

        var path = MapPath(Path.Combine(savePath, video.Name));
        LogBuffer.AddLog($"[Arr] Streaming {Path.GetFileName(path)} while downloading ({video.Size / 1048576} MB)", LogLevel.Info);
        return new ActiveDownload(hash.ToLowerInvariant(), path, video.Size, video.Offset, pieceSize, title);
    }

    private static TorrentFile? PickVideoFile(IReadOnlyList<TorrentFile> files, int? season, int? episode)
    {
        var videos = files.Where(f => VideoExtensions.Contains(Path.GetExtension(f.Name), StringComparer.OrdinalIgnoreCase)).ToList();
        if (season != null && episode != null && videos.Count > 1)
        {
            var pattern = new Regex(string.Create(CultureInfo.InvariantCulture, $@"S0*{season}E0*{episode}(?!\d)"), RegexOptions.IgnoreCase);
            var match = videos.Where(f => pattern.IsMatch(f.Name)).OrderByDescending(f => f.Size).FirstOrDefault();
            if (match != null)
            {
                return match;
            }
        }

        return videos.OrderByDescending(f => f.Size).FirstOrDefault();
    }

    private static string MapPath(string path)
    {
        var map = Config?.QbittorrentPathMap ?? string.Empty;
        var eq = map.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0)
        {
            return path;
        }

        var from = map[..eq].TrimEnd('/');
        var to = map[(eq + 1)..].TrimEnd('/');
        return path.StartsWith(from + "/", StringComparison.Ordinal) ? to + path[from.Length..] : path;
    }

    private static ArrClient CreateArr(bool sonarr)
    {
        var c = Config ?? throw new InvalidOperationException("Jellio is not configured");
        return sonarr ? new ArrClient(c.SonarrUrl, c.SonarrApiKey, true) : new ArrClient(c.RadarrUrl, c.RadarrApiKey, false);
    }

    private QbittorrentClient GetQbit()
    {
        var c = Config ?? throw new InvalidOperationException("Jellio is not configured");
        var key = $"{c.QbittorrentUrl}|{c.QbittorrentUsername}|{c.QbittorrentPassword}";
        if (_qbit == null || _qbitKey != key)
        {
            _qbit = new QbittorrentClient(c.QbittorrentUrl, c.QbittorrentUsername, c.QbittorrentPassword);
            _qbitKey = key;
        }

        return _qbit;
    }
}
