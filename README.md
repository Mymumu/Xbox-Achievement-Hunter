# 🏆 Xbox Achievement Hunter / Xbox 成就猎人

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Build & Release](https://github.com/Mymumu/Xbox-Achievement-Hunter/actions/workflows/release.yml/badge.svg)](https://github.com/Mymumu/Xbox-Achievement-Hunter/actions/workflows/release.yml)
[![Platform: Windows x64](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6.svg)](https://github.com/Mymumu/Xbox-Achievement-Hunter/releases)
[![.NET 9](https://img.shields.io/badge/.NET-9.0%20WPF%20%2B%20WebView2-512BD4.svg)](https://dotnet.microsoft.com/)

A fast, lightweight, open-source Windows desktop app crafted specifically for **Xbox & PC achievement hunters** — built with .NET 9 WPF + WebView2 (~2 MB single-file executable, no installation required).

一款专为 **Xbox / PC 成就党** 打造的轻量级开源 Windows 桌面成就追踪与多号游戏库管理工具（基于 .NET 9 WPF + WebView2，单文件绿色版仅约 2 MB，免安装双击即用）。

👉 **[Download Latest Release / 下载最新版本 (v1.12.2)](https://github.com/Mymumu/Xbox-Achievement-Hunter/releases/latest)**

<p align="center">
  <img src="docs/poster.jpg" alt="Xbox Achievement Hunter Overview" width="480" />
</p>

## 📸 Screenshot / 软件界面预览

<p align="center">
  <img src="docs/screenshot-main.png" alt="Xbox Achievement Hunter Main UI" width="880" />
</p>

---

## ✨ Key Features / 核心特性

- **🔐 One-Click Official Login · No Xbox App Required**
  - Supports official Microsoft OAuth 2.0 + Xbox Live authentication with **Windows OS Primary Account SSO** — runs completely standalone without launching the official Xbox desktop client.
  - **100% Read-Only** queries direct to official Microsoft endpoints; credentials are encrypted locally via **Windows DPAPI (`CurrentUser`)** with zero third-party servers.
- **🌐 English-First Achievements · One-Click Bilingual & Auto Translation**
  - Supports **Xbox Series X|S, Xbox One, Windows PC, and Xbox 360** achievements with global rarity (`%`), hidden achievement reveal, and incremental progress bars.
  - Opens every game in **English** by default (ideal for searching guides), with one-click toggle to **Simplified Chinese** or **Bilingual stacked view**.
  - Built-in **Free Auto-Translation** (Google GTX + MyMemory) plus configurable **DeepL API** (`:fx` Free & Pro) and **OpenAI-Compatible APIs** (GPT / DeepSeek / Ollama), all cached locally.
  - One-click **Copy EN Name** and direct guide search on **TrueAchievements / Google / Bilibili**.
- **🚨 ✦ Mythic Achievement Tracking & New DLC Regression Alerts**
  - Fully embraces Xbox's **✦ Mythic (`神话成就`)** completion branding with emerald-gold 4-point star badges across all views.
  - Smart filters for **In Progress (`进行中`)**, **✦ Mythic (`✦ 已神话`)**, **Almost Mythic (`≥75%`)**, **Watchlist (`重点监控`)**, and **Ignored (`已忽略`)**.
  - Remembers games you reached 100% Mythic on — if a developer later adds DLC achievements, the app automatically highlights them in **New DLC / Lost Mythic (`新增成就/DLC`)**.
- **📥 Remote Download to Xbox Console or PC (Xbox iOS App Style)**
  - Available in every game's detail view and right-click menu across all libraries: automatically resolves Microsoft Store Product IDs via DisplayCatalog.
  - Lists your linked **Xbox Consoles** (power state, storage drives & free space, install status) via official Xbox Remote Management APIs (`xccs.xboxlive.com`) to push remote installs directly to a chosen drive — or launches **Xbox PC App / Microsoft Store** on your PC.
- **🛍️ Owned Unplayed Library & Multi-Account Store Aggregation**
  - Imports all purchased-but-unplayed digital games from **Microsoft Store Collections + DisplayCatalog**, automatically expanding bundles, detecting Play Anywhere, and strictly filtering to **base games only** (`ProductKind == "Game"` — no DLC/character-pack clutter!).
  - **Multi-Account Support (Primary + Regional/Shared Alts)**: Link multiple Microsoft Store accounts (e.g., Primary + regional alt) via an **in-app isolated InPrivate WebView2 window** (`AllowSingleSignOnUsingOSPrimaryAccount = false`, auto-wiped temp profile) without affecting your primary Xbox profile or system browser.
  - Automatic deduplication across accounts, customizable account nicknames, owner badges on cards, **Store Source filter**, **Acquired Date sorting (Newest / Oldest First)**, and fast incremental caching.
- **💿 Local Installed Xbox PC Library + Launch & Uninstall**
  - Automatically scans installed Xbox PC games across all drives, displays disk usage and achievement progress, supports one-click **Play**, **Open Install Folder**, and highlights **100% Perfect · Safe to Uninstall** games with direct uninstall support.
- **📊 Statistics Dashboard, Playtime & Report Export**
  - Batch-syncs **Game Playtime (`MinutesPlayed`)** with total hours summary and playtime sorting.
  - Dedicated **Stats** tab featuring KPIs, 12-month unlock activity chart, recent achievement unlock timeline, Top 15 rarest unlocked showcase, and one-click **Markdown / CSV** export.
- **🎨 Polished Desktop Experience**
  - **Dark & Light Themes** synchronized with native Windows DWM title bar colors.
  - **PerMonitorV2 High-DPI & Portrait Secondary Monitor** responsive layout, 60fps progressive chunked rendering for multi-thousand-game libraries, right-click context menus, single-instance guard, and built-in **Help Guide & Changelog** in Settings.

---

## 🛠️ Build From Source / 本地编译

### Prerequisites / 环境要求
- Windows 10 / 11 (x64)
- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- Microsoft Edge WebView2 Runtime (pre-installed on Windows 11 and modern Windows 10)

### Publish Single-File Executable / 发布单文件
```powershell
dotnet publish XboxAchievementHunter.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish-out
```
The compiled executable will be generated at `publish-out/XboxAchievementHunter.exe`.

---

## 🌍 Contributing a New Language / 贡献新语种

Adding a new UI language requires **zero code changes**:
1. Copy [`wwwroot/locales/en.json`](wwwroot/locales/en.json) to `wwwroot/locales/<lang-code>.json` (e.g., `ja.json`, `ko.json`, `zh-TW.json`, `de.json`, `ru.json`).
2. Update the `_meta` header (`code`, `nativeName`, `englishName`, `appTitle`, `author`) and translate the values.
3. Submit a Pull Request — `.csproj` automatically embeds all `wwwroot/locales/*.json` files!

You can also test a custom `.json` pack without recompiling by dropping it into `%LocalAppData%\XboxAchievementHunter\locales\`. See [`wwwroot/locales/README.md`](wwwroot/locales/README.md) for details.

---

## 🔒 Privacy & Security / 隐私与安全

- All data (game & achievement cache, encrypted tokens, optional translation API keys) is stored **100% locally** under `%LocalAppData%\XboxAchievementHunter\`.
- Sensitive credentials (Microsoft OAuth / Xbox Live tokens, Microsoft Store account refresh tokens, DeepL / OpenAI API keys) are encrypted at rest using **Windows DPAPI (`CurrentUser`)**.
- All API calls go **directly from your PC to official Microsoft / Xbox Live endpoints** with zero intermediary servers.
- This app is strictly a **read-only tracker** — it never unlocks, modifies, injects into, or tampers with Xbox achievements, game processes, or save files.

---

## 📜 Release History / 版本概览

Full detailed release notes are also available directly inside the app under **Settings → About & Changelog (`设置 → 关于与更新日志`)**:

- **v1.12.2**: Removed the rarely used "Mark Previously Mythic" button from the game detail top bar for a cleaner layout.
- **v1.12.1**: Fixed incomplete/missed achievement translations on games with many achievements — rebuilt the free batch translator with POST requests, `[0]` indexed alignment markers, dynamic chunking, anti-429 pacing, true multi-endpoint + MyMemory fallback, gap-fill retries, and automatic backfilling of previously half-translated cached descriptions.
- **v1.12.0**: Game Detail overhaul — moved Refresh button next to the game title with spin animation, added a global sticky **Pin** button on the game header (remembered across all games), upgraded achievements to a responsive **2–3 column card grid** (with grid/list toggle), and added a universal globe icon next to Display Language in Settings.
- **v1.11.2**: Streamlined achievement detail UI — auto-translates missing Chinese seamlessly when switching to Chinese / Bilingual (removed redundant quick-flip & manual translate buttons), and replaced the 4 bottom card buttons with compact inline **Copy** + **🔎** (Google guide search) pills right next to the completion percentage.
- **v1.11.1**: Added per-account **🔒 Manual Sync Only** protection for all Microsoft Store accounts (both Primary & shared/regional alts default to Manual Only — completely skipped during startup & Fast Sync with zero Store token refreshes while keeping cached games) plus a per-account **🔄 Sync** button in Settings.
- **v1.11.0**: Added **📥 Download to Xbox Console / PC** (Xbox iOS app style) across all libraries & context menu — resolves Store Product IDs, lists linked Xbox consoles with power state & storage free space to push remote installs via `xccs.xboxlive.com`, and opens Xbox PC App / Microsoft Store locally; plus full **✦ Xbox Mythic (`神话成就`)** visual & copy upgrade across all views.
- **v1.10.3**: Smart dead-proxy auto-fallback (`ResilientHttpHandler`) — respects active system proxies while seamlessly falling back to direct connection when a stale loopback proxy (e.g. `127.0.0.1:10808`) refuses connections.
- **v1.10.2**: Fixed root CSS scroll container (`window.scrollY` now works accurately when returning to Stats/Yearly Recap), aligned the default Mythic Trophy Wall to a clean 2×5 (10-game) grid matching the Top 5 panel height.
- **v1.10.1**: Fixed historical year attribution for uncached completed games (prioritizes exact unlock timestamp -> `LastTimePlayedUtc`), and instantly preserves scroll position + focus highlight when returning to Stats / Yearly Recap.
- **v1.10.0**: Major Stats Dashboard overhaul — **✦ Xbox Mythic 100% Completions Timeline** with custom Mythic emblem & milestone progress, All-Time Most Played Top 15 showcase toggle, full **My Year on Xbox Yearly Recaps** (Gamerscore, Mythics, 12-month mini chart, busiest month, longest streak, rarest unlock, Top 5 played, Mythic trophy wall), one-click missing detail hydration, and **Export Recap PNG**.
- **v1.9.2**: Seamless animated branded splash screen (zero white flash on startup, Dark/Light synced) and smart dismissible New DLC alert banner (auto-acknowledges on "View Now" / "Got it", re-alerts on new DLC drops).
- **v1.9.1**: Preserves library scroll position when returning from game details, highlights the last viewed game card with a focus glow & badge, and adds a one-click Copy Game Title button in the detail header.
- **v1.9.0**: 3-tab Settings modal (General / Help Guide / About & Changelog) with full built-in quick-start guide and release timeline.
- **v1.8.0**: Multi-account Microsoft Store owned library aggregation + in-app isolated InPrivate WebView2 authorization window + owner badges & source filter.
- **v1.7.0**: Single-instance launch guard + WebView2 `0x800700AA` lock-contention automatic fallback.
- **v1.6.0**: Strict base-game-only filtering (`ProductKind == "Game"` removes DLCs/character packs/consumables), fixed 0G filter, and Acquired Date sorting.
- **v1.5.0**: 5–10× faster Store catalog sync, live progress counter, permanent incremental Store ID cache, and concurrency lock.
- **v1.4.0**: Microsoft Store owned-unplayed library import, bundle expansion, Play Anywhere detection, and Store install links.
- **v1.3.0**: Stats dashboard, 12-month trend chart, unlock timeline, rarest showcase, Markdown/CSV export, right-click menu, extensible i18n, and portrait/multi-monitor layout fixes.
- **v1.2.0**: Batch game playtime (`MinutesPlayed`) sync & sorting, plus unplayed local game translation preview cache fix.
- **v1.1.0**: Local installed Xbox PC game library (launch & uninstall), Dark/Light themes with native DWM titlebar sync, and Windows Primary Account SSO.
- **v1.0.0**: Initial release with official Xbox Live OAuth, bilingual achievements, auto-translation, guide links, and 100% New DLC alerts.

---

## 🔗 Sister Project / 姐妹项目

- 🏆 **[Steam Achievement Hunter / Steam 成就猎人](https://github.com/Mymumu/Steam-Achievement-Hunter)** — Fast local-first Steam achievement tracker & library manager.

---

## 📄 License

Released under the [MIT License](LICENSE).
