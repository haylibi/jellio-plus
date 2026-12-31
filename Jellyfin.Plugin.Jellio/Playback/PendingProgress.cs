using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Jellio.Helpers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Jellio.Playback;

/// <summary>Watch progress of a title streamed before it existed in Jellyfin.</summary>
internal sealed class PendingEntry
{
    public Guid UserId { get; set; }

    public string ImdbId { get; set; } = string.Empty;

    public bool Series { get; set; }

    public int Season { get; set; }

    public int Episode { get; set; }

    public string Title { get; set; } = string.Empty;

    public double Fraction { get; set; }

    public DateTime LastPlayedUtc { get; set; }
}

/// <summary>
/// Remembers how far Radarr/Sonarr streams were watched and, once the title is imported into
/// Jellyfin, writes that as the resume point or played state of the new item.
/// </summary>
public sealed class PendingProgress : IHostedService, IDisposable
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private static readonly long ReadAheadTicks = TimeSpan.FromSeconds(30).Ticks;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ConcurrentDictionary<string, PendingEntry> _entries = new();
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly SemaphoreSlim _sweepLock = new(1, 1);
    private readonly object _saveLock = new();
    private Timer? _timer;
    private int _dirty;

    /// <summary>
    /// Initializes a new instance of the <see cref="PendingProgress"/> class.
    /// </summary>
    /// <param name="libraryManager">Jellyfin library manager.</param>
    /// <param name="userManager">Jellyfin user manager.</param>
    /// <param name="userDataManager">Jellyfin user data manager.</param>
    public PendingProgress(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
    }

    private static string? StorePath => Plugin.Instance == null ? null : Path.Combine(Plugin.Instance.DataFolderPath, "pending-progress.json");

    /// <summary>Records the latest watched position of a stream.</summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <param name="imdbId">IMDb id of the movie or series.</param>
    /// <param name="series">Whether this is an episode.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="title">Title for logs.</param>
    /// <param name="fraction">Position as a fraction of the file.</param>
    internal void Report(Guid userId, string imdbId, bool series, int season, int episode, string title, double fraction)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{userId:N}:{imdbId}:{season}:{episode}");
        var entry = _entries.GetOrAdd(key, _ => new PendingEntry { UserId = userId, ImdbId = imdbId, Series = series, Season = season, Episode = episode, Title = title });
        lock (entry)
        {
            entry.Fraction = Math.Clamp(fraction, 0, 1);
            entry.LastPlayedUtc = DateTime.UtcNow;
        }

        Interlocked.Exchange(ref _dirty, 1);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Load();
        _libraryManager.ItemAdded += OnItemAdded;
        _timer = new Timer(_ => _ = SweepAsync(), null, TimeSpan.FromSeconds(30), SweepInterval);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        Save();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer?.Dispose();
        _sweepLock.Dispose();
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (!_entries.IsEmpty && e.Item is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode)
        {
            _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => SweepAsync(), TaskScheduler.Default);
        }
    }

    private async Task SweepAsync()
    {
        if (!await _sweepLock.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            foreach (var (key, entry) in _entries)
            {
                try
                {
                    if (DateTime.UtcNow - entry.LastPlayedUtc > MaxAge || Apply(entry))
                    {
                        _entries.TryRemove(key, out _);
                        Interlocked.Exchange(ref _dirty, 1);
                    }
                }
                catch (Exception ex)
                {
                    LogBuffer.AddLog($"[Pending] Could not apply progress for {entry.Title}: {ex.Message}", LogLevel.Warning);
                }
            }

            if (Interlocked.Exchange(ref _dirty, 0) == 1)
            {
                Save();
            }
        }
        finally
        {
            _sweepLock.Release();
        }
    }

    private bool Apply(PendingEntry entry)
    {
        var user = _userManager.GetUserById(entry.UserId);
        if (user == null)
        {
            return true;
        }

        var item = FindItem(user, entry);
        if (item == null || (item.RunTimeTicks ?? 0) <= 0)
        {
            return false;
        }

        double fraction;
        DateTime lastPlayed;
        lock (entry)
        {
            fraction = entry.Fraction;
            lastPlayed = entry.LastPlayedUtc;
        }

        var runtime = item.RunTimeTicks!.Value;
        var ticks = fraction >= 0.99 ? runtime : Math.Clamp((long)(fraction * runtime) - ReadAheadTicks, 0, runtime);
        var data = _userDataManager.GetUserData(user, item);
        if (data == null || data.Played)
        {
            LogBuffer.AddLog($"[Pending] {item.Name} is already played in Jellyfin, dropping Stremio progress", LogLevel.Info);
            return true;
        }

        if (_userDataManager.UpdatePlayState(item, data, ticks) || data.Played)
        {
            data.Played = true;
            data.PlayCount++;
        }

        data.LastPlayedDate = lastPlayed;
        _userDataManager.SaveUserData(user, item, data, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
        LogBuffer.AddLog(
            $"[Pending] Applied Stremio progress to {item.Name}: {(data.Played ? "played" : TimeSpan.FromTicks(ticks).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture))}",
            LogLevel.Info);
        return true;
    }

    private BaseItem? FindItem(Jellyfin.Database.Implementations.Entities.User user, PendingEntry entry)
    {
        var ids = new Dictionary<string, string> { ["Imdb"] = entry.ImdbId };
        if (!entry.Series)
        {
            return _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = [BaseItemKind.Movie], HasAnyProviderId = ids }).FirstOrDefault();
        }

        var series = _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = [BaseItemKind.Series], HasAnyProviderId = ids });
        if (series.Count == 0)
        {
            return null;
        }

        return _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = series.Select(s => s.Id).ToArray(),
            ParentIndexNumber = entry.Season,
            IndexNumber = entry.Episode,
        }).FirstOrDefault();
    }

    private void Load()
    {
        var path = StorePath;
        if (path == null || !File.Exists(path))
        {
            return;
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<PendingEntry>>(File.ReadAllText(path)) ?? [];
            foreach (var e in list)
            {
                _entries[string.Create(CultureInfo.InvariantCulture, $"{e.UserId:N}:{e.ImdbId}:{e.Season}:{e.Episode}")] = e;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            LogBuffer.AddLog($"[Pending] Could not read {path}: {ex.Message}", LogLevel.Warning);
        }
    }

    private void Save()
    {
        var path = StorePath;
        if (path == null)
        {
            return;
        }

        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_entries.Values.ToList(), JsonOptions));
                File.Move(tmp, path, true);
            }
            catch (IOException ex)
            {
                LogBuffer.AddLog($"[Pending] Could not write {path}: {ex.Message}", LogLevel.Warning);
            }
        }
    }
}
