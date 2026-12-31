using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellio.Arr;
using Jellyfin.Plugin.Jellio.Helpers;
using Jellyfin.Plugin.Jellio.Models;
using Jellyfin.Plugin.Jellio.Playback;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;

namespace Jellyfin.Plugin.Jellio.Controllers;

/// <summary>
/// "Play while downloading": grabs a release through Radarr/Sonarr for the chosen quality profile
/// and streams the file from qBittorrent as it downloads.
/// </summary>
[ApiController]
[ConfigAuthorize]
[Route("jellio/{config}/arr")]
public class ArrController : ControllerBase
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private readonly ArrStreamManager _manager;
    private readonly PendingProgress _pending;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArrController"/> class.
    /// </summary>
    /// <param name="manager">Arr stream manager.</param>
    /// <param name="pending">Pending progress store.</param>
    public ArrController(ArrStreamManager manager, PendingProgress pending)
    {
        _manager = manager;
        _pending = pending;
    }

    /// <summary>Streams a movie grabbed through Radarr.</summary>
    /// <param name="config">Addon configuration.</param>
    /// <param name="imdbId">IMDb id without the tt prefix.</param>
    /// <param name="profileId">Radarr quality profile id.</param>
    /// <param name="fileName">Ignored file name for players.</param>
    /// <returns>The growing file.</returns>
    [HttpGet("movie/tt{imdbId}/{profileId:int}/{fileName}")]
    [HttpHead("movie/tt{imdbId}/{profileId:int}/{fileName}")]
    public Task<IActionResult> Movie([ConfigFromBase64Json] ConfigModel config, string imdbId, int profileId, string fileName) =>
        Serve(false, imdbId, 0, 0, profileId);

    /// <summary>Streams an episode grabbed through Sonarr.</summary>
    /// <param name="config">Addon configuration.</param>
    /// <param name="imdbId">Series IMDb id without the tt prefix.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="profileId">Sonarr quality profile id.</param>
    /// <param name="fileName">Ignored file name for players.</param>
    /// <returns>The growing file.</returns>
    [HttpGet("series/tt{imdbId}/{season:int}/{episode:int}/{profileId:int}/{fileName}")]
    [HttpHead("series/tt{imdbId}/{season:int}/{episode:int}/{profileId:int}/{fileName}")]
    public Task<IActionResult> Episode([ConfigFromBase64Json] ConfigModel config, string imdbId, int season, int episode, int profileId, string fileName) =>
        Serve(true, imdbId, season, episode, profileId);

    private async Task<IActionResult> Serve(bool sonarr, string imdbId, int season, int episode, int profileId)
    {
        if (!ArrStreamManager.IsEnabled(sonarr) || !System.Text.RegularExpressions.Regex.IsMatch(imdbId, "^[0-9]{5,10}$"))
        {
            return NotFound();
        }

        ActiveDownload download;
        try
        {
            download = await _manager.GetOrStartAsync(sonarr, "tt" + imdbId, season, episode, profileId).WaitAsync(TimeSpan.FromMinutes(5), HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            LogBuffer.AddLog($"[Arr] Could not start tt{imdbId}: {ex.Message}", LogLevel.Warning);
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }

        if (!ContentTypes.TryGetContentType(download.Path, out var contentType))
        {
            contentType = Path.GetExtension(download.Path).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ? "video/x-matroska" : "application/octet-stream";
        }

        Stream body = new GrowingFileStream(_manager, download);
        if (HttpMethods.IsGet(Request.Method) && HttpContext.Items["JellioUserId"] is Guid userId)
        {
            var imdb = "tt" + imdbId;
            body = new PendingTrackingStream(body, f => _pending.Report(userId, imdb, sonarr, season, episode, download.Title, f));
        }

        return File(body, contentType, enableRangeProcessing: true);
    }
}
