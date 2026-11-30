using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QualityDownload;

/// <summary>A conversion of one item with one set of options. Shared by every user who asks for the same thing.</summary>
public sealed class DownloadJob
{
    public string Key { get; set; }
    public Guid ItemId { get; set; }
    public JobOptions Options { get; set; }
    public string Name { get; set; }
    public string FileName { get; set; }
    public string Summary { get; set; }
    public long RunTimeTicks { get; set; }
    public string State { get; set; } = "queued"; // queued, converting, finishing, ready, failed
    public double Percent { get; set; }
    public string Error { get; set; }
    public long SizeBytes { get; set; }
    public long EstimatedBytes { get; set; }
    public long VideoBitrate { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ReadyUtc { get; set; }
    public HashSet<Guid> UserIds { get; set; } = new();

    /// <summary>Subtitle tracks inside the finished file.</summary>
    public List<string> Subtitles { get; set; } = new();

    /// <summary>Text subtitle tracks of the item, offered as separate .srt files.</summary>
    public List<TrackRef> TextTracks { get; set; } = new();

    internal CancellationTokenSource Cts { get; } = new();
    internal string Token { get; set; }
    internal string SourcePath { get; set; }
    internal List<TrackInfo> Embed { get; set; } = new();
    internal string AudioLanguage { get; set; }
}

/// <summary>A subtitle track reference saved with a job.</summary>
public sealed record TrackRef(int Id, string Label, string Language, bool IsForced);

/// <summary>
/// Runs conversions by asking Jellyfin itself for a progressive stream at the chosen size (so it uses the server's
/// hardware acceleration, HDR tone mapping, audio handling and subtitle burn-in), saves it to the cache, then
/// remuxes it into a normal seekable file with the chosen subtitle tracks. Finished files are kept for
/// <see cref="PluginConfiguration.KeepHours"/> and within <see cref="PluginConfiguration.MaxCacheGb"/>.
/// </summary>
public sealed class DownloadJobManager : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new();
    private readonly object _lock = new();
    private readonly ILogger<DownloadJobManager> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ITranscodeManager _transcodeManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IConfigurationManager _configurationManager;
    private readonly SemaphoreSlim _gate;
    private readonly Timer _cleanupTimer;

    public DownloadJobManager(
        ILogger<DownloadJobManager> logger,
        IHttpClientFactory httpClientFactory,
        ITranscodeManager transcodeManager,
        IMediaEncoder mediaEncoder,
        IConfigurationManager configurationManager,
        IApplicationPaths applicationPaths)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _transcodeManager = transcodeManager;
        _mediaEncoder = mediaEncoder;
        _configurationManager = configurationManager;
        CacheDir = Path.Combine(applicationPaths.CachePath, "quality-download");
        Directory.CreateDirectory(CacheDir);
        _gate = new SemaphoreSlim(Math.Max(1, Config.MaxConcurrent));
        LoadFinished();
        _cleanupTimer = new Timer(_ => Cleanup(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
    }

    public string CacheDir { get; }

    public static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>Whether Jellyfin's "Allow encoding in HEVC format" is on.</summary>
    public bool HevcAllowed => _configurationManager.GetEncodingOptions().AllowHevcEncoding;

    public static string KeyFor(Guid itemId, JobOptions o) => $"{itemId:N}-{o.Height}-{o.Hash()}";

    public string FilePath(DownloadJob job) => Path.Combine(CacheDir, job.Key + "." + job.Options.Extension);

    private string MetaPath(string key) => Path.Combine(CacheDir, key + ".json");

    public IEnumerable<DownloadJob> JobsFor(Guid userId, bool isAdmin) =>
        _jobs.Values.Where(j => isAdmin || j.UserIds.Contains(userId)).OrderByDescending(j => j.CreatedUtc);

    public IEnumerable<DownloadJob> JobsForItem(Guid itemId, Guid userId) =>
        _jobs.Values.Where(j => j.ItemId == itemId && j.UserIds.Contains(userId)).OrderByDescending(j => j.CreatedUtc);

    public DownloadJob Get(string key) => _jobs.TryGetValue(key, out var j) ? j : null;

    public int QueuePosition(DownloadJob job) =>
        job.State != "queued" ? 0 : _jobs.Values.Count(j => j.State == "queued" && j.CreatedUtc <= job.CreatedUtc);

    /// <summary>
    /// Video bitrate for a conversion: the quality's bitrate, but never more than the original's bitrate scaled to the
    /// smaller picture, so a "smaller" copy of a low-bitrate original really is smaller. Then the size choice and codec.
    /// </summary>
    public static long VideoBitrate(Quality q, JobOptions o, BaseItem item)
    {
        var target = q.Mbps * 1_000_000;
        var v = item.GetMediaStreams().FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video);
        double src = v?.BitRate ?? 0;
        var seconds = (item.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;
        if (src <= 0 && item.Size > 0 && seconds > 0)
        {
            src = (item.Size.Value * 8 / seconds) - 256_000;
        }

        if (src > 0 && v?.Width > 0 && v?.Height > 0)
        {
            var area = Math.Min(1.0, (double)q.Width * q.Height / (v.Width.Value * (double)v.Height.Value));
            target = Math.Min(target, src * Math.Pow(area, 0.75));
        }

        return (long)Math.Max(300_000, target * o.SizeFactor * (o.Codec == "hevc" ? 0.7 : 1.0));
    }

    public static long EstimateBytes(Quality q, JobOptions o, BaseItem item) =>
        (long)((VideoBitrate(q, o, item) + AudioBitrate(q, o)) / 8.0 * (item.RunTimeTicks ?? 0) / TimeSpan.TicksPerSecond);

    private static int AudioBitrate(Quality q, JobOptions o) => o.Audio == "surround" ? 384_000 : q.Height <= 480 ? 128_000 : 160_000;

    /// <summary>Start (or join) a conversion. Returns the shared job.</summary>
    public DownloadJob Start(BaseItem item, Quality quality, JobOptions options, Guid userId, string token, string subtitleLanguage)
    {
        var key = KeyFor(item.Id, options);
        lock (_lock)
        {
            if (_jobs.TryGetValue(key, out var existing) && existing.State != "failed")
            {
                existing.UserIds.Add(userId);
                if (existing.State == "ready")
                {
                    SaveMeta(existing);
                }
                else if (string.IsNullOrEmpty(existing.Token))
                {
                    existing.Token = token;
                }

                return existing;
            }

            var subs = Tracks.Subtitles(item);
            var name = DisplayName(item);
            var job = new DownloadJob
            {
                Key = key,
                ItemId = item.Id,
                Options = options,
                Name = name,
                FileName = SafeFileName($"{name} - {quality.Label}{(options.Codec == "hevc" ? " HEVC" : string.Empty)}.{options.Extension}"),
                Summary = options.Summary(subs),
                RunTimeTicks = item.RunTimeTicks ?? 0,
                EstimatedBytes = EstimateBytes(quality, options, item),
                VideoBitrate = VideoBitrate(quality, options, item),
                Token = token,
                SourcePath = item.Path,
                Embed = Tracks.ToEmbed(subs, options, subtitleLanguage),
                AudioLanguage = (Tracks.Audio(item).FirstOrDefault(a => a.Id == options.AudioIndex)
                                 ?? Tracks.Audio(item).FirstOrDefault(a => a.IsDefault)
                                 ?? Tracks.Audio(item).FirstOrDefault())?.Language,
                TextTracks = subs.Where(s => s.IsText).Select(s => new TrackRef(s.Id, s.Label, s.Language, s.IsForced)).ToList(),
            };
            job.UserIds.Add(userId);
            _jobs[key] = job;
            _ = Task.Run(() => RunAsync(job, quality));
            return job;
        }
    }

    /// <summary>A user no longer wants a job. The conversion stops and files go once nobody wants them.</summary>
    public void Remove(DownloadJob job, Guid userId, bool force)
    {
        lock (_lock)
        {
            job.UserIds.Remove(userId);
            if (force)
            {
                job.UserIds.Clear();
            }

            if (job.UserIds.Count > 0)
            {
                if (job.State == "ready")
                {
                    SaveMeta(job);
                }

                return;
            }

            _jobs.TryRemove(job.Key, out _);
        }

        job.Cts.Cancel();
        DeleteFiles(job);
    }

    private async Task RunAsync(DownloadJob job, Quality quality)
    {
        var o = job.Options;
        var part = Path.Combine(CacheDir, $"{job.Key}.part.{o.Extension}");
        var remuxed = Path.Combine(CacheDir, $"{job.Key}.remux.{o.Extension}");
        var playSessionId = "qd" + Guid.NewGuid().ToString("N");
        var ct = job.Cts.Token;
        var entered = false;
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            job.State = "converting";
            _logger.LogInformation("Quality Download: converting {Name} ({Summary})", job.Name, job.Summary);

            var net = _configurationManager.GetNetworkConfiguration();
            var baseUrl = (net.BaseUrl ?? string.Empty).TrimEnd('/');
            var videoBitrate = job.VideoBitrate;
            var url = new StringBuilder(string.Create(
                CultureInfo.InvariantCulture,
                $"http://127.0.0.1:{Config.LocalPort}{baseUrl}/Videos/{job.ItemId:N}/stream.{o.Extension}?static=false&mediaSourceId={job.ItemId:N}" +
                $"&videoCodec={o.Codec}&audioCodec=aac&maxWidth={quality.Width}&maxHeight={quality.Height}" +
                $"&videoBitrate={videoBitrate}&audioBitrate={AudioBitrate(quality, o)}&maxAudioChannels={(o.Audio == "surround" ? 6 : 2)}" +
                $"&deviceId=quality-download&playSessionId={playSessionId}"));
            if (o.AudioIndex != null)
            {
                url.Append(CultureInfo.InvariantCulture, $"&audioStreamIndex={o.AudioIndex}");
            }

            if (o.BurnIndex != null)
            {
                url.Append(CultureInfo.InvariantCulture, $"&subtitleStreamIndex={o.BurnIndex}&subtitleMethod=Encode");
            }

            url.Append("&ApiKey=").Append(Uri.EscapeDataString(job.Token));

            using (var client = _httpClientFactory.CreateClient())
            {
                client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
                using var response = await client.GetAsync(url.ToString(), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, true);
                var buffer = new byte[1 << 20];
                var lastCheck = DateTime.MinValue;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    job.SizeBytes += read;
                    if (DateTime.UtcNow - lastCheck > TimeSpan.FromSeconds(2))
                    {
                        lastCheck = DateTime.UtcNow;
                        UpdatePercent(job, playSessionId);
                    }
                }
            }

            job.State = "finishing";
            job.Percent = 99;
            // Rewrite the streamed file as a normal, seekable one, adding the chosen subtitle tracks from the original.
            // This copies the streams, so it takes seconds. If a subtitle can't be read, finish without subtitles.
            var (code, err) = await RunProcessAsync(_mediaEncoder.EncoderPath, RemuxArgs(part, remuxed, job.SourcePath, job.Embed, o, job.AudioLanguage), ct)
                .ConfigureAwait(false);
            job.Subtitles = job.Embed.Select(s => s.Label).ToList();
            if (code != 0 && job.Embed.Count > 0)
            {
                _logger.LogWarning("Quality Download: subtitles for {Name} could not be added, finishing without them: {Error}", job.Name, err);
                (code, err) = await RunProcessAsync(_mediaEncoder.EncoderPath, RemuxArgs(part, remuxed, null, new List<TrackInfo>(), o, job.AudioLanguage), ct)
                    .ConfigureAwait(false);
                job.Subtitles = new List<string>();
            }

            if (code != 0)
            {
                throw new InvalidOperationException("remux failed: " + err);
            }

            var seconds = await ProbeDurationAsync(remuxed, ct).ConfigureAwait(false);
            var expected = job.RunTimeTicks / (double)TimeSpan.TicksPerSecond;
            if (expected > 60 && seconds < expected * 0.97)
            {
                throw new InvalidOperationException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"the converted file is only {seconds / 60:0} of {expected / 60:0} minutes; the conversion stopped early"));
            }

            File.Move(remuxed, FilePath(job), true);
            File.Delete(part);
            job.SizeBytes = new FileInfo(FilePath(job)).Length;
            job.Percent = 100;
            job.ReadyUtc = DateTime.UtcNow;
            job.State = "ready";
            job.Token = null;
            lock (_lock)
            {
                SaveMeta(job);
            }

            _logger.LogInformation("Quality Download: {Name} ({Summary}) ready, {Size} MB", job.Name, job.Summary, job.SizeBytes / 1_000_000);
            Cleanup();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Quality Download: {Name} cancelled", job.Name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Quality Download: {Name} ({Summary}) failed", job.Name, job.Summary);
            job.State = "failed";
            job.Error = ex is HttpRequestException h && h.StatusCode != null
                ? $"Jellyfin refused the conversion ({(int)h.StatusCode}). The account may not be allowed to convert video."
                : ex.Message;
            job.Token = null;
        }
        finally
        {
            if (entered)
            {
                _gate.Release();
            }

            TryDelete(part);
            TryDelete(remuxed);
        }
    }

    private static List<string> RemuxArgs(string part, string output, string sourcePath, List<TrackInfo> subs, JobOptions o, string audioLanguage)
    {
        var args = new List<string> { "-v", "error", "-y", "-i", part };
        var maps = new List<string> { "-map", "0:v", "-map", "0:a?" };
        // Tracks keep the order given (a normal track first, forced ones last); each maps from its own input.
        var nextInput = 1;
        var sourceInput = -1;
        foreach (var s in subs)
        {
            if (s.IsExternal)
            {
                args.AddRange(new[] { "-i", s.ExternalPath });
                maps.AddRange(new[] { "-map", string.Create(CultureInfo.InvariantCulture, $"{nextInput++}:s:0") });
            }
            else
            {
                if (sourceInput < 0)
                {
                    args.AddRange(new[] { "-i", sourcePath });
                    sourceInput = nextInput++;
                }

                maps.AddRange(new[] { "-map", string.Create(CultureInfo.InvariantCulture, $"{sourceInput}:{s.Id}") });
            }
        }

        args.AddRange(maps);
        // Chapters come from the original when it is an input (MKV chapters become MP4 chapters).
        args.AddRange(new[] { "-c:v", "copy", "-c:a", "copy", "-c:s", o.Container == "mkv" ? "copy" : "mov_text" });
        var ordered = subs;
        if (!string.IsNullOrWhiteSpace(audioLanguage))
        {
            args.AddRange(new[] { "-metadata:s:a:0", "language=" + audioLanguage });
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            var n = i.ToString(CultureInfo.InvariantCulture);
            args.AddRange(new[] { $"-metadata:s:s:{n}", "language=" + (string.IsNullOrWhiteSpace(s.Language) ? "und" : s.Language) });
            args.AddRange(new[] { $"-metadata:s:s:{n}", "title=" + s.Label });
            // MP4 marks the first subtitle track as the default one regardless, which is why a normal track goes first.
            args.AddRange(new[] { $"-disposition:s:{n}", s.IsForced ? "forced" : "0" });
        }

        if (o.Container != "mkv")
        {
            args.AddRange(new[] { "-movflags", "+faststart" });
        }

        args.Add(output);
        return args;
    }

    /// <summary>A subtitle track of an item as an .srt file (for players that pick up a matching .srt next to the video).</summary>
    public async Task<byte[]> ExtractSrtAsync(string sourcePath, TrackInfo track, CancellationToken ct)
    {
        var args = track.IsExternal
            ? new[] { "-v", "error", "-i", track.ExternalPath, "-map", "0:s:0", "-f", "srt", "pipe:1" }
            : new[] { "-v", "error", "-i", sourcePath, "-map", string.Create(CultureInfo.InvariantCulture, $"0:{track.Id}"), "-f", "srt", "pipe:1" };
        var psi = new ProcessStartInfo(_mediaEncoder.EncoderPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start ffmpeg");
        using var ms = new MemoryStream();
        var err = p.StandardError.ReadToEndAsync(ct);
        await p.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException(await err.ConfigureAwait(false));
        }

        return ms.ToArray();
    }

    private void UpdatePercent(DownloadJob job, string playSessionId)
    {
        var tj = _transcodeManager.GetTranscodingJob(playSessionId);
        double? pct = tj?.CompletionPercentage;
        if ((pct == null || pct <= 0) && tj?.TranscodingPositionTicks is long pos && job.RunTimeTicks > 0)
        {
            pct = 100.0 * pos / job.RunTimeTicks;
        }

        if ((pct == null || pct <= 0) && job.EstimatedBytes > 0)
        {
            pct = 100.0 * job.SizeBytes / job.EstimatedBytes;
        }

        if (pct != null)
        {
            job.Percent = Math.Clamp(pct.Value, job.Percent, 98.5);
        }
    }

    private async Task<double> ProbeDurationAsync(string path, CancellationToken ct)
    {
        var (code, output) = await RunProcessAsync(_mediaEncoder.ProbePath, new List<string>
        {
            "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path,
        }, ct, readStdout: true).ConfigureAwait(false);
        return code == 0 && double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0;
    }

    private static async Task<(int Code, string Output)> RunProcessAsync(string exe, List<string> args, CancellationToken ct, bool readStdout = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start " + exe);
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        try
        {
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                p.Kill(true);
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }

        return (p.ExitCode, readStdout ? await stdout.ConfigureAwait(false) : await stderr.ConfigureAwait(false));
    }

    private void LoadFinished()
    {
        foreach (var meta in Directory.GetFiles(CacheDir, "*.json"))
        {
            try
            {
                var job = JsonSerializer.Deserialize<DownloadJob>(File.ReadAllText(meta));
                if (job?.Options != null && File.Exists(FilePath(job)))
                {
                    job.State = "ready";
                    job.Percent = 100;
                    job.SizeBytes = new FileInfo(FilePath(job)).Length;
                    _jobs[job.Key] = job;
                }
                else
                {
                    File.Delete(meta);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
            {
                _logger.LogWarning(ex, "Quality Download: skipping unreadable {File}", meta);
                TryDelete(meta);
            }
        }

        // Leftovers from a conversion interrupted by a restart.
        foreach (var f in Directory.GetFiles(CacheDir).Where(f => f.Contains(".part.", StringComparison.Ordinal) || f.Contains(".remux.", StringComparison.Ordinal)))
        {
            TryDelete(f);
        }
    }

    private void Cleanup()
    {
        var cfg = Config;
        var keep = TimeSpan.FromHours(Math.Max(1, cfg.KeepHours));
        foreach (var job in _jobs.Values.ToList())
        {
            var stale = (job.State == "ready" && job.ReadyUtc != null && DateTime.UtcNow - job.ReadyUtc > keep)
                        || (job.State == "failed" && DateTime.UtcNow - job.CreatedUtc > TimeSpan.FromHours(6));
            if (stale)
            {
                Drop(job, "expired");
            }
        }

        if (cfg.MaxCacheGb > 0)
        {
            var limit = cfg.MaxCacheGb * 1_000_000_000L;
            var ready = _jobs.Values.Where(j => j.State == "ready").OrderBy(j => j.ReadyUtc).ToList();
            var total = ready.Sum(j => j.SizeBytes);
            foreach (var job in ready)
            {
                if (total <= limit) break;
                total -= job.SizeBytes;
                Drop(job, "over the storage limit");
            }
        }

        // Files no job knows about (for example after a crash).
        foreach (var f in Directory.GetFiles(CacheDir).Where(f => f.EndsWith(".mp4", StringComparison.Ordinal) || f.EndsWith(".mkv", StringComparison.Ordinal)))
        {
            var key = Path.GetFileName(f).Split('.')[0];
            if (!_jobs.ContainsKey(key) && DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromHours(1))
            {
                TryDelete(f);
            }
        }
    }

    private void Drop(DownloadJob job, string why)
    {
        _jobs.TryRemove(job.Key, out _);
        DeleteFiles(job);
        _logger.LogInformation("Quality Download: removed {Name} ({Summary}), {Why}", job.Name, job.Summary, why);
    }

    private void SaveMeta(DownloadJob job)
    {
        File.WriteAllText(MetaPath(job.Key), JsonSerializer.Serialize(job, JsonOptions));
    }

    private void DeleteFiles(DownloadJob job)
    {
        TryDelete(FilePath(job));
        TryDelete(MetaPath(job.Key));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static string DisplayName(BaseItem item)
    {
        if (item is Episode ep)
        {
            var se = ep.ParentIndexNumber != null && ep.IndexNumber != null
                ? string.Create(CultureInfo.InvariantCulture, $" S{ep.ParentIndexNumber:00}E{ep.IndexNumber:00}")
                : string.Empty;
            return $"{ep.SeriesName}{se} - {ep.Name}";
        }

        return item.ProductionYear != null
            ? string.Create(CultureInfo.InvariantCulture, $"{item.Name} ({item.ProductionYear})")
            : item.Name;
    }

    public static string SafeFileName(string name)
    {
        name = name.Replace(": ", " - ", StringComparison.Ordinal);
        var bad = Path.GetInvalidFileNameChars().Concat(new[] { ':', '*', '?', '"', '<', '>', '|', '/', '\\' }).ToHashSet();
        var clean = new string(name.Select(c => bad.Contains(c) ? ' ' : c).ToArray());
        while (clean.Contains("  ", StringComparison.Ordinal))
        {
            clean = clean.Replace("  ", " ", StringComparison.Ordinal);
        }

        return clean.Trim();
    }

    public void Dispose()
    {
        _cleanupTimer.Dispose();
        foreach (var job in _jobs.Values)
        {
            job.Cts.Cancel();
        }

        _gate.Dispose();
    }
}
