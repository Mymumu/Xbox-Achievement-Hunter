using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XboxAchievementHunter.Models;

namespace XboxAchievementHunter.Services;

/// <summary>
/// Persists user translation engine preferences (free_auto / deepl / openai_compat)
/// encrypted via Windows DPAPI so optional API keys never sit in plaintext on disk.
/// </summary>
public sealed class TranslatorConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _configPath;
    private readonly object _lock = new();
    private TranslatorConfig _config;

    public TranslatorConfigService(string appDataDir)
    {
        Directory.CreateDirectory(appDataDir);
        _configPath = Path.Combine(appDataDir, "translator_config.dat");
        _config = Load();
    }

    public TranslatorConfig GetConfig()
    {
        lock (_lock)
        {
            return new TranslatorConfig
            {
                Provider = _config.Provider,
                ApiKey = _config.ApiKey,
                BaseUrl = _config.BaseUrl,
                Model = _config.Model,
                TargetLang = _config.TargetLang
            };
        }
    }

    public TranslatorConfigDto GetPublicDto()
    {
        lock (_lock)
        {
            string key = _config.ApiKey ?? "";
            string preview = "";
            if (key.Length >= 8)
                preview = key.Substring(0, 4) + "••••" + key.Substring(key.Length - 4);
            else if (key.Length > 0)
                preview = "••••";

            return new TranslatorConfigDto
            {
                Provider = string.IsNullOrWhiteSpace(_config.Provider) ? "free_auto" : _config.Provider,
                HasApiKey = !string.IsNullOrWhiteSpace(key),
                ApiKeyPreview = preview,
                BaseUrl = string.IsNullOrWhiteSpace(_config.BaseUrl) ? "https://api.openai.com/v1" : _config.BaseUrl,
                Model = string.IsNullOrWhiteSpace(_config.Model) ? "gpt-4o-mini" : _config.Model,
                TargetLang = string.IsNullOrWhiteSpace(_config.TargetLang) ? "zh-CN" : _config.TargetLang
            };
        }
    }

    public TranslatorConfigDto SaveConfig(string provider, string? newApiKey, bool clearApiKey, string? baseUrl, string? model, string? targetLang)
    {
        lock (_lock)
        {
            _config.Provider = provider switch
            {
                "deepl" => "deepl",
                "openai_compat" => "openai_compat",
                _ => "free_auto"
            };

            if (clearApiKey)
            {
                _config.ApiKey = "";
            }
            else if (!string.IsNullOrWhiteSpace(newApiKey))
            {
                _config.ApiKey = newApiKey.Trim();
            }

            if (!string.IsNullOrWhiteSpace(baseUrl))
                _config.BaseUrl = baseUrl.Trim().TrimEnd('/');

            if (!string.IsNullOrWhiteSpace(model))
                _config.Model = model.Trim();

            if (!string.IsNullOrWhiteSpace(targetLang))
                _config.TargetLang = targetLang.Trim();

            PersistUnlocked(_config);
            return GetPublicDto();
        }
    }

    private TranslatorConfig Load()
    {
        try
        {
            if (!File.Exists(_configPath)) return new TranslatorConfig();
            var encrypted = File.ReadAllBytes(_configPath);
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(plain);
            return JsonSerializer.Deserialize<TranslatorConfig>(json, JsonOptions) ?? new TranslatorConfig();
        }
        catch
        {
            return new TranslatorConfig();
        }
    }

    private void PersistUnlocked(TranslatorConfig cfg)
    {
        try
        {
            var json = JsonSerializer.Serialize(cfg, JsonOptions);
            var plain = Encoding.UTF8.GetBytes(json);
            var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            var tmp = _configPath + ".tmp";
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, _configPath, overwrite: true);
        }
        catch { }
    }
}
