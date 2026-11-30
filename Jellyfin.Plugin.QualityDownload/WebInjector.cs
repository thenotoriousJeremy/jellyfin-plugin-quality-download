using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QualityDownload;

/// <summary>
/// Adds the plugin to Jellyfin's web app when the server starts: a script tag in index.html (the ⋮ menu's size list)
/// and a "Downloads" link in config.json's menu links. Both are re-applied on every start, because a Jellyfin update
/// replaces the web files. If the web folder isn't writable (for example the linuxserver.io image, where Jellyfin
/// runs as a non-root user), it logs how to add them another way; the plugin's pages and API work regardless.
/// </summary>
public sealed class WebInjector : IHostedService
{
    public const string ScriptTag = "<script defer src=\"../QualityDownload/inject.js\"></script>";

    private readonly IApplicationPaths _paths;
    private readonly ILogger<WebInjector> _logger;

    public WebInjector(IApplicationPaths paths, ILogger<WebInjector> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var web = _paths.WebPath;
        if (string.IsNullOrEmpty(web) || !Directory.Exists(web))
        {
            _logger.LogInformation("Quality Download: no web app folder found ({Path}); skipping the menu integration", web);
            return Task.CompletedTask;
        }

        try
        {
            var index = Path.Combine(web, "index.html");
            if (File.Exists(index))
            {
                var html = File.ReadAllText(index);
                if (!html.Contains("QualityDownload/inject.js", StringComparison.Ordinal) && html.Contains("</head>", StringComparison.Ordinal))
                {
                    File.WriteAllText(index, html.Replace("</head>", ScriptTag + "</head>", StringComparison.Ordinal));
                    _logger.LogInformation("Quality Download: added the download menu script to the web app");
                }
            }

            var config = Path.Combine(web, "config.json");
            if (File.Exists(config))
            {
                var root = JsonNode.Parse(File.ReadAllText(config)) as JsonObject;
                if (root != null)
                {
                    var links = root["menuLinks"] as JsonArray ?? new JsonArray();
                    if (!links.Any(l => (l?["url"]?.GetValue<string>() ?? string.Empty).Contains("QualityDownload/Page", StringComparison.Ordinal)))
                    {
                        links.Insert(0, new JsonObject { ["name"] = "Downloads", ["icon"] = "download", ["url"] = "../QualityDownload/Page" });
                        root["menuLinks"] = links;
                        File.WriteAllText(config, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                        _logger.LogInformation("Quality Download: added the Downloads link to the web app menu");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _logger.LogWarning(
                "Quality Download: can't write to the web app folder {Path} ({Message}). The ⋮ menu sizes and the Downloads link need it. " +
                "See the plugin's README: on the linuxserver.io image add its startup script, or use the JavaScript Injector plugin. " +
                "The Downloads page still works at /QualityDownload/Page.",
                web,
                ex.Message);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Quality Download: couldn't read the web app's config.json; skipping the Downloads link");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
