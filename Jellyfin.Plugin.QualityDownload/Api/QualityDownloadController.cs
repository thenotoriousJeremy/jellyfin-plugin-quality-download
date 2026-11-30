using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.QualityDownload.Api;

/// <summary>Endpoints for the Quality Download page.</summary>
[ApiController]
[Route("QualityDownload")]
public class QualityDownloadController : ControllerBase
{
    private static readonly Regex TokenInHeader = new("Token=\"([^\"]+)\"", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly DownloadJobManager _jobs;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;

    public QualityDownloadController(DownloadJobManager jobs, IUserManager userManager, ILibraryManager libraryManager)
    {
        _jobs = jobs;
        _userManager = userManager;
        _libraryManager = libraryManager;
    }

    /// <summary>The download page. It signs in with the Jellyfin web app's saved login (same site).</summary>
    [HttpGet("Page")]
    [AllowAnonymous]
    public ActionResult Page() => Resource("page.html", "text/html; charset=utf-8");

    /// <summary>Swaps in (or adds) the download button on item pages in the Jellyfin web app.</summary>
    [HttpGet("inject.js")]
    [AllowAnonymous]
    public ActionResult Inject() => Resource("inject.js", "text/javascript; charset=utf-8");

    /// <summary>What the web app needs to know.</summary>
    [HttpGet("Settings")]
    [Authorize]
    public ActionResult Settings()
    {
        var c = DownloadJobManager.Config;
        return Ok(new { replaceDownloadButton = c.ReplaceDownloadButton, keepHours = c.KeepHours, separateSrt = c.DefaultSeparateSrt });
    }

    /// <summary>
    /// The resolutions an item can be downloaded at, with sizes and this person's conversion of each.
    /// Everything else (audio, subtitles, file type, bitrate) comes from the plugin settings.
    /// </summary>
    [HttpGet("Options/{itemId}")]
    [Authorize]
    public ActionResult Options([FromRoute] Guid itemId)
    {
        var user = CurrentUser();
        if (user == null)
        {
            return Unauthorized();
        }

        var item = _libraryManager.GetItemById<BaseItem>(itemId, user);
        if (item is not Video)
        {
            return NotFound(new { error = "That item isn't a movie or episode you can access." });
        }

        var (w, h) = SourceSize(item);
        var canConvert = user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding);
        return Ok(new
        {
            itemId = item.Id.ToString("N"),
            name = DownloadJobManager.DisplayName(item),
            sourceWidth = w,
            sourceHeight = h,
            originalBytes = item.Size ?? 0,
            canDownload = user.HasPermission(PermissionKind.EnableContentDownloading),
            canConvert,
            qualities = !canConvert ? null : DownloadJobManager.Config.Qualities().Where(q => w > q.Width || h > q.Height).Select(q =>
            {
                var o = OptionsFor(user, item, q.Height);
                return new
                {
                    height = q.Height,
                    label = q.Label,
                    estimatedBytes = DownloadJobManager.EstimateBytes(q, o, item),
                    job = Describe(_jobs.Get(DownloadJobManager.KeyFor(item.Id, o))),
                };
            }),
        });
    }

    /// <summary>Start converting an item at a resolution, or join the same conversion someone else already started.</summary>
    [HttpPost("Jobs")]
    [Authorize]
    public ActionResult Start([FromBody] StartRequest request)
    {
        var user = CurrentUser();
        if (user == null)
        {
            return Unauthorized();
        }

        if (!user.HasPermission(PermissionKind.EnableContentDownloading))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Your account isn't allowed to download. Ask the server admin." });
        }

        if (!user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Your account isn't allowed to convert video. Ask the server admin." });
        }

        var height = request?.Height ?? request?.Options?.Height ?? 0;
        var quality = DownloadJobManager.Config.Qualities().FirstOrDefault(q => q.Height == height);
        var item = request == null ? null : _libraryManager.GetItemById<BaseItem>(request.ItemId, user);
        if (quality == null || item is not Video)
        {
            return BadRequest(new { error = "Pick a movie or episode and one of the offered resolutions." });
        }

        var (w, h) = SourceSize(item);
        if (w <= quality.Width && h <= quality.Height)
        {
            return BadRequest(new { error = $"This video is already {h}p or smaller; download the original instead." });
        }

        var token = RequestToken();
        if (string.IsNullOrEmpty(token))
        {
            return Unauthorized();
        }

        var (_, subLang) = Languages(user);
        return Ok(Describe(_jobs.Start(item, quality, OptionsFor(user, item, quality.Height), user.Id, token, subLang)));
    }

    private JobOptions OptionsFor(User user, BaseItem item, int height)
    {
        var (audioLang, subLang) = Languages(user);
        return JobOptions.For(item, height, audioLang, subLang, DownloadJobManager.Config, _jobs.HevcAllowed);
    }

    /// <summary>The signed-in user's conversions (all of them for admins).</summary>
    [HttpGet("Jobs")]
    [Authorize]
    public ActionResult List()
    {
        var user = CurrentUser();
        return user == null ? Unauthorized() : Ok(_jobs.JobsFor(user.Id, IsAdmin(user)).Select(Describe));
    }

    /// <summary>Download a finished conversion.</summary>
    [HttpGet("Jobs/{key}/File")]
    [Authorize]
    public ActionResult File([FromRoute] string key)
    {
        var user = CurrentUser();
        var job = _jobs.Get(key ?? string.Empty);
        if (user == null || job == null || (!job.UserIds.Contains(user.Id) && !IsAdmin(user)) || job.State != "ready")
        {
            return NotFound();
        }

        if (!user.HasPermission(PermissionKind.EnableContentDownloading))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var path = _jobs.FilePath(job);
        return System.IO.File.Exists(path)
            ? PhysicalFile(path, job.Options.Container == "mkv" ? "video/x-matroska" : "video/mp4", job.FileName, enableRangeProcessing: true)
            : NotFound();
    }

    /// <summary>
    /// A text subtitle track as a separate .srt file, named to match a download (or the item) so players like VLC
    /// load it automatically when both files are in the same folder.
    /// </summary>
    [HttpGet("Items/{itemId}/Subtitles/{trackId}")]
    [Authorize]
    public async Task<ActionResult> Srt([FromRoute] Guid itemId, [FromRoute] int trackId, [FromQuery] string job, CancellationToken ct)
    {
        var user = CurrentUser();
        if (user == null)
        {
            return Unauthorized();
        }

        if (!user.HasPermission(PermissionKind.EnableContentDownloading) || !DownloadJobManager.Config.DefaultSeparateSrt)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var item = _libraryManager.GetItemById<BaseItem>(itemId, user);
        var track = item == null ? null : Tracks.Subtitles(item).FirstOrDefault(t => t.Id == trackId && t.IsText);
        if (track == null)
        {
            return NotFound();
        }

        byte[] data;
        try
        {
            data = await _jobs.ExtractSrtAsync(item.Path, track, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "That subtitle track couldn't be read." });
        }

        var baseName = _jobs.Get(job ?? string.Empty) is { } j
            ? Path.GetFileNameWithoutExtension(j.FileName)
            : DownloadJobManager.SafeFileName(DownloadJobManager.DisplayName(item));
        var lang = string.IsNullOrWhiteSpace(track.Language) ? "und" : track.Language;
        var name = $"{baseName}.{lang}{(track.IsForced ? ".forced" : string.Empty)}.srt";
        return File(data, "application/x-subrip", name);
    }

    /// <summary>Cancel a conversion or delete a finished one (for this user; files go once nobody wants them).</summary>
    [HttpDelete("Jobs/{key}")]
    [Authorize]
    public ActionResult Remove([FromRoute] string key)
    {
        var user = CurrentUser();
        var job = _jobs.Get(key ?? string.Empty);
        if (user == null || job == null || (!job.UserIds.Contains(user.Id) && !IsAdmin(user)))
        {
            return NotFound();
        }

        _jobs.Remove(job, user.Id, IsAdmin(user) && !job.UserIds.Contains(user.Id));
        return NoContent();
    }

    private object Describe(DownloadJob job) => job == null ? null : new
    {
        key = job.Key,
        itemId = job.ItemId.ToString("N"),
        name = job.Name,
        height = job.Options.Height,
        summary = job.Summary,
        container = job.Options.Container,
        fileName = job.FileName,
        state = job.State,
        percent = Math.Round(job.Percent, 1),
        queuePosition = _jobs.QueuePosition(job),
        error = job.Error,
        sizeBytes = job.SizeBytes,
        estimatedBytes = job.EstimatedBytes,
        subtitles = job.Subtitles,
        textTracks = job.TextTracks,
        createdUtc = job.CreatedUtc,
        readyUtc = job.ReadyUtc,
        expiresUtc = job.ReadyUtc?.AddHours(DownloadJobManager.Config.KeepHours),
    };

    private User CurrentUser()
    {
        // Jellyfin's authentication puts the user's id in this claim ("Jellyfin-UserId").
        var claim = User.FindFirst("Jellyfin-UserId")?.Value;
        return Guid.TryParse(claim, out var id) && id != Guid.Empty ? _userManager.GetUserById(id) : null;
    }

    private static bool IsAdmin(User user) => user.HasPermission(PermissionKind.IsAdministrator);

    /// <summary>Audio and subtitle language for this person: their own Jellyfin settings if set (and allowed), else the plugin's.</summary>
    private static (string Audio, string Subtitle) Languages(User user)
    {
        var c = DownloadJobManager.Config;
        var audio = c.UsePersonalLanguages && !string.IsNullOrWhiteSpace(user.AudioLanguagePreference) ? user.AudioLanguagePreference : c.PreferredAudioLanguage;
        var sub = c.UsePersonalLanguages && !string.IsNullOrWhiteSpace(user.SubtitleLanguagePreference) ? user.SubtitleLanguagePreference : c.PreferredSubtitleLanguage;
        return (audio, sub);
    }

    private static (int Width, int Height) SourceSize(BaseItem item)
    {
        var v = item.GetMediaStreams().FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video);
        return (v?.Width ?? 0, v?.Height ?? 0);
    }

    /// <summary>The caller's access token, so the conversion runs as them (their library access and limits apply).</summary>
    private string RequestToken()
    {
        foreach (var header in new[] { "Authorization", "X-Emby-Authorization" })
        {
            var m = TokenInHeader.Match(Request.Headers[header].ToString());
            if (m.Success)
            {
                return m.Groups[1].Value;
            }
        }

        foreach (var header in new[] { "X-Emby-Token", "X-MediaBrowser-Token" })
        {
            var v = Request.Headers[header].ToString();
            if (!string.IsNullOrEmpty(v))
            {
                return v;
            }
        }

        var q = Request.Query["api_key"].ToString();
        return string.IsNullOrEmpty(q) ? Request.Query["ApiKey"].ToString() : q;
    }

    private ActionResult Resource(string name, string contentType)
    {
        var asm = Assembly.GetExecutingAssembly();
        var resource = asm.GetManifestResourceNames().First(n => n.EndsWith("." + name, StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(resource);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        Response.Headers["Cache-Control"] = "no-cache";
        return Content(reader.ReadToEnd(), contentType);
    }

    /// <summary>Body of POST /QualityDownload/Jobs.</summary>
    public class StartRequest
    {
        public Guid ItemId { get; set; }

        /// <summary>1080, 720, 480 or 360.</summary>
        public int? Height { get; set; }

        /// <summary>Older pages sent { options: { height } }; only the height is used.</summary>
        public JobOptions Options { get; set; }
    }
}
