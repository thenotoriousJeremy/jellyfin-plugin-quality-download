#!/bin/bash
# Runs as root when the Jellyfin container starts (linuxserver /custom-cont-init.d).
# Adds the Quality Download plugin to the web app: a "Download smaller" side-menu link and the item-page button
# script. Re-applied on every start, so it survives image updates. Safe to run twice.
WEB=/usr/share/jellyfin/web
if [ -f "$WEB/index.html" ] && ! grep -q "QualityDownload/inject.js" "$WEB/index.html"; then
  sed -i 's#</head>#<script defer src="../QualityDownload/inject.js"></script></head>#' "$WEB/index.html"
  echo "[quality-download] added the item-page button script"
fi
if [ -f "$WEB/config.json" ] && ! grep -q "QualityDownload/Page" "$WEB/config.json"; then
  sed -i 's#"menuLinks": *\[#"menuLinks": [{"name": "Downloads", "icon": "download", "url": "/QualityDownload/Page"}#' "$WEB/config.json"
  sed -i 's#"url": "/QualityDownload/Page"}\([^]]\)#"url": "/QualityDownload/Page"}, \1#' "$WEB/config.json"
  sed -i 's#"url": "/QualityDownload/Page"}, \]#"url": "/QualityDownload/Page"}]#' "$WEB/config.json"
  echo "[quality-download] added the side-menu link"
fi
# 1.4 renamed the link.
if [ -f "$WEB/config.json" ] && grep -q '"name": "Download smaller"' "$WEB/config.json"; then
  sed -i 's#{"name": "Download smaller", "icon": "video_settings", "url": "/QualityDownload/Page"}#{"name": "Downloads", "icon": "download", "url": "/QualityDownload/Page"}#' "$WEB/config.json"
  echo "[quality-download] renamed the side-menu link to Downloads"
fi
