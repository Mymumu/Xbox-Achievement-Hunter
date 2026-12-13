(() => {
  'use strict';

  const t = (key, params) => (window.I18n ? window.I18n.t(key, params) : key);

  // --- C# WebView2 Bridge ---
  let reqSeq = 1;
  const pendingRequests = new Map();

  function invokeHost(action, payload = {}) {
    return new Promise((resolve, reject) => {
      const id = String(reqSeq++);
      pendingRequests.set(id, { resolve, reject });
      window.chrome.webview.postMessage({ id, action, payload });
    });
  }

  window.chrome.webview.addEventListener('message', (event) => {
    const msg = event.data;
    if (!msg) return;
    if (msg.type === 'response' && msg.id && pendingRequests.has(msg.id)) {
      const { resolve, reject } = pendingRequests.get(msg.id);
      pendingRequests.delete(msg.id);
      if (msg.ok) resolve(msg.data);
      else reject(new Error(msg.error || 'Operation failed'));
    } else if (msg.type === 'event') {
      handleHostEvent(msg.event, msg.data);
    }
  });

  // --- Application State ---
  const LIBRARY_CHUNK_SIZE = 60;
  let libraryObserver = null;

  const state = {
    appVersion: '1.12.0',
    platform: window.__XAH_PLATFORM || 'windows',
    supportsLocalGames: (window.__XAH_PLATFORM || 'windows') === 'windows',
    settingsTab: 'general',
    isLoggedIn: false,
    hasStoreCollectionsAuth: false,
    needsStoreAuthForOwned: false,
    storeAccounts: [],
    storeBannerDismissed: sessionStorage.getItem('xah_store_banner_dismissed') === '1',
    dismissedLostSignature: localStorage.getItem('xah_dismissed_lost_sig') || '',
    isAuthorizingStore: false,
    profile: null,
    lastSyncUtc: '',
    cachePath: '',
    games: [],
    installedGames: [],
    isSyncing: false,
    theme: localStorage.getItem('xah_theme') === 'light' ? 'light' : 'dark',
    activeTab: 'tracker', // tracker | local | stats
    returnTab: 'tracker',
    lastViewedTitleId: '',
    lastViewedLocalId: '',
    lastOpenedFromRecent: false,
    savedScrollY: { tracker: 0, local: 0, stats: 0, statsTimeline: 0, statsRarest: 0 },

    // Library UI filters & progressive chunk rendering
    libraryFilter: 'all', // all | incomplete | completed | newdlc | almost | watchlist | installed | ignored
    platformFilter: 'all',
    ownerFilter: 'all',
    sortBy: 'recent',
    searchQuery: '',
    hideZeroG: true,
    viewMode: 'grid', // grid | list
    recentCollapsed: false,
    renderedGamesList: [],
    renderedGamesCount: 0,

    // Local Library UI filters
    localFilter: 'all', // all | incomplete | completed | unstarted
    localSort: 'recent',
    localSearch: '',

    // Stats overview cache
    statsOverview: null,
    statsShowcaseTab: 'rarest', // rarest | playtime
    statsCollapsed: (() => {
      try { return JSON.parse(localStorage.getItem('xah_stats_collapsed') || '{}') || {}; }
      catch { return {}; }
    })(),
    selectedRecapYear: null,
    expandedRecapWallYears: new Set(),

    // Translator config
    translatorConfig: null,

    // Game Detail UI state
    activeGame: null,
    activeAchievements: [],
    achLang: 'en', // ALWAYS resets to 'en' when opening a game!
    achFilter: 'all', // all | locked | unlocked | secret | rare
    achFilterUserTouched: false,
    achSort: 'lockedFirst',
    achSearch: '',
    showSecrets: true,
    revealedSecrets: new Set(),
    isLoadingAch: false,
    isTranslating: false,
    detailHeaderPinned: localStorage.getItem('xah_detail_header_pinned') === '1',
    achLayout: localStorage.getItem('xah_ach_layout') === 'list' ? 'list' : 'grid',
    autoTranslatedTitles: new Set(),

    // Remote Install to Console modal state
    remoteInstallGame: null,
    remoteInstallData: null,
    isLoadingRemoteInstall: false
  };

  const $ = (id) => document.getElementById(id);

  // --- Theme ---
  function applyTheme(theme, notifyHost = true) {
    const normalized = theme === 'light' ? 'light' : 'dark';
    state.theme = normalized;
    document.documentElement.dataset.theme = normalized;
    localStorage.setItem('xah_theme', normalized);

    const icon = $('themeToggleIcon');
    const label = $('themeToggleLabel');
    if (icon && label) {
      if (normalized === 'dark') {
        icon.textContent = '☀️';
        label.textContent = t('theme.toLight');
      } else {
        icon.textContent = '🌙';
        label.textContent = t('theme.toDark');
      }
    }

    document.querySelectorAll('#themeSegment .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-theme-choice') === normalized);
    });

    if (notifyHost) {
      invokeHost('setTheme', { theme: normalized }).catch(() => {});
    }
  }

  // --- Utilities ---
  function esc(str) {
    if (str == null) return '';
    return String(str)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function showToast(message, type = 'info', durationMs = 3200) {
    const stack = $('toastStack');
    const el = document.createElement('div');
    el.className = `toast ${type}`;
    el.textContent = message;
    stack.appendChild(el);
    setTimeout(() => {
      el.style.opacity = '0';
      el.style.transform = 'translateY(6px)';
      el.style.transition = 'all 0.2s ease';
      setTimeout(() => el.remove(), 220);
    }, durationMs);
  }

  function formatPlaytime(minutes, compact = false) {
    if (minutes == null || Number.isNaN(Number(minutes)) || minutes < 0) return '';
    const m = Math.round(Number(minutes));
    if (m === 0) return t('time.less1Min');
    if (m < 60) return t('time.mins', { n: m });
    const hours = Math.floor(m / 60);
    const remMin = m % 60;
    if (compact) {
      if (hours >= 100) return t('time.hrs', { n: hours });
      const dec = (m / 60).toFixed(1).replace(/\.0$/, '');
      return t('time.hrs', { n: dec });
    }
    return remMin > 0 ? t('time.hrsMins', { h: hours, m: remMin }) : t('time.hrs', { n: hours });
  }

  function formatDiskSize(bytes) {
    if (!bytes || bytes <= 0) return '';
    const gb = bytes / (1024 * 1024 * 1024);
    if (gb >= 1) return `${gb.toFixed(gb >= 10 ? 1 : 2)} GB`;
    const mb = bytes / (1024 * 1024);
    return `${Math.max(1, Math.round(mb))} MB`;
  }

  function formatRelativeTime(isoStr) {
    if (!isoStr) return t('time.unknown');
    const d = new Date(isoStr);
    if (Number.isNaN(d.getTime()) || d.getFullYear() < 1990) return t('time.unknown');
    const diffMs = Date.now() - d.getTime();
    const diffMin = Math.floor(diffMs / 60000);
    if (diffMin < 1) return t('time.justNow');
    if (diffMin < 60) return t('time.minAgo', { n: diffMin });
    const diffHr = Math.floor(diffMin / 60);
    if (diffHr < 24) return t('time.hrAgo', { n: diffHr });
    const diffDay = Math.floor(diffHr / 24);
    if (diffDay === 1) return t('time.yesterday');
    if (diffDay < 30) return t('time.dayAgo', { n: diffDay });
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, '0');
    const day = String(d.getDate()).padStart(2, '0');
    return `${y}/${m}/${day}`;
  }

  function formatDateTime(isoStr) {
    if (!isoStr) return '';
    const d = new Date(isoStr);
    if (Number.isNaN(d.getTime()) || d.getFullYear() < 1990) return '';
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, '0');
    const day = String(d.getDate()).padStart(2, '0');
    const hh = String(d.getHours()).padStart(2, '0');
    const mm = String(d.getMinutes()).padStart(2, '0');
    return `${y}/${m}/${day} ${hh}:${mm}`;
  }

  function isZhUi() {
    return (window.I18n?.code || 'zh-CN').toLowerCase().startsWith('zh');
  }

  function getPrimaryGameTitle(g) {
    if (!isZhUi()) return g.nameEn || g.nameZh || 'Unknown Title';
    return g.nameZh && g.nameZh.trim() ? g.nameZh : (g.nameEn || 'Unknown Title');
  }

  function getSecondaryGameTitle(g) {
    if (!g.nameZh || !g.nameEn) return '';
    if (g.nameZh.trim().toLowerCase() === g.nameEn.trim().toLowerCase()) return '';
    return isZhUi() ? g.nameEn : g.nameZh;
  }

  function formatPlatforms(devices) {
    if (!devices || devices.length === 0) return ['Xbox'];
    const labels = [];
    const has = (k) => devices.some((d) => d.toLowerCase().includes(k));
    if (has('xboxseries')) labels.push('XSX/S');
    if (has('xboxone')) labels.push('Xbox One');
    if (has('pc')) labels.push('PC');
    if (has('win32')) labels.push('Win32');
    if (has('xbox360')) labels.push('Xbox 360');
    return labels.length > 0 ? labels.slice(0, 3) : devices.slice(0, 2);
  }

  function matchesPlatform(game, filter) {
    if (filter === 'all') return true;
    const devs = (game.devices || []).map((d) => d.toLowerCase());
    if (filter === 'xbox') return devs.some((d) => d.includes('xboxseries') || d.includes('xboxone'));
    if (filter === 'pc') return devs.some((d) => d === 'pc');
    if (filter === 'xbox360') return devs.some((d) => d.includes('xbox360'));
    if (filter === 'win32') return devs.some((d) => d.includes('win32'));
    return true;
  }

  function formatStatusBadgeContent(st) {
    if (st && st.cls === 'badge-complete') {
      const label = (st.text || '').replace(/^[✦🏆✨]\s*/, '').trim() || (isZhUi() ? '神话' : 'Mythic');
      return `${mythicIconSvg(12)}<span>${esc(label)}</span>`;
    }
    return esc(st?.text || '');
  }

  function getGameStatusInfo(g) {
    if (g.isUnplayedOwned) {
      return { text: t('badge.unplayedOwned'), cls: 'badge-owned-unplayed', progressCls: '' };
    }
    if (!g.hasAchievements) {
      return { text: t('badge.noAch'), cls: 'badge-incomplete', progressCls: '' };
    }
    if (g.lostCompletionAlert) {
      const extra = g.newGamerscoreAddedSince100 > 0 ? ` +${g.newGamerscoreAddedSince100}G` : '';
      return { text: t('badge.newAch', { extra }), cls: 'badge-alert', progressCls: 'alert' };
    }
    if (g.isCompleted100) {
      return { text: t('badge.complete'), cls: 'badge-complete', progressCls: 'complete' };
    }
    if (g.suspectedNewDlc) {
      const remG = Math.max(0, g.totalGamerscore - g.currentGamerscore);
      return { text: t('badge.suspectDlc', { g: remG }), cls: 'badge-suspect', progressCls: 'alert' };
    }
    if (g.totalAchievements > 0) {
      const remAch = Math.max(0, g.totalAchievements - g.currentAchievements);
      return { text: t('badge.remAch', { n: remAch }), cls: 'badge-incomplete', progressCls: '' };
    }
    const remG = Math.max(0, g.totalGamerscore - g.currentGamerscore);
    return { text: t('badge.remG', { g: remG }), cls: 'badge-incomplete', progressCls: '' };
  }

  function findInstalledMatchForGame(game) {
    if (!game || !state.installedGames.length) return null;
    const tid = (game.titleId || '').toLowerCase();
    const pfn = (game.pfn || '').toLowerCase();
    return state.installedGames.find((loc) =>
      (tid && loc.titleId && loc.titleId.toLowerCase() === tid) ||
      (pfn && loc.packageFamilyName && loc.packageFamilyName.toLowerCase() === pfn)
    ) || null;
  }

  function findXboxMatchForInstalled(loc) {
    if (!loc || !state.games.length) return null;
    const tid = (loc.titleId || '').toLowerCase();
    const pfn = (loc.packageFamilyName || '').toLowerCase();
    const dName = (loc.displayName || '').toLowerCase();
    return state.games.find((g) =>
      (tid && g.titleId && g.titleId.toLowerCase() === tid) ||
      (pfn && g.pfn && g.pfn.toLowerCase() === pfn)
    ) || state.games.find((g) =>
      dName && ((g.nameEn || '').toLowerCase() === dName || (g.nameZh || '').toLowerCase() === dName)
    ) || null;
  }

  async function launchInstalledGame(loc) {
    if (!loc) return;
    try {
      await invokeHost('launchLocalGame', {
        aumid: loc.launchAumid || '',
        fallbackExe: loc.fallbackExePath || ''
      });
      showToast(`🚀 ${loc.displayName}`, 'success', 3000);
    } catch (err) {
      showToast(`启动失败：${err.message}`, 'error', 5000);
    }
  }

  async function uninstallInstalledGame(loc) {
    if (!loc) return;
    const ok = confirm(isZhUi()
      ? `确定要卸载本地游戏《${loc.displayName}》吗？\n（卸载后不会影响你的云端存档与 Xbox 成就记录）`
      : `Uninstall "${loc.displayName}" from this PC?\n(Your Xbox cloud saves and achievements remain safe.)`);
    if (!ok) return;

    showToast(isZhUi() ? `正在卸载《${loc.displayName}》...` : `Uninstalling ${loc.displayName}...`, 'info', 3500);
    try {
      const res = await invokeHost('uninstallLocalGame', { packageFullName: loc.packageFullName || '' });
      if (Array.isArray(res?.installedGames)) {
        state.installedGames = res.installedGames;
      } else {
        state.installedGames = state.installedGames.filter((x) => x.id !== loc.id);
      }
      renderLocalLibraryAll();
      updateFilterCounts();
      renderLibraryList();
      if (state.activeGame) renderDetailHero();
      showToast(isZhUi() ? `已卸载《${loc.displayName}》` : `Uninstalled ${loc.displayName}`, 'success', 3000);
    } catch (err) {
      showToast(err.message, 'error', 5500);
    }
  }

  // --- Host Event Handler ---
  function handleHostEvent(eventName, data) {
    if (eventName === 'syncProgress' && data?.message) {
      $('syncStatusText').textContent = data.message;
      const loginDetail = $('loginProgressDetail');
      if (loginDetail) loginDetail.textContent = data.message;
    } else if (eventName === 'gameUpdated' && data?.titleId) {
      const idx = state.games.findIndex((g) => g.titleId === data.titleId);
      if (idx >= 0) {
        state.games[idx] = data;
        if (state.activeGame && state.activeGame.titleId === data.titleId) {
          state.activeGame = data;
          renderDetailHero();
        }
        renderRecentSpotlight();
        updateHeaderStats();
        updateFilterCounts();
        renderLibraryList();
      }
    } else if (eventName === 'lostCompletionAlert' && data?.titles?.length) {
      showToast(`🚨 ${t('banner.lostTitle', { n: data.titles.length })} ${data.titles.slice(0, 2).join('、')}`, 'error', 6000);
    } else if (eventName === 'storeAuthCode' && data?.userCode) {
      try { navigator.clipboard.writeText(data.userCode); } catch {}
      const msg = t('banner.storeWaiting', { code: data.userCode });
      $('syncStatusText').textContent = msg;
      const desc = $('storeAuthBannerDesc');
      if (desc) desc.textContent = msg;
      showToast(msg, 'info', 8000);
    }
  }

  function hideBootSplash() {
    const splash = $('appBootSplash');
    if (!splash || splash.classList.contains('hidden')) return;
    splash.classList.add('fade-out');
    setTimeout(() => splash.classList.add('hidden'), 280);
  }

  // --- Bootstrap & Auth ---
  async function bootstrap() {
    try {
      await window.I18n.init(invokeHost);
      populateLanguageSelector();
      applyTheme(state.theme, true);
      applyPlatformCapabilities();

      const statusEl = $('bootSplashStatus');
      if (statusEl) {
        statusEl.textContent = isZhUi() ? '正在加载本地游戏库与成就数据...' : 'Loading local game library & achievements...';
      }

      const data = await invokeHost('bootstrap');
      applyBootstrapData(data);
      hideBootSplash();

      // Load translator config quietly for Settings modal
      loadTranslatorConfig();

      if (data.isLoggedIn) {
        if (!data.games || data.games.length === 0) {
          await syncLibrary();
        } else if (data.authError) {
          showToast(data.authError, 'error', 5000);
        } else {
          const ageMin = data.lastSyncUtc ? (Date.now() - new Date(data.lastSyncUtc).getTime()) / 60000 : 9999;
          const missingPlaytime = !data.games.some((g) => g.minutesPlayed != null);
          if (ageMin > 15 || missingPlaytime) {
            syncLibrary({ quiet: true });
          }
        }
      }
    } catch (err) {
      hideBootSplash();
      showToast(`Init error: ${err.message}`, 'error', 5000);
      showLoginView();
    }
  }

  function applyStatsCollapsedUi() {
    document.querySelectorAll('[data-stats-panel]').forEach((panel) => {
      const key = panel.getAttribute('data-stats-panel');
      if (!key) return;
      const collapsed = !!state.statsCollapsed[key];
      panel.classList.toggle('is-collapsed', collapsed);
      const btn = panel.querySelector(`[data-collapse-stats="${key}"]`);
      if (btn) {
        btn.textContent = collapsed ? t('recent.expand') : t('recent.collapse');
        btn.setAttribute('aria-expanded', collapsed ? 'false' : 'true');
      }
    });
  }

  function canSwipeBackNow() {
    if ($('remoteInstallModal') && !$('remoteInstallModal').classList.contains('hidden')) return true;
    if ($('settingsModal') && !$('settingsModal').classList.contains('hidden')) return true;
    if ($('detailView') && !$('detailView').classList.contains('hidden')) return true;
    if ($('statsView') && !$('statsView').classList.contains('hidden')) return true;
    return false;
  }

  function performSwipeBackAction() {
    hideContextMenu();
    if ($('remoteInstallModal') && !$('remoteInstallModal').classList.contains('hidden')) {
      $('remoteInstallModal').classList.add('hidden');
      return;
    }
    if ($('settingsModal') && !$('settingsModal').classList.contains('hidden')) {
      $('settingsModal').classList.add('hidden');
      return;
    }
    if ($('detailView') && !$('detailView').classList.contains('hidden')) {
      returnFromDetailView();
      return;
    }
    if ($('statsView') && !$('statsView').classList.contains('hidden')) {
      showLibraryView();
    }
  }

  window.__xahHandleHardwareBack = function () {
    if (canSwipeBackNow()) {
      performSwipeBackAction();
      return true;
    }
    return false;
  };

  function isInsideHorizontalScroller(target) {
    let el = target instanceof Element ? target : null;
    while (el && el !== document.body) {
      const tag = el.tagName;
      if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return true;
      if (el.scrollWidth > el.clientWidth + 6) {
        const style = window.getComputedStyle(el);
        if (style.overflowX === 'auto' || style.overflowX === 'scroll') return true;
      }
      el = el.parentElement;
    }
    return false;
  }

  function initSwipeBackGesture() {
    const indicator = $('swipeBackIndicator');
    let tracking = false;
    let decided = false;
    let isSwipe = false;
    let startX = 0;
    let startY = 0;
    let startTime = 0;
    let fromEdge = false;
    let lastDx = 0;

    function resetIndicator() {
      if (!indicator) return;
      indicator.classList.remove('visible', 'ready');
      indicator.style.transform = '';
      indicator.style.opacity = '';
    }

    document.addEventListener('touchstart', (e) => {
      if (e.touches.length !== 1) { tracking = false; resetIndicator(); return; }
      if (!canSwipeBackNow()) { tracking = false; return; }
      const touch = e.touches[0];
      startX = touch.clientX;
      startY = touch.clientY;
      startTime = Date.now();
      fromEdge = startX <= 48;
      // Ignore horizontal scrollers unless user starts right at the left edge
      if (!fromEdge && isInsideHorizontalScroller(e.target)) {
        tracking = false;
        return;
      }
      tracking = true;
      decided = false;
      isSwipe = false;
      lastDx = 0;
    }, { passive: true });

    document.addEventListener('touchmove', (e) => {
      if (!tracking || e.touches.length !== 1) return;
      const touch = e.touches[0];
      const dx = touch.clientX - startX;
      const dy = touch.clientY - startY;

      if (!decided) {
        if (Math.abs(dx) < 10 && Math.abs(dy) < 10) return;
        decided = true;
        const ratio = fromEdge ? 1.35 : 1.9;
        isSwipe = dx > 0 && dx > Math.abs(dy) * ratio;
        if (!isSwipe) {
          tracking = false;
          resetIndicator();
          return;
        }
      }

      if (!isSwipe) return;
      lastDx = Math.max(0, dx);
      const threshold = fromEdge ? 68 : 92;
      const progress = Math.min(1, lastDx / threshold);
      if (indicator) {
        indicator.classList.add('visible');
        indicator.classList.toggle('ready', lastDx >= threshold);
        const shift = Math.min(54, lastDx * 0.52);
        indicator.style.transform = `translate3d(${shift - 44}px, -50%, 0)`;
        indicator.style.opacity = String(Math.min(1, 0.25 + progress * 0.75));
      }
    }, { passive: true });

    const finishSwipe = () => {
      if (!tracking) return;
      const elapsed = Math.max(1, Date.now() - startTime);
      const velocity = lastDx / elapsed;
      const threshold = fromEdge ? 68 : 92;
      const triggered = isSwipe && (lastDx >= threshold || (fromEdge && lastDx >= 44 && velocity >= 0.45));
      tracking = false;
      decided = false;
      isSwipe = false;
      lastDx = 0;
      resetIndicator();
      if (triggered) performSwipeBackAction();
    };

    document.addEventListener('touchend', finishSwipe, { passive: true });
    document.addEventListener('touchcancel', () => {
      tracking = false;
      decided = false;
      isSwipe = false;
      lastDx = 0;
      resetIndicator();
    }, { passive: true });
  }

  function populateLanguageSelector() {
    const sel = $('settingsLanguageSelect');
    if (!sel || !window.I18n) return;
    sel.innerHTML = window.I18n.locales.map((l) =>
      `<option value="${esc(l.code)}" ${l.code === window.I18n.code ? 'selected' : ''}>${esc(l.nativeName)}${l.isCustom ? ' (Custom)' : ''}</option>`
    ).join('');
  }

  async function loadTranslatorConfig() {
    try {
      const cfg = await invokeHost('getTranslatorConfig');
      state.translatorConfig = cfg;
      applyTranslatorConfigToForm(cfg);
    } catch {}
  }

  function applyTranslatorConfigToForm(cfg) {
    if (!cfg) return;
    const provider = cfg.provider || 'free_auto';
    $('translatorProviderSelect').value = provider;
    $('translatorBaseUrlInput').value = cfg.baseUrl || 'https://api.openai.com/v1';
    $('translatorModelInput').value = cfg.model || 'gpt-4o-mini';
    $('translatorApiKeyInput').value = '';

    const hint = $('translatorSavedKeyHint');
    if (cfg.hasApiKey && cfg.apiKeyPreview) {
      hint.textContent = isZhUi() ? `已保存密钥：${cfg.apiKeyPreview}` : `Saved key: ${cfg.apiKeyPreview}`;
      hint.classList.remove('hidden');
    } else {
      hint.classList.add('hidden');
    }
    updateTranslatorFieldsVisibility(provider);
  }

  function updateTranslatorFieldsVisibility(provider) {
    $('translatorApiFields').classList.toggle('hidden', provider === 'free_auto');
    $('translatorOpenAiFields').classList.toggle('hidden', provider !== 'openai_compat');
  }

  function openStoreUrlForProductId(sid) {
    if (!sid) return;
    if (state.platform === 'ios' || state.platform === 'android') {
      invokeHost('openUrl', { url: `https://www.xbox.com/games/store/-/${encodeURIComponent(sid)}` });
    } else {
      invokeHost('openUrl', { url: `ms-windows-store://pdp/?ProductId=${encodeURIComponent(sid)}` });
    }
  }

  function applyPlatformCapabilities() {
    const isIos = state.platform === 'ios';
    const isAndroid = state.platform === 'android';
    const isMobile = isIos || isAndroid;
    const supportsLocal = !!state.supportsLocalGames;

    document.body.classList.toggle('platform-ios', isMobile);
    document.body.classList.toggle('platform-android', isAndroid);
    document.body.classList.toggle('no-local-games', !supportsLocal);

    const localNav = document.querySelector('#mainNavTabs .nav-tab[data-nav="local"]');
    if (localNav) localNav.classList.toggle('hidden', !supportsLocal);

    const installedPill = document.querySelector('#libraryFilterPills .pill[data-filter="installed"]');
    if (installedPill) installedPill.classList.toggle('hidden', !supportsLocal);

    if (!supportsLocal) {
      $('loginLocalHint')?.classList.add('hidden');
      if (state.activeTab === 'local') state.activeTab = 'tracker';
      if (state.libraryFilter === 'installed') state.libraryFilter = 'all';
    }

    if (isMobile) {
      $('openLocalesDirBtn')?.classList.add('hidden');
      $('openCacheDirBtn')?.classList.add('hidden');
      $('quickFlipLangBtn')?.classList.add('hidden');
      const backBtn = $('backToLibraryBtn');
      if (backBtn) {
        backBtn.textContent = isZhUi() ? '← 返回游戏库' : '← Back';
      }
      const metaTip = document.querySelector('.meta-tip');
      if (metaTip) {
        metaTip.textContent = isZhUi()
          ? '提示：点击游戏卡片查看双语成就详情与远程下载到主机'
          : 'Tip: Tap any game to view bilingual achievements or remote install to console';
      }
    }
  }

  function applyBootstrapData(data) {
    if (data.appVersion) state.appVersion = data.appVersion;
    if (data.platform) state.platform = data.platform;
    if (typeof data.supportsLocalGames === 'boolean') {
      state.supportsLocalGames = data.supportsLocalGames;
    }
    applyPlatformCapabilities();

    state.isLoggedIn = !!data.isLoggedIn;
    state.hasStoreCollectionsAuth = !!data.hasStoreCollectionsAuth;
    state.needsStoreAuthForOwned = !!data.needsStoreAuthForOwned;
    if (Array.isArray(data.storeAccounts)) {
      state.storeAccounts = data.storeAccounts;
    }
    state.profile = data.profile || null;
    state.lastSyncUtc = data.lastSyncUtc || '';
    state.cachePath = data.cachePath || '';
    state.games = Array.isArray(data.games) ? data.games : [];
    if (Array.isArray(data.installedGames)) {
      state.installedGames = state.supportsLocalGames ? data.installedGames : [];
    }

    $('navLocalCount').textContent = String(state.installedGames.length);
    if (state.supportsLocalGames && state.installedGames.length > 0) {
      $('loginLocalHintText').textContent = t('login.localHint', { n: state.installedGames.length });
      $('loginLocalHint').classList.remove('hidden');
    } else {
      $('loginLocalHint').classList.add('hidden');
    }

    if (state.isLoggedIn || state.games.length > 0) {
      renderProfileAndHeader();
      renderLibraryAll();
      if (state.supportsLocalGames) renderLocalLibraryAll();
      if (state.supportsLocalGames && state.activeTab === 'local') showLocalGamesView();
      else if (state.activeTab === 'stats') showStatsView();
      else showLibraryView();
    } else {
      if (state.supportsLocalGames && state.activeTab === 'local') {
        renderLocalLibraryAll();
        showLocalGamesView();
      } else {
        showLoginView();
      }
    }
  }

  function updateNavTabsUi() {
    document.querySelectorAll('#mainNavTabs .nav-tab').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-nav') === state.activeTab);
    });
  }

  function hideAllViews() {
    $('loginView').classList.add('hidden');
    $('libraryView').classList.add('hidden');
    $('localGamesView').classList.add('hidden');
    $('statsView').classList.add('hidden');
    $('detailView').classList.add('hidden');
    const compactBar = $('detailCompactStickyBar');
    if (compactBar) {
      compactBar.classList.add('hidden');
      compactBar.setAttribute('aria-hidden', 'true');
    }
  }

  function showLoginView() {
    state.activeTab = 'tracker';
    state.activeGame = null;
    updateNavTabsUi();
    hideAllViews();
    $('loginView').classList.remove('hidden');
    $('profilePill').classList.add('hidden');
    $('syncBtn').classList.add('hidden');
    $('settingsBtn').classList.add('hidden');
    $('syncStatusText').textContent = '';
  }

  function showLibraryView() {
    state.activeTab = 'tracker';
    state.activeGame = null;
    updateNavTabsUi();
    hideAllViews();
    $('libraryView').classList.remove('hidden');
    $('profilePill').classList.remove('hidden');
    $('syncBtn').classList.remove('hidden');
    $('settingsBtn').classList.remove('hidden');
  }

  function showLocalGamesView() {
    state.activeTab = 'local';
    state.activeGame = null;
    updateNavTabsUi();
    hideAllViews();
    $('localGamesView').classList.remove('hidden');
    const signed = state.isLoggedIn || state.games.length > 0;
    $('profilePill').classList.toggle('hidden', !signed);
    $('syncBtn').classList.toggle('hidden', !signed);
    $('settingsBtn').classList.toggle('hidden', !signed);
    $('localSignInPromptBtn').classList.toggle('hidden', signed);
    renderLocalLibraryAll();
  }

  async function showStatsView(opts = {}) {
    if (!state.isLoggedIn && state.games.length === 0) {
      showLoginView();
      return;
    }
    state.activeTab = 'stats';
    state.activeGame = null;
    updateNavTabsUi();
    hideAllViews();
    $('statsView').classList.remove('hidden');
    applyStatsCollapsedUi();
    $('profilePill').classList.remove('hidden');
    $('syncBtn').classList.remove('hidden');
    $('settingsBtn').classList.remove('hidden');
    if (opts.skipReload && state.statsOverview) return;
    await loadAndRenderStats();
  }

  function getPageScrollTop() {
    return window.scrollY || document.documentElement.scrollTop || document.body.scrollTop || 0;
  }

  function setPageScrollTop(y) {
    const top = Math.max(0, Number(y) || 0);
    window.scrollTo({ top, behavior: 'instant' });
    document.documentElement.scrollTop = top;
    document.body.scrollTop = top;
  }

  function syncTopbarHeightVar() {
    const tb = document.querySelector('.topbar');
    if (tb) {
      document.documentElement.style.setProperty('--topbar-height', `${Math.round(tb.getBoundingClientRect().height)}px`);
    }
  }

  function updateDetailCompactStickyVisibility() {
    const bar = $('detailCompactStickyBar');
    if (!bar) return;
    const detailHidden = $('detailView')?.classList.contains('hidden');
    const isNarrow = window.innerWidth <= 760;
    if (!state.detailHeaderPinned || !state.activeGame || detailHidden || !isNarrow) {
      bar.classList.add('hidden');
      bar.setAttribute('aria-hidden', 'true');
      return;
    }
    const headerEl = $('detailHeaderSticky');
    const tb = document.querySelector('.topbar');
    const topbarH = tb ? tb.getBoundingClientRect().height : 64;
    const headerBottom = headerEl ? headerEl.getBoundingClientRect().bottom : 9999;
    const shouldShow = headerBottom <= (topbarH + 4);
    bar.classList.toggle('hidden', !shouldShow);
    bar.setAttribute('aria-hidden', shouldShow ? 'false' : 'true');
  }

  function applyDetailPinUi() {
    const pinned = !!state.detailHeaderPinned;
    const sticky = $('detailHeaderSticky');
    const btn = $('detailPinBtn');
    const label = $('detailPinLabel');
    if (sticky) sticky.classList.toggle('is-pinned', pinned);
    if (btn) {
      btn.classList.toggle('is-pinned', pinned);
      btn.setAttribute('aria-pressed', pinned ? 'true' : 'false');
    }
    if (label) {
      label.textContent = pinned ? t('detail.pinnedBtn') : t('detail.pinBtn');
    }
    if (pinned) syncTopbarHeightVar();
    updateDetailCompactStickyVisibility();
  }

  function applyAchLayoutUi() {
    const isList = state.achLayout === 'list';
    $('achList')?.classList.toggle('is-single-col', isList);
    $('achLayoutGridBtn')?.classList.toggle('active', !isList);
    $('achLayoutListBtn')?.classList.toggle('active', isList);
  }

  function showDetailView() {
    hideAllViews();
    $('detailView').classList.remove('hidden');
    syncTopbarHeightVar();
    applyDetailPinUi();
    applyAchLayoutUi();
    setPageScrollTop(0);
    updateDetailCompactStickyVisibility();
  }

  async function syncLibrary({ quiet = false } = {}) {
    if (state.isSyncing) return;
    state.isSyncing = true;
    const btn = $('syncBtn');
    btn.disabled = true;
    $('syncBtnIcon').textContent = '⏳';
    $('syncBtnLabel').textContent = t('topbar.syncing');
    $('syncStatusText').textContent = t('topbar.syncingStatus');

    try {
      const data = await invokeHost('syncLibrary', { hydrateRecent: true });
      applyBootstrapData(data);
      if (!quiet) {
        showToast(isZhUi() ? `同步完成！已读取 ${state.games.length} 款游戏。` : `Synced ${state.games.length} games!`, 'success');
      }
    } catch (err) {
      showToast(err.message, 'error', 5000);
    } finally {
      state.isSyncing = false;
      btn.disabled = false;
      $('syncBtnIcon').textContent = '⚡';
      $('syncBtnLabel').textContent = t('topbar.sync');
      updateSyncTimestampLabel();
    }
  }

  // --- Header & Stats ---
  function renderProfileAndHeader() {
    const p = state.profile;
    if (p) {
      $('profileGamertag').textContent = p.modernGamertag || p.gamertag || 'Xbox Player';
      $('profileGamerscore').textContent = Number(p.gamerscore || 0).toLocaleString();
      if (p.gamerpicUrl) $('profileAvatar').src = p.gamerpicUrl;
      $('settingsAccountInfo').textContent = `${p.modernGamertag || p.gamertag} (XUID: ${p.xuid})`;
    }
    $('settingsCachePath').textContent = state.cachePath || '--';
    const verBadge = $('settingsHeaderVersionBadge');
    if (verBadge) verBadge.textContent = `v${state.appVersion}`;
    renderStoreAuthUi();
    renderHelpAndAbout();
    updateHeaderStats();
    updateSyncTimestampLabel();
  }

  function switchSettingsTab(tab) {
    state.settingsTab = tab || 'general';
    document.querySelectorAll('#settingsTabs .modal-tab').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-settings-tab') === state.settingsTab);
    });
    $('settingsTabGeneral')?.classList.toggle('hidden', state.settingsTab !== 'general');
    $('settingsTabHelp')?.classList.toggle('hidden', state.settingsTab !== 'help');
    $('settingsTabAbout')?.classList.toggle('hidden', state.settingsTab !== 'about');
    const body = $('settingsModalBody');
    if (body) body.scrollTop = 0;
  }

  function renderHelpAndAbout() {
    const zh = isZhUi();
    const helpEl = $('settingsTabHelp');
    if (helpEl) {
      const sections = zh ? [
        {
          title: '🔐 1. 账号登录与数据安全',
          items: [
            '<strong>一键安全登录</strong>：支持 Windows 主账号单点登录（SSO），无需先打开官方 Xbox 客户端也可独立使用。',
            '<strong>100% 纯只读查询</strong>：本软件仅读取游玩记录、成就、时长与商店已购列表，绝不修改任何成就或游戏数据。',
            '<strong>纯本地加密存储</strong>：登录令牌使用 Windows DPAPI 硬件/用户加密保存在本机，直连微软官方接口，不经过任何第三方服务器。'
          ]
        },
        {
          title: '🏆 2. 成就追踪、双语切换与攻略查询',
          items: [
            '<strong>默认英文 + 一键切换中文/双语</strong>：进入游戏成就页默认展示英文原版（防止机翻误导），顶部可随时一键切回简体中文或中英双语对照。',
            '<strong>无官方中文自动翻译</strong>：遇到无中文成就的游戏，点击「✨ 翻译为中文」即可自动翻译并缓存到本地；可在「常规设置」里选择免费内置引擎或配置 DeepL / OpenAI 兼容接口。',
            '<strong>一键查攻略与预警</strong>：每条成就旁支持复制英文名、直达 TrueAchievements / Google / B站搜索攻略；曾达成 100% 的游戏若后续推出新 DLC 成就，会在顶部和「🚨 新增成就/DLC」自动高亮提醒。'
          ]
        },
        {
          title: '🛍️ 3. 微软商店「已拥有未玩」与多号聚合（如阿根廷小号）',
          items: [
            '<strong>自动聚合已购本体</strong>：授权微软商店后自动读取账号下所有已买断且未玩过的游戏本体，自动拆解合集捆绑包并过滤掉 DLC/角色包/消耗品。',
            '<strong>支持绑定多个共享/小号与「🔒 仅手动同步」保护</strong>：在「常规设置 → 微软商店已购库存账号」填入备注名（如“阿根廷小号”），点击「🕵️ 添加商店账号（隐私窗口）」在隔离窗口登录。大号与副号商店库存均默认开启「🔒 仅手动同步」（可随时一键恢复自动），平时启动或快速同步完全不刷新商店令牌，已同步库存完整保留在本地；买新游戏后按需点对应账号旁的「🔄 单独同步」即可。',
            '<strong>按来源与购入时间筛选</strong>：绑定 2 个及以上商店账号后，工具栏会自动出现「商店来源」筛选器，游戏卡片也会标注所属账号；排序支持按「购入时间 新→旧 / 旧→新」。'
          ]
        },
        {
          title: '💿 4. 本地游戏库 & 📊 统计面板',
          items: [
            '<strong>本地游戏库</strong>：自动扫描本机所有盘符已安装的 Xbox PC 游戏，展示硬盘占用与成就进度，支持一键启动、打开安装目录，并标记「已全成就·可卸载」帮你一键清理硬盘空间。',
            '<strong>统计面板</strong>：汇总全成就数量、累计 Gamerscore、总游玩时长、近 12 个月解锁趋势柱状图、最近解锁时间线与 Top 15 最稀有成就展柜，支持一键导出 Markdown / CSV 报告。'
          ]
        },
        {
          title: '⌨️ 5. 日常实用小技巧',
          items: [
            '<strong>右键菜单</strong>：在任意游戏卡片上右键，可快捷启动、查看成就、星标重点监控、忽略隐藏或直接卸载。',
            '<strong>增量快速同步</strong>：商店库存已建立永久增量缓存，日常打完游戏点一次右上角「⚡ 快速同步」即可几秒内刷新最新进度。',
            '<strong>快捷键与离线</strong>：按 <code>Esc</code> 可快速返回游戏库或关闭弹窗；点「预缓存最近游戏详情」后断网也能秒开成就明细。'
          ]
        }
      ] : [
        {
          title: '🔐 1. Sign-In & Security',
          items: [
            '<strong>One-Click Official Login</strong>: Supports Windows OS Primary Account SSO and runs independently without launching the official Xbox app.',
            '<strong>100% Read-Only</strong>: Only queries play history, achievements, playtime, and Store entitlements — never writes or modifies any game/achievement data.',
            '<strong>Local DPAPI Encryption</strong>: Tokens are encrypted locally via Windows DPAPI and connect directly to official Microsoft endpoints with zero third-party servers.'
          ]
        },
        {
          title: '🏆 2. Achievements, Bilingual Toggle & Guides',
          items: [
            '<strong>English by Default + Instant ZH/Bilingual Flip</strong>: Opens achievements in English by default with one-click Chinese or Bilingual toggle.',
            '<strong>Auto Translation</strong>: Click "Translate to Chinese" for titles without official Chinese text; supports built-in free engines plus DeepL and OpenAI-compatible APIs.',
            '<strong>Guides & New DLC Alerts</strong>: One-click copy EN name or search TrueAchievements / Google / Bilibili; previously 100% games automatically flag when new DLC achievements drop.'
          ]
        },
        {
          title: '🛍️ 3. Owned Unplayed Library & Multi-Account Aggregation',
          items: [
            '<strong>Base Games Only</strong>: Imports all purchased unplayed games from Microsoft Store, expands bundles, and filters out DLCs/character packs/consumables.',
            '<strong>Multiple Store Accounts</strong>: Link regional/shared alt accounts via Settings using an isolated InPrivate window (OS SSO disabled) without affecting your primary Xbox profile.',
            '<strong>Owner Badges & Purchase Date Sort</strong>: Filter by Store account source and sort by Acquired Date (Newest / Oldest First).'
          ]
        },
        {
          title: '💿 4. Local Library & 📊 Statistics',
          items: [
            '<strong>Local Installed Games</strong>: Scans installed Xbox PC games across all drives with disk size, one-click launch, folder access, and 100% safe-to-uninstall indicators.',
            '<strong>Stats Dashboard</strong>: Tracks perfect games, Gamerscore, total playtime, 12-month unlock chart, recent unlock timeline, rarest showcase, and Markdown/CSV export.'
          ]
        },
        {
          title: '⌨️ 5. Tips & Shortcuts',
          items: [
            '<strong>Right-Click Menu</strong>: Right-click any game card for Play, Achievements, Watchlist, Ignore, or Uninstall.',
            '<strong>Fast Incremental Sync</strong>: Store catalog IDs are cached incrementally so subsequent Fast Syncs finish in seconds.',
            '<strong>Shortcuts</strong>: Press <code>Esc</code> to return from game details or close modals; pre-cache recent games for instant offline browsing.'
          ]
        }
      ];

      helpEl.innerHTML = sections.map((sec) => `
        <div class="help-card">
          <h4>${sec.title}</h4>
          <ul>${sec.items.map((it) => `<li>${it}</li>`).join('')}</ul>
        </div>
      `).join('');
    }

    const aboutEl = $('settingsTabAbout');
    if (aboutEl) {
      const releases = zh ? [
        {
          ver: `v${state.appVersion}`,
          latest: true,
          title: '翻译引擎全面重写 · 全局固定游戏信息栏 · 主机磁盘选择 · 横屏多列成就网格',
          items: [
            '重写内置免费自动翻译引擎（POST 请求 + 去重 + 动态字符分块 + [0] 索引锚点 + 120ms 防 429 限流 + 多节点/MyMemory 兜底 + 漏翻逐条补漏），并自动检测补全旧缓存中残缺未译的中文条目。',
            '游戏详情页新增全局「固定」按钮：手机竖屏固定后下滑自动切为紧凑单行顶栏（仅约 46px，含快捷刷新与一键取消固定），横屏/iPad 宽屏完整吸顶，所有游戏全局同步生效；移除无用的「标记曾神话」按钮。',
            '远程「📲 下载到主机」新增主机目标存储盘选择（支持多硬盘/扩展卡展示剩余空间、默认盘与 XSX|S 优化标识）。',
            '成就列表升级智能响应式排版：手机竖屏默认清爽单列，横屏/iPad/多屏等宽屏自动切换 2~3 列多列网格并支持自由切换；设置页「界面显示语言」新增通用地球图标；统计面板 4 大模块（近 12 个月趋势、神话成就时间线、最稀有/时长展柜、历年年度总结）均支持独立「收起 / 展开」折叠并本地记忆状态。'
          ]
        },
        {
          ver: 'v1.11.1',
          title: '商店库存账号（大号 / 副号）「🔒 仅手动同步」保护与单账号按需同步',
          items: [
            '所有已绑定的微软商店账号（含大号主号与共享/跨区副号）均默认启用「🔒 仅手动同步」模式（可随时在设置中一键切换「⏸ 仅手动 / ⚡ 恢复自动」）：开启后，日常打开软件或点击右上角「⚡ 快速同步」仅刷新主号成就与时长，完全跳过商店账号令牌刷新与库存请求（防跨区 IP 问题），已同步到本地的已购游戏完整保留。',
            '设置页每个商店账号（大号与副号）均新增「🔄 单独同步」按钮，新购入游戏或切好对应节点时可随时按需单独同步指定账号一次。'
          ]
        },
        {
          ver: 'v1.11.0',
          title: 'iOS 侧载适配 · 一键下载到主机 · 全站升级「✦ 神话成就」与手势返回',
          items: [
            '新增 iOS 独立侧载版与移动端排版适配，支持全局右滑返回上一层、统计面板折叠、9 宫格神话封面墙与封面侧边刷新卡片。',
            '游戏明细新增「📲 下载到主机」，自动解析商店 Product ID 并推送远程下载到关联 Xbox 主机；全站全面升级为「✦ 神话」四芒星体系。'
          ]
        },
        {
          ver: 'v1.10.3',
          title: '智能失效本地代理自动回退直连（解决 127.0.0.1 拒绝连接）',
          items: [
            '新增 ResilientHttpHandler 智能网络兜底：正常运行的系统代理（如 Clash / v2rayN）照常生效；若检测到本机残留的失效系统代理（如退出代理工具后遗留的 127.0.0.1:10808 导致目标计算机积极拒绝），自动无缝切换直连重试并缓存 60 秒，彻底避免登录和同步报错。'
          ]
        },
        {
          ver: 'v1.10.2',
          title: '彻底修复统计页返回滚动位置 · 封面墙两行对齐美化',
          items: [
            '定位并修复 WebView2 下 body 滚动容器导致 window.scrollY 恒为 0 的底层问题，从统计面板 / 年度总结点开游戏再按 Esc 返回后，严格停留在原来的滚动位置（并去掉统计页多余的脉冲聚焦框）。',
            '优化年度「神话全成就封面墙」默认展示为整齐的 2 行 10 款，与左侧 Top 5 卡片高度协调对齐；超过 10 款时底部一键展开全部。'
          ]
        },
        {
          ver: 'v1.10.1',
          title: '修复历年时间线年份归属 · 统计页返回记忆滚动位置',
          items: [
            '修复未缓存成就明细的老全成就游戏（如 2022 年游戏）因首次同步时间被误归入 2026 年的问题：改为优先采用真实成就解锁时间，其次采用 Xbox 官方真实最后游玩时间，历年统计立刻恢复准确。',
            '修复从「📊 统计面板 / 历年年度总结」点开游戏再返回时滚回顶部的问题：返回统计页现在零刷新瞬间恢复原滚动位置，并高亮脉冲聚焦刚查看过的游戏卡片。'
          ]
        },
        {
          ver: 'v1.10.0',
          title: '统计面板重磅升级 · ✦ 神话全成就荣誉榜 & 历年年度总结',
          items: [
            '全局总览新增 Xbox ✦ 神话（Mythic）发光徽章与下一档神话里程碑进度，支持一键补齐未缓存游戏成就明细。',
            '原“单条成就时间线”全面升级为「✦ 神话全成就时间线」（展示所有 100% 游戏、达成日期、神话标志与游玩时长）；右栏支持一键切换「💎 最稀有成就」与「⏱️ 历史游玩时长 Top 15」。',
            '全新推出「🗓️ 历年年度总结（My Year on Xbox 本地版）」：按年份切换查看每年的获得点数、神话全成就数、1~12 月迷你柱状图、游玩总时长、最肝月份、最长连续解锁天数、年度最稀有成就、点数贡献王、当年时长 Top 5 与神话封面墙。',
            '新增「📸 导出年度战绩图（PNG）」功能，一键生成高清年度战绩分享图保存本地。'
          ]
        },
        {
          ver: 'v1.9.2',
          title: '品牌动画启动屏（告别白屏）· 新增成就横幅智能已读',
          items: [
            '重做应用启动加载流程：原生 WPF 与网页层无缝衔接带图标脉冲与流光进度条的品牌启动屏（同步适配黑夜/白天主题），彻底告别启动几秒白屏。',
            '优化「新增成就/DLC」顶部红色预警横幅：新增「知道了」关闭按钮，点击「立即查看」或「知道了」后自动标记当前这批新成就已读并收起横幅（下方「🚨 新增成就/DLC」筛选标签与卡片红标仍完整保留；日后若有新的 DLC 成就更新会自动再次提醒）。'
          ]
        },
        {
          ver: 'v1.9.1',
          title: '返回记忆滚动位置 · 上次查看高亮聚焦 · 游戏名一键复制',
          items: [
            '从游戏成就详情返回游戏库（点击返回或按 Esc）时，自动记住并恢复之前的滚动位置，千款大库再也不用重新往下翻。',
            '返回游戏库或本地游戏库后，刚刚查看过的游戏卡片自动带绿色高亮聚焦框与「👁️ 上次查看」标识，一眼定位上次浏览位置。',
            '游戏明细页游戏名称右侧新增「📋 复制」按钮（副标题也可点击复制），查攻略一秒复制游戏名。',
            '优化游戏卡片底部对齐布局：同一行所有卡片的成就进度条与底栏严格水平齐平。'
          ]
        },
        {
          ver: 'v1.9.0',
          title: '设置中心升级 · 使用帮助与版本更新日志',
          items: [
            '设置弹窗升级为「常规设置 / 使用帮助 / 关于与更新日志」三标签页结构，查找更清爽。',
            '内置软件核心功能快速上手指南与隐私安全说明。',
            '新增关于页面与完整版本迭代记录，版本号与可执行程序属性保持同步。'
          ]
        },
        {
          ver: 'v1.8.0',
          title: '多微软商店账号聚合（主号 + 副号/跨区小号）与隐私隔离窗口',
          items: [
            '支持同时绑定多个微软商店账号（如主号 + 阿根廷小号）聚合已购游戏本体，主账号成就统计完全不受影响。',
            '新增软件内纯 InPrivate 隐私隔离授权窗口（强制关闭 Windows 主号 SSO，关窗自动销毁临时配置），彻底避免串号。',
            '旧版单账号商店授权自动无损迁移；支持账号自定义改名、一键解绑、卡片来源标签与工具栏「商店来源」筛选。'
          ]
        },
        {
          ver: 'v1.7.0',
          title: '单实例防重开保护与 WebView2 占用自动兜底',
          items: [
            '新增单实例互斥保护：软件运行时再次双击自动唤醒已有窗口，遇到异常无窗口残留进程自动清理接管。',
            '修复偶发 WebView2 目录锁定报错（0x800700AA），冲突时自动切换备用会话目录平滑启动。'
          ]
        },
        {
          ver: 'v1.6.0',
          title: '精准过滤 DLC 只保留游戏本体 · 新增购入时间排序',
          items: [
            '拆解商店合集/豪华版时严格校验 ProductKind == "Game"，彻底过滤 DLC、角色包、外观包与消耗品，并自动清理旧缓存中的非本体条目。',
            '修复勾选「隐藏无成就项目」时仍显示 0G 已购未玩项目的问题。',
            '新增「排序：购入时间 新 → 旧 / 旧 → 新」，卡片与列表视图均清晰展示购入时间。'
          ]
        },
        {
          ver: 'v1.5.0',
          title: '超大商店库存同步 5–10 倍提速与永久增量缓存',
          items: [
            '中文目录改用轻量 Browse 模板（体积缩小 3.5 倍），目录解析提至 12 路并行、成就匹配提至 6 路并行，单批增加 15 秒超时保护。',
            '同步顶部新增实时跳动进度计数，解决千款游戏库同步看似卡住的体验问题。',
            '新增永久增量缓存与后台同步互斥锁，后续同步自动跳过已解析商品，几秒即可完成。'
          ]
        },
        {
          ver: 'v1.4.0',
          title: '微软商店「已拥有未玩」库存读取',
          items: [
            '接入微软商店 Collections 与 DisplayCatalog 接口，支持读取已买断但尚未启动游玩的游戏库存。',
            '支持合集捆绑包拆解、Play Anywhere 平台识别、「🛍️ 已拥有未玩」专属筛选及一键跳转微软商店安装。'
          ]
        },
        {
          ver: 'v1.3.0',
          title: '统计面板、右键菜单、多语言架构与双屏/竖屏显示修复',
          items: [
            '新增「📊 统计面板」（KPI 概览、近 12 个月解锁趋势图、解锁时间线、Top 15 最稀有成就展柜与 Markdown / CSV 导出）。',
            '新增「🎯 进行中」与「🚫 已忽略」筛选、卡片右键快捷菜单、插件化多语言系统（简中/英文 + 自定义语言包目录）与长列表渐进渲染。',
            '修复双屏副屏竖屏最大化时界面右侧裁切异常（启用 PerMonitorV2 高分屏感知 + 全断点响应式布局）。'
          ]
        },
        {
          ver: 'v1.2.0',
          title: '游戏游玩时长统计与未玩游戏翻译修复',
          items: [
            '接入 Xbox Live UserStats 批量同步游玩时长，支持首页总时长汇总、卡片时长展示及按时长正/倒序排序。',
            '修复本地未游玩游戏点击成就翻译报错「找不到该游戏」的问题（引入独立预览缓存与多引擎兜底）。'
          ]
        },
        {
          ver: 'v1.1.0',
          title: '本地游戏库、黑白双主题与 Windows 单点登录',
          items: [
            '新增「💿 本地已安装 Xbox 游戏库」：扫描本机已下载游戏、占用空间与全成就可卸载提醒，支持软件内一键直启与卸载。',
            '新增黑夜 / 白天双主题（同步适配 Windows 原生深浅标题栏），精简优化左上角标题栏重复元素。',
            '修复登录弹窗黑屏卡住问题并启用 Windows 主账号单点登录，无需先打开官方 Xbox 客户端即可独立运行。'
          ]
        },
        {
          ver: 'v1.0.0',
          title: '首个正式版本发布',
          items: [
            '支持官方 Microsoft OAuth 2.0 + Xbox Live 登录与 Windows DPAPI 本地加密持久化。',
            '支持 Xbox One / Series / PC / Xbox 360 双语成就拉取（默认英文 + 一键切中文/双语）、内置免费及 DeepL / OpenAI 自动翻译。',
            '支持 TrueAchievements / Google / B站一键攻略检索、100% 全成就快照与新增 DLC 掉全成就预警。'
          ]
        }
      ] : [
        {
          ver: `v${state.appVersion}`,
          latest: true,
          title: 'Translator Engine Rewrite · Global Sticky Pin · Console Drive Picker · Responsive Wide-Screen Grid',
          items: [
            'Rebuilt the built-in free translation engine (POST requests, deduplication, dynamic chunking, [0] index anchors, 120ms anti-429 pacing, multi-endpoint + MyMemory gap-fill retries) with automatic backfill for partially translated cached entries.',
            'Added global Pin toggle in Game Details: shows a sleek single-row compact sticky bar (~46px with quick refresh & unpin) on narrow mobile screens when scrolled, or full sticky header on wide/iPad screens; removed unused Mark Previously Mythic button.',
            'Added target console storage drive picker (free/total space, default & XSX|S badges) to Remote Install to Console.',
            'Achievements list stays single-column on portrait phones and automatically switches to a 2–3 column responsive grid with grid/list toggle on landscape/iPad/wide screens; added universal globe icon in Language settings and persistent Collapse/Expand toggles on all 4 Stats Dashboard panels.'
          ]
        },
        {
          ver: 'v1.11.1',
          title: 'Per-Account "🔒 Manual Sync Only" Protection & Single-Account Sync (Primary & Alts)',
          items: [
            'All bound Microsoft Store accounts (both Primary and shared/alt accounts) now default to "🔒 Manual Sync Only" (toggleable per account in Settings): skipped during startup auto-sync and Fast Sync with zero Store token refreshes (preventing cross-region IP issues) while keeping all cached owned games intact.',
            'Added a per-account "🔄 Sync" button on every Store account in Settings to manually refresh any individual account on demand.'
          ]
        },
        {
          ver: 'v1.11.0',
          title: 'iOS Sideload App · Remote Install to Console · Full ✦ Mythic Rebrand',
          items: [
            'Added standalone iOS sideload app with mobile layout, global swipe-right back gesture, collapsible stats sections, and 9-game Mythic trophy wall.',
            'Added "📲 Install to Console" in game details via official Xbox Remote Management APIs and upgraded all 100% badges to Xbox ✦ Mythic style.'
          ]
        },
        {
          ver: 'v1.10.3',
          title: 'Smart Dead-Proxy Auto-Fallback to Direct Connection',
          items: [
            'Added ResilientHttpHandler: respects active system proxies (Clash / v2rayN) while automatically falling back to direct connections when a stale local loopback proxy (e.g. 127.0.0.1:10808) refuses connections.'
          ]
        },
        {
          ver: 'v1.10.2',
          title: 'Fix Scroll Container Position Restore & 2-Row Trophy Wall Alignment',
          items: [
            'Fixed the root CSS scroll-container issue where window.scrollY read 0 in WebView2, ensuring returning from game details to Stats / Yearly Recap restores the exact scroll position cleanly (without pulse highlight on Stats).',
            'Aligned the default Yearly Mythic Trophy Wall to a balanced 2×5 (10-game) grid matching the Top 5 panel height, with expand-all toggle.'
          ]
        },
        {
          ver: 'v1.10.1',
          title: 'Fix Historical Year Attribution & Preserve Stats Scroll Position',
          items: [
            'Fixed uncached historical 100% games (e.g. 2022 completions) being misattributed to 2026: now prioritizes exact achievement unlock timestamps, then Xbox Live LastTimePlayedUtc.',
            'Fixed returning from game details to Stats / Yearly Recap resetting scroll to top: now instantly restores your exact scroll position and highlights the viewed game card.'
          ]
        },
        {
          ver: 'v1.10.0',
          title: 'Stats Dashboard Overhaul · ✦ Mythic Hall of Fame & Yearly Recaps',
          items: [
            'Added official-style Xbox ✦ Mythic badge & milestone progress on the Stats overview, plus one-click missing achievement cache hydration.',
            'Replaced single-achievement timeline with the "✦ Mythic 100% Completions" timeline (game + completion date + Mythic emblem + playtime) and added an All-Time Most Played Top 15 showcase toggle.',
            'Added full "🗓️ My Year on Xbox" Yearly Recaps per year: Gamerscore earned, Mythics unlocked with cover preview, 12-month mini chart, playtime, busiest month, longest unlock streak, rarest unlock, top Gamerscore contributor, Top 5 played games & Mythic trophy wall.',
            'Added one-click "📸 Export Recap PNG" shareable card generator.'
          ]
        },
        {
          ver: 'v1.9.2',
          title: 'Animated Branded Splash Screen · Smart Dismissible New DLC Banner',
          items: [
            'Eliminated startup white flash with a seamless Dark/Light animated splash screen (pulsing app emblem + smooth progress bar) from launch until the library paints.',
            'Improved New DLC / Lost 100% alert banner: clicking "View Now" or "Got it" acknowledges and hides the current banner while keeping the New DLC filter pill intact (automatically reappears if future new DLC achievements arrive).'
          ]
        },
        {
          ver: 'v1.9.1',
          title: 'Scroll Position Memory · Last Viewed Focus Highlight · Copy Game Title',
          items: [
            'Returning from a game detail page (Back button or Esc) now preserves your exact scroll position and pre-renders chunks up to that game.',
            'Highlights the last viewed game card with a distinct focus glow and "Last Viewed" badge in both the main library and local library.',
            'Added a one-click Copy button right next to the game title in the detail header for fast guide lookups.',
            'Aligned card progress bars and footers cleanly across grid rows regardless of title or badge wrapping.'
          ]
        },
        {
          ver: 'v1.9.0',
          title: 'Settings Upgrade · Help Guide & Version Changelog',
          items: [
            'Redesigned Settings into 3 clean tabs: General, Help Guide, and About & Changelog.',
            'Added a structured quick-start guide covering security, achievements, multi-account Store libraries, and shortcuts.',
            'Added About card with live version badge and complete release history.'
          ]
        },
        {
          ver: 'v1.8.0',
          title: 'Multi-Account Microsoft Store Library & Isolated InPrivate Auth',
          items: [
            'Link multiple Microsoft Store accounts (Primary + Regional/Shared Alts) to aggregate owned base games without affecting main profile stats.',
            'Added an in-app isolated InPrivate WebView2 authorization window (OS SSO disabled, auto-wiped temp profile).',
            'Seamless migration of existing Store auth, custom account nicknames, owner badges, and Store source filter.'
          ]
        },
        {
          ver: 'v1.7.0',
          title: 'Single-Instance Guard & WebView2 0x800700AA Fallback',
          items: [
            'Added single-instance mutex that focuses the existing window on relaunch and cleans up stuck headless processes.',
            'Added automatic fallback user data folder when WebView2 encounters 0x800700AA lock contention.'
          ]
        },
        {
          ver: 'v1.6.0',
          title: 'Base-Game-Only DLC Filtering & Acquired Date Sorting',
          items: [
            'Strictly filters Store catalog to ProductKind == "Game" to exclude DLCs, character packs, and consumables, with automatic cache cleanup.',
            'Fixed Hide 0G Titles filter for owned unplayed items and added Acquired Date (Newest / Oldest First) sorting.'
          ]
        },
        {
          ver: 'v1.5.0',
          title: '5–10× Faster Store Sync & Incremental Cache',
          items: [
            'Switched ZH catalog lookup to lightweight Browse template, 12x parallel catalog fetches, 6x parallel TitleHub lookups, and 15s per-batch timeouts.',
            'Added live progress counters, permanent incremental Store ID cache, and sync concurrency lock.'
          ]
        },
        {
          ver: 'v1.4.0',
          title: 'Microsoft Store Owned Unplayed Library',
          items: [
            'Added Microsoft Store Collections + DisplayCatalog sync for purchased unplayed games, bundle expansion, Play Anywhere detection, and Store install links.'
          ]
        },
        {
          ver: 'v1.3.0',
          title: 'Stats Dashboard, Context Menu, i18n & Portrait Monitor Fix',
          items: [
            'Added Stats Dashboard (KPIs, 12-month chart, unlock timeline, Top 15 rarest showcase, Markdown/CSV export), In Progress & Ignored filters, right-click menu, extensible i18n, and progressive list rendering.',
            'Fixed right-edge clipping on portrait/secondary monitors via PerMonitorV2 DPI awareness and responsive breakpoints.'
          ]
        },
        {
          ver: 'v1.2.0',
          title: 'Game Playtime & Unplayed Game Translation Fix',
          items: [
            'Added batch MinutesPlayed playtime sync, totals, and playtime sorting.',
            'Fixed translation error on unplayed local games via dedicated preview cache.'
          ]
        },
        {
          ver: 'v1.1.0',
          title: 'Local Installed Library, Light/Dark Themes & Windows SSO',
          items: [
            'Added Local Installed Xbox PC Game Library with disk usage, direct launch, and 100% uninstall helpers.',
            'Added Dark/Light themes with native Windows titlebar sync, cleaner header, and Windows Primary Account SSO.'
          ]
        },
        {
          ver: 'v1.0.0',
          title: 'Initial Release',
          items: [
            'Official Microsoft OAuth 2.0 + Xbox Live login with DPAPI local encryption.',
            'Bilingual achievement tracking (EN default + one-click ZH/Bilingual), auto-translation (Free / DeepL / OpenAI), guide shortcuts, and 100% New DLC alerts.'
          ]
        }
      ];

      aboutEl.innerHTML = `
        <div class="about-hero">
          <img class="about-hero-icon" src="app-icon.png" alt="App Icon" />
          <div class="about-hero-meta">
            <h4>
              <span>${zh ? 'Xbox 成就猎人' : 'Xbox Achievement Hunter'}</span>
              <span class="version-pill">v${esc(state.appVersion)}</span>
            </h4>
            <p>${zh ? '专为 Xbox / PC 成就猎人打造的轻量高速本地成就追踪与多号库存管理工具' : 'Fast, local-first Xbox & PC achievement tracker and multi-account library manager'}</p>
            <div class="about-badges">
              <span class="about-badge">.NET 9 WPF + WebView2</span>
              <span class="about-badge">${zh ? '🔒 100% 纯只读查询' : '🔒 100% Read-Only'}</span>
              <span class="about-badge">${zh ? '🛡️ Windows DPAPI 本地加密' : '🛡️ Local DPAPI Encryption'}</span>
            </div>
          </div>
        </div>
        <div class="changelog-heading">${zh ? '📜 版本更新日志（共 ' + releases.length + ' 个版本）' : '📜 Release Changelog (' + releases.length + ' releases)'}</div>
        <div class="changelog-list">
          ${releases.map((r) => `
            <article class="changelog-item ${r.latest ? 'is-latest' : ''}">
              <div class="changelog-header">
                <div class="changelog-ver-group">
                  <span class="changelog-ver">${esc(r.ver)}</span>
                  <span class="changelog-title">${esc(r.title)}</span>
                </div>
                ${r.latest ? `<span class="changelog-latest-tag">${zh ? '当前版本' : 'Current'}</span>` : ''}
              </div>
              <ul>${r.items.map((it) => `<li>${esc(it)}</li>`).join('')}</ul>
            </article>
          `).join('')}
        </div>
      `;
    }
  }

  function renderOwnerFilterOptions() {
    const sel = $('ownerFilter');
    if (!sel) return;
    const accounts = state.storeAccounts || [];
    if (accounts.length <= 1) {
      sel.classList.add('hidden');
      state.ownerFilter = 'all';
      return;
    }
    sel.classList.remove('hidden');
    const prev = state.ownerFilter;
    const validLabels = new Set(accounts.map((a) => a.label));
    if (prev !== 'all' && !validLabels.has(prev)) {
      state.ownerFilter = 'all';
    }
    sel.innerHTML = `<option value="all">${esc(t('owner.all'))}</option>` +
      accounts.map((a) => `<option value="${esc(a.label)}" ${a.label === state.ownerFilter ? 'selected' : ''}>🛍️ ${esc(a.label)}</option>`).join('');
  }

  function renderStoreAuthUi() {
    const showBanner = state.isLoggedIn && state.needsStoreAuthForOwned && !state.hasStoreCollectionsAuth && !state.storeBannerDismissed;
    $('storeAuthBanner').classList.toggle('hidden', !showBanner);
    renderOwnerFilterOptions();

    const listEl = $('storeAccountsList');
    if (!listEl) return;
    const accounts = state.storeAccounts || [];
    if (accounts.length === 0) {
      listEl.innerHTML = `<div class="store-account-sub" style="padding:6px 2px;">${esc(t('settings.storeEmpty'))}</div>`;
      return;
    }

    const zh = isZhUi();
    listEl.innerHTML = accounts.map((acc) => {
      const badge = acc.isPrimaryAccount
        ? `<span class="status-badge badge-complete">${zh ? '主号' : 'Primary'}</span>`
        : `<span class="status-badge badge-owned-unplayed">${zh ? '共享/副号' : 'Shared / Alt'}</span>`;
      const syncModeBadge = acc.manualSyncOnly
        ? `<span class="status-badge badge-incomplete" title="${esc(zh ? '自动同步与快速同步将完全跳过此账号，不刷新令牌、不产生访问记录；已缓存游戏照常保留' : 'Skipped during auto-sync & Fast Sync (zero token refreshes); cached games remain')}">🔒 ${zh ? '仅手动同步' : 'Manual Only'}</span>`
        : `<span class="status-badge badge-installed" title="${esc(zh ? '跟随软件启动与「快速同步」自动拉取最新库存' : 'Automatically synced on startup & Fast Sync')}">⚡ ${zh ? '自动同步' : 'Auto Sync'}</span>`;
      const parts = [];
      if (acc.gamertag) parts.push(`Xbox: ${acc.gamertag}`);
      if (acc.lastOwnedCount > 0) parts.push(zh ? `${acc.lastOwnedCount} 项已购商品` : `${acc.lastOwnedCount} Store items`);
      if (acc.lastSyncedUtc) parts.push((zh ? '同步于 ' : 'Synced ') + formatRelativeTime(acc.lastSyncedUtc));
      const sub = parts.join(' · ') || (zh ? '已授权，点击右侧「单独同步」即可拉取库存' : 'Authorized — click Sync to fetch');

      return `
        <div class="store-account-item">
          <div class="store-account-meta">
            <div class="store-account-name-row">
              <span class="store-account-label">${esc(acc.label || acc.gamertag || 'Store Account')}</span>
              ${badge}
              ${syncModeBadge}
            </div>
            <div class="store-account-sub">${esc(sub)}</div>
          </div>
          <div class="store-account-actions">
            <button class="btn btn-secondary btn-sm" data-sync-store-acc="${esc(acc.id)}" data-current-label="${esc(acc.label || '')}" title="${esc(zh ? '仅同步此账号的已购库存' : 'Sync only this account now')}">🔄 ${zh ? '单独同步' : 'Sync'}</button>
            <button class="btn btn-ghost btn-sm" data-toggle-store-sync="${esc(acc.id)}" data-next-manual="${acc.manualSyncOnly ? '0' : '1'}" data-current-label="${esc(acc.label || '')}" title="${esc(acc.manualSyncOnly ? (zh ? '恢复跟随快速同步自动刷新' : 'Enable automatic sync') : (zh ? '暂停自动同步（日常零连接，仅手动同步）' : 'Pause auto-sync (manual only)'))}">${acc.manualSyncOnly ? (zh ? '⚡ 恢复自动' : '⚡ Auto') : (zh ? '⏸ 仅手动' : '⏸ Pause')}</button>
            <button class="btn btn-ghost btn-sm" data-rename-store-acc="${esc(acc.id)}" data-current-label="${esc(acc.label || '')}" title="${zh ? '修改备注名' : 'Rename'}">✏️ ${zh ? '改名' : 'Rename'}</button>
            <button class="btn btn-danger-soft btn-sm" data-remove-store-acc="${esc(acc.id)}" data-current-label="${esc(acc.label || '')}" title="${zh ? '解除绑定' : 'Remove'}">🗑️ ${zh ? '解绑' : 'Remove'}</button>
          </div>
        </div>
      `;
    }).join('');
  }

  function updateHeaderStats() {
    const active = state.games.filter((g) => !g.isIgnored);
    const withAch = active.filter((g) => g.hasAchievements);
    const completed = withAch.filter((g) => g.isCompleted100).length;
    const inProgress = withAch.filter((g) => g.currentAchievements > 0 && !g.isCompleted100).length;
    const started = withAch.filter((g) => g.currentAchievements > 0);
    const avgPct = started.length > 0
      ? Math.round(started.reduce((acc, g) => acc + Math.min(100, g.progressPercentage || 0), 0) / started.length)
      : 0;

    $('statCompleted').textContent = t('header.completed', { n: completed });
    $('statIncomplete').textContent = t('header.inProgress', { n: inProgress });
    $('statCompletionRate').textContent = t('header.avgRate', { pct: avgPct });

    const totalMins = active.reduce((acc, g) => acc + (g.minutesPlayed > 0 ? g.minutesPlayed : 0), 0);
    const hoursWrap = $('statTotalHoursWrap');
    if (totalMins > 0) {
      const hrs = Math.round(totalMins / 60);
      $('statTotalHours').textContent = t('header.totalHours', { hours: hrs.toLocaleString() });
      hoursWrap.classList.remove('hidden');
    } else {
      hoursWrap.classList.add('hidden');
    }
  }

  function updateSyncTimestampLabel() {
    if (state.isSyncing) return;
    $('syncStatusText').textContent = state.lastSyncUtc
      ? t('topbar.lastSync', { time: formatRelativeTime(state.lastSyncUtc) })
      : t('topbar.neverSynced');
  }

  // --- Library Rendering ---
  function renderLibraryAll(opts = {}) {
    renderLostCompletionBanner();
    renderRecentSpotlight();
    updateFilterCounts();
    renderLibraryList(opts);
  }

  function computeLostAlertSignature(lostGames) {
    return lostGames
      .map((g) => `${g.titleId}:${g.totalGamerscore}:${g.totalAchievements}`)
      .sort()
      .join('|');
  }

  function acknowledgeLostBanner() {
    const lost = state.games.filter((g) => !g.isIgnored && g.lostCompletionAlert);
    const sig = computeLostAlertSignature(lost);
    state.dismissedLostSignature = sig;
    try { localStorage.setItem('xah_dismissed_lost_sig', sig); } catch {}
    $('lostCompletionBanner')?.classList.add('hidden');
  }

  function renderLostCompletionBanner() {
    const lost = state.games.filter((g) => !g.isIgnored && g.lostCompletionAlert);
    const banner = $('lostCompletionBanner');
    if (lost.length === 0) {
      banner.classList.add('hidden');
      return;
    }
    const sig = computeLostAlertSignature(lost);
    if (sig && sig === state.dismissedLostSignature) {
      banner.classList.add('hidden');
      return;
    }
    banner.classList.remove('hidden');
    const names = lost.slice(0, 3).map(getPrimaryGameTitle).join('、') + (lost.length > 3 ? '...' : '');
    $('lostBannerTitle').textContent = t('banner.lostTitle', { n: lost.length });
    $('lostBannerSub').textContent = t('banner.lostSub', { names });
  }

  function renderRecentSpotlight() {
    const recentGrid = $('recentGrid');
    const recentGames = state.games
      .filter((g) => !g.isIgnored && g.hasAchievements)
      .slice(0, 8);

    if (recentGames.length === 0) {
      $('recentSection').classList.add('hidden');
      return;
    }
    $('recentSection').classList.remove('hidden');
    recentGrid.classList.toggle('hidden', state.recentCollapsed);
    $('toggleRecentBtn').textContent = state.recentCollapsed ? t('recent.expand') : t('recent.collapse');

    recentGrid.innerHTML = recentGames.map((g) => {
      const st = getGameStatusInfo(g);
      const pct = Math.min(100, Math.round(g.progressPercentage || 0));
      const isLastViewedRecent = state.lastOpenedFromRecent && !!state.lastViewedTitleId && g.titleId === state.lastViewedTitleId;
      const cardCls = [
        g.lostCompletionAlert ? 'is-alert' : (g.isCompleted100 ? 'is-complete' : ''),
        isLastViewedRecent ? 'is-last-viewed' : ''
      ].filter(Boolean).join(' ');
      const achText = g.totalAchievements > 0
        ? `${g.currentAchievements}/${g.totalAchievements}`
        : `${g.currentGamerscore}/${g.totalGamerscore}G`;
      const ptText = formatPlaytime(g.minutesPlayed, true);
      return `
        <div class="recent-card ${cardCls}" data-open-game="${esc(g.titleId)}" data-ctx-game="${esc(g.titleId)}">
          <img class="recent-cover" src="${esc(g.displayImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
          <div class="recent-info">
            <div class="recent-title" title="${esc(getPrimaryGameTitle(g))}">${esc(getPrimaryGameTitle(g))}</div>
            <div class="recent-sub">
              <span>${esc(formatRelativeTime(g.lastTimePlayedUtc))} · ${esc(achText)}${ptText ? ` · ⏱️ ${esc(ptText)}` : ''}</span>
            </div>
            <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;margin-bottom:5px;">
              <span class="status-badge ${st.cls}">${formatStatusBadgeContent(st)}</span>
              <span style="font-size:11.5px;font-weight:700;color:var(--text-secondary)">${pct}%</span>
            </div>
            <div class="progress-track">
              <div class="progress-fill ${st.progressCls}" style="width:${pct}%"></div>
            </div>
          </div>
        </div>
      `;
    }).join('');
  }

  function getActiveLibraryPool() {
    return state.games.filter((g) => !g.isIgnored && (!state.hideZeroG || g.hasAchievements));
  }

  function hasValidIsoDate(iso) {
    return !!iso && !iso.startsWith('0001-');
  }

  function updateFilterCounts() {
    const pool = getActiveLibraryPool();
    const counts = {
      all: pool.length,
      incomplete: pool.filter((g) => g.hasAchievements && g.currentAchievements > 0 && !g.isCompleted100).length,
      completed: pool.filter((g) => g.isCompleted100).length,
      unplayedOwned: pool.filter((g) => g.isUnplayedOwned).length,
      newdlc: pool.filter((g) => g.lostCompletionAlert || g.suspectedNewDlc).length,
      almost: pool.filter((g) => g.hasAchievements && g.currentAchievements > 0 && !g.isCompleted100 && (g.progressPercentage || 0) >= 75).length,
      watchlist: pool.filter((g) => g.watchlistPinned).length,
      installed: pool.filter((g) => !!findInstalledMatchForGame(g)).length,
      ignored: state.games.filter((g) => g.isIgnored).length
    };

    document.querySelectorAll('[data-count]').forEach((el) => {
      const key = el.getAttribute('data-count');
      if (key && key in counts) el.textContent = String(counts[key]);
    });
  }

  function getFilteredGames() {
    let list = state.libraryFilter === 'ignored'
      ? state.games.filter((g) => g.isIgnored)
      : getActiveLibraryPool();

    switch (state.libraryFilter) {
      case 'incomplete':
        list = list.filter((g) => g.hasAchievements && g.currentAchievements > 0 && !g.isCompleted100);
        break;
      case 'completed':
        list = list.filter((g) => g.isCompleted100);
        break;
      case 'unplayedOwned':
        list = list.filter((g) => g.isUnplayedOwned);
        break;
      case 'newdlc':
        list = list.filter((g) => g.lostCompletionAlert || g.suspectedNewDlc);
        break;
      case 'almost':
        list = list.filter((g) => g.hasAchievements && g.currentAchievements > 0 && !g.isCompleted100 && (g.progressPercentage || 0) >= 75);
        break;
      case 'watchlist':
        list = list.filter((g) => g.watchlistPinned);
        break;
      case 'installed':
        list = list.filter((g) => !!findInstalledMatchForGame(g));
        break;
    }

    if (state.platformFilter !== 'all') {
      list = list.filter((g) => matchesPlatform(g, state.platformFilter));
    }

    if (state.ownerFilter !== 'all') {
      const targetOwner = state.ownerFilter.toLowerCase();
      list = list.filter((g) =>
        Array.isArray(g.ownedByAccounts) &&
        g.ownedByAccounts.some((lbl) => (lbl || '').toLowerCase() === targetOwner)
      );
    }

    const q = state.searchQuery.trim().toLowerCase();
    if (q) {
      list = list.filter((g) =>
        (g.nameEn || '').toLowerCase().includes(q) ||
        (g.nameZh || '').toLowerCase().includes(q) ||
        (g.titleId || '').toLowerCase().includes(q) ||
        (Array.isArray(g.ownedByAccounts) && g.ownedByAccounts.some((lbl) => (lbl || '').toLowerCase().includes(q)))
      );
    }

    const sorted = [...list];
    switch (state.sortBy) {
      case 'recent':
        sorted.sort((a, b) => {
          const lp = (b.lastTimePlayedUtc || '').localeCompare(a.lastTimePlayedUtc || '');
          if (lp !== 0) return lp;
          return (b.acquiredDateUtc || '').localeCompare(a.acquiredDateUtc || '');
        });
        break;
      case 'acquiredDesc':
        sorted.sort((a, b) => {
          const va = hasValidIsoDate(a.acquiredDateUtc);
          const vb = hasValidIsoDate(b.acquiredDateUtc);
          if (va !== vb) return va ? -1 : 1;
          if (va && vb) {
            const cmp = b.acquiredDateUtc.localeCompare(a.acquiredDateUtc);
            if (cmp !== 0) return cmp;
          }
          return (b.lastTimePlayedUtc || '').localeCompare(a.lastTimePlayedUtc || '');
        });
        break;
      case 'acquiredAsc':
        sorted.sort((a, b) => {
          const va = hasValidIsoDate(a.acquiredDateUtc);
          const vb = hasValidIsoDate(b.acquiredDateUtc);
          if (va !== vb) return va ? -1 : 1;
          if (va && vb) {
            const cmp = a.acquiredDateUtc.localeCompare(b.acquiredDateUtc);
            if (cmp !== 0) return cmp;
          }
          return (b.lastTimePlayedUtc || '').localeCompare(a.lastTimePlayedUtc || '');
        });
        break;
      case 'playtimeDesc':
        sorted.sort((a, b) => (b.minutesPlayed ?? -1) - (a.minutesPlayed ?? -1));
        break;
      case 'playtimeAsc':
        sorted.sort((a, b) => {
          const ma = a.minutesPlayed != null ? a.minutesPlayed : Number.MAX_SAFE_INTEGER;
          const mb = b.minutesPlayed != null ? b.minutesPlayed : Number.MAX_SAFE_INTEGER;
          return ma - mb;
        });
        break;
      case 'progressDesc':
        sorted.sort((a, b) => (b.progressPercentage || 0) - (a.progressPercentage || 0));
        break;
      case 'progressAsc':
        sorted.sort((a, b) => (a.progressPercentage || 0) - (b.progressPercentage || 0));
        break;
      case 'remainingAsc':
        sorted.sort((a, b) => {
          const ra = a.hasAchievements && !a.isCompleted100 ? Math.max(0, a.totalGamerscore - a.currentGamerscore) : 999999;
          const rb = b.hasAchievements && !b.isCompleted100 ? Math.max(0, b.totalGamerscore - b.currentGamerscore) : 999999;
          return ra - rb;
        });
        break;
      case 'nameAsc':
        sorted.sort((a, b) => getPrimaryGameTitle(a).localeCompare(getPrimaryGameTitle(b), isZhUi() ? 'zh-CN' : 'en'));
        break;
    }

    return sorted;
  }

  function renderGameCardHtml(g) {
    const st = getGameStatusInfo(g);
    const pct = Math.min(100, Math.round(g.progressPercentage || 0));
    const subTitle = getSecondaryGameTitle(g);
    const isLastViewed = !!state.lastViewedTitleId && g.titleId === state.lastViewedTitleId;
    const cardCls = [
      g.lostCompletionAlert ? 'is-alert' : (g.isCompleted100 ? 'is-complete' : ''),
      g.isIgnored ? 'is-ignored' : '',
      isLastViewed ? 'is-last-viewed' : ''
    ].filter(Boolean).join(' ');
    const lastViewedBadgeHtml = isLastViewed
      ? `<span class="last-viewed-tag">${esc(t('badge.lastViewed'))}</span>`
      : '';
    const achStr = g.totalAchievements > 0
      ? `${g.currentAchievements} / ${g.totalAchievements}`
      : `${g.currentAchievements}`;
    const platforms = formatPlatforms(g.devices).map((p) => `<span class="platform-tag">${esc(p)}</span>`).join('');
    const showOwnerTags = Array.isArray(g.ownedByAccounts) && g.ownedByAccounts.length > 0 && state.storeAccounts.length > 1;
    const ownerTagsHtml = showOwnerTags
      ? g.ownedByAccounts.map((lbl) => `<span class="owner-tag" title="${esc(isZhUi() ? `购入账号：${lbl}` : `Owned by: ${lbl}`)}">🛍️ ${esc(lbl)}</span>`).join('')
      : '';
    const localMatch = findInstalledMatchForGame(g);
    const playBtnHtml = localMatch
      ? `<button class="quick-play-btn" data-launch-local="${esc(localMatch.id)}" title="${esc(t('ctx.play'))}">▶</button>`
      : '';
    const ptShort = formatPlaytime(g.minutesPlayed, true);
    const showAcquiredDate = (state.sortBy === 'acquiredDesc' || state.sortBy === 'acquiredAsc') && hasValidIsoDate(g.acquiredDateUtc);
    const acquiredLabel = hasValidIsoDate(g.acquiredDateUtc)
      ? `${isZhUi() ? '购入：' : 'Acquired: '}${formatRelativeTime(g.acquiredDateUtc)}`
      : (isZhUi() ? '微软商店已拥有' : 'Owned in Store');
    const cardFooterTime = (g.isUnplayedOwned || showAcquiredDate)
      ? `${ptShort && !g.isUnplayedOwned ? `⏱️ ${esc(ptShort)} · ` : ''}${esc(acquiredLabel)}`
      : `${ptShort ? `⏱️ ${esc(ptShort)} · ` : ''}${esc(formatRelativeTime(g.lastTimePlayedUtc))}`;
    const rowTimeText = (g.isUnplayedOwned || showAcquiredDate)
      ? acquiredLabel
      : formatRelativeTime(g.lastTimePlayedUtc);

    if (state.viewMode === 'grid') {
      return `
        <article class="game-card ${cardCls}" data-open-game="${esc(g.titleId)}" data-ctx-game="${esc(g.titleId)}">
          <div class="game-card-top">
            <img class="game-cover" src="${esc(g.displayImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
            <div class="game-card-meta">
              <div>
                <div class="game-title-row">
                  <div class="game-title" title="${esc(getPrimaryGameTitle(g))}">${esc(getPrimaryGameTitle(g))}</div>
                  <button class="watch-star ${g.watchlistPinned ? 'pinned' : ''}" data-watch="${esc(g.titleId)}">${g.watchlistPinned ? '⭐' : '☆'}</button>
                </div>
                ${subTitle ? `<div class="game-en-sub" title="${esc(subTitle)}">${esc(subTitle)}</div>` : ''}
              </div>
              <div class="game-card-badges">
                <span class="status-badge ${st.cls}">${formatStatusBadgeContent(st)}</span>
                ${lastViewedBadgeHtml}
                ${g.isIgnored ? `<span class="status-badge badge-incomplete">${esc(t('badge.ignored'))}</span>` : ''}
                ${localMatch ? `<span class="status-badge badge-installed">${esc(t('badge.installed'))}</span>` : ''}
                ${ownerTagsHtml}
                ${platforms}
              </div>
            </div>
          </div>
          <div class="game-card-bottom">
            <div class="game-progress-row">
              <span>${esc(achStr)} ${esc(t('detail.achLabel'))}</span>
              <span><strong>${g.currentGamerscore}</strong> / ${g.totalGamerscore} G (${pct}%)</span>
            </div>
            <div class="progress-track">
              <div class="progress-fill ${st.progressCls}" style="width:${pct}%"></div>
            </div>
              <div class="game-footer-row">
                <span>${cardFooterTime}</span>
                <span style="display:inline-flex;align-items:center;gap:6px;">${playBtnHtml}<span>${g.hasCachedDetails ? '⚡' : ''}</span></span>
              </div>
          </div>
        </article>
      `;
    }

    return `
      <article class="game-row ${cardCls}" data-open-game="${esc(g.titleId)}" data-ctx-game="${esc(g.titleId)}">
        <img class="game-row-cover" src="${esc(g.displayImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
        <div class="game-row-title">
          <strong>${esc(getPrimaryGameTitle(g))} ${lastViewedBadgeHtml}</strong>
          <span>${esc(subTitle || formatPlatforms(g.devices).join(' / '))}</span>
        </div>
        <div><span class="status-badge ${st.cls}">${formatStatusBadgeContent(st)}</span></div>
        <div style="font-size:12.5px;color:var(--text-secondary)">${esc(achStr)} ${esc(t('detail.achLabel'))}${ptShort ? `<div style="font-size:11px;color:var(--text-muted)">⏱️ ${esc(ptShort)}</div>` : ''}</div>
        <div>
          <div style="font-size:12px;margin-bottom:4px;"><strong>${g.currentGamerscore}</strong>/${g.totalGamerscore}G · ${pct}%</div>
          <div class="progress-track"><div class="progress-fill ${st.progressCls}" style="width:${pct}%"></div></div>
        </div>
        <div style="font-size:12px;color:var(--text-muted);text-align:right">${esc(rowTimeText)}</div>
        <button class="watch-star ${g.watchlistPinned ? 'pinned' : ''}" data-watch="${esc(g.titleId)}">${g.watchlistPinned ? '⭐' : '☆'}</button>
      </article>
    `;
  }

  function renderLibraryList(opts = {}) {
    const games = getFilteredGames();
    const container = $('gamesContainer');
    const empty = $('gamesEmptyState');
    const sentinel = $('libraryScrollSentinel');

    $('libraryResultInfo').textContent = t('library.resultInfo', { shown: games.length, total: state.games.length });

    state.renderedGamesList = games;
    state.renderedGamesCount = 0;
    container.innerHTML = '';

    if (games.length === 0) {
      empty.classList.remove('hidden');
      sentinel.classList.add('hidden');
      return;
    }

    empty.classList.add('hidden');
    container.className = state.viewMode === 'grid' ? 'games-grid' : 'games-list';

    let initialCount = LIBRARY_CHUNK_SIZE;
    if (opts.ensureTitleId) {
      const idx = games.findIndex((g) => g.titleId === opts.ensureTitleId);
      if (idx >= 0) {
        initialCount = Math.max(
          LIBRARY_CHUNK_SIZE,
          Math.ceil((idx + 18) / LIBRARY_CHUNK_SIZE) * LIBRARY_CHUNK_SIZE
        );
      }
    }

    appendNextLibraryChunk(initialCount);
    ensureLibraryObserver();
  }

  function appendNextLibraryChunk(chunkSize = LIBRARY_CHUNK_SIZE) {
    const total = state.renderedGamesList.length;
    if (state.renderedGamesCount >= total) {
      $('libraryScrollSentinel').classList.add('hidden');
      return;
    }

    const nextEnd = Math.min(total, state.renderedGamesCount + chunkSize);
    const slice = state.renderedGamesList.slice(state.renderedGamesCount, nextEnd);
    const html = slice.map(renderGameCardHtml).join('');
    $('gamesContainer').insertAdjacentHTML('beforeend', html);
    state.renderedGamesCount = nextEnd;

    const sentinel = $('libraryScrollSentinel');
    if (state.renderedGamesCount < total) {
      sentinel.textContent = t('library.loadMore', { shown: state.renderedGamesCount, total });
      sentinel.classList.remove('hidden');
    } else {
      sentinel.classList.add('hidden');
    }
  }

  function highlightAndRestoreCard(containerEl, attrName, targetVal, savedScroll) {
    requestAnimationFrame(() => {
      setPageScrollTop(savedScroll);
      if (!containerEl || !targetVal) return;

      let targetEl = null;
      for (const el of containerEl.querySelectorAll(`[${attrName}]`)) {
        if (el.getAttribute(attrName) === targetVal) {
          targetEl = el;
          break;
        }
      }
      if (!targetEl) return;

      const rect = targetEl.getBoundingClientRect();
      const vh = window.innerHeight || document.documentElement.clientHeight;
      if (rect.bottom < 80 || rect.top > vh - 40) {
        targetEl.scrollIntoView({ block: 'center', behavior: 'instant' });
      }
      targetEl.classList.remove('focus-arrive');
      void targetEl.offsetWidth;
      targetEl.classList.add('focus-arrive');
    });
  }

  function returnFromDetailView() {
    if (state.returnTab === 'local') {
      showLocalGamesView();
      highlightAndRestoreCard(
        $('localGamesGrid'),
        'data-ctx-local',
        state.lastViewedLocalId,
        state.savedScrollY.local
      );
    } else if (state.returnTab === 'stats') {
      const savedY = state.savedScrollY.stats || 0;
      const savedTimeline = state.savedScrollY.statsTimeline || 0;
      const savedRarest = state.savedScrollY.statsRarest || 0;
      showStatsView({ skipReload: true });
      const applyStatsScroll = () => {
        setPageScrollTop(savedY);
        const tl = $('statsTimelineList');
        const rl = $('statsRarestList');
        if (tl) tl.scrollTop = savedTimeline;
        if (rl) rl.scrollTop = savedRarest;
      };
      applyStatsScroll();
      requestAnimationFrame(() => {
        applyStatsScroll();
        requestAnimationFrame(applyStatsScroll);
      });
    } else {
      showLibraryView();
      renderLibraryAll({ ensureTitleId: state.lastOpenedFromRecent ? '' : state.lastViewedTitleId });
      highlightAndRestoreCard(
        state.lastOpenedFromRecent ? $('recentGrid') : $('gamesContainer'),
        'data-open-game',
        state.lastViewedTitleId,
        state.savedScrollY.tracker
      );
    }
  }

  function ensureLibraryObserver() {
    if (libraryObserver) return;
    const sentinel = $('libraryScrollSentinel');
    if (!sentinel || typeof IntersectionObserver === 'undefined') return;
    libraryObserver = new IntersectionObserver((entries) => {
      if (entries.some((e) => e.isIntersecting)) {
        appendNextLibraryChunk();
      }
    }, { rootMargin: '260px' });
    libraryObserver.observe(sentinel);
  }

  // --- Local Installed Games Library ---
  function getEnrichedLocalGames() {
    return state.installedGames.map((loc) => {
      const xbox = findXboxMatchForInstalled(loc);
      const isComplete = !!(xbox && xbox.isCompleted100);
      const isIncomplete = !!(xbox && xbox.hasAchievements && xbox.currentAchievements > 0 && !xbox.isCompleted100);
      const isUnstarted = !xbox || (xbox.currentAchievements === 0 && xbox.currentGamerscore === 0);
      return { loc, xbox, isComplete, isIncomplete, isUnstarted };
    });
  }

  function renderLocalLibraryAll() {
    const items = getEnrichedLocalGames();
    $('navLocalCount').textContent = String(items.length);

    const completedItems = items.filter((i) => i.isComplete);
    const completedCount = completedItems.length;
    const incompleteCount = items.filter((i) => i.isIncomplete).length;
    const unstartedCount = items.filter((i) => i.isUnstarted).length;

    const totalBytes = items.reduce((acc, i) => acc + (i.loc.sizeOnDiskBytes || 0), 0);
    const reclaimBytes = completedItems.reduce((acc, i) => acc + (i.loc.sizeOnDiskBytes || 0), 0);
    const totalSize = formatDiskSize(totalBytes) || '0 GB';
    const reclaimSize = formatDiskSize(reclaimBytes) || '0 GB';

    if (items.length === 0) {
      $('localSummarySub').textContent = t('local.summaryEmpty');
    } else if (state.isLoggedIn || state.games.length > 0) {
      $('localSummarySub').textContent = t('local.summaryLoggedIn', {
        total: items.length,
        totalSize,
        completed: completedCount,
        reclaimSize,
        inProgress: incompleteCount,
        unstarted: unstartedCount
      });
    } else {
      $('localSummarySub').textContent = t('local.summaryOffline', { total: items.length, totalSize });
    }

    const counts = { all: items.length, incomplete: incompleteCount, completed: completedCount, unstarted: unstartedCount };
    document.querySelectorAll('[data-local-count]').forEach((el) => {
      const k = el.getAttribute('data-local-count');
      if (k && k in counts) el.textContent = String(counts[k]);
    });

    let filtered = items;
    if (state.localFilter === 'incomplete') filtered = items.filter((i) => i.isIncomplete);
    else if (state.localFilter === 'completed') filtered = items.filter((i) => i.isComplete);
    else if (state.localFilter === 'unstarted') filtered = items.filter((i) => i.isUnstarted);

    const q = state.localSearch.trim().toLowerCase();
    if (q) {
      filtered = filtered.filter(({ loc, xbox }) =>
        (loc.displayName || '').toLowerCase().includes(q) ||
        (loc.driveLetter || '').toLowerCase().includes(q) ||
        (loc.installPath || '').toLowerCase().includes(q) ||
        (xbox?.nameZh || '').toLowerCase().includes(q) ||
        (xbox?.nameEn || '').toLowerCase().includes(q)
      );
    }

    const sorted = [...filtered];
    switch (state.localSort) {
      case 'recent':
        sorted.sort((a, b) => (b.xbox?.lastTimePlayedUtc || '').localeCompare(a.xbox?.lastTimePlayedUtc || ''));
        break;
      case 'playtimeDesc':
        sorted.sort((a, b) => (b.xbox?.minutesPlayed ?? -1) - (a.xbox?.minutesPlayed ?? -1));
        break;
      case 'sizeDesc':
        sorted.sort((a, b) => (b.loc.sizeOnDiskBytes || 0) - (a.loc.sizeOnDiskBytes || 0));
        break;
      case 'incompleteFirst':
        sorted.sort((a, b) => {
          const rank = (x) => (x.xbox?.lostCompletionAlert ? 0 : x.isIncomplete ? 1 : x.isUnstarted ? 2 : 3);
          const diff = rank(a) - rank(b);
          if (diff !== 0) return diff;
          return (b.xbox?.progressPercentage || 0) - (a.xbox?.progressPercentage || 0);
        });
        break;
      case 'progressDesc':
        sorted.sort((a, b) => (b.xbox?.progressPercentage || -1) - (a.xbox?.progressPercentage || -1));
        break;
      case 'nameAsc':
        sorted.sort((a, b) => (a.loc.displayName || '').localeCompare(b.loc.displayName || '', isZhUi() ? 'zh-CN' : 'en'));
        break;
    }

    const grid = $('localGamesGrid');
    const empty = $('localEmptyState');

    if (sorted.length === 0) {
      grid.innerHTML = '';
      empty.classList.remove('hidden');
      return;
    }

    empty.classList.add('hidden');
    grid.innerHTML = sorted.map(({ loc, xbox, isComplete }) => {
      const titlePrimary = xbox ? getPrimaryGameTitle(xbox) : loc.displayName;
      const titleSub = xbox ? getSecondaryGameTitle(xbox) : (loc.publisher || '');
      const cover = (xbox && xbox.displayImage) ? xbox.displayImage : (loc.localIconUrl || 'app-icon.png');
      const isLastViewedLocal = (!!state.lastViewedLocalId && loc.id === state.lastViewedLocalId) ||
        (!!state.lastViewedTitleId && ((xbox && xbox.titleId === state.lastViewedTitleId) || loc.titleId === state.lastViewedTitleId));
      const cardCls = [
        xbox?.lostCompletionAlert ? 'is-alert' : (isComplete ? 'is-complete' : ''),
        isLastViewedLocal ? 'is-last-viewed' : ''
      ].filter(Boolean).join(' ');
      const sizeText = formatDiskSize(loc.sizeOnDiskBytes);

      let badgeHtml = `<span class="status-badge badge-incomplete">${esc(t('badge.unstarted'))}</span>`;
      let progressHtml = `<div class="game-progress-row"><span>--</span><span>--</span></div>`;

      if (xbox && xbox.hasAchievements) {
        const st = getGameStatusInfo(xbox);
        const pct = Math.min(100, Math.round(xbox.progressPercentage || 0));
        const achStr = xbox.totalAchievements > 0
          ? `${xbox.currentAchievements} / ${xbox.totalAchievements}`
          : `${xbox.currentAchievements}`;
        badgeHtml = `<span class="status-badge ${st.cls}">${esc(st.text)}</span>`;
        progressHtml = `
          <div class="game-progress-row">
            <span>${esc(achStr)} ${esc(t('detail.achLabel'))}</span>
            <span><strong>${xbox.currentGamerscore}</strong> / ${xbox.totalGamerscore} G (${pct}%)</span>
          </div>
          <div class="progress-track">
            <div class="progress-fill ${st.progressCls}" style="width:${pct}%"></div>
          </div>
        `;
      }

      const canViewAch = !!(xbox || (loc.titleId && state.isLoggedIn));
      const targetTitleId = xbox ? xbox.titleId : (loc.titleId || '');

      return `
        <article class="local-card ${cardCls}" data-ctx-local="${esc(loc.id)}" data-ctx-game="${esc(targetTitleId)}">
          <div class="local-card-head">
            <img class="local-cover" src="${esc(cover)}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
            <div class="local-card-info">
              <div>
                <div class="local-card-title" title="${esc(titlePrimary)}">${esc(titlePrimary)}</div>
                ${titleSub ? `<div class="local-card-sub" title="${esc(titleSub)}">${esc(titleSub)}</div>` : ''}
              </div>
              <div class="local-card-tags">
                ${badgeHtml}
                ${isLastViewedLocal ? `<span class="last-viewed-tag">${esc(t('badge.lastViewed'))}</span>` : ''}
                ${loc.driveLetter ? `<span class="platform-tag">💾 ${esc(loc.driveLetter)}${sizeText ? ` · ${esc(sizeText)}` : ''}</span>` : ''}
                ${xbox && xbox.minutesPlayed != null ? `<span class="platform-tag">⏱️ ${esc(formatPlaytime(xbox.minutesPlayed, true))}</span>` : ''}
              </div>
            </div>
          </div>

          <div style="display:flex;flex-direction:column;gap:6px;">
            ${progressHtml}
          </div>

          <div class="local-card-actions">
            <button class="btn btn-primary btn-sm btn-play-main" data-launch-local="${esc(loc.id)}">${esc(t('local.playBtn'))}</button>
            ${canViewAch
              ? `<button class="btn btn-secondary btn-sm" data-open-local-ach="${esc(loc.id)}" data-title-id="${esc(targetTitleId)}">${esc(t('local.achBtn'))}</button>`
              : ''}
            <button class="btn btn-ghost btn-sm" data-open-folder="${esc(loc.installPath)}" title="${esc(t('local.folderTitle', { path: loc.installPath }))}">📁</button>
            <button class="btn btn-danger-soft btn-sm" data-uninstall-local="${esc(loc.id)}" title="${esc(t('local.uninstallTitle'))}">🗑️</button>
          </div>
        </article>
      `;
    }).join('');
  }

  // --- Stats Dashboard, Mythic Timeline & Yearly Recaps ---
  let mythicSvgSeq = 0;
  function mythicIconSvg(size = 14) {
    const gid = `mg${++mythicSvgSeq}`;
    return `<svg class="mythic-svg" width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" aria-hidden="true">
      <defs>
        <linearGradient id="${gid}" x1="0" y1="0" x2="24" y2="24" gradientUnits="userSpaceOnUse">
          <stop offset="0%" stop-color="#34d399"/>
          <stop offset="55%" stop-color="#2ee679"/>
          <stop offset="100%" stop-color="#facc15"/>
        </linearGradient>
      </defs>
      <path d="M12 1.2L15.1 8.9L22.8 12L15.1 15.1L12 22.8L8.9 15.1L1.2 12L8.9 8.9L12 1.2Z" fill="url(#${gid})"/>
      <path d="M12 6.2L13.5 10.5L17.8 12L13.5 13.5L12 17.8L10.5 13.5L6.2 12L10.5 10.5L12 6.2Z" fill="#ffffff" fill-opacity="0.72"/>
    </svg>`;
  }

  function formatShortDate(iso) {
    if (!iso || iso.startsWith('0001-')) return '';
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return '';
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, '0');
    const day = String(d.getDate()).padStart(2, '0');
    return `${y}/${m}/${day}`;
  }

  function formatMonthName(m, zh) {
    if (!m || m < 1 || m > 12) return '--';
    if (zh) return `${m} 月`;
    return ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'][m - 1];
  }

  async function loadAndRenderStats() {
    try {
      const stats = await invokeHost('getStatsOverview');
      state.statsOverview = stats;
      renderStatsDashboard(stats);
    } catch (err) {
      showToast(err.message, 'error');
    }
  }

  function renderStatsDashboard(stats) {
    if (!stats) return;
    const zh = isZhUi();
    const totalHours = Math.round((stats.totalMinutesPlayed || 0) / 60);

    // Optional button to hydrate remaining uncached played games
    const hydrateBtn = $('hydrateMissingStatsBtn');
    if (hydrateBtn) {
      const missing = stats.uncachedPlayedGamesCount || 0;
      hydrateBtn.classList.toggle('hidden', missing <= 0);
      hydrateBtn.textContent = zh
        ? `⚡ 补齐未缓存明细 (${missing})`
        : `⚡ Cache Missing Details (${missing})`;
    }

    const perfectCount = Number(stats.perfectGames || 0);
    const nextMs = Number(stats.nextMythicMilestone || 0);
    const toNext = Math.max(0, nextMs - perfectCount);
    const mythicSub = nextMs > perfectCount
      ? (zh ? `距 ${nextMs} 神话还差 ${toNext} 款 · 进行中 ${stats.inProgressGames || 0} 款` : `${toNext} to ${nextMs} Mythics · ${stats.inProgressGames || 0} in progress`)
      : t('stats.kpiPerfectSub', { withAch: stats.gamesWithAchievements || 0, inProgress: stats.inProgressGames || 0 });

    const cachedKpiCard = (state.platform === 'ios' || state.platform === 'android') ? '' : `
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiCached'))}</div>
        <div class="kpi-value">${stats.cachedDetailGamesCount || 0}</div>
        <div class="kpi-sub">${esc(t('stats.kpiCachedSub', { ignored: stats.ignoredGames || 0 }))}</div>
      </div>
    `;

    $('statsKpiGrid').innerHTML = `
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiPerfect'))}</div>
        <div class="kpi-value gold kpi-mythic-row">${mythicIconSvg(24)}<span>${perfectCount.toLocaleString()}</span></div>
        <div class="kpi-sub">${esc(mythicSub)}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiGamerscore'))}</div>
        <div class="kpi-value accent">${Number(stats.totalGamerscore || 0).toLocaleString()} G</div>
        <div class="kpi-sub">${esc(t('stats.kpiGamerscoreSub', { unlocked: Number(stats.totalUnlockedAchievements || 0).toLocaleString(), avg: stats.avgCompletionRate || 0 }))}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiPlaytime'))}</div>
        <div class="kpi-value">${totalHours.toLocaleString()} h</div>
        <div class="kpi-sub">${esc(t('stats.kpiPlaytimeSub', { games: stats.totalGames || 0 }))}</div>
      </div>
      ${cachedKpiCard}
    `;

    // 12-month emerald bar chart
    const months = Array.isArray(stats.monthlyActivity) ? stats.monthlyActivity : [];
    const maxCount = Math.max(1, ...months.map((m) => m.count || 0));
    $('statsMonthlyChart').innerHTML = months.map((m) => {
      const pct = Math.round(((m.count || 0) / maxCount) * 100);
      const label = (m.monthKey || '').slice(2); // YY-MM
      return `
        <div class="month-col" title="${esc(m.monthKey)}: ${m.count || 0}">
          <span class="month-count">${m.count > 0 ? m.count : ''}</span>
          <div class="month-bar-wrap">
            <div class="month-bar-fill" style="height:${m.count > 0 ? Math.max(6, pct) : 2}%;opacity:${m.count > 0 ? 1 : 0.25}"></div>
          </div>
          <span class="month-label">${esc(label)}</span>
        </div>
      `;
    }).join('');

    // Layer 2 Left: Mythic Completed Games Timeline (100% games + completion date + Mythic emblem!)
    const completed = Array.isArray(stats.completedTimeline) ? stats.completedTimeline : [];
    const countHint = $('statsMythicCountHint');
    if (countHint) {
      countHint.textContent = zh ? `共 ${completed.length} 款` : `${completed.length} total`;
    }
    applyStatsCollapsedUi();
    if (completed.length === 0) {
      $('statsTimelineList').innerHTML = `<div class="empty-state" style="padding:26px 12px;"><p>${zh ? '暂无已完成 100% 全成就的游戏。' : 'No 100% Mythic completions yet.'}</p></div>`;
    } else {
      $('statsTimelineList').innerHTML = completed.map((g) => {
        const gTitle = zh ? (g.nameZh || g.nameEn) : (g.nameEn || g.nameZh);
        const dateStr = formatShortDate(g.completedAtUtc) || (zh ? '未知日期' : 'Unknown');
        const ptStr = formatPlaytime(g.minutesPlayed, true);
        return `
          <div class="timeline-row" data-open-game="${esc(g.titleId)}">
            <img class="timeline-icon" src="${esc(g.displayImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
            <div class="timeline-info">
              <div class="timeline-ach">${esc(gTitle)}</div>
              <div class="timeline-sub-meta">
                <span>${g.totalAchievements || 0} ${esc(t('detail.achLabel'))}</span>
                <span>·</span>
                <span>${Number(g.totalGamerscore || 0).toLocaleString()} G</span>
                ${ptStr ? `<span>· ⏱️ ${esc(ptStr)}</span>` : ''}
              </div>
            </div>
            <div class="timeline-right">
              <span class="mythic-pill" title="Xbox Mythic · 100%">${mythicIconSvg(12)} ${zh ? '神话' : 'Mythic'}</span>
              <span class="timeline-time">${esc(dateStr)}</span>
            </div>
          </div>
        `;
      }).join('');
    }

    // Layer 2 Right: Showcase (Rarest Achievements / Top 15 All-Time Played)
    renderStatsShowcase(stats);

    // Layer 3: Yearly Recaps (My Year on Xbox)
    renderYearlyRecapSection(stats);
  }

  function renderStatsShowcase(stats) {
    if (!stats) return;
    const zh = isZhUi();
    const tab = state.statsShowcaseTab || 'rarest';
    document.querySelectorAll('#statsShowcaseToggle .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-showcase') === tab);
    });
    const heading = $('statsShowcaseHeading');
    if (heading) {
      heading.textContent = tab === 'playtime' ? t('stats.topPlayedTitle') : t('stats.rarestTitle');
    }

    const container = $('statsRarestList');
    if (tab === 'playtime') {
      const topPlayed = Array.isArray(stats.topPlayedAllTime) ? stats.topPlayedAllTime : [];
      if (topPlayed.length === 0) {
        container.innerHTML = `<div class="empty-state" style="padding:26px 12px;"><p>${zh ? '暂无游玩时长数据，点击右上角「快速同步」拉取时长。' : 'No playtime data yet.'}</p></div>`;
        return;
      }
      const maxMins = Math.max(1, topPlayed[0].minutesPlayed || 1);
      container.innerHTML = topPlayed.map((g, idx) => {
        const gTitle = zh ? (g.nameZh || g.nameEn) : (g.nameEn || g.nameZh);
        const pct = Math.max(4, Math.round(((g.minutesPlayed || 0) / maxMins) * 100));
        const ptStr = formatPlaytime(g.minutesPlayed, false);
        return `
          <div class="timeline-row" data-open-game="${esc(g.titleId)}">
            <img class="timeline-icon" src="${esc(g.displayImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
            <div class="timeline-info">
              <div class="timeline-ach">#${idx + 1} ${esc(gTitle)}</div>
              <div class="playtime-bar-mini"><div class="playtime-bar-mini-fill" style="width:${pct}%"></div></div>
            </div>
            <div class="timeline-right">
              <span style="font-size:12.5px;font-weight:700;color:var(--xbox-mint);">⏱️ ${esc(ptStr)}</span>
              <span class="timeline-time">${g.isCompleted100 ? `${mythicIconSvg(11)} 100%` : `${Math.round(g.progressPercentage || 0)}%`}</span>
            </div>
          </div>
        `;
      }).join('');
      return;
    }

    const rarest = Array.isArray(stats.rarestUnlocks) ? stats.rarestUnlocks : [];
    if (rarest.length === 0) {
      container.innerHTML = `<div class="empty-state" style="padding:26px 12px;"><p>${esc(t('stats.emptyRarest'))}</p></div>`;
      return;
    }
    container.innerHTML = rarest.map((a) => {
      const gTitle = zh ? (a.gameNameZh || a.gameNameEn) : (a.gameNameEn || a.gameNameZh);
      const aTitle = zh ? (a.achNameZh || a.achNameEn) : (a.achNameEn || a.achNameZh);
      return `
        <div class="timeline-row" data-open-game="${esc(a.titleId)}">
          <img class="timeline-icon" src="${esc(a.iconUrl || a.gameCoverImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
          <div class="timeline-info">
            <div class="timeline-ach">${esc(aTitle)}</div>
            <div class="timeline-game">${esc(gTitle)}</div>
          </div>
          <div class="timeline-right">
            <span class="status-badge badge-rare">💎 ${Number(a.rarityPercentage || 0).toFixed(1)}%</span>
            <span class="timeline-time">${a.gamerscore || 0} G</span>
          </div>
        </div>
      `;
    }).join('');
  }

  function renderYearlyRecapSection(stats) {
    const zh = isZhUi();
    const recaps = Array.isArray(stats?.yearlyRecaps) ? stats.yearlyRecaps : [];
    const pillsEl = $('yearlyPills');
    const bodyEl = $('yearlyRecapBody');
    const exportBtn = $('exportYearPngBtn');
    if (!pillsEl || !bodyEl) return;

    if (recaps.length === 0) {
      pillsEl.innerHTML = '';
      if (exportBtn) exportBtn.classList.add('hidden');
      bodyEl.innerHTML = `<div class="empty-state" style="padding:28px 12px;"><p>${zh ? '暂无年度统计数据，打开游戏详情或点击「补齐未缓存明细」即可生成历年年度总结。' : 'No yearly recap data yet.'}</p></div>`;
      return;
    }

    if (exportBtn) exportBtn.classList.remove('hidden');
    if (!state.selectedRecapYear || !recaps.some((r) => r.year === state.selectedRecapYear)) {
      state.selectedRecapYear = recaps[0].year;
    }

    pillsEl.innerHTML = recaps.map((r) => `
      <button class="year-pill ${r.year === state.selectedRecapYear ? 'active' : ''}" data-recap-year="${r.year}">${r.year}</button>
    `).join('');

    const rec = recaps.find((r) => r.year === state.selectedRecapYear) || recaps[0];
    const p = state.profile;
    const gamerName = p ? (p.modernGamertag || p.gamertag || 'Xbox Player') : 'Xbox Player';
    const gamerAvatar = p?.gamerpicUrl || 'app-icon.png';

    const yearHours = Math.round((rec.estimatedMinutesPlayed || 0) / 60);
    const monthsArr = Array.isArray(rec.monthlyCounts) && rec.monthlyCounts.length === 12
      ? rec.monthlyCounts
      : new Array(12).fill(0);
    const maxM = Math.max(1, ...monthsArr);
    const monthShortLabels = zh
      ? ['1', '2', '3', '4', '5', '6', '7', '8', '9', '10', '11', '12']
      : ['J', 'F', 'M', 'A', 'M', 'J', 'J', 'A', 'S', 'O', 'N', 'D'];

    const completedList = Array.isArray(rec.completedGames) ? rec.completedGames : [];
    const coverPreview = completedList.slice(0, 5);
    const extraCovers = Math.max(0, completedList.length - coverPreview.length);

    const rarest = rec.rarestUnlock;
    const rarestName = rarest ? (zh ? (rarest.achNameZh || rarest.achNameEn) : (rarest.achNameEn || rarest.achNameZh)) : '';
    const rarestGame = rarest ? (zh ? (rarest.gameNameZh || rarest.gameNameEn) : (rarest.gameNameEn || rarest.gameNameZh)) : '';

    const topGs = rec.topGamerscoreGame;
    const topGsName = topGs ? (zh ? (topGs.nameZh || topGs.nameEn) : (topGs.nameEn || topGs.nameZh)) : '';

    const topPlayed = Array.isArray(rec.topPlayedGames) ? rec.topPlayedGames : [];
    const maxTopMins = topPlayed.length > 0 ? Math.max(1, topPlayed[0].minutesPlayed || 1) : 1;

    const wallExpanded = state.expandedRecapWallYears.has(rec.year);
    const wallItems = wallExpanded ? completedList : completedList.slice(0, 9);

    bodyEl.innerHTML = `
      <div class="yearly-hero-grid">
        <div class="yearly-hero-card">
          <div class="yearly-hero-top">
            <div class="yearly-hero-user">
              <img class="yearly-hero-avatar" src="${esc(gamerAvatar)}" alt="" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
              <div>
                <div style="font-weight:800;font-size:15px;">${esc(gamerName)}</div>
                <div style="font-size:11.5px;color:var(--text-muted);">${zh ? `Xbox 成就猎人 · ${rec.year} 年度战绩` : `Xbox Achievement Hunter · ${rec.year} Recap`}</div>
              </div>
            </div>
            <div class="yearly-hero-badge">My ${rec.year} on Xbox</div>
          </div>

          <div class="yearly-bento-grid">
            <div class="yearly-bento-cell is-gs">
              <div class="yearly-bento-label">${zh ? '年度获得成就点数' : 'Gamerscore Earned'}</div>
              <div class="yearly-bento-value emerald">${Number(rec.gamerscoreEarned || 0).toLocaleString()} G</div>
              <div class="yearly-bento-note">${zh ? `共活跃于 ${rec.gamesPlayedCount || 0} 款游戏` : `Across ${rec.gamesPlayedCount || 0} games played`}</div>
            </div>

            <div class="yearly-bento-cell">
              <div class="yearly-bento-label">${zh ? '年度达成神话全成就' : 'Mythics Completed'}</div>
              <div class="yearly-bento-value gold">${mythicIconSvg(22)}<span>${rec.mythicsCompleted || 0}</span></div>
              ${coverPreview.length > 0 ? `
                <div class="yearly-cover-strip">
                  ${coverPreview.map((g) => `<img class="yearly-cover-mini" data-open-game="${esc(g.titleId)}" src="${esc(g.displayImage || 'app-icon.png')}" title="${esc(zh ? (g.nameZh || g.nameEn) : (g.nameEn || g.nameZh))}" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />`).join('')}
                  ${extraCovers > 0 ? `<span class="yearly-cover-more">+${extraCovers}</span>` : ''}
                </div>
              ` : `<div class="yearly-bento-note">${zh ? '该年暂无 100% 记录' : 'No completions recorded'}</div>`}
            </div>

            <div class="yearly-bento-cell">
              <div class="yearly-bento-label">${zh ? '年度解锁成就数' : 'Achievements Unlocked'}</div>
              <div class="yearly-bento-value">${Number(rec.achievementsUnlocked || 0).toLocaleString()} 🏆</div>
              <div class="yearly-mini-bars">
                ${monthsArr.map((c, idx) => {
                  const h = c > 0 ? Math.max(14, Math.round((c / maxM) * 100)) : 8;
                  const isPeak = (idx + 1) === rec.busiestMonth && c > 0;
                  return `<div class="yearly-mini-col ${isPeak ? 'is-peak' : ''}" title="${esc(formatMonthName(idx + 1, zh))}: ${c}">
                    <div class="yearly-mini-fill" style="height:${h}%;opacity:${c > 0 ? 1 : 0.2}"></div>
                    <span class="yearly-mini-lbl">${monthShortLabels[idx]}</span>
                  </div>`;
                }).join('')}
              </div>
            </div>

            <div class="yearly-bento-cell">
              <div class="yearly-bento-label">${zh ? '年度游玩时长' : 'Playtime Logged'}</div>
              <div class="yearly-bento-value">⏱️ ${yearHours.toLocaleString()} ${zh ? '小时' : 'hrs'}</div>
              <div class="yearly-bento-note" title="${zh ? 'Xbox 接口仅提供单游戏累计总时长，此处按当年活跃或达成全成就的游戏汇总' : 'Aggregated from games completed or last played in this year'}">${zh ? '按当年活跃/全成就游戏累计时长统计' : 'From games active/completed this year'}</div>
            </div>
          </div>
        </div>

        <div class="yearly-highlights-grid">
          <div class="yearly-highlight-tile">
            <div class="yearly-hl-kicker">🔥 ${zh ? '最肝月份' : 'Busiest Month'}</div>
            <div class="yearly-hl-big">${esc(formatMonthName(rec.busiestMonth, zh))}</div>
            <div class="yearly-hl-sub">${rec.busiestMonthCount > 0 ? (zh ? `单月狂解 ${rec.busiestMonthCount} 个成就` : `${rec.busiestMonthCount} achievements unlocked`) : '--'}</div>
          </div>

          <div class="yearly-highlight-tile">
            <div class="yearly-hl-kicker">⚡ ${zh ? '最长连续解锁' : 'Longest Streak'}</div>
            <div class="yearly-hl-big">${rec.longestStreakDays || 0} ${zh ? '天' : 'days'}</div>
            <div class="yearly-hl-sub">${zh ? '连续每日不断档解锁成就纪录' : 'Consecutive days with unlocks'}</div>
          </div>

          <div class="yearly-highlight-tile ${rarest ? 'clickable' : ''}" ${rarest ? `data-open-game="${esc(rarest.titleId)}"` : ''}>
            <div class="yearly-hl-kicker">💎 ${zh ? '年度最稀有成就' : 'Rarest Unlock'}</div>
            <div class="yearly-hl-big">${rarest ? `${Number(rarest.rarityPercentage || 0).toFixed(2)}%` : '--'}</div>
            ${rarest ? `
              <div class="yearly-hl-game">
                <img src="${esc(rarest.iconUrl || rarest.gameCoverImage || 'app-icon.png')}" alt="" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
                <div class="yearly-hl-sub"><strong>${esc(rarestName)}</strong><br/>${esc(rarestGame)}</div>
              </div>
            ` : `<div class="yearly-hl-sub">--</div>`}
          </div>

          <div class="yearly-highlight-tile ${topGs ? 'clickable' : ''}" ${topGs ? `data-open-game="${esc(topGs.titleId)}"` : ''}>
            <div class="yearly-hl-kicker">🏆 ${zh ? '年度点数贡献王' : 'Top Gamerscore Game'}</div>
            <div class="yearly-hl-big">${topGs ? `+${Number(topGs.gamerscoreEarnedInYear || 0).toLocaleString()} G` : '--'}</div>
            ${topGs ? `
              <div class="yearly-hl-game">
                <img src="${esc(topGs.displayImage || 'app-icon.png')}" alt="" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
                <div class="yearly-hl-sub"><strong>${esc(topGsName)}</strong><br/>${zh ? `解锁 ${topGs.achievementsInYear} 个成就` : `${topGs.achievementsInYear} achievements`}</div>
              </div>
            ` : `<div class="yearly-hl-sub">--</div>`}
          </div>
        </div>
      </div>

      <div class="yearly-details-grid">
        <div class="yearly-subpanel">
          <h3>
            <span>⏱️ ${zh ? `${rec.year} 游玩时长 Top 5` : `${rec.year} Most Played Top 5`}</span>
            <span class="section-hint">${topPlayed.length} ${zh ? '款' : 'games'}</span>
          </h3>
          ${topPlayed.length === 0
            ? `<div class="empty-state" style="padding:20px 8px;"><p>${zh ? '该年暂无时长记录' : 'No playtime recorded'}</p></div>`
            : topPlayed.map((g, i) => {
                const name = zh ? (g.nameZh || g.nameEn) : (g.nameEn || g.nameZh);
                const pct = Math.max(5, Math.round(((g.minutesPlayed || 0) / maxTopMins) * 100));
                return `
                  <div class="timeline-row" data-open-game="${esc(g.titleId)}">
                    <img class="timeline-icon" src="${esc(g.displayImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
                    <div class="timeline-info">
                      <div class="timeline-ach">#${i + 1} ${esc(name)}</div>
                      <div class="playtime-bar-mini"><div class="playtime-bar-mini-fill" style="width:${pct}%"></div></div>
                    </div>
                    <div class="timeline-right">
                      <span style="font-size:12.5px;font-weight:700;color:var(--xbox-mint);">${esc(formatPlaytime(g.minutesPlayed, true))}</span>
                      <span class="timeline-time">${g.isCompleted100 ? `${mythicIconSvg(11)} 100%` : `${Math.round(g.progressPercentage || 0)}%`}</span>
                    </div>
                  </div>
                `;
              }).join('')}
        </div>

        <div class="yearly-subpanel">
          <h3>
            <span>${mythicIconSvg(15)} ${zh ? `${rec.year} 神话全成就封面墙` : `${rec.year} Mythic Trophy Wall`}</span>
            <span class="section-hint">${completedList.length} ${zh ? '款' : 'Mythics'}</span>
          </h3>
          ${completedList.length === 0
            ? `<div class="empty-state" style="padding:20px 8px;"><p>${zh ? '该年暂无全成就游戏' : 'No 100% games in this year'}</p></div>`
            : `
              <div class="yearly-wall-grid">
                ${wallItems.map((g) => {
                  const name = zh ? (g.nameZh || g.nameEn) : (g.nameEn || g.nameZh);
                  return `
                    <div class="yearly-wall-card" data-open-game="${esc(g.titleId)}" title="${esc(name)}">
                      <div class="yearly-wall-thumb-wrap">
                        <img src="${esc(g.displayImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
                        <span class="yearly-wall-mythic-dot">${mythicIconSvg(12)}</span>
                      </div>
                      <div class="yearly-wall-name">${esc(name)}</div>
                      <div class="yearly-wall-date">${esc(formatShortDate(g.completedAtUtc))}</div>
                    </div>
                  `;
                }).join('')}
              </div>
              ${completedList.length > 9 ? `
                <button class="btn btn-ghost btn-sm" data-toggle-wall-year="${rec.year}" style="align-self:center;margin-top:auto;">
                  ${wallExpanded
                    ? (zh ? '收起封面墙' : 'Show Less')
                    : (zh ? `展开全部 ${completedList.length} 款神话游戏` : `Show All ${completedList.length} Mythics`)}
                </button>
              ` : ''}
            `}
        </div>
      </div>
    `;
  }

  async function exportYearlyRecapPng() {
    const recaps = Array.isArray(state.statsOverview?.yearlyRecaps) ? state.statsOverview.yearlyRecaps : [];
    const rec = recaps.find((r) => r.year === state.selectedRecapYear) || recaps[0];
    if (!rec) return;

    const zh = isZhUi();
    const W = 1200;
    const H = 680;
    const canvas = document.createElement('canvas');
    canvas.width = W;
    canvas.height = H;
    const ctx = canvas.getContext('2d');

    const roundRect = (x, y, w, h, r) => {
      ctx.beginPath();
      ctx.moveTo(x + r, y);
      ctx.arcTo(x + w, y, x + w, y + h, r);
      ctx.arcTo(x + w, y + h, x, y + h, r);
      ctx.arcTo(x, y + h, x, y, r);
      ctx.arcTo(x, y, x + w, y, r);
      ctx.closePath();
    };

    const drawMythicStar = (cx, cy, outerR, innerR) => {
      ctx.save();
      ctx.beginPath();
      ctx.moveTo(cx, cy - outerR);
      ctx.lineTo(cx + innerR, cy - innerR);
      ctx.lineTo(cx + outerR, cy);
      ctx.lineTo(cx + innerR, cy + innerR);
      ctx.lineTo(cx, cy + outerR);
      ctx.lineTo(cx - innerR, cy + innerR);
      ctx.lineTo(cx - outerR, cy);
      ctx.lineTo(cx - innerR, cy - innerR);
      ctx.closePath();
      const grad = ctx.createLinearGradient(cx - outerR, cy - outerR, cx + outerR, cy + outerR);
      grad.addColorStop(0, '#34d399');
      grad.addColorStop(0.55, '#2ee679');
      grad.addColorStop(1, '#facc15');
      ctx.fillStyle = grad;
      ctx.fill();
      ctx.restore();
    };

    // Background gradient
    const bg = ctx.createLinearGradient(0, 0, W, H);
    bg.addColorStop(0, '#0a1410');
    bg.addColorStop(0.5, '#0e1d16');
    bg.addColorStop(1, '#09110d');
    ctx.fillStyle = bg;
    ctx.fillRect(0, 0, W, H);

    // Subtle radial emerald glow
    const glow = ctx.createRadialGradient(260, 120, 20, 260, 120, 420);
    glow.addColorStop(0, 'rgba(46, 230, 121, 0.16)');
    glow.addColorStop(1, 'rgba(46, 230, 121, 0)');
    ctx.fillStyle = glow;
    ctx.fillRect(0, 0, W, H);

    // Outer frame
    roundRect(28, 28, W - 56, H - 56, 24);
    ctx.strokeStyle = 'rgba(46, 230, 121, 0.32)';
    ctx.lineWidth = 2;
    ctx.stroke();

    // Header
    const gamerName = state.profile?.modernGamertag || state.profile?.gamertag || 'Xbox Player';
    drawMythicStar(84, 86, 20, 7);
    ctx.fillStyle = '#e8f6ee';
    ctx.font = 'bold 30px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(gamerName, 118, 84);
    ctx.fillStyle = '#84a595';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? 'Xbox 成就猎人 · 年度战绩总结' : 'Xbox Achievement Hunter · Year in Review', 118, 108);

    ctx.fillStyle = '#2ee679';
    ctx.font = 'bold 34px "Segoe UI", sans-serif';
    ctx.textAlign = 'right';
    ctx.fillText(`My ${rec.year} on Xbox`, W - 64, 96);
    ctx.textAlign = 'left';

    const drawCard = (x, y, w, h, highlight = false) => {
      roundRect(x, y, w, h, 16);
      ctx.fillStyle = 'rgba(17, 30, 24, 0.92)';
      ctx.fill();
      ctx.strokeStyle = highlight ? 'rgba(46, 230, 121, 0.55)' : 'rgba(255, 255, 255, 0.08)';
      ctx.lineWidth = highlight ? 2 : 1;
      ctx.stroke();
    };

    // Row 1: 3 Big Cards
    drawCard(56, 146, 354, 190, true);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '16px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '年度获得成就点数' : 'Gamerscore Earned', 82, 184);
    ctx.fillStyle = '#2ee679';
    ctx.font = 'bold 50px "Segoe UI", sans-serif';
    ctx.fillText(`${Number(rec.gamerscoreEarned || 0).toLocaleString()} G`, 82, 254);
    ctx.fillStyle = '#a5c2b4';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? `活跃于 ${rec.gamesPlayedCount || 0} 款游戏` : `Across ${rec.gamesPlayedCount || 0} games played`, 82, 304);

    drawCard(428, 146, 354, 190);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '16px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '年度神话全成就' : 'Mythics Completed', 454, 184);
    drawMythicStar(474, 240, 22, 8);
    ctx.fillStyle = '#facc15';
    ctx.font = 'bold 52px "Segoe UI", sans-serif';
    ctx.fillText(`${rec.mythicsCompleted || 0}`, 510, 258);
    ctx.fillStyle = '#a5c2b4';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    const hrs = Math.round((rec.estimatedMinutesPlayed || 0) / 60);
    ctx.fillText(zh ? `累计游玩 ${hrs.toLocaleString()} 小时` : `${hrs.toLocaleString()} hours played`, 454, 304);

    drawCard(800, 146, 344, 190);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '16px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '年度解锁成就数' : 'Achievements Unlocked', 826, 184);
    ctx.fillStyle = '#e8f6ee';
    ctx.font = 'bold 42px "Segoe UI", sans-serif';
    ctx.fillText(`${Number(rec.achievementsUnlocked || 0).toLocaleString()}`, 826, 236);

    // Mini 12-month bar chart inside card 3
    const monthsArr = Array.isArray(rec.monthlyCounts) && rec.monthlyCounts.length === 12 ? rec.monthlyCounts : new Array(12).fill(0);
    const maxM = Math.max(1, ...monthsArr);
    for (let i = 0; i < 12; i++) {
      const bx = 826 + i * 24.5;
      const maxH = 54;
      const bh = monthsArr[i] > 0 ? Math.max(6, Math.round((monthsArr[i] / maxM) * maxH)) : 4;
      ctx.fillStyle = (i + 1) === rec.busiestMonth && monthsArr[i] > 0 ? '#2ee679' : (monthsArr[i] > 0 ? '#16a34a' : 'rgba(255,255,255,0.12)');
      roundRect(bx, 312 - bh, 16, bh, 3);
      ctx.fill();
    }

    // Row 2: 4 Highlight Cards
    const truncate = (s, n) => (s && s.length > n ? s.slice(0, n - 1) + '…' : (s || '--'));

    drawCard(56, 358, 256, 215);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '🔥 最肝月份' : '🔥 Busiest Month', 78, 396);
    ctx.fillStyle = '#2ee679';
    ctx.font = 'bold 38px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(formatMonthName(rec.busiestMonth, zh), 78, 462);
    ctx.fillStyle = '#a5c2b4';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? `单月解锁 ${rec.busiestMonthCount || 0} 个` : `${rec.busiestMonthCount || 0} unlocked`, 78, 520);

    drawCard(330, 358, 256, 215);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '⚡ 最长连续解锁' : '⚡ Longest Streak', 352, 396);
    ctx.fillStyle = '#2ee679';
    ctx.font = 'bold 38px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(`${rec.longestStreakDays || 0} ${zh ? '天' : 'days'}`, 352, 462);
    ctx.fillStyle = '#a5c2b4';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '连续每日解锁纪录' : 'Consecutive unlock days', 352, 520);

    drawCard(604, 358, 260, 215);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '💎 年度最稀有成就' : '💎 Rarest Unlock', 626, 396);
    ctx.fillStyle = '#38bdf8';
    ctx.font = 'bold 36px "Segoe UI", sans-serif';
    ctx.fillText(rec.rarestUnlock ? `${Number(rec.rarestUnlock.rarityPercentage || 0).toFixed(2)}%` : '--', 626, 456);
    ctx.fillStyle = '#e8f6ee';
    ctx.font = 'bold 15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    const rName = rec.rarestUnlock ? (zh ? (rec.rarestUnlock.achNameZh || rec.rarestUnlock.achNameEn) : (rec.rarestUnlock.achNameEn || rec.rarestUnlock.achNameZh)) : '--';
    const rGame = rec.rarestUnlock ? (zh ? (rec.rarestUnlock.gameNameZh || rec.rarestUnlock.gameNameEn) : (rec.rarestUnlock.gameNameEn || rec.rarestUnlock.gameNameZh)) : '';
    ctx.fillText(truncate(rName, 16), 626, 502);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '13.5px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(truncate(rGame, 19), 626, 530);

    drawCard(882, 358, 262, 215);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '⏱️ 年度最肝游戏' : '⏱️ Most Played Game', 904, 396);
    const tp = rec.topPlayedGames?.[0];
    ctx.fillStyle = '#facc15';
    ctx.font = 'bold 34px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(tp ? formatPlaytime(tp.minutesPlayed, true) : '--', 904, 456);
    ctx.fillStyle = '#e8f6ee';
    ctx.font = 'bold 15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    const tpName = tp ? (zh ? (tp.nameZh || tp.nameEn) : (tp.nameEn || tp.nameZh)) : '--';
    ctx.fillText(truncate(tpName, 16), 904, 502);
    ctx.fillStyle = '#8ab09d';
    ctx.font = '13.5px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(tp?.isCompleted100 ? (zh ? '✦ 已达成神话全成就' : '✦ Mythic Completed') : '', 904, 530);

    // Footer watermark
    ctx.fillStyle = '#5e7e6e';
    ctx.font = '13.5px "Segoe UI", sans-serif';
    ctx.fillText(`Generated by Xbox Achievement Hunter v${state.appVersion}`, 56, H - 52);
    ctx.textAlign = 'right';
    ctx.fillText('github.com/Mymumu/Xbox-Achievement-Hunter', W - 56, H - 52);
    ctx.textAlign = 'left';

    try {
      const dataUrl = canvas.toDataURL('image/png');
      const res = await invokeHost('saveRecapImage', {
        fileName: `Xbox_Year_${rec.year}_${gamerName.replace(/[^a-zA-Z0-9_-]/g, '')}.png`,
        dataUrl
      });
      showToast(zh ? `年度战绩图已保存：${res.fileName}` : `Saved recap PNG: ${res.fileName}`, 'success', 4000);
    } catch (err) {
      showToast(err.message, 'error', 4500);
    }
  }

  // --- Custom Right-Click Context Menu ---
  function hideContextMenu() {
    $('gameContextMenu').classList.add('hidden');
  }

  function openContextMenu(x, y, titleId, localId) {
    const game = titleId ? state.games.find((g) => g.titleId === titleId) : null;
    const loc = localId
      ? state.installedGames.find((l) => l.id === localId)
      : (game ? findInstalledMatchForGame(game) : null);

    if (!game && !loc) return;

    const title = game ? getPrimaryGameTitle(game) : loc.displayName;
    const items = [];

    if (game || (loc && loc.titleId && state.isLoggedIn)) {
      items.push({ action: 'view', label: t('ctx.viewAch') });
    }
    if (loc) {
      items.push({ action: 'play', label: t('ctx.play') });
      items.push({ action: 'folder', label: t('ctx.openFolder') });
    }
    if (game?.storeProductId || loc?.storeId) {
      items.push({ action: 'store', label: t('ctx.store') });
    }
    if (game) {
      items.push({ divider: true });
      items.push({ action: 'watch', label: game.watchlistPinned ? t('ctx.unwatch') : t('ctx.watch') });
      items.push({ action: 'ignore', label: game.isIgnored ? t('ctx.unignore') : t('ctx.ignore') });
    }
    if (loc) {
      items.push({ divider: true });
      items.push({ action: 'uninstall', label: t('ctx.uninstall'), danger: true });
    }

    const menu = $('gameContextMenu');
    menu.innerHTML = `
      <div class="ctx-header">${esc(title)}</div>
      ${items.map((it) => it.divider
        ? '<div class="ctx-divider"></div>'
        : `<button class="ctx-item ${it.danger ? 'danger' : ''}" data-ctx-action="${esc(it.action)}">${esc(it.label)}</button>`
      ).join('')}
    `;

    menu.dataset.titleId = game ? game.titleId : (loc?.titleId || '');
    menu.dataset.localId = loc ? loc.id : '';
    menu.classList.remove('hidden');

    const rect = menu.getBoundingClientRect();
    const clampedX = Math.min(x, window.innerWidth - rect.width - 10);
    const clampedY = Math.min(y, window.innerHeight - rect.height - 10);
    menu.style.left = `${Math.max(8, clampedX)}px`;
    menu.style.top = `${Math.max(8, clampedY)}px`;
  }

  // --- Game Detail & Bilingual Achievements ---
  async function openGameDetail(titleId, forceRefresh = false, fallbackLocal = null) {
    let game = state.games.find((g) => g.titleId === titleId);
    if (!game && fallbackLocal) {
      game = {
        titleId: fallbackLocal.titleId,
        pfn: fallbackLocal.packageFamilyName,
        nameEn: fallbackLocal.displayName,
        nameZh: fallbackLocal.displayName,
        displayImage: fallbackLocal.localIconUrl || 'app-icon.png',
        devices: ['PC'],
        isXbox360: false,
        lastTimePlayedUtc: '',
        currentAchievements: 0,
        totalAchievements: 0,
        currentGamerscore: 0,
        totalGamerscore: 0,
        progressPercentage: 0,
        hasAchievements: true,
        isCompleted100: false,
        everCompleted100: false,
        lostCompletionAlert: false,
        suspectedNewDlc: false,
        watchlistPinned: false,
        isIgnored: false
      };
    }
    if (!game) return;

    if (forceRefresh) {
      state.autoTranslatedTitles.delete(titleId);
    } else {
      state.returnTab = state.activeTab;
      state.savedScrollY[state.activeTab] = getPageScrollTop();
      if (state.activeTab === 'stats') {
        state.savedScrollY.statsTimeline = $('statsTimelineList')?.scrollTop || 0;
        state.savedScrollY.statsRarest = $('statsRarestList')?.scrollTop || 0;
      }
      state.lastViewedTitleId = titleId;
      state.lastViewedLocalId = fallbackLocal?.id || findInstalledMatchForGame(game)?.id || '';
    }
    state.activeGame = game;
    state.activeAchievements = [];

    if (!forceRefresh) {
      state.achLang = 'en'; // ALWAYS default to English on open!
      state.achFilterUserTouched = false;
      state.achFilter = game.isCompleted100 ? 'all' : 'locked';
      state.achSearch = '';
      state.revealedSecrets.clear();
      $('achSearchInput').value = '';
      $('clearAchSearchBtn').classList.add('hidden');
      updateLangButtonsUi();
      updateAchFilterPillsUi();
    }

    showDetailView();
    renderDetailHero();
    setAchLoading(true);

    try {
      const res = await invokeHost('getGameAchievements', { titleId, forceRefresh });
      if (!state.activeGame || state.activeGame.titleId !== titleId) return;

      if (res.game) {
        if (!res.game.nameEn && state.activeGame.nameEn) res.game.nameEn = state.activeGame.nameEn;
        if (!res.game.nameZh && state.activeGame.nameZh) res.game.nameZh = state.activeGame.nameZh;
        if (!res.game.displayImage && state.activeGame.displayImage) res.game.displayImage = state.activeGame.displayImage;
        if (!res.game.pfn && state.activeGame.pfn) res.game.pfn = state.activeGame.pfn;
        state.activeGame = res.game;
        const idx = state.games.findIndex((g) => g.titleId === titleId);
        if (idx >= 0) state.games[idx] = res.game;
      }
      state.activeAchievements = Array.isArray(res.achievements) ? res.achievements : [];
      if (!forceRefresh && !state.achFilterUserTouched) {
        const lockedCount = state.activeAchievements.filter((a) => !a.isUnlocked).length;
        state.achFilter = (!state.activeGame.isCompleted100 && lockedCount > 0) ? 'locked' : 'all';
        updateAchFilterPillsUi();
      }
      renderDetailHero();
      updateAchCounts();
      renderAchievementsList();
      maybeAutoTranslateMissingChinese();

      if (forceRefresh) {
        showToast(isZhUi() ? '已刷新该游戏的最新成就进度！' : 'Refreshed achievements!', 'success');
      }
    } catch (err) {
      showToast(err.message, 'error', 5000);
      $('achEmptyTitle').textContent = t('ach.emptyNoData');
      $('achEmptyDesc').textContent = err.message;
      $('achEmptyState').classList.remove('hidden');
    } finally {
      setAchLoading(false);
    }
  }

  function setAchLoading(loading) {
    state.isLoadingAch = loading;
    $('achLoadingBox').classList.toggle('hidden', !loading);
    if (loading) {
      $('achList').innerHTML = '';
      $('achEmptyState').classList.add('hidden');
    }
  }

  function renderDetailHero() {
    const g = state.activeGame;
    if (!g) return;
    const st = getGameStatusInfo(g);
    const pct = Math.min(100, Math.round(g.progressPercentage || 0));

    $('detailCover').src = g.displayImage || 'app-icon.png';
    $('detailTitlePrimary').textContent = state.achLang === 'en'
      ? (g.nameEn || getPrimaryGameTitle(g))
      : getPrimaryGameTitle(g);

    const altTitle = state.achLang === 'en'
      ? (g.nameZh && g.nameZh !== g.nameEn ? g.nameZh : '')
      : getSecondaryGameTitle(g);
    $('detailTitleSecondary').textContent = altTitle;

    const badge = $('detailStatusBadge');
    badge.className = `status-badge ${st.cls}`;
    badge.innerHTML = formatStatusBadgeContent(st);

    const playtimeStr = formatPlaytime(g.minutesPlayed, false);
    const playtimeTag = playtimeStr
      ? `<span class="platform-tag" style="color:var(--xbox-mint);font-weight:600;">${esc(t('detail.playtimeLabel', { time: playtimeStr }))}</span>`
      : `<span class="platform-tag">${esc(t('detail.playtimeNone'))}</span>`;
    const tags = [
      ...formatPlatforms(g.devices).map((p) => `<span class="platform-tag">${esc(p)}</span>`),
      playtimeTag,
      `<span class="platform-tag">${esc(t('detail.lastPlayedLabel', { time: formatDateTime(g.lastTimePlayedUtc) || t('time.unknown') }))}</span>`,
      `<span class="platform-tag">TitleID: ${esc(g.titleId)}</span>`
    ];
    $('detailMetaTags').innerHTML = tags.join('');

    const totalAch = g.totalAchievements || state.activeAchievements.length;
    const unlockedAch = state.activeAchievements.length > 0
      ? state.activeAchievements.filter((a) => a.isUnlocked).length
      : g.currentAchievements;

    $('detailAchCount').textContent = totalAch > 0 ? `${unlockedAch} / ${totalAch}` : `${unlockedAch}`;
    $('detailGsCount').textContent = `${g.currentGamerscore} / ${g.totalGamerscore}`;

    const remAch = totalAch > 0 ? Math.max(0, totalAch - unlockedAch) : 0;
    const remG = Math.max(0, g.totalGamerscore - g.currentGamerscore);
    $('detailRemainingText').textContent = g.isCompleted100
      ? t('detail.congrats')
      : (remAch > 0 ? t('detail.remainingAchG', { ach: remAch, g: remG }) : (remG > 0 ? t('detail.remainingG', { g: remG }) : ''));

    $('detailPctText').textContent = `${pct}%`;
    const fill = $('detailProgressFill');
    fill.style.width = `${pct}%`;
    fill.className = `progress-fill ${st.progressCls}`;

    const inHistory = state.games.some((x) => x.titleId === g.titleId);
    $('detailWatchlistBtn').classList.toggle('hidden', !inHistory);
    $('detailWatchlistBtn').textContent = g.watchlistPinned ? t('detail.watchedBtn') : t('detail.watchBtn');
    $('detailIgnoreBtn').classList.toggle('hidden', !inHistory);
    $('detailIgnoreBtn').textContent = g.isIgnored ? t('detail.unignoreBtn') : t('detail.ignoreBtn');

    // Sync compact mobile sticky mini-bar
    const compactCover = $('detailCompactCover');
    const compactTitle = $('detailCompactTitle');
    const compactSub = $('detailCompactSub');
    if (compactCover) compactCover.src = g.displayImage || 'app-icon.png';
    if (compactTitle) compactTitle.textContent = $('detailTitlePrimary').textContent || '--';
    if (compactSub) {
      compactSub.textContent = totalAch > 0
        ? `${unlockedAch} / ${totalAch} · ${g.currentGamerscore}/${g.totalGamerscore}G (${pct}%)`
        : `${pct}%`;
    }
    updateDetailCompactStickyVisibility();

    const installedMatch = state.supportsLocalGames ? findInstalledMatchForGame(g) : null;
    const launchBtn = $('detailLaunchBtn');
    const uninstallBtn = $('detailUninstallBtn');
    const remoteInstallBtn = $('detailRemoteInstallBtn');
    const storeBtn = $('detailStoreBtn');
    launchBtn.classList.toggle('hidden', !installedMatch);
    launchBtn.dataset.localId = installedMatch ? installedMatch.id : '';
    uninstallBtn.classList.toggle('hidden', !installedMatch);
    uninstallBtn.dataset.localId = installedMatch ? installedMatch.id : '';
    const storeId = g.storeProductId || installedMatch?.storeId || '';
    if (remoteInstallBtn) {
      remoteInstallBtn.classList.toggle('hidden', !state.isLoggedIn);
      remoteInstallBtn.dataset.storeId = storeId;
    }
    storeBtn.classList.toggle('hidden', !storeId);
    storeBtn.dataset.storeId = storeId;
  }

  // --- Remote Install to Console / Client ---
  function formatBytesShort(bytes) {
    if (!bytes || bytes <= 0) return '0 GB';
    const gb = bytes / (1024 * 1024 * 1024);
    if (gb >= 1000) return `${(gb / 1024).toFixed(2)} TB`;
    return `${gb.toFixed(1)} GB`;
  }

  function formatConsoleTypeLabel(type) {
    switch (type) {
      case 'XboxSeriesX': return 'Xbox Series X';
      case 'XboxSeriesS': return 'Xbox Series S';
      case 'XboxOneX': return 'Xbox One X';
      case 'XboxOneS': return 'Xbox One S';
      case 'XboxOneSDigital': return 'Xbox One S All-Digital';
      case 'XboxOne': return 'Xbox One';
      default: return type || 'Xbox Console';
    }
  }

  function formatConsolePowerPill(powerState) {
    switch (powerState) {
      case 'On': return { cls: 'power-on', text: t('remoteInstall.powerOn') };
      case 'ConnectedStandby': return { cls: 'power-standby', text: t('remoteInstall.powerStandby') };
      case 'Off': return { cls: 'power-off', text: t('remoteInstall.powerOff') };
      case 'SystemUpdate': return { cls: 'power-standby', text: t('remoteInstall.powerUpdate') };
      default: return { cls: 'power-off', text: t('remoteInstall.powerUnknown') };
    }
  }

  async function openRemoteInstallModal(game) {
    if (!state.isLoggedIn) {
      showToast(t('remoteInstall.loginRequired'), 'error');
      return;
    }
    if (!game) return;
    state.remoteInstallGame = game;
    state.remoteInstallData = null;

    const titleText = getPrimaryGameTitle(game);
    $('remoteInstallGameSub').textContent = titleText;
    $('remoteInstallModal').classList.remove('hidden');
    await loadRemoteInstallTargets();
  }

  async function loadRemoteInstallTargets() {
    const game = state.remoteInstallGame;
    if (!game || state.isLoadingRemoteInstall) return;

    state.isLoadingRemoteInstall = true;
    $('remoteInstallLoading').classList.remove('hidden');
    $('remoteInstallErrorBox').classList.add('hidden');
    $('remoteInstallProductMeta').classList.add('hidden');
    $('remoteInstallConsolesList').innerHTML = '';

    try {
      const data = await invokeHost('getRemoteInstallTargets', {
        titleId: game.titleId || '',
        storeProductId: game.storeProductId || '',
        pfn: game.pfn || '',
        gameName: game.nameEn || game.nameZh || ''
      });
      state.remoteInstallData = data;

      // Sync newly resolved StoreProductId back into activeGame & detailStoreBtn
      if (data.storeProductId) {
        if (state.activeGame && state.activeGame.titleId === game.titleId) {
          state.activeGame.storeProductId = data.storeProductId;
          const storeBtn = $('detailStoreBtn');
          if (storeBtn) {
            storeBtn.dataset.storeId = data.storeProductId;
            storeBtn.classList.remove('hidden');
          }
        }
        const idx = state.games.findIndex((x) => x.titleId === game.titleId);
        if (idx >= 0 && !state.games[idx].storeProductId) {
          state.games[idx].storeProductId = data.storeProductId;
        }
      }

      renderRemoteInstallTargets();
    } catch (err) {
      const errBox = $('remoteInstallErrorBox');
      errBox.textContent = err.message || 'Failed to load consoles';
      errBox.classList.remove('hidden');
    } finally {
      state.isLoadingRemoteInstall = false;
      $('remoteInstallLoading').classList.add('hidden');
    }
  }

  function renderRemoteInstallTargets() {
    const data = state.remoteInstallData;
    if (!data) return;

    const metaEl = $('remoteInstallProductMeta');
    const errBox = $('remoteInstallErrorBox');
    const listEl = $('remoteInstallConsolesList');

    if (data.storeProductId) {
      metaEl.textContent = t('remoteInstall.productIdTag', { id: data.storeProductId });
      metaEl.classList.remove('hidden');
    } else {
      metaEl.textContent = t('remoteInstall.noProductId');
      metaEl.classList.remove('hidden');
    }

    if (data.consoleListError) {
      errBox.textContent = data.consoleListError;
      errBox.classList.remove('hidden');
    } else {
      errBox.classList.add('hidden');
    }

    const consoles = Array.isArray(data.consoles) ? data.consoles : [];
    if (consoles.length === 0) {
      listEl.innerHTML = `
        <div class="remote-empty-card">
          <div class="remote-empty-icon">🎮</div>
          <strong>${esc(t('remoteInstall.noConsolesTitle'))}</strong>
          <p>${esc(t('remoteInstall.noConsolesDesc'))}</p>
        </div>
      `;
      return;
    }

    const canSend = !!data.storeProductId;
    listEl.innerHTML = consoles.map((c) => {
      const pwr = formatConsolePowerPill(c.powerState);
      const modelLabel = formatConsoleTypeLabel(c.consoleType);
      const storages = Array.isArray(c.storageDevices) ? c.storageDevices : [];
      let storageHtml = '';
      if (storages.length > 1) {
        const opts = storages.map((d) => {
          const name = d.storageDeviceName || 'Internal';
          const space = d.totalSpaceBytes > 0
            ? ` (${t('remoteInstall.freeSpace', { free: formatBytesShort(d.freeSpaceBytes), total: formatBytesShort(d.totalSpaceBytes) })})`
            : '';
          const tags = [
            d.isDefault ? t('remoteInstall.defaultDrive') : '',
            d.isGen9Compatible ? t('remoteInstall.gen9Tag') : ''
          ].filter(Boolean).join(' · ');
          const suffix = tags ? ` [${tags}]` : '';
          return `<option value="${esc(d.storageDeviceId || '')}" ${d.isDefault ? 'selected' : ''}>💾 ${esc(name)}${esc(space)}${esc(suffix)}</option>`;
        }).join('');
        storageHtml = `
          <div class="console-storage-row">
            <span class="console-storage-label">${esc(t('remoteInstall.storageLabel'))}</span>
            <select class="select-input console-storage-select" data-console-storage="${esc(c.id)}">${opts}</select>
          </div>
        `;
      } else {
        const defaultDrive = storages.find((d) => d.isDefault) || storages[0];
        if (defaultDrive && defaultDrive.totalSpaceBytes > 0) {
          const gen9Badge = defaultDrive.isGen9Compatible
            ? `<span class="console-gen9-tag">${esc(t('remoteInstall.gen9Tag'))}</span>`
            : '';
          storageHtml = `<div class="console-storage">💾 ${esc(defaultDrive.storageDeviceName || 'Internal')} · ${esc(t('remoteInstall.freeSpace', {
            free: formatBytesShort(defaultDrive.freeSpaceBytes),
            total: formatBytesShort(defaultDrive.totalSpaceBytes)
          }))}${gen9Badge}</div>`;
        }
      }
      const disabledWarn = !c.remoteManagementEnabled
        ? `<div class="console-warn">${esc(t('remoteInstall.remoteDisabled'))}</div>`
        : '';
      const installedBadge = c.isGameInstalled
        ? `<span class="console-pill installed">${esc(t('remoteInstall.installedBadge'))}</span>`
        : '';
      const btnText = c.isGameInstalled ? t('remoteInstall.reinstallBtn') : t('remoteInstall.installBtn');
      const btnDisabled = !canSend || !c.remoteManagementEnabled;

      return `
        <div class="console-card">
          <div class="console-card-main">
            <div class="console-title-row">
              <span class="console-icon">🎮</span>
              <strong>${esc(c.name || modelLabel)}</strong>
              <span class="console-model">${esc(modelLabel)}</span>
            </div>
            <div class="console-pills">
              <span class="console-pill ${pwr.cls}">${esc(pwr.text)}</span>
              ${installedBadge}
            </div>
            ${storageHtml}
            ${disabledWarn}
          </div>
          <div class="console-card-action">
            <button
              class="btn ${c.isGameInstalled ? 'btn-secondary' : 'btn-primary'} btn-sm"
              data-remote-install-console="${esc(c.id)}"
              data-remote-install-name="${esc(c.name || modelLabel)}"
              ${btnDisabled ? 'disabled' : ''}>
              ${esc(btnText)}
            </button>
          </div>
        </div>
      `;
    }).join('');
  }

  async function handleSendRemoteInstall(consoleId, consoleName, btnEl) {
    const data = state.remoteInstallData;
    const game = state.remoteInstallGame;
    if (!data || !game || !consoleId) return;

    const origText = btnEl.textContent;
    btnEl.disabled = true;
    btnEl.textContent = t('remoteInstall.installing');
    const escapedConsoleId = (window.CSS && typeof CSS.escape === 'function')
      ? CSS.escape(consoleId)
      : String(consoleId).replace(/"/g, '\\"');
    const storageSelect = $('remoteInstallConsolesList')?.querySelector(`[data-console-storage="${escapedConsoleId}"]`);
    const storageDeviceId = storageSelect ? storageSelect.value : '';
    try {
      const res = await invokeHost('remoteInstallToConsole', {
        consoleId,
        consoleName,
        productId: data.storeProductId || '',
        titleId: game.titleId || '',
        storageDeviceId
      });
      if (res && res.ok) {
        showToast(t('remoteInstall.sentOk', { name: consoleName }), 'success', 5000);
        btnEl.textContent = '✅ 已推送';
      } else {
        showToast((res && res.message) || 'Remote install failed', 'error', 6000);
        btnEl.disabled = false;
        btnEl.textContent = origText;
      }
    } catch (err) {
      showToast(err.message || 'Remote install failed', 'error', 6000);
      btnEl.disabled = false;
      btnEl.textContent = origText;
    }
  }

  function updateLangButtonsUi() {
    document.querySelectorAll('#langSegment .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-lang') === state.achLang);
    });
    if (state.activeGame) renderDetailHero();
  }

  function hasAsciiLetters(s) {
    if (!s) return false;
    const m = String(s).match(/[A-Za-z]/g);
    return !!(m && m.length >= 2);
  }

  function isUntranslatedText(en, zh) {
    const cleanEn = String(en || '').replace(/\s+/g, ' ').trim();
    if (!cleanEn || !hasAsciiLetters(cleanEn)) return false;
    const cleanZh = String(zh || '').replace(/\s+/g, ' ').trim();
    if (!cleanZh) return true;
    return cleanEn.toLowerCase() === cleanZh.toLowerCase();
  }

  function achievementNeedsZhTranslation(a) {
    if (!a || a.hasOfficialZh) return false;
    if (!a.isMachineTranslatedZh) return true;
    const enDesc = a.descriptionEn || a.lockedDescriptionEn || '';
    const zhDesc = a.descriptionZh || a.lockedDescriptionZh || '';
    if (isUntranslatedText(enDesc, zhDesc)) return true;
    if (a.lockedDescriptionEn && isUntranslatedText(a.lockedDescriptionEn, a.lockedDescriptionZh)) return true;
    if (!a.nameZh && hasAsciiLetters(a.nameEn)) return true;
    return false;
  }

  async function maybeAutoTranslateMissingChinese() {
    if (!state.activeGame || state.isTranslating) return;
    if (state.achLang !== 'zh' && state.achLang !== 'both') return;
    if (!state.activeAchievements.length) return;

    const targetTitleId = state.activeGame.titleId;
    const missingItems = state.activeAchievements.filter(achievementNeedsZhTranslation);
    if (missingItems.length === 0) return;
    if (state.autoTranslatedTitles.has(targetTitleId)) return;

    state.isTranslating = true;
    const spinner = $('autoTranslateSpinner');
    spinner?.classList.remove('hidden');

    try {
      const res = await invokeHost('translateGameAchievements', { titleId: targetTitleId });
      state.autoTranslatedTitles.add(targetTitleId);
      if (state.activeGame?.titleId === targetTitleId && Array.isArray(res.achievements)) {
        state.activeAchievements = res.achievements;
        renderAchievementsList();
      }
    } catch (err) {
      if (state.activeGame?.titleId === targetTitleId) {
        showToast(err.message, 'error', 4500);
      }
    } finally {
      state.isTranslating = false;
      spinner?.classList.add('hidden');
    }
  }

  async function copyTextSafe(text) {
    if (!text) return false;
    try {
      if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
        await navigator.clipboard.writeText(text);
        return true;
      }
    } catch {}
    try {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.setAttribute('readonly', '');
      ta.style.position = 'fixed';
      ta.style.opacity = '0';
      ta.style.left = '-9999px';
      document.body.appendChild(ta);
      ta.select();
      const ok = document.execCommand('copy');
      document.body.removeChild(ta);
      return ok;
    } catch {
      return false;
    }
  }

  function updateAchFilterPillsUi() {
    document.querySelectorAll('#achFilterPills .pill').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-ach-filter') === state.achFilter);
    });
  }

  function updateAchCounts() {
    const all = state.activeAchievements;
    const counts = {
      all: all.length,
      locked: all.filter((a) => !a.isUnlocked).length,
      unlocked: all.filter((a) => a.isUnlocked).length,
      secret: all.filter((a) => a.isSecret).length,
      rare: all.filter((a) => a.rarityPercentage > 0 && a.rarityPercentage < 10).length
    };
    document.querySelectorAll('[data-ach-count]').forEach((el) => {
      const key = el.getAttribute('data-ach-count');
      if (key && key in counts) el.textContent = String(counts[key]);
    });
  }

  function getDisplayTextForAch(ach, lang) {
    if (lang === 'zh') {
      const name = ach.nameZh || ach.nameEn || 'Unnamed';
      const desc = (ach.isUnlocked ? ach.descriptionZh : (ach.lockedDescriptionZh || ach.descriptionZh))
        || ach.descriptionEn || ach.lockedDescriptionEn || '';
      return { name, desc };
    }
    const name = ach.nameEn || ach.nameZh || 'Unnamed';
    const desc = (ach.isUnlocked ? ach.descriptionEn : (ach.lockedDescriptionEn || ach.descriptionEn))
      || ach.descriptionZh || '';
    return { name, desc };
  }

  function getFilteredAchievements() {
    let list = [...state.activeAchievements];
    switch (state.achFilter) {
      case 'locked': list = list.filter((a) => !a.isUnlocked); break;
      case 'unlocked': list = list.filter((a) => a.isUnlocked); break;
      case 'secret': list = list.filter((a) => a.isSecret); break;
      case 'rare': list = list.filter((a) => a.rarityPercentage > 0 && a.rarityPercentage < 10); break;
    }

    const q = state.achSearch.trim().toLowerCase();
    if (q) {
      list = list.filter((a) =>
        (a.nameEn || '').toLowerCase().includes(q) ||
        (a.descriptionEn || '').toLowerCase().includes(q) ||
        (a.lockedDescriptionEn || '').toLowerCase().includes(q) ||
        (a.nameZh || '').toLowerCase().includes(q) ||
        (a.descriptionZh || '').toLowerCase().includes(q) ||
        (a.lockedDescriptionZh || '').toLowerCase().includes(q)
      );
    }

    switch (state.achSort) {
      case 'lockedFirst':
        list.sort((a, b) => (a.isUnlocked !== b.isUnlocked ? (a.isUnlocked ? 1 : -1) : (b.gamerscore || 0) - (a.gamerscore || 0)));
        break;
      case 'gsDesc':
        list.sort((a, b) => (b.gamerscore || 0) - (a.gamerscore || 0));
        break;
      case 'rarityAsc':
        list.sort((a, b) => (a.rarityPercentage || 999) - (b.rarityPercentage || 999));
        break;
      case 'recentUnlock':
        list.sort((a, b) => (a.isUnlocked !== b.isUnlocked ? (a.isUnlocked ? -1 : 1) : (b.timeUnlockedUtc || '').localeCompare(a.timeUnlockedUtc || '')));
        break;
    }
    return list;
  }

  function renderAchievementsList() {
    const list = getFilteredAchievements();
    const container = $('achList');
    const empty = $('achEmptyState');

    if (list.length === 0) {
      container.innerHTML = '';
      $('achEmptyTitle').textContent = state.activeAchievements.length === 0 ? t('ach.emptyNoData') : t('ach.emptyFilter');
      $('achEmptyDesc').textContent = state.activeAchievements.length === 0 ? t('ach.emptyNoDataDesc') : t('ach.emptyFilterDesc');
      empty.classList.remove('hidden');
      return;
    }

    empty.classList.add('hidden');
    container.innerHTML = list.map((a) => {
      const isHiddenSpoiler = a.isSecret && !a.isUnlocked && !state.showSecrets && !state.revealedSecrets.has(a.id);
      const en = getDisplayTextForAch(a, 'en');
      const zh = getDisplayTextForAch(a, 'zh');

      let nameHtml = '';
      let descHtml = '';

      if (isHiddenSpoiler) {
        nameHtml = `<div class="ach-name">🕵️ ${state.achLang === 'en' ? 'Secret Achievement' : '隐藏成就'}</div>`;
        descHtml = `<div class="ach-secret-mask" data-reveal-secret="${esc(a.id)}">${isZhUi() ? '点击显示隐藏成就解锁条件' : 'Click to reveal secret achievement'}</div>`;
      } else if (state.achLang === 'en') {
        nameHtml = `<div class="ach-name">${esc(en.name)}</div>`;
        descHtml = `<div class="ach-desc">${esc(en.desc || 'No description')}</div>`;
      } else if (state.achLang === 'zh') {
        nameHtml = `<div class="ach-name">${esc(zh.name)}</div>`;
        descHtml = `<div class="ach-desc">${esc(zh.desc || '暂无说明')}</div>`;
      } else {
        nameHtml = `
          <div class="ach-name">${esc(en.name)}</div>
          ${zh.name && zh.name !== en.name ? `<div class="ach-name-alt">${esc(zh.name)}</div>` : ''}
        `;
        descHtml = `
          <div class="ach-desc">${esc(en.desc || 'No description')}</div>
          ${zh.desc && zh.desc !== en.desc ? `<div class="ach-desc-alt">${esc(zh.desc)}</div>` : ''}
        `;
      }

      const isRare = a.rarityPercentage > 0 && a.rarityPercentage < 10;
      const rarityBadge = a.rarityPercentage > 0
        ? `<span class="status-badge ${isRare ? 'badge-rare' : 'badge-incomplete'}">${isRare ? '💎' : '📊'} ${a.rarityPercentage.toFixed(1)}%</span>`
        : '';
      const secretBadge = a.isSecret ? `<span class="platform-tag">🕵️</span>` : '';
      const mtBadge = a.isMachineTranslatedZh && state.achLang !== 'en' ? `<span class="platform-tag">✨ MT</span>` : '';
      const unlockTime = a.isUnlocked && a.timeUnlockedUtc
        ? `<span>${esc(t('ach.unlockedAt', { time: formatDateTime(a.timeUnlockedUtc) }))}</span>`
        : `<span>${esc(t('ach.locked'))}</span>`;

      let incBar = '';
      if (!a.isUnlocked && a.progressCurrent && a.progressTarget) {
        const cur = parseFloat(a.progressCurrent);
        const tgt = parseFloat(a.progressTarget);
        if (!Number.isNaN(cur) && !Number.isNaN(tgt) && tgt > 0) {
          const pct = Math.min(100, Math.max(0, Math.round((cur / tgt) * 100)));
          incBar = `
            <div class="ach-inc-progress">
              <div class="ach-inc-label">${esc(a.progressCurrent)} / ${esc(a.progressTarget)} (${pct}%)</div>
              <div class="progress-track"><div class="progress-fill" style="width:${pct}%"></div></div>
            </div>
          `;
        }
      }

      const iconHtml = a.iconUrl
        ? `<img class="ach-icon" src="${esc(a.iconUrl)}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.style.display='none'" />`
        : `<div class="ach-icon-fallback">${a.isUnlocked ? '🏆' : '🔒'}</div>`;

      return `
        <article class="ach-card ${a.isUnlocked ? 'unlocked' : 'locked'}">
          <div class="ach-icon-wrap">
            ${iconHtml}
            ${a.isUnlocked ? '<span class="ach-check-dot">✓</span>' : ''}
          </div>
          <div class="ach-main">
            <div class="ach-header-row">
              ${nameHtml}
              ${secretBadge}
              ${mtBadge}
            </div>
            ${descHtml}
            ${incBar}
            <div class="ach-meta-row">
              <div class="ach-meta-left">
                ${unlockTime}
                ${rarityBadge}
                <button class="ach-inline-btn" data-copy-en="${esc(a.nameEn)}" title="${esc(t('ach.copyEn'))}">${esc(isZhUi() ? '复制' : 'Copy')}</button>
                <button class="ach-inline-btn ach-inline-search" data-guide-google="${esc(a.nameEn)}" title="${esc(t('ach.googleGuide'))}">🔎</button>
              </div>
            </div>
          </div>
          <div class="ach-gs-col">
            <span class="ach-gs-badge"><span class="g-dot">G</span>${a.gamerscore || 0}</span>
          </div>
        </article>
      `;
    }).join('');
  }

  // --- Shared Mutators ---
  async function toggleGameWatchlist(titleId) {
    const updated = await invokeHost('toggleWatchlist', { titleId });
    const idx = state.games.findIndex((g) => g.titleId === titleId);
    if (idx >= 0) state.games[idx] = updated;
    if (state.activeGame?.titleId === titleId) {
      state.activeGame = updated;
      renderDetailHero();
    }
    updateFilterCounts();
    renderLibraryList();
    showToast(updated.watchlistPinned ? t('detail.watchedBtn') : t('detail.watchBtn'), 'success', 1800);
  }

  async function toggleGameIgnore(titleId) {
    const updated = await invokeHost('toggleIgnore', { titleId });
    const idx = state.games.findIndex((g) => g.titleId === titleId);
    if (idx >= 0) state.games[idx] = updated;
    if (state.activeGame?.titleId === titleId) {
      state.activeGame = updated;
      renderDetailHero();
    }
    updateHeaderStats();
    renderLibraryAll();
    showToast(updated.isIgnored ? t('badge.ignored') : t('detail.unignoreBtn'), 'success', 1800);
  }

  // --- Wire UI Event Listeners ---
  function bindEvents() {
    $('themeToggleBtn').addEventListener('click', () => {
      applyTheme(state.theme === 'dark' ? 'light' : 'dark', true);
    });

    $('themeSegment').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      applyTheme(btn.getAttribute('data-theme-choice') || 'dark', true);
    });

    $('settingsLanguageSelect').addEventListener('change', async (e) => {
      await window.I18n.setLocale(e.target.value, true);
      applyPlatformCapabilities();
      applyTheme(state.theme, false);
      renderProfileAndHeader();
      renderHelpAndAbout();
      renderLibraryAll();
      renderLocalLibraryAll();
      if (state.statsOverview) renderStatsDashboard(state.statsOverview);
      applyStatsCollapsedUi();
      if (state.activeGame) {
        updateLangButtonsUi();
        renderDetailHero();
        applyDetailPinUi();
        renderAchievementsList();
      }
      if (state.translatorConfig) applyTranslatorConfigToForm(state.translatorConfig);
    });

    $('openLocalesDirBtn').addEventListener('click', () => {
      invokeHost('openLocalesFolder');
    });

    $('translatorProviderSelect').addEventListener('change', (e) => {
      updateTranslatorFieldsVisibility(e.target.value);
    });

    $('saveTranslatorBtn').addEventListener('click', async () => {
      const provider = $('translatorProviderSelect').value;
      const apiKey = $('translatorApiKeyInput').value.trim();
      const baseUrl = $('translatorBaseUrlInput').value.trim();
      const model = $('translatorModelInput').value.trim();
      try {
        const saved = await invokeHost('saveTranslatorConfig', { provider, apiKey, clearApiKey: false, baseUrl, model, targetLang: 'zh-CN' });
        state.translatorConfig = saved;
        applyTranslatorConfigToForm(saved);
        showToast(isZhUi() ? '翻译引擎配置已加密保存！' : 'Translator settings saved!', 'success');
      } catch (err) {
        showToast(err.message, 'error');
      }
    });

    $('mainNavTabs').addEventListener('click', (e) => {
      const btn = e.target.closest('.nav-tab');
      if (!btn) return;
      const target = btn.getAttribute('data-nav');
      if (target === 'local') {
        showLocalGamesView();
      } else if (target === 'stats') {
        showStatsView();
      } else {
        if (state.isLoggedIn || state.games.length > 0) {
          showLibraryView();
          renderLibraryAll();
        } else {
          showLoginView();
        }
      }
    });

    // Stats View actions
    $('statsView').addEventListener('click', (e) => {
      const btn = e.target.closest('[data-collapse-stats]');
      if (!btn) return;
      const key = btn.getAttribute('data-collapse-stats');
      if (!key) return;
      state.statsCollapsed[key] = !state.statsCollapsed[key];
      try { localStorage.setItem('xah_stats_collapsed', JSON.stringify(state.statsCollapsed)); } catch {}
      applyStatsCollapsedUi();
    });
    $('refreshStatsBtn').addEventListener('click', () => loadAndRenderStats());
    $('hydrateMissingStatsBtn')?.addEventListener('click', async () => {
      const btn = $('hydrateMissingStatsBtn');
      if (btn.disabled) return;
      btn.disabled = true;
      btn.textContent = isZhUi() ? '⏳ 正在补齐未缓存游戏明细...' : '⏳ Caching missing games...';
      try {
        const res = await invokeHost('hydrateMissingStatsGames');
        if (Array.isArray(res.games)) state.games = res.games;
        if (res.stats) {
          state.statsOverview = res.stats;
          renderStatsDashboard(res.stats);
        }
        showToast(isZhUi() ? `已补齐 ${res.hydratedCount || 0} 款游戏的成就明细，历年统计已更新！` : `Cached ${res.hydratedCount || 0} games!`, 'success', 4000);
      } catch (err) {
        showToast(err.message, 'error', 4500);
      } finally {
        btn.disabled = false;
        if (state.statsOverview) renderStatsDashboard(state.statsOverview);
      }
    });
    $('statsShowcaseToggle')?.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-showcase]');
      if (!btn) return;
      state.statsShowcaseTab = btn.getAttribute('data-showcase') || 'rarest';
      if (state.statsOverview) renderStatsShowcase(state.statsOverview);
    });
    $('yearlyPills')?.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-recap-year]');
      if (!btn) return;
      state.selectedRecapYear = Number(btn.getAttribute('data-recap-year'));
      if (state.statsOverview) renderYearlyRecapSection(state.statsOverview);
    });
    $('yearlyRecapBody')?.addEventListener('click', (e) => {
      const toggleBtn = e.target.closest('[data-toggle-wall-year]');
      if (toggleBtn) {
        const yr = Number(toggleBtn.getAttribute('data-toggle-wall-year'));
        if (state.expandedRecapWallYears.has(yr)) state.expandedRecapWallYears.delete(yr);
        else state.expandedRecapWallYears.add(yr);
        if (state.statsOverview) renderYearlyRecapSection(state.statsOverview);
        return;
      }
      const row = e.target.closest('[data-open-game]');
      if (row) openGameDetail(row.getAttribute('data-open-game'), false);
    });
    $('exportYearPngBtn')?.addEventListener('click', () => exportYearlyRecapPng());
    $('exportMdBtn').addEventListener('click', async () => {
      try {
        const res = await invokeHost('exportReport', { format: 'md' });
        showToast(isZhUi() ? `已导出 Markdown：${res.fileName}` : `Exported ${res.fileName}`, 'success', 4000);
      } catch (err) { showToast(err.message, 'error'); }
    });
    $('exportCsvBtn').addEventListener('click', async () => {
      try {
        const res = await invokeHost('exportReport', { format: 'csv' });
        showToast(isZhUi() ? `已导出 CSV：${res.fileName}` : `Exported ${res.fileName}`, 'success', 4000);
      } catch (err) { showToast(err.message, 'error'); }
    });
    const handleTimelineClick = (e) => {
      const row = e.target.closest('[data-open-game]');
      if (row) openGameDetail(row.getAttribute('data-open-game'), false);
    };
    $('statsTimelineList').addEventListener('click', handleTimelineClick);
    $('statsRarestList').addEventListener('click', handleTimelineClick);

    // Login actions
    function setLoginProgressVisible(visible, detailText = '') {
      const box = $('loginProgressBox');
      const detail = $('loginProgressDetail');
      if (box) box.classList.toggle('hidden', !visible);
      if (detail) detail.textContent = detailText || '';
    }

    async function startInteractiveLogin(forceSelectAccount) {
      const btn = $('loginPrimaryBtn');
      const swBtn = $('loginSwitchAccountBtn');
      const errBox = $('loginErrorBox');
      errBox.classList.add('hidden');
      btn.disabled = true;
      swBtn.disabled = true;
      btn.textContent = t('login.verifying');
      setLoginProgressVisible(true, t('login.cachingWaiting'));
      try {
        const data = await invokeHost('login', { forceSelectAccount });
        applyBootstrapData(data);
        showToast(isZhUi() ? `登录成功！已加载 ${state.games.length} 款游戏。` : `Signed in! Loaded ${state.games.length} games.`, 'success');
      } catch (err) {
        errBox.textContent = err.message;
        errBox.classList.remove('hidden');
      } finally {
        setLoginProgressVisible(false);
        btn.disabled = false;
        swBtn.disabled = false;
        btn.innerHTML = `<span data-i18n="login.primaryBtn">${esc(t('login.primaryBtn'))}</span>`;
      }
    }

    $('loginPrimaryBtn').addEventListener('click', () => startInteractiveLogin(false));
    $('loginSwitchAccountBtn').addEventListener('click', () => startInteractiveLogin(true));
    $('loginOpenLocalBtn').addEventListener('click', () => showLocalGamesView());
    $('localSignInPromptBtn').addEventListener('click', () => showLoginView());

    $('manualTokenBtn').addEventListener('click', async () => {
      const token = $('manualTokenInput').value.trim();
      const errBox = $('loginErrorBox');
      errBox.classList.add('hidden');
      if (!token) {
        errBox.textContent = 'Please paste XBL3.0 Token.';
        errBox.classList.remove('hidden');
        return;
      }
      const btn = $('manualTokenBtn');
      btn.disabled = true;
      setLoginProgressVisible(true, t('login.cachingWaiting'));
      try {
        const data = await invokeHost('loginManualToken', { token });
        applyBootstrapData(data);
        showToast('Token signed in!', 'success');
      } catch (err) {
        errBox.textContent = err.message;
        errBox.classList.remove('hidden');
      } finally {
        setLoginProgressVisible(false);
        btn.disabled = false;
      }
    });

    $('syncBtn').addEventListener('click', () => syncLibrary());

    async function startStoreCollectionsAuth(customLabel = '') {
      if (state.isAuthorizingStore || state.isSyncing) return;
      state.isAuthorizingStore = true;
      const b1 = $('bannerStoreAuthBtn');
      const b2 = $('settingsStoreAuthBtn');
      const sb = $('syncBtn');
      const labelInput = $('newStoreAccountLabel');
      if (b1) b1.disabled = true;
      if (b2) b2.disabled = true;
      if (sb) sb.disabled = true;
      if (labelInput) labelInput.disabled = true;
      try {
        const data = await invokeHost('authorizeStoreCollections', { label: (customLabel || '').trim() });
        if (labelInput) labelInput.value = '';
        applyBootstrapData(data);
        showToast(isZhUi()
          ? `微软商店库存同步成功！当前共 ${data.ownedUnplayedCount || 0} 款已拥有未玩游戏。`
          : `Store library synced! Total ${data.ownedUnplayedCount || 0} owned unplayed games.`, 'success', 4500);
      } catch (err) {
        showToast(err.message, 'error', 5500);
      } finally {
        state.isAuthorizingStore = false;
        if (b1) b1.disabled = false;
        if (b2) b2.disabled = false;
        if (sb) sb.disabled = false;
        if (labelInput) labelInput.disabled = false;
        renderStoreAuthUi();
        updateSyncTimestampLabel();
      }
    }

    $('bannerStoreAuthBtn').addEventListener('click', () => startStoreCollectionsAuth(''));
    $('settingsStoreAuthBtn').addEventListener('click', () => {
      const lbl = $('newStoreAccountLabel')?.value || '';
      startStoreCollectionsAuth(lbl);
    });
    $('storeAccountsList')?.addEventListener('click', async (e) => {
      const syncBtn = e.target.closest('[data-sync-store-acc]');
      if (syncBtn && !syncBtn.disabled) {
        const id = syncBtn.getAttribute('data-sync-store-acc');
        const cur = syncBtn.getAttribute('data-current-label') || '';
        const prevText = syncBtn.textContent;
        syncBtn.disabled = true;
        syncBtn.textContent = isZhUi() ? '⏳ 同步中...' : '⏳ Syncing...';
        try {
          const res = await invokeHost('syncSingleStoreAccount', { id });
          if (Array.isArray(res.storeAccounts)) state.storeAccounts = res.storeAccounts;
          if (Array.isArray(res.games)) state.games = res.games;
          renderStoreAuthUi();
          renderLibraryAll();
          updateHeaderStats();
          showToast(
            isZhUi()
              ? `「${cur}」单独同步完成！（共扫描 ${res.syncedItems || 0} 项已购商品，新增 ${res.newGamesAdded || 0} 款游戏）`
              : `Synced "${cur}" (${res.syncedItems || 0} items, +${res.newGamesAdded || 0} new)!`,
            'success',
            4500
          );
        } catch (err) {
          syncBtn.disabled = false;
          syncBtn.textContent = prevText;
          showToast(err.message, 'error', 5000);
        } finally {
          updateSyncTimestampLabel();
        }
        return;
      }

      const toggleSyncBtn = e.target.closest('[data-toggle-store-sync]');
      if (toggleSyncBtn) {
        const id = toggleSyncBtn.getAttribute('data-toggle-store-sync');
        const manualSyncOnly = toggleSyncBtn.getAttribute('data-next-manual') === '1';
        const cur = toggleSyncBtn.getAttribute('data-current-label') || '';
        try {
          const res = await invokeHost('setStoreAccountSyncMode', { id, manualSyncOnly });
          if (Array.isArray(res.storeAccounts)) state.storeAccounts = res.storeAccounts;
          renderStoreAuthUi();
          showToast(
            manualSyncOnly
              ? (isZhUi() ? `「${cur}」已设为「仅手动同步」：日常同步将完全跳过，已缓存游戏保留。` : `"${cur}" set to Manual Sync Only.`)
              : (isZhUi() ? `「${cur}」已恢复为自动同步模式。` : `"${cur}" switched back to Auto Sync.`),
            'success',
            3800
          );
        } catch (err) {
          showToast(err.message, 'error');
        }
        return;
      }

      const renameBtn = e.target.closest('[data-rename-store-acc]');
      if (renameBtn) {
        const id = renameBtn.getAttribute('data-rename-store-acc');
        const cur = renameBtn.getAttribute('data-current-label') || '';
        const next = prompt(isZhUi() ? '请输入新的商店账号备注名（如：阿根廷小号）：' : 'Enter new store account nickname:', cur);
        if (next == null || !next.trim() || next.trim() === cur) return;
        try {
          const res = await invokeHost('renameStoreAccount', { id, label: next.trim() });
          if (Array.isArray(res.storeAccounts)) state.storeAccounts = res.storeAccounts;
          if (Array.isArray(res.games)) state.games = res.games;
          renderStoreAuthUi();
          renderLibraryAll();
          showToast(isZhUi() ? `备注名已更新为「${next.trim()}」` : `Renamed to "${next.trim()}"`, 'success');
        } catch (err) {
          showToast(err.message, 'error');
        }
        return;
      }

      const removeBtn = e.target.closest('[data-remove-store-acc]');
      if (removeBtn) {
        const id = removeBtn.getAttribute('data-remove-store-acc');
        const cur = removeBtn.getAttribute('data-current-label') || '';
        const msg = isZhUi()
          ? `确定解绑商店账号「${cur}」吗？\n（仅该账号独有的“已拥有未玩”记录将一并移出列表，大号玩过的成就记录不会受任何影响）`
          : `Unlink store account "${cur}"?\n(Unplayed games exclusive to this account will be removed; played achievements are untouched.)`;
        if (!confirm(msg)) return;
        try {
          const res = await invokeHost('removeStoreAccount', { id, removeExclusiveUnplayed: true });
          state.hasStoreCollectionsAuth = !!res.hasStoreCollectionsAuth;
          if (Array.isArray(res.storeAccounts)) state.storeAccounts = res.storeAccounts;
          if (Array.isArray(res.games)) state.games = res.games;
          renderStoreAuthUi();
          renderLibraryAll();
          showToast(isZhUi() ? `已解绑「${cur}」` : `Unlinked "${cur}"`, 'success');
        } catch (err) {
          showToast(err.message, 'error');
        }
      }
    });
    $('ownerFilter')?.addEventListener('change', (e) => {
      state.ownerFilter = e.target.value || 'all';
      renderLibraryList();
    });
    $('dismissStoreBannerBtn').addEventListener('click', () => {
      state.storeBannerDismissed = true;
      sessionStorage.setItem('xah_store_banner_dismissed', '1');
      $('storeAuthBanner').classList.add('hidden');
    });

    $('jumpLostFilterBtn').addEventListener('click', () => {
      acknowledgeLostBanner();
      state.libraryFilter = 'newdlc';
      document.querySelectorAll('#libraryFilterPills .pill').forEach((p) => {
        p.classList.toggle('active', p.getAttribute('data-filter') === 'newdlc');
      });
      renderLibraryList();
    });
    $('dismissLostBannerBtn')?.addEventListener('click', () => {
      acknowledgeLostBanner();
    });

    $('toggleRecentBtn').addEventListener('click', () => {
      state.recentCollapsed = !state.recentCollapsed;
      renderRecentSpotlight();
    });

    $('hydrateRecentBtn').addEventListener('click', async () => {
      const btn = $('hydrateRecentBtn');
      btn.disabled = true;
      btn.textContent = t('recent.hydrating');
      try {
        const res = await invokeHost('hydrateRecentGames', { count: 12 });
        if (res.games) state.games = res.games;
        renderLibraryAll();
        showToast(isZhUi() ? `已完成 ${res.hydratedCount || 0} 款最近游戏的双语成就缓存！` : `Cached ${res.hydratedCount || 0} recent games!`, 'success');
      } catch (err) {
        showToast(err.message, 'error');
      } finally {
        btn.disabled = false;
        btn.textContent = t('recent.hydrateBtn');
      }
    });

    $('rescanLocalBtn').addEventListener('click', async () => {
      const btn = $('rescanLocalBtn');
      btn.disabled = true;
      btn.textContent = t('local.rescanning');
      try {
        const list = await invokeHost('scanLocalGames');
        state.installedGames = Array.isArray(list) ? list : [];
        renderLocalLibraryAll();
        updateFilterCounts();
        showToast(isZhUi() ? `扫描完成！发现 ${state.installedGames.length} 款本机已安装 Xbox 游戏。` : `Found ${state.installedGames.length} local Xbox games.`, 'success');
      } catch (err) {
        showToast(err.message, 'error');
      } finally {
        btn.disabled = false;
        btn.textContent = t('local.rescanBtn');
      }
    });

    // Local Filters
    $('localFilterPills').addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      state.localFilter = btn.getAttribute('data-local-filter') || 'all';
      document.querySelectorAll('#localFilterPills .pill').forEach((p) => p.classList.remove('active'));
      btn.classList.add('active');
      renderLocalLibraryAll();
    });
    $('localSearchInput').addEventListener('input', (e) => {
      state.localSearch = e.target.value;
      $('clearLocalSearchBtn').classList.toggle('hidden', !state.localSearch);
      renderLocalLibraryAll();
    });
    $('clearLocalSearchBtn').addEventListener('click', () => {
      state.localSearch = '';
      $('localSearchInput').value = '';
      $('clearLocalSearchBtn').classList.add('hidden');
      renderLocalLibraryAll();
    });
    $('localSortSelect').addEventListener('change', (e) => {
      state.localSort = e.target.value;
      renderLocalLibraryAll();
    });

    $('localGamesGrid').addEventListener('click', async (e) => {
      const launchBtn = e.target.closest('[data-launch-local]');
      if (launchBtn) {
        const loc = state.installedGames.find((x) => x.id === launchBtn.getAttribute('data-launch-local'));
        await launchInstalledGame(loc);
        return;
      }
      const uninstallBtn = e.target.closest('[data-uninstall-local]');
      if (uninstallBtn) {
        const loc = state.installedGames.find((x) => x.id === uninstallBtn.getAttribute('data-uninstall-local'));
        await uninstallInstalledGame(loc);
        return;
      }
      const folderBtn = e.target.closest('[data-open-folder]');
      if (folderBtn) {
        try { await invokeHost('openInstallFolder', { installPath: folderBtn.getAttribute('data-open-folder') || '' }); }
        catch (err) { showToast(err.message, 'error'); }
        return;
      }
      const achBtn = e.target.closest('[data-open-local-ach]');
      if (achBtn) {
        const loc = state.installedGames.find((x) => x.id === achBtn.getAttribute('data-open-local-ach'));
        const tid = achBtn.getAttribute('data-title-id');
        if (tid) openGameDetail(tid, false, loc);
      }
    });

    // Library Filter Pills & Controls
    $('libraryFilterPills').addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      state.libraryFilter = btn.getAttribute('data-filter') || 'all';
      document.querySelectorAll('#libraryFilterPills .pill').forEach((p) => p.classList.remove('active'));
      btn.classList.add('active');
      renderLibraryList();
    });
    $('gameSearchInput').addEventListener('input', (e) => {
      state.searchQuery = e.target.value;
      $('clearGameSearchBtn').classList.toggle('hidden', !state.searchQuery);
      renderLibraryList();
    });
    $('clearGameSearchBtn').addEventListener('click', () => {
      state.searchQuery = '';
      $('gameSearchInput').value = '';
      $('clearGameSearchBtn').classList.add('hidden');
      renderLibraryList();
    });
    $('platformFilter').addEventListener('change', (e) => { state.platformFilter = e.target.value; renderLibraryList(); });
    $('gameSortSelect').addEventListener('change', (e) => { state.sortBy = e.target.value; renderLibraryList(); });
    $('hideZeroGCheckbox').addEventListener('change', (e) => { state.hideZeroG = e.target.checked; updateFilterCounts(); renderLibraryList(); });
    $('viewGridBtn').addEventListener('click', () => {
      state.viewMode = 'grid';
      $('viewGridBtn').classList.add('active');
      $('viewListBtn').classList.remove('active');
      renderLibraryList();
    });
    $('viewListBtn').addEventListener('click', () => {
      state.viewMode = 'list';
      $('viewListBtn').classList.add('active');
      $('viewGridBtn').classList.remove('active');
      renderLibraryList();
    });

    // Click delegation for Recent Grid & Games Container
    const handleGameClick = async (e) => {
      const launchBtn = e.target.closest('[data-launch-local]');
      if (launchBtn) {
        e.stopPropagation();
        const loc = state.installedGames.find((x) => x.id === launchBtn.getAttribute('data-launch-local'));
        await launchInstalledGame(loc);
        return;
      }
      const watchBtn = e.target.closest('[data-watch]');
      if (watchBtn) {
        e.stopPropagation();
        try { await toggleGameWatchlist(watchBtn.getAttribute('data-watch')); }
        catch (err) { showToast(err.message, 'error'); }
        return;
      }
      const card = e.target.closest('[data-open-game]');
      if (card) {
        state.lastOpenedFromRecent = !!e.target.closest('#recentGrid');
        openGameDetail(card.getAttribute('data-open-game'), false);
      }
    };

    $('recentGrid').addEventListener('click', handleGameClick);
    $('gamesContainer').addEventListener('click', handleGameClick);

    // Right-click Context Menu on all game cards
    document.addEventListener('contextmenu', (e) => {
      const target = e.target.closest('[data-ctx-game], [data-ctx-local]');
      if (!target) {
        hideContextMenu();
        return;
      }
      e.preventDefault();
      openContextMenu(e.clientX, e.clientY, target.getAttribute('data-ctx-game'), target.getAttribute('data-ctx-local'));
    });

    document.addEventListener('click', (e) => {
      if (!e.target.closest('#gameContextMenu')) hideContextMenu();
    });

    $('gameContextMenu').addEventListener('click', async (e) => {
      const item = e.target.closest('[data-ctx-action]');
      if (!item) return;
      const action = item.getAttribute('data-ctx-action');
      const menu = $('gameContextMenu');
      const tid = menu.dataset.titleId || '';
      const lid = menu.dataset.localId || '';
      hideContextMenu();

      const loc = lid ? state.installedGames.find((x) => x.id === lid) : null;
      try {
        if (action === 'view' && tid) openGameDetail(tid, false, loc);
        else if (action === 'play' && loc) await launchInstalledGame(loc);
        else if (action === 'folder' && loc) await invokeHost('openInstallFolder', { installPath: loc.installPath });
        else if (action === 'store') {
          const gObj = tid ? state.games.find((x) => x.titleId === tid) : null;
          const sid = gObj?.storeProductId || loc?.storeId || '';
          openStoreUrlForProductId(sid);
        }
        else if (action === 'watch' && tid) await toggleGameWatchlist(tid);
        else if (action === 'ignore' && tid) await toggleGameIgnore(tid);
        else if (action === 'uninstall' && loc) await uninstallInstalledGame(loc);
      } catch (err) {
        showToast(err.message, 'error');
      }
    });

    // Detail View controls
    $('backToLibraryBtn').addEventListener('click', () => returnFromDetailView());
    $('copyDetailTitleBtn')?.addEventListener('click', async () => {
      const text = ($('detailTitlePrimary')?.textContent || '').trim();
      if (!text || text === '--') return;
      if (await copyTextSafe(text)) {
        const btn = $('copyDetailTitleBtn');
        btn.classList.add('copied');
        btn.innerHTML = `✅ <span>${esc(t('detail.copiedTitle'))}</span>`;
        showToast(`📋 ${text}`, 'success', 2000);
        clearTimeout(btn._resetTimer);
        btn._resetTimer = setTimeout(() => {
          btn.classList.remove('copied');
          btn.innerHTML = `📋 <span data-i18n="detail.copyTitle">${esc(t('detail.copyTitle'))}</span>`;
        }, 1600);
      }
    });
    $('detailTitleSecondary')?.addEventListener('click', async () => {
      const text = ($('detailTitleSecondary')?.textContent || '').trim();
      if (!text) return;
      if (await copyTextSafe(text)) {
        showToast(`📋 ${text}`, 'success', 2000);
      }
    });
    $('detailLaunchBtn').addEventListener('click', async () => {
      const loc = state.installedGames.find((x) => x.id === $('detailLaunchBtn').dataset.localId);
      await launchInstalledGame(loc);
    });
    $('detailUninstallBtn').addEventListener('click', async () => {
      const loc = state.installedGames.find((x) => x.id === $('detailUninstallBtn').dataset.localId);
      await uninstallInstalledGame(loc);
    });
    $('detailStoreBtn').addEventListener('click', () => {
      const sid = $('detailStoreBtn').dataset.storeId || '';
      openStoreUrlForProductId(sid);
    });
    $('detailRemoteInstallBtn')?.addEventListener('click', () => {
      if (state.activeGame) openRemoteInstallModal(state.activeGame);
    });
    $('closeRemoteInstallBtn')?.addEventListener('click', () => {
      $('remoteInstallModal').classList.add('hidden');
    });
    $('remoteInstallModal')?.addEventListener('click', (e) => {
      if (e.target === $('remoteInstallModal')) $('remoteInstallModal').classList.add('hidden');
    });
    $('remoteInstallRefreshBtn')?.addEventListener('click', () => loadRemoteInstallTargets());
    $('remoteInstallWebStoreBtn')?.addEventListener('click', () => {
      const url = state.remoteInstallData?.storeWebUrl
        || (state.activeGame?.storeProductId
          ? `https://www.xbox.com/games/store/-/${encodeURIComponent(state.activeGame.storeProductId)}`
          : `https://www.xbox.com/search?q=${encodeURIComponent(state.activeGame?.nameEn || state.activeGame?.nameZh || '')}`);
      invokeHost('openUrl', { url });
    });
    $('remoteInstallConsolesList')?.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-remote-install-console]');
      if (!btn || btn.disabled) return;
      handleSendRemoteInstall(
        btn.getAttribute('data-remote-install-console') || '',
        btn.getAttribute('data-remote-install-name') || 'Xbox',
        btn);
    });
    $('detailRefreshBtn').addEventListener('click', async () => {
      if (!state.activeGame) return;
      const btn = $('detailRefreshBtn');
      const compactBtn = $('detailCompactRefreshBtn');
      btn.classList.add('is-refreshing');
      compactBtn?.classList.add('is-refreshing');
      try {
        await openGameDetail(state.activeGame.titleId, true);
      } finally {
        btn.classList.remove('is-refreshing');
        compactBtn?.classList.remove('is-refreshing');
      }
    });
    $('detailWatchlistBtn').addEventListener('click', async () => {
      if (!state.activeGame) return;
      try { await toggleGameWatchlist(state.activeGame.titleId); }
      catch (err) { showToast(err.message, 'error'); }
    });
    $('detailIgnoreBtn').addEventListener('click', async () => {
      if (!state.activeGame) return;
      try { await toggleGameIgnore(state.activeGame.titleId); }
      catch (err) { showToast(err.message, 'error'); }
    });
    $('detailPinBtn')?.addEventListener('click', () => {
      state.detailHeaderPinned = !state.detailHeaderPinned;
      try { localStorage.setItem('xah_detail_header_pinned', state.detailHeaderPinned ? '1' : '0'); } catch {}
      applyDetailPinUi();
      showToast(
        state.detailHeaderPinned
          ? (isZhUi() ? '📌 已固定游戏信息栏（所有游戏全局生效）' : '📌 Header pinned globally for all games')
          : (isZhUi() ? '已取消固定游戏信息栏（所有游戏已取消）' : 'Header unpinned for all games'),
        'info',
        2200
      );
    });
    $('detailCompactUnpinBtn')?.addEventListener('click', () => {
      state.detailHeaderPinned = false;
      try { localStorage.setItem('xah_detail_header_pinned', '0'); } catch {}
      applyDetailPinUi();
      showToast(
        isZhUi() ? '已取消固定游戏信息栏（所有游戏已取消）' : 'Header unpinned for all games',
        'info',
        2000
      );
    });
    $('detailCompactRefreshBtn')?.addEventListener('click', () => {
      $('detailRefreshBtn')?.click();
    });
    $('achLayoutSwitch')?.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-ach-layout]');
      if (!btn) return;
      state.achLayout = btn.getAttribute('data-ach-layout') === 'list' ? 'list' : 'grid';
      try { localStorage.setItem('xah_ach_layout', state.achLayout); } catch {}
      applyAchLayoutUi();
    });

    let stickyRafPending = false;
    const scheduleStickyUpdate = () => {
      if (stickyRafPending) return;
      stickyRafPending = true;
      requestAnimationFrame(() => {
        stickyRafPending = false;
        syncTopbarHeightVar();
        updateDetailCompactStickyVisibility();
      });
    };
    window.addEventListener('scroll', scheduleStickyUpdate, { passive: true });
    document.body.addEventListener('scroll', scheduleStickyUpdate, { passive: true });
    window.addEventListener('resize', scheduleStickyUpdate, { passive: true });
    window.addEventListener('orientationchange', scheduleStickyUpdate, { passive: true });

    // Bilingual Language Segment (auto-translates missing Chinese when switching to zh / both)
    $('langSegment').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      state.achLang = btn.getAttribute('data-lang') || 'en';
      updateLangButtonsUi();
      renderAchievementsList();
      maybeAutoTranslateMissingChinese();
    });

    // Achievement Filters & Search
    $('achFilterPills').addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      state.achFilterUserTouched = true;
      state.achFilter = btn.getAttribute('data-ach-filter') || 'all';
      updateAchFilterPillsUi();
      renderAchievementsList();
    });
    $('achSearchInput').addEventListener('input', (e) => {
      state.achSearch = e.target.value;
      $('clearAchSearchBtn').classList.toggle('hidden', !state.achSearch);
      renderAchievementsList();
    });
    $('clearAchSearchBtn').addEventListener('click', () => {
      state.achSearch = '';
      $('achSearchInput').value = '';
      $('clearAchSearchBtn').classList.add('hidden');
      renderAchievementsList();
    });
    $('achSortSelect').addEventListener('change', (e) => { state.achSort = e.target.value; renderAchievementsList(); });
    $('showSecretsCheckbox').addEventListener('change', (e) => { state.showSecrets = e.target.checked; renderAchievementsList(); });

    $('achList').addEventListener('click', async (e) => {
      const revealEl = e.target.closest('[data-reveal-secret]');
      if (revealEl) {
        state.revealedSecrets.add(revealEl.getAttribute('data-reveal-secret'));
        renderAchievementsList();
        return;
      }
      const copyBtn = e.target.closest('[data-copy-en]');
      if (copyBtn) {
        const text = copyBtn.getAttribute('data-copy-en') || '';
        const copied = await copyTextSafe(text);
        if (copied) {
          showToast(`📋 ${text}`, 'success', 1800);
        }
        return;
      }
      const gBtn = e.target.closest('[data-guide-google]');
      if (gBtn && state.activeGame) {
        const q = encodeURIComponent(`"${state.activeGame.nameEn || state.activeGame.nameZh || ''}" "${gBtn.getAttribute('data-guide-google') || ''}" xbox achievement guide`);
        invokeHost('openUrl', { url: `https://www.google.com/search?q=${q}` });
        return;
      }
    });

    // Settings Modal
    $('settingsBtn').addEventListener('click', () => {
      loadTranslatorConfig();
      renderStoreAuthUi();
      renderHelpAndAbout();
      switchSettingsTab('general');
      $('settingsModal').classList.remove('hidden');
    });
    $('settingsTabs')?.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-settings-tab]');
      if (!btn) return;
      switchSettingsTab(btn.getAttribute('data-settings-tab') || 'general');
    });
    $('closeSettingsBtn').addEventListener('click', () => $('settingsModal').classList.add('hidden'));
    $('settingsModal').addEventListener('click', (e) => {
      if (e.target === $('settingsModal')) $('settingsModal').classList.add('hidden');
    });
    $('openCacheDirBtn').addEventListener('click', () => invokeHost('openCacheFolder'));

    $('hydrate20Btn').addEventListener('click', async () => {
      const btn = $('hydrate20Btn');
      btn.disabled = true;
      try {
        const res = await invokeHost('hydrateRecentGames', { count: 20 });
        if (res.games) state.games = res.games;
        renderLibraryAll();
        showToast(isZhUi() ? `已成功缓存 ${res.hydratedCount || 0} 款最近游戏的双语成就！` : `Cached ${res.hydratedCount || 0} games!`, 'success');
      } catch (err) { showToast(err.message, 'error'); }
      finally { btn.disabled = false; }
    });

    $('clearCacheBtn').addEventListener('click', async () => {
      if (!confirm(isZhUi() ? '确定要清空本地游戏与成就缓存吗？（不会退出登录）' : 'Clear local game cache? (Keeps login session)')) return;
      await invokeHost('clearCache');
      state.games = [];
      state.lastSyncUtc = '';
      $('settingsModal').classList.add('hidden');
      showLibraryView();
      renderProfileAndHeader();
      renderLibraryAll();
      showToast(isZhUi() ? '本地缓存已清空，请点击「快速同步」重新读取。' : 'Cache cleared.', 'success');
    });

    $('logoutBtn').addEventListener('click', async () => {
      if (!confirm(isZhUi() ? '确定退出当前 Xbox 账号登录吗？（本地缓存文件会保留在电脑上）' : 'Sign out of this Xbox account?')) return;
      await invokeHost('logout');
      state.isLoggedIn = false;
      state.profile = null;
      state.games = [];
      $('settingsModal').classList.add('hidden');
      showLoginView();
    });

    // Global Keyboard Shortcuts
    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape') {
        hideContextMenu();
        if ($('remoteInstallModal') && !$('remoteInstallModal').classList.contains('hidden')) {
          $('remoteInstallModal').classList.add('hidden');
        } else if (!$('settingsModal').classList.contains('hidden')) {
          $('settingsModal').classList.add('hidden');
        } else if (!$('detailView').classList.contains('hidden')) {
          returnFromDetailView();
        }
      }
    });
  }

  bindEvents();
  initSwipeBackGesture();
  bootstrap();
})();
