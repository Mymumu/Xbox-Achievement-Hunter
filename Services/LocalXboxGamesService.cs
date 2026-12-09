#if WINDOWS
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using Microsoft.Win32;
using XboxAchievementHunter.Models;

namespace XboxAchievementHunter.Services;

/// <summary>
/// Discovers locally installed Xbox PC / Microsoft Store games by combining:
/// 1. Windows GamingServices PackageRepository registry entries
/// 2. CurrentUser AppModel Repository package registrations
/// 3. Fixed drives' \XboxGames\ directories (MicrosoftGame.config & AppxManifest.xml)
/// Launches games cleanly via official shell:AppsFolder\{PackageFamilyName}!{AppId}.
/// </summary>
public sealed class LocalXboxGamesService
{
    private readonly string _localIconsDir;

    public LocalXboxGamesService(string uiAssetsDir)
    {
        _localIconsDir = Path.Combine(uiAssetsDir, "local-icons");
    }

    public List<LocalInstalledGameDto> ScanInstalledGames()
    {
        Directory.CreateDirectory(_localIconsDir);

        // Map IdentityName -> (PackageFullName, PackageFamilyName, RootFolder)
        var packageByIdentity = new Dictionary<string, PackageRegistration>(StringComparer.OrdinalIgnoreCase);
        var packageByFullName = new Dictionary<string, PackageRegistration>(StringComparer.OrdinalIgnoreCase);

        CollectFromGamingServicesRegistry(packageByIdentity, packageByFullName);
        CollectFromAppModelRegistry(packageByIdentity, packageByFullName);

        var discovered = new Dictionary<string, LocalInstalledGameDto>(StringComparer.OrdinalIgnoreCase);

        // 1. Inspect every registered GamingServices / Xbox package root
        foreach (var reg in packageByFullName.Values)
        {
            TryAddGameFromFolder(reg.RootFolder, reg, discovered);
        }

        // 2. Also scan <Drive>:\XboxGames\* directly (gives cleaner user-facing install paths & catches any unpacked GDK titles)
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
            var xboxGamesDir = Path.Combine(drive.RootDirectory.FullName, "XboxGames");
            if (!Directory.Exists(xboxGamesDir)) continue;

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(xboxGamesDir);
            }
            catch
            {
                continue;
            }

            foreach (var gameDir in subDirs)
            {
                var contentDir = Path.Combine(gameDir, "Content");
                var targetDir = Directory.Exists(contentDir) ? contentDir : gameDir;
                TryAddGameFromFolder(targetDir, null, discovered, packageByIdentity, friendlyFolderPath: gameDir);
            }
        }

        var list = discovered.Values
            .OrderBy(g => g.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // Quickly calculate approximate disk space per installed game in parallel (best-effort)
        Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = 4 }, g =>
        {
            g.SizeOnDiskBytes = EstimateDirectorySizeSafe(g.InstallPath);
        });

        return list;
    }

    public static async Task UninstallGameAsync(string packageFullName)
    {
        if (string.IsNullOrWhiteSpace(packageFullName))
        {
            Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true });
            return;
        }

        // Sanitize package full name strictly (only alphanumeric, dots, underscores, hyphens)
        if (!System.Text.RegularExpressions.Regex.IsMatch(packageFullName, @"^[A-Za-z0-9._\-]+$"))
            throw new InvalidOperationException("无效的应用包名。");

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"Remove-AppxPackage -Package '{packageFullName}' -ErrorAction Stop\"",
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动系统卸载进程。");
        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
        {
            // Fallback to opening Windows Apps & Features if Remove-AppxPackage was blocked
            Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true });
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                ? "系统卸载未完成，已为你打开 Windows 应用设置页。"
                : $"卸载失败（已打开系统设置页）: {stderr.Trim()}");
        }
    }

    private static long EstimateDirectorySizeSafe(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return 0;
        long total = 0;
        int fileCount = 0;
        var stack = new Stack<string>();
        stack.Push(path);
        try
        {
            while (stack.Count > 0 && fileCount < 25000)
            {
                var current = stack.Pop();
                try
                {
                    foreach (var fi in new DirectoryInfo(current).EnumerateFiles())
                    {
                        total += fi.Length;
                        fileCount++;
                        if (fileCount >= 25000) break;
                    }
                    foreach (var sub in Directory.EnumerateDirectories(current))
                    {
                        stack.Push(sub);
                    }
                }
                catch { }
            }
        }
        catch { }
        return total;
    }

    public static void LaunchGame(string launchAumid, string? fallbackExePath = null)
    {
        if (!string.IsNullOrWhiteSpace(launchAumid))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{launchAumid}",
                UseShellExecute = true
            });
            return;
        }

        if (!string.IsNullOrWhiteSpace(fallbackExePath) && File.Exists(fallbackExePath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fallbackExePath,
                WorkingDirectory = Path.GetDirectoryName(fallbackExePath) ?? "",
                UseShellExecute = true
            });
            return;
        }

        throw new InvalidOperationException("未找到该游戏的有效启动入口 (AppUserModelID)。");
    }

    public static void OpenInstallFolder(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            throw new InvalidOperationException("未找到该游戏的安装路径。");

        var clean = CleanWin32Path(installPath);
        if (!Directory.Exists(clean))
            throw new InvalidOperationException($"目录不存在: {clean}");

        Process.Start(new ProcessStartInfo
        {
            FileName = clean,
            UseShellExecute = true
        });
    }

    private void TryAddGameFromFolder(
        string folderPath,
        PackageRegistration? knownReg,
        Dictionary<string, LocalInstalledGameDto> discovered,
        Dictionary<string, PackageRegistration>? regLookup = null,
        string? friendlyFolderPath = null)
    {
        var cleanFolder = CleanWin32Path(folderPath);
        if (string.IsNullOrWhiteSpace(cleanFolder) || !Directory.Exists(cleanFolder))
            return;

        var gameConfigPath = Path.Combine(cleanFolder, "MicrosoftGame.config");
        var appxManifestPath = Path.Combine(cleanFolder, "AppxManifest.xml");

        bool hasGameConfig = File.Exists(gameConfigPath);
        bool hasAppxManifest = File.Exists(appxManifestPath);

        if (!hasGameConfig && !hasAppxManifest)
            return;

        string? identityName = null;
        string? displayName = null;
        string? publisherName = null;
        string? titleIdDecimal = null;
        string? titleIdHex = null;
        string? storeId = null;
        string? appId = null;
        string? exeName = null;
        var candidateLogos = new List<string>();
        bool isXboxTitle = hasGameConfig;

        if (hasGameConfig)
        {
            try
            {
                var doc = XDocument.Load(gameConfigPath);
                var root = doc.Root;
                if (root != null)
                {
                    var idEl = root.Element("Identity");
                    identityName = idEl?.Attribute("Name")?.Value;

                    var visuals = root.Element("ShellVisuals");
                    if (visuals != null)
                    {
                        displayName = visuals.Attribute("DefaultDisplayName")?.Value;
                        publisherName = visuals.Attribute("PublisherDisplayName")?.Value;
                        AddIfNotEmpty(candidateLogos, visuals.Attribute("Square480x480Logo")?.Value);
                        AddIfNotEmpty(candidateLogos, visuals.Attribute("Square150x150Logo")?.Value);
                        AddIfNotEmpty(candidateLogos, visuals.Attribute("StoreLogo")?.Value);
                        AddIfNotEmpty(candidateLogos, visuals.Attribute("Square44x44Logo")?.Value);
                    }

                    titleIdHex = root.Element("TitleId")?.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(titleIdHex) &&
                        uint.TryParse(titleIdHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint tidNum))
                    {
                        titleIdDecimal = tidNum.ToString(CultureInfo.InvariantCulture);
                    }

                    storeId = root.Element("StoreId")?.Value?.Trim();

                    var execEl = root.Element("ExecutableList")?.Elements("Executable").FirstOrDefault();
                    if (execEl != null)
                    {
                        appId = execEl.Attribute("Id")?.Value;
                        exeName = execEl.Attribute("Name")?.Value;
                    }
                }
            }
            catch
            {
                // Continue with AppxManifest fallback
            }
        }

        if (hasAppxManifest)
        {
            try
            {
                var doc = XDocument.Load(appxManifestPath);
                var root = doc.Root;
                if (root != null)
                {
                    var ns = root.Name.Namespace;
                    identityName ??= root.Element(ns + "Identity")?.Attribute("Name")?.Value;

                    var props = root.Element(ns + "Properties");
                    if (props != null)
                    {
                        if (string.IsNullOrWhiteSpace(displayName) || displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                            displayName = props.Element(ns + "DisplayName")?.Value ?? displayName;
                        if (string.IsNullOrWhiteSpace(publisherName))
                            publisherName = props.Element(ns + "PublisherDisplayName")?.Value;
                        AddIfNotEmpty(candidateLogos, props.Element(ns + "Logo")?.Value);
                    }

                    var appEl = root.Element(ns + "Applications")?.Elements(ns + "Application").FirstOrDefault();
                    if (appEl != null)
                    {
                        // AppxManifest Application Id is authoritative for shell:AppsFolder
                        var manifestAppId = appEl.Attribute("Id")?.Value;
                        if (!string.IsNullOrWhiteSpace(manifestAppId))
                            appId = manifestAppId;

                        var visualEl = appEl.Elements().FirstOrDefault(e => e.Name.LocalName == "VisualElements");
                        if (visualEl != null)
                        {
                            var vName = visualEl.Attribute("DisplayName")?.Value;
                            if (!string.IsNullOrWhiteSpace(vName) && !vName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) &&
                                (string.IsNullOrWhiteSpace(displayName) || displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)))
                            {
                                displayName = vName;
                            }
                            AddIfNotEmpty(candidateLogos, visualEl.Attribute("Square150x150Logo")?.Value);
                            AddIfNotEmpty(candidateLogos, visualEl.Attribute("Square44x44Logo")?.Value);
                        }

                        // Check for ms-xbl-{hexTitleId} protocol extension (marks Xbox Live UWP games too!)
                        foreach (var proto in appEl.Descendants().Where(e => e.Name.LocalName == "Protocol"))
                        {
                            var pname = proto.Attribute("Name")?.Value ?? "";
                            if (pname.StartsWith("ms-xbl-", StringComparison.OrdinalIgnoreCase))
                            {
                                isXboxTitle = true;
                                if (string.IsNullOrWhiteSpace(titleIdDecimal))
                                {
                                    var hexPart = pname["ms-xbl-".Length..].Trim();
                                    if (uint.TryParse(hexPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint tid))
                                    {
                                        titleIdHex = hexPart;
                                        titleIdDecimal = tid.ToString(CultureInfo.InvariantCulture);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed manifest
            }
        }

        if (!isXboxTitle)
            return;

        // Skip system/companion apps (Xbox app itself, GamingServices, etc.)
        if (!string.IsNullOrWhiteSpace(identityName) &&
            (identityName.Equals("Microsoft.GamingApp", StringComparison.OrdinalIgnoreCase) ||
             identityName.Equals("Microsoft.GamingServices", StringComparison.OrdinalIgnoreCase) ||
             identityName.Equals("Microsoft.XboxGamingOverlay", StringComparison.OrdinalIgnoreCase) ||
             identityName.Equals("Microsoft.XboxIdentityProvider", StringComparison.OrdinalIgnoreCase) ||
             identityName.Equals("Microsoft.XboxApp", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var reg = knownReg;
        if (reg == null && regLookup != null && !string.IsNullOrWhiteSpace(identityName))
        {
            regLookup.TryGetValue(identityName, out reg);
        }

        string pfn = reg?.PackageFamilyName ?? "";
        string pkgFull = reg?.PackageFullName ?? "";
        string aumid = !string.IsNullOrWhiteSpace(pfn) && !string.IsNullOrWhiteSpace(appId)
            ? $"{pfn}!{appId}"
            : "";

        string key = !string.IsNullOrWhiteSpace(pfn)
            ? pfn
            : (!string.IsNullOrWhiteSpace(titleIdDecimal) ? titleIdDecimal : cleanFolder);

        string resolvedDisplayName = displayName ?? "";
        if (string.IsNullOrWhiteSpace(resolvedDisplayName) || resolvedDisplayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
        {
            resolvedDisplayName = Path.GetFileName(friendlyFolderPath ?? cleanFolder);
        }

        string installPath = friendlyFolderPath ?? cleanFolder;
        string driveLetter = Path.GetPathRoot(installPath)?.TrimEnd('\\') ?? "";
        string localIconUrl = CopyLocalLogoIfAvailable(cleanFolder, candidateLogos, key);
        string? exeFullPath = !string.IsNullOrWhiteSpace(exeName) ? Path.Combine(cleanFolder, exeName) : null;

        if (discovered.TryGetValue(key, out var existing))
        {
            // Prefer the cleaner XboxGames folder path when merging duplicate detections
            if (!string.IsNullOrWhiteSpace(friendlyFolderPath))
            {
                existing.InstallPath = friendlyFolderPath;
                existing.DriveLetter = driveLetter;
            }
            if (string.IsNullOrWhiteSpace(existing.PackageFullName) && !string.IsNullOrWhiteSpace(pkgFull))
                existing.PackageFullName = pkgFull;
            if (string.IsNullOrWhiteSpace(existing.LaunchAumid) && !string.IsNullOrWhiteSpace(aumid))
                existing.LaunchAumid = aumid;
            if (string.IsNullOrWhiteSpace(existing.TitleId) && !string.IsNullOrWhiteSpace(titleIdDecimal))
                existing.TitleId = titleIdDecimal;
            if (string.IsNullOrWhiteSpace(existing.LocalIconUrl) && !string.IsNullOrWhiteSpace(localIconUrl))
                existing.LocalIconUrl = localIconUrl;
            if (string.IsNullOrWhiteSpace(existing.FallbackExePath) && !string.IsNullOrWhiteSpace(exeFullPath))
                existing.FallbackExePath = exeFullPath;
            return;
        }

        discovered[key] = new LocalInstalledGameDto
        {
            Id = key,
            TitleId = titleIdDecimal ?? "",
            TitleIdHex = titleIdHex ?? "",
            PackageFullName = pkgFull,
            PackageFamilyName = pfn,
            LaunchAumid = aumid,
            FallbackExePath = exeFullPath ?? "",
            DisplayName = resolvedDisplayName,
            Publisher = publisherName ?? "",
            StoreId = storeId ?? "",
            InstallPath = installPath,
            DriveLetter = driveLetter,
            LocalIconUrl = localIconUrl
        };
    }

    private string CopyLocalLogoIfAvailable(string contentDir, List<string> relativeLogos, string uniqueKey)
    {
        foreach (var rel in relativeLogos)
        {
            var resolved = ResolveScaledAssetPath(contentDir, rel);
            if (resolved == null) continue;
            try
            {
                var safeName = SanitizeFileName(uniqueKey) + Path.GetExtension(resolved);
                var dest = Path.Combine(_localIconsDir, safeName);
                if (!File.Exists(dest))
                {
                    File.Copy(resolved, dest, overwrite: true);
                }
                return "local-icons/" + Uri.EscapeDataString(safeName);
            }
            catch
            {
                // Try next logo candidate
            }
        }
        return "";
    }

    private static string? ResolveScaledAssetPath(string baseDir, string relativePath)
    {
        var full = Path.Combine(baseDir, relativePath.Replace('/', '\\'));
        if (File.Exists(full)) return full;

        // UWP packages often store scale variants like Logo.scale-200.png
        var dir = Path.GetDirectoryName(full);
        var stem = Path.GetFileNameWithoutExtension(full);
        var ext = Path.GetExtension(full);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

        try
        {
            var match = Directory.EnumerateFiles(dir, $"{stem}.*{ext}")
                .OrderByDescending(f => f.Contains("scale-200", StringComparison.OrdinalIgnoreCase) ? 3 :
                                        f.Contains("scale-150", StringComparison.OrdinalIgnoreCase) ? 2 :
                                        f.Contains("scale-100", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .FirstOrDefault();
            return match;
        }
        catch
        {
            return null;
        }
    }

    private static void CollectFromGamingServicesRegistry(
        Dictionary<string, PackageRegistration> byIdentity,
        Dictionary<string, PackageRegistration> byFullName)
    {
        try
        {
            using var rootKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\GamingServices\PackageRepository\Root");
            if (rootKey == null) return;

            foreach (var groupName in rootKey.GetSubKeyNames())
            {
                using var groupKey = rootKey.OpenSubKey(groupName);
                if (groupKey == null) continue;
                foreach (var subName in groupKey.GetSubKeyNames())
                {
                    using var itemKey = groupKey.OpenSubKey(subName);
                    if (itemKey == null) continue;
                    var pkgFull = itemKey.GetValue("Package") as string;
                    var rootPath = itemKey.GetValue("Root") as string;
                    RegisterPackage(pkgFull, rootPath, byIdentity, byFullName);
                }
            }
        }
        catch
        {
            // Ignore registry permission errors
        }
    }

    private static void CollectFromAppModelRegistry(
        Dictionary<string, PackageRegistration> byIdentity,
        Dictionary<string, PackageRegistration> byFullName)
    {
        try
        {
            using var repoKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (repoKey == null) return;

            foreach (var subName in repoKey.GetSubKeyNames())
            {
                using var pkgKey = repoKey.OpenSubKey(subName);
                if (pkgKey == null) continue;
                var pkgId = pkgKey.GetValue("PackageID") as string ?? subName;
                var rootFolder = pkgKey.GetValue("PackageRootFolder") as string;
                if (string.IsNullOrWhiteSpace(rootFolder)) continue;

                // Filter early to avoid scanning unrelated Windows Inbox UWP apps
                var cleanRoot = CleanWin32Path(rootFolder);
                if (!cleanRoot.Contains("XboxGames", StringComparison.OrdinalIgnoreCase) &&
                    !File.Exists(Path.Combine(cleanRoot, "MicrosoftGame.config")))
                {
                    continue;
                }

                RegisterPackage(pkgId, cleanRoot, byIdentity, byFullName);
            }
        }
        catch
        {
            // Ignore registry errors
        }
    }

    private static void RegisterPackage(
        string? packageFullName,
        string? rootFolder,
        Dictionary<string, PackageRegistration> byIdentity,
        Dictionary<string, PackageRegistration> byFullName)
    {
        if (string.IsNullOrWhiteSpace(packageFullName) || string.IsNullOrWhiteSpace(rootFolder))
            return;

        var parsed = ParsePackageFullName(packageFullName);
        if (parsed == null) return;

        var reg = new PackageRegistration(
            packageFullName,
            parsed.Value.IdentityName,
            parsed.Value.PackageFamilyName,
            CleanWin32Path(rootFolder));

        byFullName.TryAdd(packageFullName, reg);
        byIdentity.TryAdd(reg.IdentityName, reg);
    }

    private static (string IdentityName, string PackageFamilyName)? ParsePackageFullName(string fullName)
    {
        // Format: {IdentityName}_{Version}_{Arch}_{ResourceId}_{PublisherId}
        int firstUnderscore = fullName.IndexOf('_');
        int lastUnderscore = fullName.LastIndexOf('_');
        if (firstUnderscore <= 0 || lastUnderscore <= firstUnderscore)
            return null;

        var identity = fullName[..firstUnderscore];
        var pubId = fullName[(lastUnderscore + 1)..];
        if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(pubId))
            return null;

        return (identity, $"{identity}_{pubId}");
    }

    private static string CleanWin32Path(string path)
    {
        var p = path.Trim();
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal))
            p = p[4..];
        return p.TrimEnd('\\');
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return cleaned.Length > 80 ? cleaned[..80] : cleaned;
    }

    private static void AddIfNotEmpty(List<string> list, string? val)
    {
        if (!string.IsNullOrWhiteSpace(val) && !list.Contains(val, StringComparer.OrdinalIgnoreCase))
            list.Add(val);
    }

    private sealed record PackageRegistration(
        string PackageFullName,
        string IdentityName,
        string PackageFamilyName,
        string RootFolder);
}
#else
using XboxAchievementHunter.Models;

namespace XboxAchievementHunter.Services;

/// <summary>
/// Non-Windows stub: local PC Xbox game scanning/launching is desktop-Windows only.
/// </summary>
public sealed class LocalXboxGamesService
{
    public LocalXboxGamesService(string uiAssetsDir) { }

    public List<LocalInstalledGameDto> ScanInstalledGames() => new();

    public static Task UninstallGameAsync(string packageFullName) =>
        throw new PlatformNotSupportedException("当前平台不支持本地 PC 游戏卸载。");

    public static void LaunchGame(string launchAumid, string? fallbackExePath = null) =>
        throw new PlatformNotSupportedException("当前平台不支持本地 PC 游戏启动。");

    public static void OpenInstallFolder(string installPath) =>
        throw new PlatformNotSupportedException("当前平台不支持打开本地游戏目录。");
}
#endif
