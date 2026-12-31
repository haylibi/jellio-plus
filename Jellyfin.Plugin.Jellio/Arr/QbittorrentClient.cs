using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Jellio.Arr;

/// <summary>A file inside a torrent.</summary>
/// <param name="Index">File index.</param>
/// <param name="Name">Relative path inside the save path.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Offset">Byte offset of the file within the torrent.</param>
internal sealed record TorrentFile(int Index, string Name, long Size, long Offset);

/// <summary>Minimal qBittorrent Web API v2 client with cookie login.</summary>
internal sealed class QbittorrentClient
{
    private readonly string _baseUrl;
    private readonly string _username;
    private readonly string _password;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private bool _loggedIn;

    public QbittorrentClient(string baseUrl, string username, string password)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _username = username;
        _password = password;
        _http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Referrer = new Uri(_baseUrl + "/");
        _http.DefaultRequestHeaders.Add("Origin", _baseUrl);
    }

    public async Task<JsonObject?> GetTorrentAsync(string hash, CancellationToken ct)
    {
        var arr = await GetAsync($"torrents/info?hashes={hash.ToLowerInvariant()}", ct).ConfigureAwait(false) as JsonArray;
        return arr?.FirstOrDefault() as JsonObject;
    }

    public async Task<long> GetPieceSizeAsync(string hash, CancellationToken ct)
    {
        var props = await GetAsync($"torrents/properties?hash={hash.ToLowerInvariant()}", ct).ConfigureAwait(false) as JsonObject;
        return props?["piece_size"]?.GetValue<long>() ?? 0;
    }

    public async Task<IReadOnlyList<TorrentFile>> GetFilesAsync(string hash, CancellationToken ct)
    {
        var arr = await GetAsync($"torrents/files?hash={hash.ToLowerInvariant()}", ct).ConfigureAwait(false) as JsonArray ?? [];
        var files = arr.OfType<JsonObject>()
            .Select((f, i) => (Index: f["index"]?.GetValue<int>() ?? i, Name: f["name"]!.GetValue<string>(), Size: f["size"]!.GetValue<long>()))
            .OrderBy(f => f.Index)
            .ToList();
        var result = new List<TorrentFile>();
        long offset = 0;
        foreach (var f in files)
        {
            result.Add(new TorrentFile(f.Index, f.Name, f.Size, offset));
            offset += f.Size;
        }

        return result;
    }

    public async Task<byte[]> GetPieceStatesAsync(string hash, CancellationToken ct)
    {
        var arr = await GetAsync($"torrents/pieceStates?hash={hash.ToLowerInvariant()}", ct).ConfigureAwait(false) as JsonArray ?? [];
        return arr.Select(x => (byte)(x?.GetValue<int>() ?? 0)).ToArray();
    }

    /// <summary>
    /// Turns on sequential download and first/last piece priority. Other files are skipped when
    /// <paramref name="skipOthers"/> is set, otherwise the streamed file just gets maximum priority.
    /// </summary>
    public async Task PrepareForStreamingAsync(string hash, int keepFileIndex, IReadOnlyList<TorrentFile> files, bool skipOthers, CancellationToken ct)
    {
        var t = await GetTorrentAsync(hash, ct).ConfigureAwait(false);
        var h = hash.ToLowerInvariant();
        var changed = false;
        if (t?["seq_dl"]?.GetValue<bool>() != true)
        {
            await PostAsync("torrents/toggleSequentialDownload", new() { ["hashes"] = h }, ct).ConfigureAwait(false);
            changed = true;
        }

        if (t?["f_l_piece_prio"]?.GetValue<bool>() != true)
        {
            await PostAsync("torrents/toggleFirstLastPiecePrio", new() { ["hashes"] = h }, ct).ConfigureAwait(false);
            changed = true;
        }

        if (!skipOthers)
        {
            await PostAsync("torrents/filePrio", new() { ["hash"] = h, ["id"] = keepFileIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), ["priority"] = "7" }, ct).ConfigureAwait(false);
            if (changed && (t?["progress"]?.GetValue<double>() ?? 0) > 0)
            {
                await RestartAsync(h, ct).ConfigureAwait(false);
            }

            return;
        }

        var skip = files.Where(f => f.Index != keepFileIndex).Select(f => f.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        if (skip.Count > 0)
        {
            await PostAsync("torrents/filePrio", new() { ["hash"] = h, ["id"] = string.Join('|', skip), ["priority"] = "0" }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops and starts a torrent so piece requests already handed to slow peers are dropped and
    /// re-issued in the current (sequential) order.
    /// </summary>
    public async Task RestartAsync(string hash, CancellationToken ct)
    {
        var h = hash.ToLowerInvariant();
        try
        {
            await PostAsync("torrents/stop", new() { ["hashes"] = h }, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            await PostAsync("torrents/start", new() { ["hashes"] = h }, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            await PostAsync("torrents/pause", new() { ["hashes"] = h }, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            await PostAsync("torrents/resume", new() { ["hashes"] = h }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Logs in, throwing when the URL or credentials are wrong.</summary>
    public Task TestLoginAsync(CancellationToken ct) => EnsureLoginAsync(ct, true);

    private async Task EnsureLoginAsync(CancellationToken ct, bool force = false)
    {
        if (_loggedIn && !force)
        {
            return;
        }

        await _loginLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loggedIn && !force)
            {
                return;
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = _username, ["password"] = _password });
            using var resp = await _http.PostAsync(_baseUrl + "/api/v2/auth/login", content, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || !text.StartsWith("Ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new HttpRequestException($"qBittorrent login failed: {(int)resp.StatusCode} {text}");
            }

            _loggedIn = true;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private async Task<JsonNode?> GetAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await EnsureLoginAsync(ct, attempt > 0).ConfigureAwait(false);
            using var resp = await _http.GetAsync(_baseUrl + "/api/v2/" + path, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Forbidden && attempt == 0)
            {
                continue;
            }

            resp.EnsureSuccessStatusCode();
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
    }

    private async Task PostAsync(string path, Dictionary<string, string> form, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await EnsureLoginAsync(ct, attempt > 0).ConfigureAwait(false);
            using var content = new FormUrlEncodedContent(form);
            using var resp = await _http.PostAsync(_baseUrl + "/api/v2/" + path, content, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Forbidden && attempt == 0)
            {
                continue;
            }

            resp.EnsureSuccessStatusCode();
            return;
        }
    }
}
