# Contributing a New Language (i18n Guide)

Xbox Achievement Hunter uses a zero-code, auto-discovered JSON locale system. Anyone can add a new interface language without modifying C# or JavaScript!

## Option A: Test a Custom Language Pack Without Recompiling

1. Open **Settings → Interface Language → Locales Folder** (or open `%LocalAppData%\XboxAchievementHunter\locales\`).
2. Copy [`en.json`](./en.json) and rename it to your BCP-47 language code (e.g. `ja.json`, `ko.json`, `zh-TW.json`, `de.json`, `ru.json`, `es.json`).
3. Update the `_meta` block at the top and translate the string values (keep `{placeholders}` intact):
   ```json
   {
     "_meta": {
       "code": "ja",
       "nativeName": "日本語",
       "englishName": "Japanese",
       "appTitle": "Xbox Achievement Hunter",
       "author": "Your GitHub Handle"
     },
     ...
   }
   ```
4. Restart the app — your new language automatically appears in **Settings → Interface Language**!

## Option B: Submit a Built-in Language Pull Request on GitHub

1. Add your `<lang-code>.json` file inside `wwwroot/locales/`.
2. The `.csproj` automatically embeds every `wwwroot/locales/*.json` file — **no code or `.csproj` edits are required!**
3. Missing keys automatically fall back to `en.json`, so partial translations are safe and never break the UI.
