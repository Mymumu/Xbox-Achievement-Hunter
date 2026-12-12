using System.Reflection;
using System.Text;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using Java.Interop;
using XboxAchievementHunter.Models;
using XboxAchievementHunter.Services;
using Path = System.IO.Path;

namespace XboxAchievementHunter.Android;

[Activity(
    Label = "Xbox 成就猎人",
    Icon = "@drawable/app_icon",
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode)]
public sealed class MainActivity : Activity
{
    private const string AppHost = "xah-app.local";
    private const string StartUrl = "https://xah-app.local/index.html";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private string _appDataDir = "";
    private string _uiAssetsDir = "";
    private string _themePrefPath = "";
    private LocaleService? _localeService;
    private AppController? _controller;
    private global::Android.Webkit.WebView? _webView;
    private FrameLayout? _rootLayout;
    private bool _isDarkTheme = true;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var filesRoot = FilesDir?.AbsolutePath ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.Personal);
        _appDataDir = Path.Combine(filesRoot, "XboxAchievementHunter");
        _uiAssetsDir = Path.Combine(_appDataDir, "ui");
        _themePrefPath = Path.Combine(_appDataDir, "theme.txt");

        Directory.CreateDirectory(_appDataDir);
        Directory.CreateDirectory(_uiAssetsDir);
        AppFileContentProvider.SetAllowedRoot(_appDataDir);

        _localeService = new LocaleService(_appDataDir, _uiAssetsDir);
        _isDarkTheme = LoadIsDarkPreference();

        _controller = new AppController(
            _appDataDir,
            _uiAssetsDir,
            ShowInteractiveLoginAsync,
            OpenStoreInPrivateAuthWindow,
            EmitEventToUi,
            new PlatformHostOptions
            {
                Platform = "android",
                SupportsLocalGames = false,
                OpenExternalUrl = OpenExternalUrl,
                RevealOrShareFile = ShareFile,
                OpenFolder = null
            });

        ExtractEmbeddedUiAssets();

        _rootLayout = new FrameLayout(this);
        _rootLayout.SetFitsSystemWindows(true);

        _webView = new global::Android.Webkit.WebView(this);
        var settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.DatabaseEnabled = true;
        settings.AllowFileAccess = false;
        settings.MixedContentMode = MixedContentHandling.CompatibilityMode;
        settings.MediaPlaybackRequiresUserGesture = false;
        settings.UseWideViewPort = true;
        settings.LoadWithOverviewMode = true;
        settings.SetSupportZoom(false);
        settings.BuiltInZoomControls = false;
        settings.TextZoom = 100;

        _webView.AddJavascriptInterface(new AndroidJsBridge(this), "xahAndroidBridge");
        _webView.SetWebViewClient(new LocalAssetWebViewClient(this, _uiAssetsDir));
        _webView.SetWebChromeClient(new WebChromeClient());

        _rootLayout.AddView(_webView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        SetContentView(_rootLayout);
        ApplyNativeTheme(_isDarkTheme);

        _webView.LoadUrl(StartUrl);
    }

#pragma warning disable CA1422
    public override void OnBackPressed()
    {
        if (_webView == null)
        {
            base.OnBackPressed();
            return;
        }

        _webView.EvaluateJavascript(
            "(function(){ return !!(window.__xahHandleHardwareBack && window.__xahHandleHardwareBack()); })()",
            new BackValueCallback(handled =>
            {
                if (!handled)
                {
                    RunOnUiThread(() => base.OnBackPressed());
                }
            }));
    }
#pragma warning restore CA1422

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

#pragma warning disable CA1422
    private void ApplyNativeTheme(bool isDark)
    {
        _isDarkTheme = isDark;
        var bg = isDark ? Color.Rgb(11, 16, 14) : Color.Rgb(243, 246, 244);

        _rootLayout?.SetBackgroundColor(bg);
        _webView?.SetBackgroundColor(bg);

        if (Window != null)
        {
            try
            {
                Window.AddFlags(WindowManagerFlags.DrawsSystemBarBackgrounds);
                Window.SetStatusBarColor(bg);
                Window.SetNavigationBarColor(bg);

                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    var ctrl = Window.InsetsController;
                    if (ctrl != null)
                    {
                        int lightMask = (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars);
                        ctrl.SetSystemBarsAppearance(isDark ? 0 : lightMask, lightMask);
                    }
                }
                else if (OperatingSystem.IsAndroidVersionAtLeast(23) && Window.DecorView != null)
                {
                    var flags = (int)Window.DecorView.SystemUiVisibility;
                    if (isDark)
                        flags &= ~(int)SystemUiFlags.LightStatusBar;
                    else
                        flags |= (int)SystemUiFlags.LightStatusBar;
                    Window.DecorView.SystemUiVisibility = (StatusBarVisibility)flags;
                }
            }
            catch { }
        }
    }
#pragma warning restore CA1422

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

        _localeService?.ExtractBuiltInLocales();
    }

    private static string BuildBridgePolyfillScript() => """
        (() => {
          if (window.chrome && window.chrome.webview) return;
          window.__XAH_PLATFORM = 'android';
          const listeners = new Set();
          window.chrome = window.chrome || {};
          window.chrome.webview = {
            postMessage(payload) {
              const json = typeof payload === 'string' ? payload : JSON.stringify(payload);
              window.xahAndroidBridge.postMessage(json);
            },
            addEventListener(type, fn) {
              if (type === 'message' && typeof fn === 'function') listeners.add(fn);
            },
            removeEventListener(type, fn) {
              if (type === 'message' && typeof fn === 'function') listeners.delete(fn);
            }
          };
          window.__xahReceiveBase64 = function(b64) {
            try {
              const bin = atob(b64);
              const bytes = new Uint8Array(bin.length);
              for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
              const msg = JSON.parse(new TextDecoder('utf-8').decode(bytes));
              const evt = { data: msg };
              listeners.forEach((fn) => {
                try { fn(evt); } catch (e) { console.error(e); }
              });
            } catch (e) {
              console.error('xahAndroidBridge decode error', e);
            }
          };
        })();
        """;

    private void OnScriptMessageReceived(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        _ = Task.Run(() => ProcessWebMessageAsync(rawJson));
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
                RunOnUiThread(() => ApplyNativeTheme(isDark));
                data = new { theme = isDark ? "dark" : "light" };
            }
            else if (string.Equals(request.Action, "listLocales", StringComparison.OrdinalIgnoreCase))
            {
                data = new
                {
                    activeCode = _localeService!.GetSavedLocaleCode(),
                    customDir = _localeService.CustomLocalesDir,
                    locales = _localeService.ListAvailableLocales()
                };
            }
            else if (string.Equals(request.Action, "getLocale", StringComparison.OrdinalIgnoreCase))
            {
                string code = request.Payload.HasValue && request.Payload.Value.TryGetProperty("code", out var cEl)
                    ? cEl.GetString() ?? "zh-CN"
                    : "zh-CN";
                data = new { code, strings = _localeService!.LoadLocaleStrings(code) };
            }
            else if (string.Equals(request.Action, "setLocale", StringComparison.OrdinalIgnoreCase))
            {
                string code = request.Payload.HasValue && request.Payload.Value.TryGetProperty("code", out var cEl)
                    ? cEl.GetString() ?? "zh-CN"
                    : "zh-CN";
                _localeService!.SaveLocaleCode(code);
                data = new { code };
            }
            else if (string.Equals(request.Action, "openLocalesFolder", StringComparison.OrdinalIgnoreCase))
            {
                data = new { ok = false };
            }
            else
            {
                data = await _controller!.HandleRequestAsync(request.Action, request.Payload);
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
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        var js = $"window.__xahReceiveBase64 && window.__xahReceiveBase64('{b64}');";
        RunOnUiThread(() => _webView?.EvaluateJavascript(js, null));
    }

    private Task<(bool Success, string? Code, string? Error)> ShowInteractiveLoginAsync(string authorizeUrl)
    {
        var tcs = new TaskCompletionSource<(bool, string?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            var dlg = new XboxLoginDialog(this, authorizeUrl, (ok, code, err) => tcs.TrySetResult((ok, code, err)));
            dlg.Show();
        });
        return tcs.Task;
    }

    private Action OpenStoreInPrivateAuthWindow(
        string verificationUrl,
        string userCode,
        string? accountLabel,
        Action onUserCancelled)
    {
        StoreAuthDialog? dlg = null;
        var ready = new ManualResetEventSlim(false);
        RunOnUiThread(() =>
        {
            try
            {
                dlg = new StoreAuthDialog(this, verificationUrl, userCode, accountLabel, onUserCancelled);
                dlg.Show();
            }
            finally
            {
                ready.Set();
            }
        });
        ready.Wait(TimeSpan.FromSeconds(5));

        return () => RunOnUiThread(() =>
        {
            try { dlg?.CloseFromHost(); } catch { }
        });
    }

    private void OpenExternalUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;

        RunOnUiThread(() =>
        {
            try
            {
                var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(uri.AbsoluteUri));
                intent.AddFlags(ActivityFlags.NewTask);
                StartActivity(intent);
            }
            catch { }
        });
    }

    private void ShareFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        RunOnUiThread(() =>
        {
            try
            {
                var shareUri = AppFileContentProvider.BuildShareUri(filePath);
                if (shareUri == null) return;

                var ext = Path.GetExtension(filePath).ToLowerInvariant();
                var mime = ext switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".csv" => "text/csv",
                    ".md" => "text/markdown",
                    _ => "*/*"
                };

                var intent = new Intent(Intent.ActionSend);
                intent.SetType(mime);
                intent.PutExtra(Intent.ExtraStream, shareUri);
                intent.AddFlags(ActivityFlags.GrantReadUriPermission);
                StartActivity(Intent.CreateChooser(intent, "分享 / 保存文件"));
            }
            catch { }
        });
    }

    private sealed class AndroidJsBridge : Java.Lang.Object
    {
        private readonly WeakReference<MainActivity> _owner;

        public AndroidJsBridge(MainActivity owner)
        {
            _owner = new WeakReference<MainActivity>(owner);
        }

        [JavascriptInterface]
        [Export("postMessage")]
        public void PostMessage(string? json)
        {
            if (_owner.TryGetTarget(out var act) && !string.IsNullOrWhiteSpace(json))
            {
                act.OnScriptMessageReceived(json);
            }
        }
    }

    private sealed class BackValueCallback : Java.Lang.Object, IValueCallback
    {
        private readonly Action<bool> _callback;

        public BackValueCallback(Action<bool> callback) => _callback = callback;

        public void OnReceiveValue(Java.Lang.Object? value)
        {
            var raw = value?.ToString()?.Trim() ?? "";
            _callback(string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase));
        }
    }

    private sealed class LocalAssetWebViewClient : WebViewClient
    {
        private readonly MainActivity _owner;
        private readonly string _uiAssetsDir;

        public LocalAssetWebViewClient(MainActivity owner, string uiAssetsDir)
        {
            _owner = owner;
            _uiAssetsDir = Path.GetFullPath(uiAssetsDir);
        }

        public override WebResourceResponse? ShouldInterceptRequest(
            global::Android.Webkit.WebView? view,
            IWebResourceRequest? request)
        {
            var uri = request?.Url;
            if (uri == null || !string.Equals(uri.Host, AppHost, StringComparison.OrdinalIgnoreCase))
                return base.ShouldInterceptRequest(view, request);

            try
            {
                var rawPath = (uri.Path ?? "/index.html").TrimStart('/');
                if (string.IsNullOrWhiteSpace(rawPath)) rawPath = "index.html";
                var decoded = Uri.UnescapeDataString(rawPath).Replace('\\', '/');
                var fullPath = Path.GetFullPath(Path.Combine(_uiAssetsDir, decoded));

                if (!fullPath.StartsWith(_uiAssetsDir, StringComparison.Ordinal) || !File.Exists(fullPath))
                {
                    return new WebResourceResponse(
                        "text/plain",
                        "utf-8",
                        404,
                        "Not Found",
                        new Dictionary<string, string>(),
                        new MemoryStream(Array.Empty<byte>()));
                }

                var headers = new Dictionary<string, string>
                {
                    ["Cache-Control"] = "no-cache"
                };

                if (string.Equals(decoded, "index.html", StringComparison.OrdinalIgnoreCase))
                {
                    // Inject bridge polyfill synchronously inside <head> before i18n.js / app.js execute!
                    var html = File.ReadAllText(fullPath, Encoding.UTF8);
                    var scriptTag = $"<script>{BuildBridgePolyfillScript()}</script>";
                    int headIdx = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
                    if (headIdx >= 0)
                        html = html.Insert(headIdx + "<head>".Length, "\n  " + scriptTag);
                    else
                        html = scriptTag + html;

                    var htmlBytes = Encoding.UTF8.GetBytes(html);
                    return new WebResourceResponse("text/html", "utf-8", 200, "OK", headers, new MemoryStream(htmlBytes));
                }

                var (mime, encoding) = GetMimeType(fullPath);
                var bytes = File.ReadAllBytes(fullPath);
                return new WebResourceResponse(mime, encoding, 200, "OK", headers, new MemoryStream(bytes));
            }
            catch
            {
                return base.ShouldInterceptRequest(view, request);
            }
        }

        public override bool ShouldOverrideUrlLoading(
            global::Android.Webkit.WebView? view,
            IWebResourceRequest? request)
        {
            var url = request?.Url?.ToString() ?? "";
            if (url.StartsWith($"https://{AppHost}/", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                _owner.OpenExternalUrl(url);
                return true;
            }

            return false;
        }

        private static (string Mime, string? Encoding) GetMimeType(string filePath)
        {
            return Path.GetExtension(filePath).ToLowerInvariant() switch
            {
                ".html" or ".htm" => ("text/html", "utf-8"),
                ".css" => ("text/css", "utf-8"),
                ".js" => ("application/javascript", "utf-8"),
                ".json" => ("application/json", "utf-8"),
                ".png" => ("image/png", null),
                ".jpg" or ".jpeg" => ("image/jpeg", null),
                ".svg" => ("image/svg+xml", "utf-8"),
                ".ico" => ("image/x-icon", null),
                ".woff2" => ("font/woff2", null),
                _ => ("application/octet-stream", null)
            };
        }
    }
}
