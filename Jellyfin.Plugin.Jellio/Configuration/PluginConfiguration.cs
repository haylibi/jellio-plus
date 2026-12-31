using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Jellio.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    public bool JellyseerrEnabled { get; set; } = false;
    public string JellyseerrUrl { get; set; } = string.Empty;
    public string JellyseerrApiKey { get; set; } = string.Empty;
    public string PublicBaseUrl { get; set; } = string.Empty;
    public List<Guid> SelectedLibraries { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether "play while downloading" streams via Radarr/Sonarr are offered.</summary>
    public bool ArrStreamingEnabled { get; set; } = false;

    /// <summary>Gets or sets the Radarr base URL including any URL base, e.g. http://radarr:7878/radarr.</summary>
    public string RadarrUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the Radarr API key.</summary>
    public string RadarrApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the Sonarr base URL including any URL base, e.g. http://sonarr:8989/sonarr.</summary>
    public string SonarrUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the Sonarr API key.</summary>
    public string SonarrApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the qBittorrent Web UI URL, e.g. http://gluetun:8080.</summary>
    public string QbittorrentUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the qBittorrent Web UI user name.</summary>
    public string QbittorrentUsername { get; set; } = string.Empty;

    /// <summary>Gets or sets the qBittorrent Web UI password.</summary>
    public string QbittorrentPassword { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional "qbittorrent-path=jellyfin-path" prefix mapping for download paths.</summary>
    public string QbittorrentPathMap { get; set; } = string.Empty;

    /// <summary>Gets or sets the quality profile names offered as streams; empty offers all.</summary>
    public List<string> ArrProfiles { get; set; } = new();

    /// <summary>Gets or sets the Radarr root folder for movies Jellio adds; empty picks a folder containing "movie".</summary>
    public string RadarrRootFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets the Sonarr root folder for regular series Jellio adds; empty picks a folder containing "series".</summary>
    public string SonarrRootFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets the Sonarr root folder for anime Jellio adds; empty picks a folder containing "anime".</summary>
    public string SonarrAnimeRootFolder { get; set; } = string.Empty;
}
