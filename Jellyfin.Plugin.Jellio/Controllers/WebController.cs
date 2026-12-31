using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Jellio.Arr;
using Jellyfin.Plugin.Jellio.Helpers;
using Jellyfin.Plugin.Jellio.Models;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto; // BaseItemDto
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
namespace Jellyfin.Plugin.Jellio.Controllers;

[ApiController]
[Route("jellio")]
public class WebController : ControllerBase
{
    private readonly IUserManager _userManager;
    private readonly IUserViewManager _userViewManager;
    private readonly IDtoService _dtoService;
    private readonly IServerApplicationHost _serverApplicationHost;
    private readonly IDeviceManager _deviceManager;
    private readonly ISessionManager _sessionManager;
    private readonly Assembly _executingAssembly = Assembly.GetExecutingAssembly();

    public WebController(
        IUserManager userManager,
        IUserViewManager userViewManager,
        IDtoService dtoService,
        IServerApplicationHost serverApplicationHost,
        IDeviceManager deviceManager,
        ISessionManager sessionManager
    )
    {
        _userManager = userManager;
        _userViewManager = userViewManager;
        _dtoService = dtoService;
        _serverApplicationHost = serverApplicationHost;
        _deviceManager = deviceManager;
        _sessionManager = sessionManager;
    }

    [HttpGet]
    [HttpGet("configure")]
    [HttpGet("{config?}/configure")]
    public IActionResult GetIndex(string? config = null)
    {
        const string ResourceName = "Jellyfin.Plugin.Jellio.Web.index.html";

        var resourceStream = _executingAssembly.GetManifestResourceStream(ResourceName);

        if (resourceStream == null)
        {
            return NotFound($"Resource {ResourceName} not found.");
        }

        return new FileStreamResult(resourceStream, "text/html");
    }

    [HttpGet("server-info")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetServerInfo()
    {
        // Try claims principal first (cookie/session auth)
        var userId = RequestHelpers.GetCurrentUserId(User);

        // Fallback: try token-based auth from headers
        if (userId == null)
        {
            var token = ExtractTokenFromHeaders(Request);
            if (!string.IsNullOrEmpty(token))
            {
                userId = RequestHelpers.GetUserIdByAuthToken(token!, _deviceManager, _sessionManager);
            }
        }

        if (userId == null || userId == Guid.Empty)
        {
            // LOG: No valid userId found in GetServerInfo (unauthorized request)
            return Unauthorized();
        }

        var friendlyName = _serverApplicationHost.FriendlyName;
        BaseItemDto[] libraries;
        try
        {
            libraries = LibraryHelper.GetUserLibraries(userId.Value, _userManager, _userViewManager, _dtoService);
        }
        catch (ArgumentException)
        {
            // LOG: Invalid userId (ArgumentException) in GetServerInfo
            return BadRequest(new { error = "Invalid user id." });
        }
        catch (Exception)
        {
            // LOG: Unexpected error in library enumeration in GetServerInfo
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Internal server error." });
        }

        if (libraries == null || libraries.Length == 0)
        {
            // LOG: No libraries found for user in GetServerInfo
            return NotFound(new { error = "No libraries found for user." });
        }

        // LOG: Successfully returned libraries for user in GetServerInfo
        return Ok(new { name = friendlyName, libraries });
    }

    [HttpGet("get-config")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetConfig()
    {
        // Require authentication
        var userId = RequestHelpers.GetCurrentUserId(User);
        if (userId == null)
        {
            var token = ExtractTokenFromHeaders(Request);
            if (!string.IsNullOrEmpty(token))
            {
                userId = RequestHelpers.GetUserIdByAuthToken(token!, _deviceManager, _sessionManager);
            }
        }

        if (userId == null || userId == Guid.Empty)
        {
            return Unauthorized();
        }

        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return Ok(new
            {
                jellyseerrEnabled = false,
                jellyseerrUrl = string.Empty,
                jellyseerrApiKey = string.Empty,
                publicBaseUrl = string.Empty,
                selectedLibraries = Array.Empty<string>()
            });
        }

        return Ok(new
        {
            jellyseerrEnabled = config.JellyseerrEnabled,
            jellyseerrUrl = config.JellyseerrUrl,
            jellyseerrApiKey = config.JellyseerrApiKey,
            publicBaseUrl = config.PublicBaseUrl,
            selectedLibraries = config.SelectedLibraries?.Select(g => g.ToString("N")).ToArray() ?? Array.Empty<string>(),
            isAdmin = IsAdmin(userId.Value),
        });
    }

    [HttpPost("save-config")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult SaveConfig([FromBody] SaveConfigRequest request)
    {
        // Require authentication
        var userId = RequestHelpers.GetCurrentUserId(User);
        if (userId == null)
        {
            var token = ExtractTokenFromHeaders(Request);
            if (!string.IsNullOrEmpty(token))
            {
                userId = RequestHelpers.GetUserIdByAuthToken(token!, _deviceManager, _sessionManager);
            }
        }

        if (userId == null || userId == Guid.Empty)
        {
            return Unauthorized();
        }

        if (!IsAdmin(userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only Jellyfin administrators can change Jellio settings." });
        }

        if (Plugin.Instance == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Plugin instance not available." });
        }

        var config = Plugin.Instance.Configuration;
        config.JellyseerrEnabled = request.JellyseerrEnabled;
        config.JellyseerrUrl = request.JellyseerrUrl ?? string.Empty;
        config.JellyseerrApiKey = request.JellyseerrApiKey ?? string.Empty;
        config.PublicBaseUrl = request.PublicBaseUrl ?? string.Empty;

        // Save selected libraries
        if (request.SelectedLibraries != null)
        {
            config.SelectedLibraries = request.SelectedLibraries
                .Where(id => Guid.TryParse(id, out _))
                .Select(id => Guid.Parse(id))
                .ToList();
        }
        else
        {
            config.SelectedLibraries = new List<Guid>();
        }

        Plugin.Instance.SaveConfiguration();

        return Ok(new { success = true });
    }

    private static string? ExtractTokenFromHeaders(HttpRequest request)
    {
        // Priority: X-Emby-Token
        if (request.Headers.TryGetValue("X-Emby-Token", out var embyToken) && !string.IsNullOrWhiteSpace(embyToken))
        {
            return embyToken.ToString();
        }

        // Try Authorization: MediaBrowser Token="..."
        if (request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var auth = authHeader.ToString();
            var token = ParseTokenFromMediaBrowserHeader(auth);
            if (!string.IsNullOrEmpty(token))
            {
                return token;
            }
        }

        // Try X-Emby-Authorization: MediaBrowser Client=..., Token="..."
        if (request.Headers.TryGetValue("X-Emby-Authorization", out var embyAuthHeader))
        {
            var token = ParseTokenFromMediaBrowserHeader(embyAuthHeader.ToString());
            if (!string.IsNullOrEmpty(token))
            {
                return token;
            }
        }

        return null;
    }

    private static string? ParseTokenFromMediaBrowserHeader(string headerValue)
    {
        // Expect formats like:
        // MediaBrowser Token="..."
        // MediaBrowser Client="...", Device="...", DeviceId="...", Version="...", Token="..."
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        if (!headerValue.StartsWith("MediaBrowser", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var idx = headerValue.IndexOf(' ', StringComparison.Ordinal);
        var paramPart = idx >= 0 ? headerValue[(idx + 1)..] : string.Empty;
        if (string.IsNullOrEmpty(paramPart))
        {
            return null;
        }

        // Split by commas, then by =, strip quotes
        var segments = paramPart.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            var kv = seg.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length != 2)
            {
                continue;
            }

            var key = kv[0].Trim();
            var val = kv[1].Trim().Trim('"');
            if (key.Equals("Token", StringComparison.OrdinalIgnoreCase))
            {
                return val;
            }
        }

        // Handle single-key format: Token="..." only (no comma)
        if (paramPart.StartsWith("Token=", StringComparison.OrdinalIgnoreCase))
        {
            return paramPart.Substring(6).Trim().Trim('"');
        }

        return null;
    }

    /// <summary>Returns the "play while downloading" settings (administrators only, secrets omitted).</summary>
    /// <returns>The settings.</returns>
    [HttpGet("arr-settings")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetArrSettings()
    {
        var userId = GetRequestUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        if (!IsAdmin(userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var c = Plugin.Instance?.Configuration;
        if (c == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError);
        }

        return Ok(new
        {
            enabled = c.ArrStreamingEnabled,
            radarrUrl = c.RadarrUrl,
            hasRadarrApiKey = !string.IsNullOrEmpty(c.RadarrApiKey),
            radarrRootFolder = c.RadarrRootFolder,
            sonarrUrl = c.SonarrUrl,
            hasSonarrApiKey = !string.IsNullOrEmpty(c.SonarrApiKey),
            sonarrRootFolder = c.SonarrRootFolder,
            sonarrAnimeRootFolder = c.SonarrAnimeRootFolder,
            qbittorrentUrl = c.QbittorrentUrl,
            qbittorrentUsername = c.QbittorrentUsername,
            hasQbittorrentPassword = !string.IsNullOrEmpty(c.QbittorrentPassword),
            qbittorrentPathMap = c.QbittorrentPathMap,
            profiles = c.ArrProfiles ?? new List<string>(),
        });
    }

    /// <summary>Saves the "play while downloading" settings (administrators only).</summary>
    /// <param name="request">The settings; empty secrets keep the saved values.</param>
    /// <returns>Success.</returns>
    [HttpPost("arr-settings")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult SaveArrSettings([FromBody] ArrSettingsRequest request)
    {
        var userId = GetRequestUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        if (!IsAdmin(userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (Plugin.Instance == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError);
        }

        var c = Plugin.Instance.Configuration;
        c.ArrStreamingEnabled = request.Enabled;
        c.RadarrUrl = Trim(request.RadarrUrl);
        c.RadarrRootFolder = Trim(request.RadarrRootFolder);
        c.SonarrUrl = Trim(request.SonarrUrl);
        c.SonarrRootFolder = Trim(request.SonarrRootFolder);
        c.SonarrAnimeRootFolder = Trim(request.SonarrAnimeRootFolder);
        c.QbittorrentUrl = Trim(request.QbittorrentUrl);
        c.QbittorrentUsername = request.QbittorrentUsername?.Trim() ?? string.Empty;
        c.QbittorrentPathMap = request.QbittorrentPathMap?.Trim() ?? string.Empty;
        c.ArrProfiles = request.Profiles?.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList() ?? new List<string>();
        if (!string.IsNullOrWhiteSpace(request.RadarrApiKey))
        {
            c.RadarrApiKey = request.RadarrApiKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.SonarrApiKey))
        {
            c.SonarrApiKey = request.SonarrApiKey.Trim();
        }

        if (!string.IsNullOrEmpty(request.QbittorrentPassword))
        {
            c.QbittorrentPassword = request.QbittorrentPassword;
        }

        Plugin.Instance.SaveConfiguration();
        LogBuffer.AddLog("[Arr] Settings saved from the settings page", LogLevel.Info);
        return Ok(new { success = true });
    }

    /// <summary>
    /// Tests the Radarr, Sonarr and qBittorrent connections and lists their root folders and quality
    /// profiles (administrators only). Empty secrets fall back to the saved values.
    /// </summary>
    /// <param name="request">The settings to test.</param>
    /// <returns>Per-service results.</returns>
    [HttpPost("arr-settings/test")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<IActionResult> TestArrSettings([FromBody] ArrSettingsRequest request)
    {
        var userId = GetRequestUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        if (!IsAdmin(userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var c = Plugin.Instance?.Configuration;
        var ct = HttpContext.RequestAborted;

        async Task<object> TestArr(string? url, string? key, string savedKey, bool sonarr)
        {
            var apiKey = string.IsNullOrWhiteSpace(key) ? savedKey : key.Trim();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
            {
                return new { ok = false, error = "URL and API key are required", rootFolders = Array.Empty<string>(), profiles = Array.Empty<string>() };
            }

            try
            {
                var client = new ArrClient(Trim(url), apiKey, sonarr);
                var roots = await client.GetRootFoldersAsync(ct).ConfigureAwait(false);
                var profiles = await client.GetProfilesAsync(ct).ConfigureAwait(false);
                return new { ok = true, error = (string?)null, rootFolders = roots, profiles = profiles.Select(p => p.Name).ToList() };
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException or System.Text.Json.JsonException)
            {
                return new { ok = false, error = ex.Message, rootFolders = Array.Empty<string>(), profiles = Array.Empty<string>() };
            }
        }

        var radarr = await TestArr(request.RadarrUrl, request.RadarrApiKey, c?.RadarrApiKey ?? string.Empty, false).ConfigureAwait(false);
        var sonarr = await TestArr(request.SonarrUrl, request.SonarrApiKey, c?.SonarrApiKey ?? string.Empty, true).ConfigureAwait(false);

        object qbit;
        var password = string.IsNullOrEmpty(request.QbittorrentPassword) ? c?.QbittorrentPassword ?? string.Empty : request.QbittorrentPassword;
        if (string.IsNullOrWhiteSpace(request.QbittorrentUrl))
        {
            qbit = new { ok = false, error = "URL is required" };
        }
        else
        {
            try
            {
                await new QbittorrentClient(Trim(request.QbittorrentUrl), request.QbittorrentUsername?.Trim() ?? string.Empty, password).TestLoginAsync(ct).ConfigureAwait(false);
                qbit = new { ok = true, error = (string?)null };
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or UriFormatException)
            {
                qbit = new { ok = false, error = ex.Message };
            }
        }

        return Ok(new { radarr, sonarr, qbittorrent = qbit });
    }

    private Guid? GetRequestUserId()
    {
        var userId = RequestHelpers.GetCurrentUserId(User);
        if (userId == null)
        {
            var token = ExtractTokenFromHeaders(Request);
            if (!string.IsNullOrEmpty(token))
            {
                userId = RequestHelpers.GetUserIdByAuthToken(token!, _deviceManager, _sessionManager);
            }
        }

        return userId == null || userId == Guid.Empty ? null : userId;
    }

    private bool IsAdmin(Guid userId) =>
        _userManager.GetUserById(userId)?.HasPermission(PermissionKind.IsAdministrator) == true;

    private static string Trim(string? url) => url?.Trim().TrimEnd('/') ?? string.Empty;

    [HttpGet("logs")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult GetLogs([FromQuery] int? limit = 100)
    {
        // Require authentication
        var userId = RequestHelpers.GetCurrentUserId(User);
        if (userId == null)
        {
            var token = ExtractTokenFromHeaders(Request);
            if (!string.IsNullOrEmpty(token))
            {
                userId = RequestHelpers.GetUserIdByAuthToken(token!, _deviceManager, _sessionManager);
            }
        }

        if (userId == null || userId == Guid.Empty)
        {
            return Unauthorized();
        }

        var logs = LogBuffer.GetLogs(limit ?? 100);
        var logDtos = logs.Select(log => new
        {
            timestamp = log.Timestamp.ToString("o"), // ISO 8601 format
            message = log.Message,
            level = log.Level.ToString()
        }).ToList();
        return Ok(new { logs = logDtos });
    }

    [HttpPost("logs/clear")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult ClearLogs()
    {
        // Require authentication
        var userId = RequestHelpers.GetCurrentUserId(User);
        if (userId == null)
        {
            var token = ExtractTokenFromHeaders(Request);
            if (!string.IsNullOrEmpty(token))
            {
                userId = RequestHelpers.GetUserIdByAuthToken(token!, _deviceManager, _sessionManager);
            }
        }

        if (userId == null || userId == Guid.Empty)
        {
            return Unauthorized();
        }

        LogBuffer.Clear();
        return Ok(new { success = true });
    }
}
