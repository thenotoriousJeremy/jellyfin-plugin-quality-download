using System;
using System.Collections.Generic;
using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.QualityDownload;

/// <summary>Download a movie or episode converted to a smaller quality.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin Instance { get; private set; }

    public override string Name => "Quality Download";

    public override Guid Id => Guid.Parse("6b0f1f2e-5c2a-4d0e-9a51-3d7f0c9b8e21");

    public override string Description => "Download movies and episodes at a lower quality, with subtitles.";

    public IEnumerable<PluginPageInfo> GetPages() => new[]
    {
        new PluginPageInfo { Name = "QualityDownload", EmbeddedResourcePath = GetType().Namespace + ".Web.config.html" },
    };
}

/// <summary>Server-wide settings (Dashboard → Plugins → Quality Download). Users choose per download within these.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    // ---- Storage and load ----
    /// <summary>Hours a finished conversion is kept for download before it is deleted.</summary>
    public int KeepHours { get; set; } = 48;

    /// <summary>Total size of finished conversions kept, in GB; the oldest are deleted beyond this. 0 = no limit.</summary>
    public int MaxCacheGb { get; set; } = 150;

    /// <summary>How many conversions may run at once (takes effect after a restart). One is right for most servers.</summary>
    public int MaxConcurrent { get; set; } = 1;

    /// <summary>Port Jellyfin listens on inside the container (the plugin asks Jellyfin itself to convert).</summary>
    public int LocalPort { get; set; } = 8096;

    // ---- Web app ----
    /// <summary>Replace the download button on movie and episode pages (true) or add a second button next to it (false).</summary>
    public bool ReplaceDownloadButton { get; set; } = true;

    // ---- Qualities offered and their video bitrate at "Balanced" (Mbps) ----
    public bool Enable1080 { get; set; } = true;
    public double Mbps1080 { get; set; } = 6.0;
    public bool Enable720 { get; set; } = true;
    public double Mbps720 { get; set; } = 3.0;
    public bool Enable480 { get; set; } = true;
    public double Mbps480 { get; set; } = 1.2;
    public bool Enable360 { get; set; } = false;
    public double Mbps360 { get; set; } = 0.7;

    // ---- Languages ----
    /// <summary>Audio language picked when a video has several (ISO 639-2, e.g. eng). Empty = the video's default track.</summary>
    public string PreferredAudioLanguage { get; set; } = "eng";

    /// <summary>Subtitle language put first in downloads (ISO 639-2, e.g. eng).</summary>
    public string PreferredSubtitleLanguage { get; set; } = "eng";

    /// <summary>Which subtitles go inside a download by default: "preferred" (the preferred language only) or "all".</summary>
    public string SubtitleLanguages { get; set; } = "preferred";

    /// <summary>Use each person's own Jellyfin language settings (Settings → Playback / Subtitles) when they've set them.</summary>
    public bool UsePersonalLanguages { get; set; } = true;

    // ---- How smaller copies are made (people only pick the resolution) ----
    /// <summary>small, balanced or high.</summary>
    public string DefaultSize { get; set; } = "balanced";

    /// <summary>stereo or surround.</summary>
    public string DefaultAudio { get; set; } = "stereo";

    /// <summary>Put subtitles inside the video file.</summary>
    public bool DefaultEmbedSubtitles { get; set; } = true;

    /// <summary>Also offer each text subtitle as a separate .srt file next to finished downloads.</summary>
    public bool DefaultSeparateSrt { get; set; } = false;

    /// <summary>mp4 or mkv.</summary>
    public string DefaultContainer { get; set; } = "mp4";

    /// <summary>h264 or hevc (hevc only if Jellyfin's "Allow encoding in HEVC format" is on).</summary>
    public string DefaultCodec { get; set; } = "h264";

    public IReadOnlyList<Quality> Qualities()
    {
        var list = new List<Quality>();
        if (Enable1080) list.Add(new Quality(1080, 1920, Mbps1080, "1080p"));
        if (Enable720) list.Add(new Quality(720, 1280, Mbps720, "720p"));
        if (Enable480) list.Add(new Quality(480, 854, Mbps480, "480p"));
        if (Enable360) list.Add(new Quality(360, 640, Mbps360, "360p"));
        return list;
    }
}

/// <summary>One quality level.</summary>
public sealed record Quality(int Height, int Width, double Mbps, string Label);

/// <summary>Registers the conversion job manager.</summary>
public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<DownloadJobManager>();
        serviceCollection.AddHostedService<WebInjector>();
    }
}
