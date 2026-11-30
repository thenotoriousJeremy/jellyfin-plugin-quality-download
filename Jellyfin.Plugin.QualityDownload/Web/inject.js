// Quality Download, in the Jellyfin web app.
//
// On a movie or episode page, the ⋮ menu's "Download" gets an arrow. Hovering it (or tapping it on a phone) shows
// the resolutions: Original (Jellyfin's normal download), then 1080p / 720p / 480p with their sizes. Picking a
// smaller one starts the conversion on the server; it downloads by itself when ready (while Jellyfin is open), and
// it's also listed on the Downloads page. Everything else (audio, subtitles, file type) comes from the plugin
// settings. With the plugin's "Put the sizes under Download" off, Jellyfin's Download is left alone and a separate
// "Download smaller" entry opens the list instead.
//
// Loaded by a <script> tag the plugin adds to the web app's index.html at startup (see WebInjector.cs). It only adds to or hides parts of
// Jellyfin's own menus, so if a Jellyfin update changes them, the normal download simply works as before.
(() => {
  const VIDEO = ['Movie', 'Episode', 'Video', 'MusicVideo'];
  const types = {};
  const options = {}; // itemId -> promise of /QualityDownload/Options
  let settings = null;
  let menuFor = null; // { id, at } of the last ⋮ opened on an item page
  const watching = {}; // job key -> true while we wait to auto-download it

  const api = () => window.ApiClient;
  const server = () => api().serverAddress();
  const token = () => api().accessToken();
  const call = (path, init = {}) => fetch(server() + path, {
    ...init,
    headers: { Authorization: `MediaBrowser Token="${token()}"`, 'Content-Type': 'application/json', ...(init.headers || {}) },
  }).then(async r => {
    const body = r.status === 204 ? null : await r.json().catch(() => null);
    if (!r.ok) throw new Error((body && body.error) || `Request failed (${r.status})`);
    return body;
  });
  const gb = (n) => !n ? '' : n >= 1e9 ? (n / 1e9).toFixed(1) + ' GB' : Math.max(1, Math.round(n / 1e6)) + ' MB';
  const detailsId = () => {
    const m = location.hash.match(/details\?id=([0-9a-f]{32})/i) || location.href.match(/details\?id=([0-9a-f]{32})/i);
    return m && m[1];
  };
  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

  async function loadSettings() {
    if (!settings && api() && token()) {
      try { settings = await call('/QualityDownload/Settings'); } catch (e) { /* signed out */ }
    }
    return settings || { replaceDownloadButton: true };
  }

  async function typeOf(id) {
    if (!(id in types)) {
      types[id] = null;
      try { types[id] = (await api().getItem(api().getCurrentUserId(), id)).Type; } catch (e) { delete types[id]; }
    }
    return types[id];
  }

  function closeMenu() {
    // Jellyfin's menus close when the browser goes back one step (they add a history step while open).
    const s = history.state;
    if (s && s.usr && Array.isArray(s.usr.dialogs) && s.usr.dialogs.length) history.back();
  }

  function toast(text, action) {
    let box = document.getElementById('qdToasts');
    if (!box) {
      box = document.createElement('div');
      box.id = 'qdToasts';
      box.style.cssText = 'position:fixed;left:50%;bottom:24px;transform:translateX(-50%);z-index:100000;display:flex;flex-direction:column;gap:8px;max-width:min(92vw,460px)';
      document.body.appendChild(box);
    }
    const t = document.createElement('div');
    t.style.cssText = 'background:#2b2b2b;color:#fff;padding:12px 16px;border-radius:8px;box-shadow:0 4px 18px rgba(0,0,0,.5);font-size:14px;display:flex;gap:14px;align-items:center';
    t.innerHTML = `<span style="flex:1">${esc(text)}</span>`;
    if (action) {
      const b = document.createElement('button');
      b.textContent = action.label;
      b.style.cssText = 'background:none;border:0;color:#00a4dc;font:inherit;font-weight:600;cursor:pointer;padding:0';
      b.onclick = () => { action.run(); t.remove(); };
      t.appendChild(b);
    }
    box.appendChild(t);
    setTimeout(() => t.remove(), action ? 20000 : 7000);
  }

  function saveFile(job) {
    const a = document.createElement('a');
    a.href = `${server()}/QualityDownload/Jobs/${job.key}/File?ApiKey=${encodeURIComponent(token())}`;
    a.download = job.fileName || '';
    document.body.appendChild(a);
    a.click();
    a.remove();
  }

  // Wait for a conversion, then download it (only while this Jellyfin tab stays open).
  async function watch(job, label) {
    if (watching[job.key]) return;
    watching[job.key] = true;
    try {
      for (;;) {
        await new Promise(r => setTimeout(r, 5000));
        const all = await call('/QualityDownload/Jobs').catch(() => null);
        const j = all && all.find(x => x.key === job.key);
        if (!j) return; // cancelled
        if (j.state === 'ready') {
          saveFile(j);
          toast(`${j.name} (${label}) is ready and downloading.`);
          return;
        }
        if (j.state === 'failed') {
          toast(`Couldn't convert ${j.name} to ${label}: ${j.error}`);
          return;
        }
      }
    } finally {
      delete watching[job.key];
    }
  }

  async function pick(id, q) {
    closeMenu();
    try {
      const job = await call('/QualityDownload/Jobs', { method: 'POST', body: JSON.stringify({ itemId: id, height: q.height }) });
      delete options[id];
      if (job.state === 'ready') {
        saveFile(job);
        return;
      }
      toast(`Converting to ${q.label}${q.estimatedBytes ? ` (about ${gb(q.estimatedBytes)})` : ''}. It downloads by itself when ready while Jellyfin is open, or later from the Downloads page.`,
        { label: 'Downloads', run: () => { location.href = `${server()}/QualityDownload/Page`; } });
      watch(job, q.label);
    } catch (e) {
      toast(e.message);
    }
  }

  function menuItem(icon, text, secondary, onClick) {
    const b = document.createElement('button');
    b.setAttribute('is', 'emby-button');
    b.type = 'button';
    b.className = 'listItem listItem-button actionSheetMenuItem emby-button qdItem';
    b.innerHTML = `<span class="actionsheetMenuItemIcon listItemIcon listItemIcon-transparent material-icons ${icon}" aria-hidden="true"></span>
      <div class="listItemBody actionsheetListItemBody"><div class="listItemBodyText actionSheetItemText">${esc(text)}</div>
      ${secondary ? `<div class="listItemBodyText secondary" style="font-size:.85em;opacity:.7">${esc(secondary)}</div>` : ''}</div>`;
    b.addEventListener('click', (e) => { e.preventDefault(); e.stopImmediatePropagation(); onClick(); }, true);
    return b;
  }

  // Fill a container with the resolution entries: Original (Jellyfin's own download), then the smaller sizes.
  async function fillResolutions(box, id, nativeDownload) {
    const loading = menuItem('hourglass_empty', 'Loading sizes…', null, () => {});
    box.appendChild(loading);
    let o;
    try {
      o = await (options[id] = options[id] || call(`/QualityDownload/Options/${id}`));
      if (!o) throw new Error('not available');
    } catch (e) {
      delete options[id];
      loading.remove();
      box.appendChild(menuItem('error_outline', "Couldn't load the sizes", e.message, () => {}));
      return;
    }
    loading.remove();
    if (nativeDownload) {
      box.appendChild(menuItem('get_app', 'Original', gb(o.originalBytes) || 'full quality', () => {
        closeFlyout();
        nativeDownload.dataset.qdBypass = '1';
        nativeDownload.click();
      }));
    }
    for (const q of o.qualities || []) {
      const j = q.job;
      const note = !j || j.state === 'failed' ? `about ${gb(q.estimatedBytes)}`
        : j.state === 'ready' ? `ready · ${gb(j.sizeBytes)}`
        : j.state === 'queued' ? 'waiting to convert' : `converting · ${Math.round(j.percent)}%`;
      box.appendChild(menuItem(j && j.state === 'ready' ? 'download_done' : 'get_app', q.label, note, () => { closeFlyout(); pick(id, q); }));
    }
    if (!o.qualities) box.appendChild(menuItem('block', 'Smaller copies', "your account can't convert video", () => {}));
    else if (!o.qualities.length) box.appendChild(menuItem('info', 'No smaller copies', 'this video is already small', () => {}));
  }

  // Phones and tablets (no hover): tapping Download swaps the menu's entries for the resolution list.
  function showResolutions(sheet, id, nativeDownload) {
    closeFlyout();
    const scroller = sheet.querySelector('.actionSheetScroller') || sheet;
    const originals = [...scroller.children];
    originals.forEach(el => { el.dataset.qdHidden = el.style.display || '-'; el.style.display = 'none'; });
    const back = () => {
      scroller.querySelectorAll('.qdItem').forEach(el => el.remove());
      originals.forEach(el => { el.style.display = el.dataset.qdHidden === '-' ? '' : el.dataset.qdHidden; delete el.dataset.qdHidden; });
    };
    scroller.appendChild(menuItem('arrow_back', 'Download', null, back));
    fillResolutions(scroller, id, nativeDownload);
  }

  // Mouse: hovering Download opens the resolution list beside the menu, like any submenu.
  const canHover = window.matchMedia('(hover: hover) and (pointer: fine)');
  let flyout = null, flyoutFor = null, hideTimer = null;
  function closeFlyout() {
    clearTimeout(hideTimer);
    if (flyout) flyout.remove();
    flyout = flyoutFor = null;
  }
  // Like a normal submenu: it closes as soon as the pointer leaves Download for anything but the list itself.
  // The short grace only covers crossing the menu's edge on the way into the list.
  function scheduleClose() {
    clearTimeout(hideTimer);
    hideTimer = setTimeout(closeFlyout, 80);
  }
  function openFlyout(entry, id, nativeDownload) {
    clearTimeout(hideTimer);
    if (flyout && flyoutFor === entry) return;
    closeFlyout();
    const sheet = entry.closest('.actionSheet');
    const host = sheet.parentElement || document.body; // inside Jellyfin's dialog, so clicks don't count as "outside"
    const style = getComputedStyle(sheet);
    flyout = document.createElement('div');
    flyout.className = 'qdFlyout';
    flyout.style.cssText = `position:fixed;z-index:100001;min-width:210px;padding:.4em 0;border-radius:${style.borderRadius || '.3em'};` +
      `background:${style.backgroundColor && style.backgroundColor !== 'rgba(0, 0, 0, 0)' ? style.backgroundColor : '#202020'};` +
      'box-shadow:0 0 20px 0 rgba(0,0,0,.6);color:inherit;visibility:hidden';
    flyoutFor = entry;
    host.appendChild(flyout);
    flyout.addEventListener('mouseenter', () => clearTimeout(hideTimer));
    flyout.addEventListener('mouseleave', (e) => {
      if (e.relatedTarget && flyoutFor && flyoutFor.contains(e.relatedTarget)) return; // back onto Download
      closeFlyout();
    });
    const place = () => {
      if (!flyout) return;
      const r = entry.getBoundingClientRect(), s = sheet.getBoundingClientRect(), w = flyout.offsetWidth, h = flyout.offsetHeight;
      const right = s.right, left = s.left - w; // flush against the menu: no gap to cross
      flyout.style.left = `${right + w <= window.innerWidth ? right : Math.max(4, left)}px`;
      flyout.style.top = `${Math.max(4, Math.min(r.top - 6, window.innerHeight - h - 4))}px`;
      flyout.style.visibility = 'visible';
    };
    place();
    fillResolutions(flyout, id, nativeDownload).then(place);
  }

  // Remember which item a ⋮ menu belongs to; intercept its Download.
  document.addEventListener('click', (e) => {
    const more = e.target.closest && e.target.closest('.itemDetailPage .btnMoreCommands');
    if (more) {
      const id = detailsId();
      menuFor = id ? { id, at: Date.now() } : null;
      if (id) {
        typeOf(id);
        loadSettings();
        options[id] = call(`/QualityDownload/Options/${id}`).catch(() => { delete options[id]; return null; });
      }
      return;
    }
    const entry = e.target.closest && e.target.closest('.actionSheet .actionSheetMenuItem[data-id="download"]');
    if (!entry) return;
    if (entry.dataset.qdBypass) { delete entry.dataset.qdBypass; return; } // "Original": Jellyfin's own download
    if (ours() && (settings || {}).replaceDownloadButton !== false) {
      e.preventDefault();
      e.stopImmediatePropagation();
      if (canHover.matches) openFlyout(entry, menuFor.id, entry);
      else showResolutions(entry.closest('.actionSheet'), menuFor.id, entry);
    }
  }, true);

  const ours = () => menuFor && Date.now() - menuFor.at < 300000 && menuFor.id === detailsId() && VIDEO.includes(types[menuFor.id]);

  // Hover: open the flyout on the Download entry (or "Download smaller"), close it when moving to another entry.
  document.addEventListener('mouseover', (e) => {
    if (!canHover.matches || !e.target.closest) return;
    const item = e.target.closest('.actionSheet.opened .actionSheetMenuItem');
    if (!item) return;
    const isOurs = ours();
    const replace = (settings || {}).replaceDownloadButton !== false;
    if (isOurs && replace && item.dataset.id === 'download') openFlyout(item, menuFor.id, item);
    else if (isOurs && !replace && item.dataset.id === 'qd-download') openFlyout(item, menuFor.id, null);
    else if (flyout && !item.classList.contains('qdItem')) closeFlyout();
  });
  document.addEventListener('mouseout', (e) => {
    if (flyout && flyoutFor && e.target.closest && e.target.closest('.actionSheetMenuItem') === flyoutFor
        && !(e.relatedTarget && (flyoutFor.contains(e.relatedTarget) || flyout.contains(e.relatedTarget)))) scheduleClose();
  });


  // While the menu is open: give Download an arrow (or add "Download smaller" next to it).
  new MutationObserver(() => {
    if (flyout && !document.querySelector('.actionSheet.opened')) closeFlyout();
    const entry = document.querySelector('.actionSheet.opened .actionSheetMenuItem[data-id="download"]');
    if (!entry || entry.dataset.qd || !menuFor || menuFor.id !== detailsId() || !VIDEO.includes(types[menuFor.id])) return;
    entry.dataset.qd = '1';
    const arrow = '<span class="material-icons chevron_right" aria-hidden="true" style="margin-left:auto;opacity:.7"></span>';
    if ((settings || {}).replaceDownloadButton !== false) {
      entry.insertAdjacentHTML('beforeend', arrow);
    } else {
      const id = menuFor.id;
      const extra = menuItem('video_settings', 'Download smaller', null, () => {
        if (canHover.matches) openFlyout(extra, id, null);
        else showResolutions(entry.closest('.actionSheet'), id, null);
      });
      extra.dataset.id = 'qd-download';
      extra.classList.remove('qdItem');
      extra.insertAdjacentHTML('beforeend', arrow);
      entry.after(extra);
    }
  }).observe(document.body, { childList: true, subtree: true });

  // Older Jellyfin layouts show a download button on the page instead of the menu entry: send it to the list page.
  setInterval(async () => {
    const id = detailsId();
    document.querySelectorAll('.qdButton').forEach(b => { if (b.dataset.id !== id) { if (b.qdOriginal) b.qdOriginal.style.display = ''; b.remove(); } });
    if (!id || !api()) return;
    const page = [...document.querySelectorAll('.itemDetailPage')].find(p => !p.classList.contains('hide'));
    const dl = page && page.querySelector('.mainDetailButtons .btnDownload');
    if (!dl || dl.classList.contains('hide') || page.querySelector('.qdButton')) return;
    if (!VIDEO.includes(await typeOf(id)) || page.querySelector('.qdButton')) return;
    const swap = (await loadSettings()).replaceDownloadButton !== false;
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'button-flat detailButton qdButton';
    b.title = swap ? 'Download' : 'Download smaller';
    b.dataset.id = id;
    b.innerHTML = `<div class="detailButton-content"><span class="material-icons detailButton-icon ${swap ? 'get_app' : 'video_settings'}" aria-hidden="true"></span></div>`;
    b.addEventListener('click', () => { location.href = `${server()}/QualityDownload/Page?id=${id}`; });
    dl.after(b);
    if (swap) { b.qdOriginal = dl; dl.style.display = 'none'; }
  }, 1000);
})();
