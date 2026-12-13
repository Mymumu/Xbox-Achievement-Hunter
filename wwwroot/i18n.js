(() => {
  'use strict';

  // Polyfill String.prototype.replaceAll for older Android System WebView (Chromium < 85)
  if (!String.prototype.replaceAll) {
    String.prototype.replaceAll = function (search, replacement) {
      if (search instanceof RegExp) return this.replace(search, replacement);
      return this.split(String(search)).join(String(replacement));
    };
  }

  /**
   * Lightweight, extensible i18n manager for Xbox Achievement Hunter.
   * - Built-in locales live in wwwroot/locales/*.json
   * - User/contributor drop-in locales live in %LocalAppData%/XboxAchievementHunter/locales/*.json
   * - Automatically falls back to English ('en') if a key is missing in a partial translation.
   */
  const I18n = {
    code: localStorage.getItem('xah_locale') || 'zh-CN',
    locales: [],
    dict: {},
    fallbackDict: {},
    _invokeHost: null,

    async init(invokeHostFn) {
      this._invokeHost = invokeHostFn;
      try {
        const res = await invokeHostFn('listLocales');
        this.locales = Array.isArray(res?.locales) ? res.locales : [];
        if (res?.activeCode && !localStorage.getItem('xah_locale')) {
          this.code = res.activeCode;
        }
      } catch {
        this.locales = [
          { code: 'zh-CN', nativeName: '简体中文', englishName: 'Simplified Chinese' },
          { code: 'en', nativeName: 'English', englishName: 'English' }
        ];
      }

      this.fallbackDict = await this._fetchLocaleDict('en');
      await this.setLocale(this.code, false);
    },

    async _fetchLocaleDict(code) {
      try {
        const res = await this._invokeHost('getLocale', { code });
        if (res && typeof res.strings === 'object') return res.strings;
      } catch {}
      try {
        const resp = await fetch(`locales/${encodeURIComponent(code)}.json`);
        if (resp.ok) return await resp.json();
      } catch {}
      return {};
    },

    async setLocale(code, notifyHost = true) {
      const target = code || 'zh-CN';
      const loaded = await this._fetchLocaleDict(target);
      if (Object.keys(loaded).length > 0) {
        this.code = target;
        this.dict = loaded;
      } else {
        this.code = 'en';
        this.dict = this.fallbackDict;
      }

      localStorage.setItem('xah_locale', this.code);
      document.documentElement.lang = this.code;
      const appTitle = this.t('app.title');
      document.title = appTitle;

      if (notifyHost && this._invokeHost) {
        this._invokeHost('setLocale', { code: this.code, appTitle }).catch(() => {});
      }

      this.applyToDom();
      return this.getCurrentMeta();
    },

    getCurrentMeta() {
      return this.locales.find((l) => l.code === this.code)
        || this.dict._meta
        || { code: this.code, nativeName: this.code, englishName: this.code };
    },

    t(key, params = null) {
      let val = this.dict[key];
      if (typeof val !== 'string') val = this.fallbackDict[key];
      if (typeof val !== 'string') return key;
      if (params) {
        for (const [k, v] of Object.entries(params)) {
          val = val.split(`{${k}}`).join(v == null ? '' : String(v));
        }
      }
      return val;
    },

    applyToDom(root = document) {
      root.querySelectorAll('[data-i18n]').forEach((el) => {
        const key = el.getAttribute('data-i18n');
        if (key) el.textContent = this.t(key);
      });
      root.querySelectorAll('[data-i18n-placeholder]').forEach((el) => {
        const key = el.getAttribute('data-i18n-placeholder');
        if (key) el.setAttribute('placeholder', this.t(key));
      });
      root.querySelectorAll('[data-i18n-title]').forEach((el) => {
        const key = el.getAttribute('data-i18n-title');
        if (key) el.setAttribute('title', this.t(key));
      });
    }
  };

  window.I18n = I18n;
})();
