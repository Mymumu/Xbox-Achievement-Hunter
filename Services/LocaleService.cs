using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace XboxAchievementHunter.Services;

public sealed class LocaleDescriptor
{
    public string Code { get; set; } = "";
    public string NativeName { get; set; } = "";
    public string EnglishName { get; set; } = "";
    public string AppTitle { get; set; } = "Xbox Achievement Hunter";
    public string Author { get; set; } = "";
    public bool IsCustom { get; set; }
}

/// <summary>
/// Auto-discovers both built-in embedded locales (wwwroot/locales/*.json) and
/// user/contributor drop-in locales (%LocalAppData%/XboxAchievementHunter/locales/*.json).
/// </summary>
public sealed class LocaleService
{
    private const string EmbeddedPrefix = "wwwroot.locales.";

    private readonly string _builtInDir;
    private readonly string _customDir;
    private readonly string _prefPath;

    public LocaleService(string appDataDir, string uiAssetsDir)
    {
        _builtInDir = Path.Combine(uiAssetsDir, "locales");
        _customDir = Path.Combine(appDataDir, "locales");
        _prefPath = Path.Combine(appDataDir, "lang.txt");

        Directory.CreateDirectory(_builtInDir);
        Directory.CreateDirectory(_customDir);
    }

    public string CustomLocalesDir => _customDir;

    public void ExtractBuiltInLocales()
    {
        Directory.CreateDirectory(_builtInDir);
        var asm = Assembly.GetExecutingAssembly();
        foreach (var resName in asm.GetManifestResourceNames())
        {
            if (!resName.StartsWith(EmbeddedPrefix, StringComparison.OrdinalIgnoreCase) ||
                !resName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                continue;

            var fileName = resName.Substring(EmbeddedPrefix.Length);
            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null) continue;
            var target = Path.Combine(_builtInDir, fileName);
            using var fs = File.Create(target);
            stream.CopyTo(fs);
        }
    }

    public string GetSavedLocaleCode()
    {
        try
        {
            if (File.Exists(_prefPath))
            {
                var saved = File.ReadAllText(_prefPath).Trim();
                if (!string.IsNullOrWhiteSpace(saved))
                    return saved;
            }
        }
        catch { }
        return "zh-CN";
    }

    public void SaveLocaleCode(string code)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_prefPath)!);
            File.WriteAllText(_prefPath, string.IsNullOrWhiteSpace(code) ? "zh-CN" : code.Trim());
        }
        catch { }
    }

    public List<LocaleDescriptor> ListAvailableLocales()
    {
        var map = new Dictionary<string, LocaleDescriptor>(StringComparer.OrdinalIgnoreCase);

        ScanFolder(_builtInDir, isCustom: false, map);
        ScanFolder(_customDir, isCustom: true, map);

        return map.Values
            .OrderBy(l => l.Code.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ? 0
                        : l.Code.Equals("en", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(l => l.EnglishName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Dictionary<string, object?> LoadLocaleStrings(string code)
    {
        var safeCode = SanitizeCode(code);
        var customPath = Path.Combine(_customDir, $"{safeCode}.json");
        var builtInPath = Path.Combine(_builtInDir, $"{safeCode}.json");

        string? path = File.Exists(customPath) ? customPath
                     : File.Exists(builtInPath) ? builtInPath
                     : null;

        if (path == null)
        {
            path = FindFileByCode(_customDir, safeCode) ?? FindFileByCode(_builtInDir, safeCode);
        }

        if (path == null) return new Dictionary<string, object?>();

        try
        {
            var raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    dict[prop.Name] = prop.Value.GetString();
                }
                else if (prop.Name == "_meta" && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    dict[prop.Name] = JsonSerializer.Deserialize<Dictionary<string, string>>(prop.Value.GetRawText());
                }
            }
            return dict;
        }
        catch
        {
            return new Dictionary<string, object?>();
        }
    }

    public void OpenCustomLocalesFolder()
    {
        Directory.CreateDirectory(_customDir);

        var readmePath = Path.Combine(_customDir, "HOW_TO_ADD_LANGUAGE.txt");
        if (!File.Exists(readmePath))
        {
            try
            {
                File.WriteAllText(readmePath,
                    "How to add a custom language pack to Xbox Achievement Hunter:\n" +
                    "1. Copy en.json (or zh-CN.json) from wwwroot/locales/ into this folder.\n" +
                    "2. Rename it to your language code, e.g., ja.json, ko.json, zh-TW.json, de.json, ru.json.\n" +
                    "3. Update the \"_meta\" block (code, nativeName, englishName, appTitle) and translate values.\n" +
                    "4. Restart Xbox Achievement Hunter — your language will appear automatically in Settings!\n");
            }
            catch { }
        }

#if WINDOWS
        Process.Start(new ProcessStartInfo
        {
            FileName = _customDir,
            UseShellExecute = true
        });
#endif
    }

    private static void ScanFolder(string dir, bool isCustom, Dictionary<string, LocaleDescriptor> target)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var raw = File.ReadAllText(file);
                using var doc = JsonDocument.Parse(raw);
                var fallbackCode = Path.GetFileNameWithoutExtension(file);
                var desc = new LocaleDescriptor
                {
                    Code = fallbackCode,
                    NativeName = fallbackCode,
                    EnglishName = fallbackCode,
                    IsCustom = isCustom
                };

                if (doc.RootElement.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    if (meta.TryGetProperty("code", out var c) && !string.IsNullOrWhiteSpace(c.GetString()))
                        desc.Code = c.GetString()!.Trim();
                    if (meta.TryGetProperty("nativeName", out var nn) && !string.IsNullOrWhiteSpace(nn.GetString()))
                        desc.NativeName = nn.GetString()!.Trim();
                    if (meta.TryGetProperty("englishName", out var en) && !string.IsNullOrWhiteSpace(en.GetString()))
                        desc.EnglishName = en.GetString()!.Trim();
                    if (meta.TryGetProperty("appTitle", out var at) && !string.IsNullOrWhiteSpace(at.GetString()))
                        desc.AppTitle = at.GetString()!.Trim();
                    if (meta.TryGetProperty("author", out var au) && !string.IsNullOrWhiteSpace(au.GetString()))
                        desc.Author = au.GetString()!.Trim();
                }

                target[desc.Code] = desc;
            }
            catch { }
        }
    }

    private static string? FindFileByCode(string dir, string code)
    {
        if (!Directory.Exists(dir)) return null;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            if (string.Equals(Path.GetFileNameWithoutExtension(file), code, StringComparison.OrdinalIgnoreCase))
                return file;
        }
        return null;
    }

    private static string SanitizeCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "zh-CN";
        var invalid = Path.GetInvalidFileNameChars();
        return new string(code.Trim().Where(c => !invalid.Contains(c) && c != '.' && c != '/' && c != '\\').ToArray());
    }
}
