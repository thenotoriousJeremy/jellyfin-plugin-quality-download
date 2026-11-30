<div align="center">

<img src="images/logo.svg" width="120" height="120" alt="" />

# Quality Download

**Download movies and episodes from Jellyfin at the size you want.**

Pick 1080p, 720p or 480p right from the ⋮ menu. Jellyfin converts the copy, puts the subtitles inside it, and hands you a file that fits on your phone.

[![Build](https://img.shields.io/github/actions/workflow/status/thenotoriousJeremy/jellyfin-plugin-quality-download/build.yml?branch=main&label=build&logo=github)](https://github.com/thenotoriousJeremy/jellyfin-plugin-quality-download/actions/workflows/build.yml)
[![Release](https://img.shields.io/github/v/release/thenotoriousJeremy/jellyfin-plugin-quality-download?label=release)](https://github.com/thenotoriousJeremy/jellyfin-plugin-quality-download/releases/latest)
[![Jellyfin 12](https://img.shields.io/badge/Jellyfin-12.0%2B-AA5CC3?logo=jellyfin&logoColor=white)](https://jellyfin.org)
[![License: GPL-3.0](https://img.shields.io/github/license/thenotoriousJeremy/jellyfin-plugin-quality-download?color=blue)](LICENSE)

[Install](#install) · [Settings](#settings) · [How it works](#how-it-works) · [Report a bug](https://github.com/thenotoriousJeremy/jellyfin-plugin-quality-download/issues/new)

</div>

---

![Quality Download on three phones: the ⋮ menu listing Original, 1080p, 720p and 480p with their sizes, the Downloads page with a conversion in progress, and a movie page with the "converting" notice](docs/images/hero.png)

Jellyfin's download button always gives you the original file, so a 4K movie comes down as 40 GB. Quality Download adds smaller sizes next to it.

## Features

- **Sizes in the ⋮ menu.** Hover Download (or tap it on a phone) to see Original, 1080p, 720p and 480p, each with its size. Copies that are already converted say **ready** and download straight away.
- **Converted by Jellyfin itself.** Copies go through Jellyfin's own transcoding, so your hardware acceleration and HDR tone mapping settings apply. A 720p copy of a 2-hour film is usually 2 to 3 GB.
- **Never bigger than the original.** Each size's bitrate is capped by the original's, scaled to the smaller picture.
- **Subtitles inside the file.** Phones only show subtitles that are inside the video, so text subtitles in your language (including `.srt` files next to the video, such as Bazarr's) go into the MP4. Separate `.srt` files are optional.
- **Your language.** The audio track and subtitles follow a preferred language, English by default. Each person's own Jellyfin language settings win when they've set them.
- **Downloads page.** Conversions with their progress and time left, a Download button when ready, and a list to come back to later. A finished copy downloads by itself if Jellyfin is still open.
- **Shared and tidy.** Two people asking for the same copy share one conversion. Finished copies are deleted after 48 hours, and a storage limit keeps the cache in check.
- **One choice for people, every choice for admins.** People only pick the resolution; the admin settings page sets everything else.

## Install

1. In Jellyfin, open **Dashboard → Plugins → Repositories** (or **Catalog → ⚙**) and add a repository:
   - **Name:** `Quality Download`
   - **URL:**
     ```
     https://raw.githubusercontent.com/thenotoriousJeremy/jellyfin-plugin-quality-download/main/manifest.json
     ```
2. Open **Catalog**, find **Quality Download** under General, and install it.
3. Restart Jellyfin.
4. Make sure people who should use it have **Allow media downloading** and **Allow video playback that requires transcoding** (Dashboard → Users → a user).

Requires Jellyfin 12.0 or later.

### The ⋮ menu and the Downloads link

At startup the plugin adds a small script and a **Downloads** menu link to Jellyfin's web app. That needs Jellyfin to be able to write to its web folder, which is the case for the official Docker image and most native installs. If it can't, the log says so and the plugin still works at `/QualityDownload/Page`; add the menu one of these ways:

- **linuxserver.io image** (Jellyfin runs as a non-root user there): mount the startup script from [`contrib/linuxserver`](contrib/linuxserver) into `/custom-cont-init.d`. It runs as root on every container start.
  ```yaml
  services:
    jellyfin:
      image: lscr.io/linuxserver/jellyfin:latest
      volumes:
        - ./jellyfin-init:/custom-cont-init.d:ro   # contains 90-quality-download-web.sh, owned by root
  ```
- **A script-injection plugin** (for example JavaScript Injector): add
  ```js
  const s = document.createElement('script'); s.defer = true; s.src = '../QualityDownload/inject.js'; document.head.appendChild(s);
  ```

The script only adds to Jellyfin's own menu. If a Jellyfin update changes the menu, the normal download keeps working.

## Settings

**Dashboard → Plugins → Quality Download**

| Section | Setting | Default |
|---|---|---|
| Languages | Audio language | English |
| | Subtitle language | English |
| | Subtitles inside the file | Only the subtitle language |
| | Use each person's own Jellyfin language settings | On |
| How copies are made | File size | Balanced (×0.6 smaller, ×1.6 better picture) |
| | Sound | Stereo (or surround 5.1) |
| | File type | MP4 (or MKV, which keeps picture-based subtitles) |
| | Video format | H.264 (HEVC if Jellyfin allows HEVC encoding) |
| | Put subtitles inside the video | On |
| | Offer separate `.srt` files | Off |
| Resolutions | 1080p / 720p / 480p / 360p and their bitrates | 6 / 3 / 1.2 / 0.7 Mbps, 360p off |
| Web app | Put the sizes under Download in the ⋮ menu | On (off adds a separate "Download smaller" entry) |
| Storage and load | Keep finished copies | 48 hours |
| | Storage limit | 150 GB (oldest go first) |
| | Conversions at the same time | 1 |

## How it works

- Picking a size asks Jellyfin for a progressive stream of the video at that size, as the person who asked (their library access and limits apply). The plugin saves it to Jellyfin's cache folder (`cache/quality-download`), then rewrites it as a normal seekable MP4 with the subtitle tracks and chapters added. That last step copies streams, so it takes seconds.
- Conversion speed depends on your server. With hardware acceleration, a 4K film typically converts to 720p at 3× real time or better.
- Only text subtitles (SRT, ASS, WebVTT) fit in an MP4. Picture-based ones (Blu-ray PGS, DVD VobSub) are kept when the file type is set to MKV.
- Downloads use links that carry the person's session (`ApiKey=`), like Jellyfin's own download.

## API

All endpoints except the page and the script need a signed-in user.

| Method | Path | |
|---|---|---|
| `GET` | `/QualityDownload/Page[?id=<itemId>]` | The Downloads page |
| `GET` | `/QualityDownload/inject.js` | The web app script |
| `GET` | `/QualityDownload/Settings` | What the web app needs to know |
| `GET` | `/QualityDownload/Options/{itemId}` | Sizes for an item, with estimates and existing copies |
| `POST` | `/QualityDownload/Jobs` with `{ "itemId": "…", "height": 720 }` | Start, or join, a conversion |
| `GET` | `/QualityDownload/Jobs` | Your conversions (all of them for admins) |
| `GET` | `/QualityDownload/Jobs/{key}/File` | Download a finished copy |
| `GET` | `/QualityDownload/Items/{itemId}/Subtitles/{trackId}?job={key}` | A text subtitle track as an `.srt` named to match the copy |
| `DELETE` | `/QualityDownload/Jobs/{key}` | Cancel, or delete your copy |

## Building

```sh
dotnet build Jellyfin.Plugin.QualityDownload/Jellyfin.Plugin.QualityDownload.csproj -c Release -o out
```

Copy `out/Jellyfin.Plugin.QualityDownload.dll` into a `Quality Download_<version>` folder in Jellyfin's `plugins` folder and restart Jellyfin. Releases are built by GitHub Actions: pushing a tag like `v1.5.1` builds the zip, publishes the release and adds it to `manifest.json`.

## License

[GPL-3.0](LICENSE). Not affiliated with the Jellyfin project.
