# Changelog

## 1.5.1

- **Sizes in every ⋮ menu.** Download now gets its sizes when the menu is opened from a list too (an episode list, Continue Watching, Next Up, search), or by a long press or right click on a card, not only on a movie's or episode's own page. On phones that is where the menu is usually opened.
- Each menu is tied to the item it was opened for, so it can never offer another video's sizes.

## 1.5.0

First public release.

- **Sizes in the ⋮ menu.** On a movie or episode, Download gets an arrow; hover it (or tap it on a phone) for Original, 1080p, 720p and 480p with their sizes. Copies already converted are marked ready and download straight away.
- **Converted by Jellyfin.** Copies use Jellyfin's own transcoding, so hardware acceleration and HDR tone mapping apply. A copy is never bigger than the original: its bitrate is capped by the original's, scaled to the smaller picture.
- **Languages.** The audio track and subtitles follow a preferred language (English by default). A person's own Jellyfin language settings win when set. Text subtitles in that language go inside the MP4, with a normal track first; audio and subtitle tracks are tagged with their language. Chapters are kept.
- **Downloads page.** Every conversion with its progress, a Download button when ready, and optional separate `.srt` files named to match the video.
- **Settings page.** Bitrate per resolution, file size, H.264 or HEVC, stereo or 5.1, MP4 or MKV, subtitles, languages, how long finished copies are kept, a storage limit, and how many conversions run at once.
- **Menu integration.** The plugin adds its script and a Downloads link to the web app at startup when it can write there, with a startup script for the linuxserver.io image.
- Works with Jellyfin 12.0 and later.
