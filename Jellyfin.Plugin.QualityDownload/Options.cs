using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.QualityDownload;

/// <summary>What the user picked for one download. Different choices make a different file.</summary>
public sealed class JobOptions
{
    public int Height { get; set; } = 720;

    /// <summary>h264 (plays everywhere) or hevc (smaller, newer devices).</summary>
    public string Codec { get; set; } = "h264";

    /// <summary>small, balanced or high: 0.6x, 1x or 1.6x the quality's bitrate.</summary>
    public string Size { get; set; } = "balanced";

    /// <summary>stereo or surround (5.1).</summary>
    public string Audio { get; set; } = "stereo";

    /// <summary>Jellyfin stream index of the audio track; null = the item's default.</summary>
    public int? AudioIndex { get; set; }

    /// <summary>Put subtitle tracks inside the file.</summary>
    public bool EmbedSubtitles { get; set; } = true;

    /// <summary>Jellyfin stream indexes of the subtitle tracks to put in; null = every one the file type can hold.</summary>
    public int[] SubtitleIds { get; set; }

    /// <summary>Jellyfin stream index of a subtitle to draw onto the picture (works for picture-based ones too); null = none.</summary>
    public int? BurnIndex { get; set; }

    /// <summary>mp4 (phones, everything) or mkv (keeps picture-based subtitles; needs VLC or similar).</summary>
    public string Container { get; set; } = "mp4";

    public double SizeFactor => Size switch { "small" => 0.6, "high" => 1.6, _ => 1.0 };

    public string Extension => Container == "mkv" ? "mkv" : "mp4";

    /// <summary>
    /// Everything except the resolution comes from the plugin settings (the person only picks 1080p / 720p / 480p),
    /// with the audio track and subtitles chosen by language.
    /// </summary>
    public static JobOptions For(BaseItem item, int height, string audioLanguage, string subtitleLanguage, PluginConfiguration c, bool hevcAllowed)
    {
        var o = new JobOptions
        {
            Height = height,
            Codec = c.DefaultCodec == "hevc" && hevcAllowed ? "hevc" : "h264",
            Size = c.DefaultSize is "small" or "high" ? c.DefaultSize : "balanced",
            Audio = c.DefaultAudio == "surround" ? "surround" : "stereo",
            Container = c.DefaultContainer == "mkv" ? "mkv" : "mp4",
            EmbedSubtitles = c.DefaultEmbedSubtitles,
            AudioIndex = Tracks.PreferredAudio(item, audioLanguage),
        };
        if (o.EmbedSubtitles && c.SubtitleLanguages != "all" && !string.IsNullOrWhiteSpace(subtitleLanguage))
        {
            o.SubtitleIds = Tracks.Subtitles(item).Where(t => Tracks.SameLanguage(t.Language, subtitleLanguage)).Select(t => t.Id).OrderBy(i => i).ToArray();
        }

        return o;
    }

    /// <summary>Short id of these choices, part of the cache file name.</summary>
    public string Hash()
    {
        var s = string.Join('|', Height, Codec, Size, Audio, AudioIndex, EmbedSubtitles,
            SubtitleIds == null ? "all" : string.Join(',', SubtitleIds), BurnIndex, Container);
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..8].ToLowerInvariant();
    }

    /// <summary>For the page: "720p · H.264 · stereo".</summary>
    public string Summary(IReadOnlyList<TrackInfo> subs)
    {
        var parts = new List<string> { $"{Height}p" };
        if (Codec == "hevc") parts.Add("HEVC");
        if (Size != "balanced") parts.Add(Size == "small" ? "smaller file" : "better picture");
        parts.Add(Audio == "surround" ? "5.1 audio" : "stereo");
        var burned = BurnIndex == null ? null : subs?.FirstOrDefault(s => s.Id == BurnIndex)?.Label;
        if (burned != null) parts.Add($"{burned} subtitles burned in");
        if (Container == "mkv") parts.Add("MKV");
        return string.Join(" · ", parts);
    }
}

/// <summary>An audio or subtitle track of an item, as offered on the page.</summary>
public sealed record TrackInfo(int Id, string Label, string Language, bool IsText, bool IsExternal, string ExternalPath, bool IsDefault, bool IsForced, int Channels);

/// <summary>Reads an item's tracks.</summary>
public static class Tracks
{
    private static readonly Dictionary<string, string> LanguageNames = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .Where(c => !string.IsNullOrEmpty(c.ThreeLetterISOLanguageName))
        .GroupBy(c => c.ThreeLetterISOLanguageName)
        .ToDictionary(g => g.Key, g => g.First().EnglishName);

    // ISO 639-2 has two codes for some languages ("bibliographic" fre/ger and "terminology" fra/deu); both appear.
    private static readonly Dictionary<string, string> Bibliographic = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fre"] = "fra", ["ger"] = "deu", ["chi"] = "zho", ["cze"] = "ces", ["dut"] = "nld", ["gre"] = "ell", ["per"] = "fas",
        ["rum"] = "ron", ["slo"] = "slk", ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus", ["bur"] = "mya", ["geo"] = "kat",
        ["ice"] = "isl", ["mac"] = "mkd", ["mao"] = "mri", ["may"] = "msa", ["tib"] = "bod", ["wel"] = "cym",
    };

    public static string LanguageName(string code)
    {
        if (string.IsNullOrWhiteSpace(code) || code == "und") return "Unknown language";
        code = code.Trim().ToLowerInvariant();
        if (Bibliographic.TryGetValue(code, out var t)) code = t;
        if (LanguageNames.TryGetValue(code, out var n)) return n;
        var two = CultureInfo.GetCultures(CultureTypes.NeutralCultures).FirstOrDefault(c => c.TwoLetterISOLanguageName == code);
        return two?.EnglishName ?? code;
    }

    private static string Label(MediaStream s, string extra)
    {
        var name = LanguageName(s.Language);
        // Keep short, meaningful titles ("SDH", "Commentary"); ignore release names and repeats of the language.
        var title = (s.Title ?? string.Empty).Trim();
        // Drop technical titles ("EAC3 5.1 640 kbps") and language codes ("ENG SDH" -> "SDH").
        title = System.Text.RegularExpressions.Regex.Replace(title, @"^\s*(" + System.Text.RegularExpressions.Regex.Escape(s.Language ?? "~") + @"|en|eng)\b[\s\-:]*", string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var technical = System.Text.RegularExpressions.Regex.IsMatch(title, @"\d|kbps|\b(aac|ac3|e-?ac-?3|dts|truehd|flac|atmos|stereo|mono|surround|subrip|srt|pgs)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (title.Length is > 0 and <= 24 && !technical && !title.Contains(name, StringComparison.OrdinalIgnoreCase)
            && !title.Contains("forced", StringComparison.OrdinalIgnoreCase))
        {
            name += $" ({title})";
        }

        if (s.IsForced) name += " (forced)";
        return extra == null ? name : $"{name} · {extra}";
    }

    /// <summary>Same language, whether written as eng, en or English.</summary>
    public static bool SameLanguage(string a, string b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || LanguageName(a) == LanguageName(b));

    /// <summary>The audio track to use when the person didn't pick one: the preferred language if the video has it.</summary>
    public static int? PreferredAudio(BaseItem item, string language)
    {
        var audio = Audio(item);
        if (string.IsNullOrWhiteSpace(language) || audio.Count < 2) return null;
        var def = audio.FirstOrDefault(a => a.IsDefault) ?? audio[0];
        if (SameLanguage(def.Language, language)) return null;
        return audio.Where(a => SameLanguage(a.Language, language)).OrderByDescending(a => a.Channels).FirstOrDefault()?.Id;
    }

    public static List<TrackInfo> Subtitles(BaseItem item)
    {
        var list = new List<TrackInfo>();
        foreach (var s in item.GetMediaStreams().Where(s => s.Type == MediaStreamType.Subtitle))
        {
            if (s.IsExternal && (string.IsNullOrEmpty(s.Path) || !File.Exists(s.Path))) continue;
            if (!s.IsExternal && (string.IsNullOrEmpty(item.Path) || !File.Exists(item.Path))) continue;
            var kind = s.IsTextSubtitleStream ? null : "picture";
            list.Add(new TrackInfo(s.Index, Label(s, kind), s.Language, s.IsTextSubtitleStream, s.IsExternal, s.Path, s.IsDefault, s.IsForced, 0));
        }

        return list;
    }

    public static List<TrackInfo> Audio(BaseItem item)
    {
        return item.GetMediaStreams().Where(s => s.Type == MediaStreamType.Audio)
            .Select(s =>
            {
                var ch = s.Channels ?? 2;
                var layout = ch >= 8 ? "7.1" : ch >= 6 ? "5.1" : ch == 1 ? "mono" : "stereo";
                return new TrackInfo(s.Index, Label(s, $"{(s.Codec ?? string.Empty).ToUpperInvariant()} {layout}".Trim()), s.Language, false, false, null, s.IsDefault, false, ch);
            })
            .ToList();
    }

    /// <summary>The subtitle tracks that go inside the file for these options.</summary>
    public static List<TrackInfo> ToEmbed(List<TrackInfo> all, JobOptions o, string preferred)
    {
        if (!o.EmbedSubtitles) return new List<TrackInfo>();
        var chosen = all.Where(s => (o.Container == "mkv" || s.IsText) && s.Id != o.BurnIndex
                                    && (o.SubtitleIds == null || o.SubtitleIds.Contains(s.Id)));
        // Same label inside the file and in a separate file next to it: keep one.
        // Normal tracks first (the original's default one leading), forced ones last: MP4 players treat the first
        // subtitle track as the default, and a forced foreign-language track there would switch itself on.
        // The preferred language leads, so it is the one players treat as the main subtitle track.
        return chosen.GroupBy(s => s.Label).Select(g => g.First())
            .OrderBy(s => s.IsForced)
            .ThenByDescending(s => SameLanguage(s.Language, preferred))
            .ThenByDescending(s => s.IsDefault)
            .ToList();
    }
}
