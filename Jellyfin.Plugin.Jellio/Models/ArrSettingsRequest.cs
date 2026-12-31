using System.Collections.Generic;

namespace Jellyfin.Plugin.Jellio.Models;

/// <summary>"Play while downloading" settings sent by the settings page. Empty secrets keep the saved value.</summary>
public class ArrSettingsRequest
{
    /// <summary>Gets or sets a value indicating whether Radarr/Sonarr streams are offered.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the Radarr URL.</summary>
    public string? RadarrUrl { get; set; }

    /// <summary>Gets or sets the Radarr API key; empty keeps the saved key.</summary>
    public string? RadarrApiKey { get; set; }

    /// <summary>Gets or sets the Radarr root folder for new movies.</summary>
    public string? RadarrRootFolder { get; set; }

    /// <summary>Gets or sets the Sonarr URL.</summary>
    public string? SonarrUrl { get; set; }

    /// <summary>Gets or sets the Sonarr API key; empty keeps the saved key.</summary>
    public string? SonarrApiKey { get; set; }

    /// <summary>Gets or sets the Sonarr root folder for new series.</summary>
    public string? SonarrRootFolder { get; set; }

    /// <summary>Gets or sets the Sonarr root folder for new anime.</summary>
    public string? SonarrAnimeRootFolder { get; set; }

    /// <summary>Gets or sets the qBittorrent WebUI URL.</summary>
    public string? QbittorrentUrl { get; set; }

    /// <summary>Gets or sets the qBittorrent username.</summary>
    public string? QbittorrentUsername { get; set; }

    /// <summary>Gets or sets the qBittorrent password; empty keeps the saved password.</summary>
    public string? QbittorrentPassword { get; set; }

    /// <summary>Gets or sets the qBittorrent path map ("qbitPath=jellyfinPath").</summary>
    public string? QbittorrentPathMap { get; set; }

    /// <summary>Gets or sets the quality profile names offered as streams; empty offers all.</summary>
    public List<string>? Profiles { get; set; }
}
