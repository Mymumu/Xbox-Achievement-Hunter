using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using XboxAchievementHunter.Models;
using XboxAchievementHunter.Services;

namespace XboxAchievementHunter;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly AppController _controller;
    private readonly LocaleService _localeService;
    private readonly string _appDataDir;
    private readonly string _webViewDataDir;
    private readonly string _uiAssetsDir;
    private readonly string _themePrefPath;
    private bool _isDarkTheme = true;

    public MainWindow()
    {
        InitializeComponent();

        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "XboxAchievementHunter");
        _webViewDataDir = Path.Combine(_appDataDir, "WebView2");
        _uiAssetsDir = Path.Combine(_appDataDir, "ui");
        _themePrefPath = Path.Combine(_appDataDir, "theme.txt");

        _localeService = new LocaleService(_appDataDir, _uiAssetsDir);
        _isDarkTheme = LoadIsDarkPreference();
        ApplyNativeTheme(_isDarkTheme);

        _controller = new AppController(
            _appDataDir,
            _uiAssetsDir,
            ShowInteractiveLoginAsync,
            OpenStoreInPrivateAuthWindow,
            EmitEventToUi,
            new PlatformHostOptions
            {
                Platform = "windows",
                SupportsLocalGames = true,
                OpenExternalUrl = OpenExternalUrl,
                RevealOrShareFile = RevealFileInExplorer,
                OpenFolder = OpenFolderInExplorer
            });
        Loaded += OnLoaded;
    }

    private static void RevealFileInExplorer(string fullPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{fullPath}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static void OpenFolderInExplorer(string folderPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = folderPath,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private bool LoadIsDarkPreference()
    {
        try
        {
            if (File.Exists(_themePrefPath))
            {
                var val = File.ReadAllText(_themePrefPath).Trim();
                return !string.Equals(val, "light", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return true;
    }

    private void ApplyNativeTheme(bool isDark)
    {
        _isDarkTheme = isDark;
        WindowThemeHelper.ApplyTitleBarTheme(this, isDark);
        var bgHex = isDark ? "#0B100E" : "#F3F6F4";
        var conv = new System.Windows.Media.BrushConverter();
        var brush = (System.Windows.Media.Brush)conv.ConvertFromString(bgHex)!;
        Background = brush;
        RootGrid.Background = brush;
        SplashOverlay.Background = brush;
        SplashIconRing.Background = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#14231B" : "#E6F4EC")!;
        SplashIconRing.BorderBrush = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#24543B" : "#A7DFBE")!;
        SplashTitle.Foreground = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#E6F4EC" : "#111F17")!;
        SplashSubtitle.Foreground = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#6C8779" : "#5D7869")!;
        SplashProgress.Background = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#1B2A22" : "#DCE7E0")!;
        SplashStatus.Foreground = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#7D9689" : "#567062")!;
        WebView.DefaultBackgroundColor = isDark
            ? System.Drawing.Color.FromArgb(255, 11, 16, 14)
            : System.Drawing.Color.FromArgb(255, 243, 246, 244);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            SplashStatus.Text = "正在准备本地界面资源...";
            ExtractEmbeddedUiAssets();

            SplashStatus.Text = "正在初始化 WebView2...";
            Directory.CreateDirectory(_webViewDataDir);
            CoreWebView2Environment env;
            try
            {
                env = await CoreWebView2Environment.CreateAsync(null, _webViewDataDir);
                await WebView.EnsureCoreWebView2Async(env);
            }
            catch (Exception wvEx) when (
                wvEx.HResult == unchecked((int)0x800700AA) ||
                wvEx.Message.Contains("0x800700AA", StringComparison.OrdinalIgnoreCase) ||
                wvEx.Message.Contains("in use", StringComparison.OrdinalIgnoreCase))
            {
                // Fallback if a previous instance or orphaned WebView2 process still holds a file lock
                var fallbackDir = Path.Combine(_appDataDir, $"WebView2_s{Environment.ProcessId}");
                Directory.CreateDirectory(fallbackDir);
                env = await CoreWebView2Environment.CreateAsync(null, fallbackDir);
                await WebView.EnsureCoreWebView2Async(env);
            }

            var core = WebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            core.SetVirtualHostNameToFolderMapping(
                "app.local",
                _uiAssetsDir,
                CoreWebView2HostResourceAccessKind.Allow);

            core.WebMessageReceived += OnWebMessageReceived;
            core.NewWindowRequested += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Uri))
                {
                    args.Handled = true;
                    OpenExternalUrl(args.Uri);
                }
            };
            core.NavigationCompleted += (_, _) =>
            {
                WebView.Visibility = Visibility.Visible;
                SplashOverlay.Visibility = Visibility.Collapsed;
            };

            core.Navigate("https://app.local/index.html");
        }
        catch (Exception ex)
        {
            SplashStatus.Text = $"启动失败: {ex.Message}";
            MessageBox.Show(
                $"无法启动 WebView2 界面组件，请确认系统已安装 Microsoft Edge WebView2 Runtime。\n\n详细信息: {ex.Message}",
                "Xbox 成就猎人 - 启动错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ExtractEmbeddedUiAssets()
    {
        Directory.CreateDirectory(_uiAssetsDir);
        var assembly = Assembly.GetExecutingAssembly();
        var map = new (string resourceName, string fileName)[]
        {
            ("wwwroot.index.html", "index.html"),
            ("wwwroot.styles.css", "styles.css"),
            ("wwwroot.i18n.js", "i18n.js"),
            ("wwwroot.app.js", "app.js"),
            ("wwwroot.app-icon.png", "app-icon.png"),
        };

        foreach (var (res, file) in map)
        {
            using var stream = assembly.GetManifestResourceStream(res);
            if (stream == null) continue;
            var target = Path.Combine(_uiAssetsDir, file);
            using var fs = File.Create(target);
            stream.CopyTo(fs);
        }

        _localeService.ExtractBuiltInLocales();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // IMPORTANT: Return from WebMessageReceived immediately before doing async/UI work
        // so WebView2's COM STA message pump never deadlocks when opening LoginWindow!
        var raw = e.WebMessageAsJson;
        _ = Task.Run(() => ProcessWebMessageAsync(raw));
    }

    private async Task ProcessWebMessageAsync(string raw)
    {
        string? requestId = null;
        try
        {
            var request = JsonSerializer.Deserialize<BridgeRequest>(raw, JsonOptions);
            if (request == null || string.IsNullOrWhiteSpace(request.Action))
                return;

            requestId = request.Id;
            object? data;
            if (string.Equals(request.Action, "setTheme", StringComparison.OrdinalIgnoreCase))
            {
                string theme = request.Payload.HasValue && request.Payload.Value.TryGetProperty("theme", out var tEl)
                    ? tEl.GetString() ?? "dark"
                    : "dark";
                bool isDark = !string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
                try
                {
                    Directory.CreateDirectory(_appDataDir);
                    File.WriteAllText(_themePrefPath, isDark ? "dark" : "light");
                }
                catch { }
                _ = Dispatcher.BeginInvoke(() => ApplyNativeTheme(isDark));
                data = new { theme = isDark ? "dark" : "light" };
            }
            else if (string.Equals(request.Action, "listLocales", StringComparison.OrdinalIgnoreCase))
            {
                data = new
                {
                    activeCode = _localeService.GetSavedLocaleCode(),
                    customDir = _localeService.CustomLocalesDir,
                    locales = _localeService.ListAvailableLocales()
                };
            }
            else if (string.Equals(request.Action, "getLocale", StringComparison.OrdinalIgnoreCase))
            {
                string code = request.Payload.HasValue && request.Payload.Value.TryGetProperty("code", out var cEl)
                    ? cEl.GetString() ?? "zh-CN"
                    : "zh-CN";
                data = new { code, strings = _localeService.LoadLocaleStrings(code) };
            }
            else if (string.Equals(request.Action, "setLocale", StringComparison.OrdinalIgnoreCase))
            {
                string code = request.Payload.HasValue && request.Payload.Value.TryGetProperty("code", out var cEl)
                    ? cEl.GetString() ?? "zh-CN"
                    : "zh-CN";
                string? appTitle = request.Payload.HasValue && request.Payload.Value.TryGetProperty("appTitle", out var atEl)
                    ? atEl.GetString()
                    : null;
                _localeService.SaveLocaleCode(code);
                if (!string.IsNullOrWhiteSpace(appTitle))
                {
                    _ = Dispatcher.BeginInvoke(() => Title = appTitle);
                }
                data = new { code };
            }
            else if (string.Equals(request.Action, "openLocalesFolder", StringComparison.OrdinalIgnoreCase))
            {
                _localeService.OpenCustomLocalesFolder();
                data = new { ok = true };
            }
            else
            {
                data = await _controller.HandleRequestAsync(request.Action, request.Payload);
            }
            SendMessage(new BridgeResponse
            {
                Type = "response",
                Id = requestId,
                Ok = true,
                Data = data
            });
        }
        catch (Exception ex)
        {
            SendMessage(new BridgeResponse
            {
                Type = "response",
                Id = requestId,
                Ok = false,
                Error = ex.Message
            });
        }
    }

    private void EmitEventToUi(string eventName, object? payload)
    {
        SendMessage(new BridgeResponse
        {
            Type = "event",
            Event = eventName,
            Ok = true,
            Data = payload
        });
    }

    private void SendMessage(BridgeResponse message)
    {
        var json = JsonSerializer.Serialize(message, JsonOptions);
        if (Dispatcher.CheckAccess())
        {
            WebView.CoreWebView2?.PostWebMessageAsJson(json);
        }
        else
        {
            Dispatcher.BeginInvoke(() => WebView.CoreWebView2?.PostWebMessageAsJson(json));
        }
    }

    private Task<(bool Success, string? Code, string? Error)> ShowInteractiveLoginAsync(string authorizeUrl)
    {
        var tcs = new TaskCompletionSource<(bool, string?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.BeginInvoke(() =>
        {
            var loginWin = new LoginWindow(authorizeUrl, Path.Combine(_webViewDataDir, "Login"))
            {
                Owner = this
            };
            loginWin.Closed += (_, _) =>
            {
                tcs.TrySetResult((loginWin.LoginSucceeded, loginWin.AuthorizationCode, loginWin.ErrorMessage));
            };
            loginWin.Show();
            loginWin.Activate();
        });
        return tcs.Task;
    }

    private Action OpenStoreInPrivateAuthWindow(string verificationUrl, string userCode, string? accountLabel, Action onUserCancelled)
    {
        StoreAuthWindow? win = null;
        Dispatcher.Invoke(() =>
        {
            win = new StoreAuthWindow(verificationUrl, userCode, accountLabel, onUserCancelled)
            {
                Owner = this
            };
            win.Show();
            win.Activate();
        });

        return () =>
        {
            try { win?.CloseFromHost(); } catch { }
        };
    }

    internal static void OpenExternalUrl(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp ||
                 uri.Scheme == Uri.UriSchemeHttps ||
                 string.Equals(uri.Scheme, "ms-windows-store", StringComparison.OrdinalIgnoreCase)))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }
}
