namespace EstirahaLibraryCopier.Core.WebView;

/// <summary>
/// Generates the non-intrusive JavaScript overlay bridge injected into WebView2 pages
/// for both Estiraha 1 (Emby Web UI) and Estiraha 2 (Web Portal).
/// Adds distinct app-owned selection checkboxes and quick-action controls next to site items
/// without interfering with native site icons or bypassing authentication.
/// </summary>
public static class WebViewSelectionBridgeScript
{
    public static string Build(string profileId, bool isEmby)
    {
        var escapedProfileId = profileId.Replace("\\", "\\\\").Replace("'", "\\'");
        var isEmbyLiteral = isEmby ? "true" : "false";

        return $$"""
(function () {
  if (window.__elcBridgeInstalled) {
    if (window.__elcBridge && window.__elcBridge.rescan) {
      window.__elcBridge.rescan();
    }
    return;
  }
  window.__elcBridgeInstalled = true;

  const PROFILE_ID = '{{escapedProfileId}}';
  const IS_EMBY = {{isEmbyLiteral}};
  const selectedIds = new Set();
  let overlayVisible = true;
  let lastItemsSignature = '';
  let lastSessionSignature = '';
  let scanTimer = null;

  const VIDEO_EXT = /\.(mp4|mkv|avi|mov|m4v|webm|ts|wmv|flv)$/i;
  const SUB_EXT = /\.(srt|ass|ssa|vtt|sub)$/i;
  const FILE_EXT = /\.(mp4|mkv|avi|mov|m4v|webm|ts|wmv|flv|srt|ass|ssa|vtt|sub|zip|rar|7z|mp3|flac|pdf|txt|nfo|jpg|jpeg|png|iso)$/i;

  function postToHost(payload) {
    try {
      if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
        window.chrome.webview.postMessage(JSON.stringify(payload));
      }
    } catch (_) {}
  }

  function injectStyles() {
    if (document.getElementById('elc-bridge-styles')) return;
    const style = document.createElement('style');
    style.id = 'elc-bridge-styles';
    style.textContent = `
      .elc-item-host { position: relative !important; }
      .elc-overlay-box {
        position: absolute;
        top: 6px;
        right: 6px;
        z-index: 99990;
        display: inline-flex;
        align-items: center;
        gap: 4px;
        background: rgba(15, 23, 42, 0.88);
        color: #fff;
        border: 1.5px solid #38bdf8;
        border-radius: 6px;
        padding: 3px 6px;
        font-family: 'Segoe UI', Tahoma, sans-serif;
        font-size: 11px;
        line-height: 1;
        box-shadow: 0 2px 8px rgba(0,0,0,0.35);
        direction: rtl;
        user-select: none;
      }
      .elc-overlay-inline {
        position: static !important;
        margin-left: 8px;
        margin-right: 4px;
        vertical-align: middle;
      }
      .elc-overlay-box.elc-selected {
        background: #0f6cbd;
        border-color: #bae6fd;
      }
      .elc-overlay-hidden .elc-overlay-box {
        display: none !important;
      }
      .elc-check-input {
        width: 15px;
        height: 15px;
        margin: 0;
        cursor: pointer;
        accent-color: #38bdf8;
      }
      .elc-menu-btn {
        background: transparent;
        border: none;
        color: #e2e8f0;
        cursor: pointer;
        font-size: 12px;
        padding: 0 3px;
        font-weight: 700;
      }
      .elc-menu-btn:hover { color: #ffffff; }
      .elc-popup-menu {
        position: fixed;
        z-index: 999999;
        background: #ffffff;
        color: #0f172a;
        border: 1px solid #cbd5e1;
        border-radius: 6px;
        box-shadow: 0 8px 24px rgba(15,23,42,0.22);
        min-width: 175px;
        padding: 4px;
        font-family: 'Segoe UI', Tahoma, sans-serif;
        font-size: 12px;
        direction: rtl;
      }
      .elc-popup-menu button {
        display: block;
        width: 100%;
        text-align: right;
        background: transparent;
        border: none;
        padding: 7px 10px;
        border-radius: 4px;
        cursor: pointer;
        color: #0f172a;
        font-family: inherit;
        font-size: 12px;
      }
      .elc-popup-menu button:hover {
        background: #eaf3fb;
        color: #0f6cbd;
      }
    `;
    (document.head || document.documentElement).appendChild(style);
  }

  function closePopupMenu() {
    const existing = document.getElementById('elc-active-popup');
    if (existing) existing.remove();
  }

  document.addEventListener('click', function () { closePopupMenu(); });

  function getEmbyDeviceId() {
    try {
      if (window.ApiClient && typeof window.ApiClient.deviceId === 'function') {
        const d = window.ApiClient.deviceId();
        if (d) return String(d);
      }
      return localStorage.getItem('_deviceId2') || localStorage.getItem('deviceId') || '';
    } catch (_) {
      return '';
    }
  }

  function pickMatchingEmbyServer(servers) {
    if (!Array.isArray(servers)) return null;
    const valid = servers.filter(s => s && s.AccessToken && s.UserId);
    if (valid.length === 0) return null;

    const currentOrigin = location.origin.toLowerCase();
    const matched = valid.find(s => {
      const addrs = [s.ManualAddress, s.LocalAddress, s.RemoteAddress];
      return addrs.some(a => {
        try { return a && new URL(a).origin.toLowerCase() === currentOrigin; } catch (_) { return false; }
      });
    });
    if (matched) return matched;

    valid.sort((a, b) => (Number(b.DateLastAccessed || 0) - Number(a.DateLastAccessed || 0)));
    return valid[0];
  }

  function extractEmbySession() {
    if (!IS_EMBY) return;
    try {
      const deviceId = getEmbyDeviceId();
      // 1. Check live Emby ApiClient if exposed on window
      if (window.ApiClient && typeof window.ApiClient.accessToken === 'function') {
        const token = window.ApiClient.accessToken();
        const userId = typeof window.ApiClient.getCurrentUserId === 'function'
          ? window.ApiClient.getCurrentUserId()
          : '';
        if (token && userId) {
          const sig = userId + ':' + String(token).slice(0, 8) + ':' + deviceId;
          if (sig !== lastSessionSignature) {
            lastSessionSignature = sig;
            postToHost({
              action: 'embySession',
              profileId: PROFILE_ID,
              pageUrl: location.href,
              embySession: {
                serverUrl: location.origin,
                userId: String(userId),
                accessToken: String(token),
                deviceId: deviceId
              }
            });
          }
          return;
        }
      }

      // 2. Check standard Emby / Jellyfin localStorage credential entries
      const keys = ['servercredentials3', 'emby_credentials', 'jellyfin_credentials'];
      for (let i = 0; i < localStorage.length; i++) {
        const k = localStorage.key(i);
        if (k && /cred/i.test(k) && !keys.includes(k)) keys.push(k);
      }

      for (const k of keys) {
        const raw = localStorage.getItem(k);
        if (!raw) continue;
        let parsed = null;
        try { parsed = JSON.parse(raw); } catch (_) { continue; }
        const srv = pickMatchingEmbyServer(parsed && parsed.Servers);
        if (srv) {
          const sig = srv.UserId + ':' + String(srv.AccessToken).slice(0, 8) + ':' + deviceId;
          if (sig !== lastSessionSignature) {
            lastSessionSignature = sig;
            postToHost({
              action: 'embySession',
              profileId: PROFILE_ID,
              pageUrl: location.href,
              embySession: {
                serverUrl: location.origin,
                userId: String(srv.UserId),
                accessToken: String(srv.AccessToken),
                deviceId: deviceId
              }
            });
          }
          return;
        }
      }
    } catch (_) {}
  }

  function extractEmbyParentIdFromUrl() {
    try {
      const full = location.href;
      const m = full.match(/[?&](?:parentId|topParentId|id)=([^&#]+)/i);
      return m ? decodeURIComponent(m[1]) : '';
    } catch (_) {
      return '';
    }
  }

  const EMBY_EXCLUDED_TYPES = new Set([
    'person', 'genre', 'musicgenre', 'studio', 'tag', 'year', 'user',
    'device', 'server', 'tvchannel', 'channel', 'program', 'livetv', 'timer'
  ]);

  function detectEmbyItems() {
    const detected = [];
    const seen = new Set();
    const candidates = document.querySelectorAll('.card[data-id], .listItem[data-id]');

    candidates.forEach(el => {
      if (detected.length >= 250) return;
      const embyId = (el.getAttribute('data-id') || '').trim();
      if (!embyId || seen.has(embyId)) return;

      // Avoid forced synchronous layout reflow (getBoundingClientRect) on hundreds of cards
      if (el.offsetParent === null) return;

      const embyType = (el.getAttribute('data-type') || '').trim();
      const lowerType = embyType.toLowerCase();
      if (lowerType && EMBY_EXCLUDED_TYPES.has(lowerType)) return;

      const titleNode = el.querySelector('.cardText-first, .cardText, .listItemBodyText, .itemName, [title]');
      let title = titleNode
        ? (titleNode.textContent || titleNode.getAttribute('title') || '').trim()
        : (el.getAttribute('aria-label') || el.getAttribute('title') || '').trim();
      if (!title) title = embyId;

      const isFolderAttr = (el.getAttribute('data-isfolder') || '').toLowerCase() === 'true';
      const isContainer = isFolderAttr || ['series', 'season', 'folder', 'boxset', 'playlist', 'collectionfolder', 'userview'].includes(lowerType);

      const kind = lowerType || (isContainer ? 'folder' : 'file');
      seen.add(embyId);

      const item = {
        id: embyId,
        title: title,
        href: location.href,
        kind: kind,
        embyItemId: embyId,
        embyType: embyType,
        isContainer: isContainer,
        isSelected: selectedIds.has(embyId)
      };

      detected.push({ item, hostEl: el, inline: el.classList.contains('listItem') });
    });

    return detected;
  }

  function detectPortalItems() {
    const detected = [];
    const seen = new Set();
    const anchors = document.querySelectorAll('a[href]');

    anchors.forEach(a => {
      const rawHref = (a.getAttribute('href') || '').trim();
      if (!rawHref || rawHref.startsWith('#') || rawHref.startsWith('?') ||
          rawHref.startsWith('javascript:') || rawHref.startsWith('mailto:') ||
          rawHref === '../' || rawHref === '..' || rawHref === './' || rawHref === '.') {
        return;
      }

      let resolved;
      try {
        resolved = new URL(rawHref, location.href);
      } catch (_) {
        return;
      }

      if (resolved.origin !== location.origin) return;
      if (resolved.href === location.href) return;
      if (resolved.pathname.length < location.pathname.length &&
          location.pathname.startsWith(resolved.pathname)) {
        return;
      }

      const key = resolved.href;
      if (seen.has(key)) return;

      const isDirPath = resolved.pathname.endsWith('/');
      const isMediaFile = FILE_EXT.test(resolved.pathname);
      const cardAncestor = a.closest('article, .card, .movie-card, .series-card, .item, .post, .grid-item, li');
      const hasPosterImg = cardAncestor ? !!cardAncestor.querySelector('img') : !!a.querySelector('img');

      // Include directory folders, direct downloadable files, or visual media cards on web portals
      if (!isDirPath && !isMediaFile && !hasPosterImg) return;

      const decodedSeg = decodeURIComponent(resolved.pathname.replace(/\/+$/, '').split('/').pop() || '');
      let title = (a.getAttribute('title') || a.textContent || '').replace(/\s+/g, ' ').trim();
      if (!title && cardAncestor) {
        const heading = cardAncestor.querySelector('h1, h2, h3, h4, .title, .name');
        if (heading) title = (heading.textContent || '').replace(/\s+/g, ' ').trim();
      }
      if (!title) title = decodedSeg || resolved.pathname;
      if (title.length > 140) title = title.slice(0, 140);

      let kind = 'file';
      let isContainer = false;
      if (isDirPath) {
        kind = 'folder';
        isContainer = true;
      } else if (VIDEO_EXT.test(resolved.pathname)) {
        kind = 'videofile';
        isContainer = false;
      } else if (SUB_EXT.test(resolved.pathname)) {
        kind = 'subtitle';
        isContainer = false;
      } else if (isMediaFile) {
        kind = 'file';
        isContainer = false;
      } else {
        // Media card pointing to a series/movie/folder detail page
        kind = 'folder';
        isContainer = true;
      }

      seen.add(key);

      const item = {
        id: key,
        title: title,
        href: key,
        kind: kind,
        embyItemId: '',
        embyType: '',
        isContainer: isContainer,
        isSelected: selectedIds.has(key)
      };

      const useCard = hasPosterImg && cardAncestor;
      detected.push({ item, hostEl: useCard ? cardAncestor : a, inline: !useCard });
    });

    return detected;
  }

  function showContextMenu(x, y, item) {
    closePopupMenu();
    const menu = document.createElement('div');
    menu.id = 'elc-active-popup';
    menu.className = 'elc-popup-menu';
    menu.style.left = Math.min(x, window.innerWidth - 195) + 'px';
    menu.style.top = Math.min(y, window.innerHeight - 165) + 'px';

    const actions = [
      {
        label: selectedIds.has(item.id) ? 'إلغاء تحديد هذا العنصر' : 'تحديد العنصر',
        cmd: 'toggleItem'
      },
      { label: 'نسخ المسلسل وحلقاته فوراً', cmd: 'downloadSeriesNow' },
      { label: 'نسخ المجلد بالكامل فوراً', cmd: 'downloadFolderNow' },
      { label: 'تحديد الكل في الصفحة', cmd: 'selectAll' },
      { label: 'إلغاء التحديد بالكامل', cmd: 'clearSelection' }
    ];

    actions.forEach(act => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.textContent = act.label;
      btn.addEventListener('click', function (ev) {
        ev.preventDefault();
        ev.stopPropagation();
        closePopupMenu();

        if (act.cmd === 'toggleItem') {
          setItemSelected(item, !selectedIds.has(item.id));
        } else if (act.cmd === 'selectAll') {
          window.__elcBridge.selectAll();
        } else if (act.cmd === 'clearSelection') {
          window.__elcBridge.clearSelection();
        } else {
          setItemSelected(item, true);
          postToHost({
            action: 'contextAction',
            profileId: PROFILE_ID,
            pageUrl: location.href,
            pageTitle: document.title || '',
            contextCommand: act.cmd,
            item: item
          });
        }
      });
      menu.appendChild(btn);
    });

    document.body.appendChild(menu);
  }

  function setItemSelected(item, isSelected) {
    if (isSelected) selectedIds.add(item.id);
    else selectedIds.delete(item.id);

    item.isSelected = isSelected;
    document.querySelectorAll('.elc-overlay-box').forEach(box => {
      if (box.getAttribute('data-elc-id') === item.id) {
        box.classList.toggle('elc-selected', isSelected);
        const cb = box.querySelector('input[type="checkbox"]');
        if (cb) cb.checked = isSelected;
      }
    });

    postToHost({
      action: 'selectionChanged',
      profileId: PROFILE_ID,
      pageUrl: location.href,
      item: item,
      selected: isSelected
    });
  }

  function attachOverlay(entry) {
    const { item, hostEl, inline } = entry;
    const existing = hostEl.querySelector(':scope > .elc-overlay-box[data-elc-id="' + CSS.escape(item.id) + '"]') ||
                     (inline && hostEl.previousElementSibling &&
                      hostEl.previousElementSibling.classList &&
                      hostEl.previousElementSibling.classList.contains('elc-overlay-box') &&
                      hostEl.previousElementSibling.getAttribute('data-elc-id') === item.id
                      ? hostEl.previousElementSibling : null);

    if (existing) {
      existing.classList.toggle('elc-selected', selectedIds.has(item.id));
      const cb = existing.querySelector('input[type="checkbox"]');
      if (cb) cb.checked = selectedIds.has(item.id);
      return;
    }

    const box = document.createElement('span');
    box.className = 'elc-overlay-box' + (inline ? ' elc-overlay-inline' : '') + (selectedIds.has(item.id) ? ' elc-selected' : '');
    box.setAttribute('data-elc-id', item.id);
    box.title = 'تحديد للنسخ — EstirahaLibraryCopier';

    const cb = document.createElement('input');
    cb.type = 'checkbox';
    cb.className = 'elc-check-input';
    cb.checked = selectedIds.has(item.id);
    cb.addEventListener('click', function (ev) {
      ev.stopPropagation();
    });
    cb.addEventListener('change', function (ev) {
      ev.stopPropagation();
      setItemSelected(item, cb.checked);
    });

    const menuBtn = document.createElement('button');
    menuBtn.type = 'button';
    menuBtn.className = 'elc-menu-btn';
    menuBtn.textContent = '⋮';
    menuBtn.title = 'خيارات النسخ لهذا العنصر';
    menuBtn.addEventListener('click', function (ev) {
      ev.preventDefault();
      ev.stopPropagation();
      showContextMenu(ev.clientX, ev.clientY, item);
    });

    box.addEventListener('click', function (ev) {
      ev.stopPropagation();
    });

    box.appendChild(cb);
    box.appendChild(menuBtn);

    if (inline && hostEl.parentNode) {
      hostEl.parentNode.insertBefore(box, hostEl);
    } else {
      hostEl.classList.add('elc-item-host');
      hostEl.appendChild(box);
    }
  }

  let currentDetected = [];
  let isScanning = false;

  function isOwnOverlayNode(node) {
    if (!node || node.nodeType !== 1) return false;
    return node.id === 'elc-bridge-styles' ||
           node.id === 'elc-active-popup' ||
           (node.classList && (node.classList.contains('elc-overlay-box') || node.classList.contains('elc-popup-menu')));
  }

  function scanPage() {
    if (isScanning) return;
    isScanning = true;
    try {
      observer.disconnect();
      injectStyles();
      extractEmbySession();

      const entries = IS_EMBY ? detectEmbyItems() : detectPortalItems();
      currentDetected = entries.map(e => e.item);
      entries.forEach(attachOverlay);

      const sig = location.href + '|' + currentDetected.map(i => i.id + ':' + i.title).join('|');
      if (sig !== lastItemsSignature) {
        lastItemsSignature = sig;
        postToHost({
          action: 'pageItems',
          profileId: PROFILE_ID,
          pageUrl: location.href,
          pageTitle: document.title || '',
          embyParentId: IS_EMBY ? extractEmbyParentIdFromUrl() : '',
          items: currentDetected
        });
      }
    } catch (_) {
    } finally {
      isScanning = false;
      if (document.body) {
        observer.observe(document.body, { childList: true, subtree: true });
      }
    }
  }

  function scheduleScan() {
    if (isScanning) return;
    if (scanTimer) clearTimeout(scanTimer);
    scanTimer = setTimeout(scanPage, 650);
  }

  window.__elcBridge = {
    rescan: function () {
      lastItemsSignature = '';
      scanPage();
    },
    selectAll: function () {
      currentDetected.forEach(item => setItemSelected(item, true));
    },
    clearSelection: function () {
      const prev = Array.from(selectedIds);
      selectedIds.clear();
      document.querySelectorAll('.elc-overlay-box').forEach(box => {
        box.classList.remove('elc-selected');
        const cb = box.querySelector('input[type="checkbox"]');
        if (cb) cb.checked = false;
      });
      prev.forEach(id => {
        const found = currentDetected.find(i => i.id === id);
        if (found) found.isSelected = false;
      });
      postToHost({
        action: 'contextAction',
        profileId: PROFILE_ID,
        contextCommand: 'clearedAllInPage',
        pageUrl: location.href
      });
    },
    setItemSelectedById: function (id, isSelected) {
      const found = currentDetected.find(i => i.id === id);
      if (found) {
        setItemSelected(found, !!isSelected);
      } else {
        if (isSelected) selectedIds.add(id);
        else selectedIds.delete(id);
      }
    },
    selectCurrentFolder: function () {
      postToHost({
        action: 'contextAction',
        profileId: PROFILE_ID,
        contextCommand: 'selectCurrentFolder',
        pageUrl: location.href,
        pageTitle: document.title || '',
        embyParentId: IS_EMBY ? extractEmbyParentIdFromUrl() : ''
      });
    },
    toggleOverlay: function (visible) {
      overlayVisible = !!visible;
      document.documentElement.classList.toggle('elc-overlay-hidden', !overlayVisible);
    }
  };

  const observer = new MutationObserver(function (mutations) {
    if (isScanning) return;
    let hasExternalChange = false;
    for (let i = 0; i < mutations.length; i++) {
      const m = mutations[i];
      if (isOwnOverlayNode(m.target)) continue;
      for (let j = 0; j < m.addedNodes.length; j++) {
        if (!isOwnOverlayNode(m.addedNodes[j])) {
          hasExternalChange = true;
          break;
        }
      }
      if (hasExternalChange) break;
    }
    if (hasExternalChange) scheduleScan();
  });

  if (document.body) {
    observer.observe(document.body, { childList: true, subtree: true });
  }
  window.addEventListener('hashchange', scheduleScan);
  window.addEventListener('popstate', scheduleScan);
  setInterval(function () {
    if (!lastSessionSignature) extractEmbySession();
  }, 4000);
  setTimeout(scanPage, 400);
})();
""";
    }
}
