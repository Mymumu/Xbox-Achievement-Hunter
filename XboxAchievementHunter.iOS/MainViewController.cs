using System.Reflection;
using System.Text;
using System.Text.Json;
using CoreGraphics;
using Foundation;
using UIKit;
using WebKit;
using XboxAchievementHunter.Models;
using XboxAchievementHunter.Services;

namespace XboxAchievementHunter.iOS;

/// <summary>
/// Main iOS root controller hosting the shared Xbox Achievement Hunter web UI inside a
/// full-screen WKWebView with a drop-in window.chrome.webview compatibility bridge.
/// </summary>
public sealed class MainViewController : UIViewController
{
    private const string BridgeHandlerName = "xahBridge";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _appDataDir;
    private readonly string _uiAssetsDir;
    private readonly string _themePrefPath;
    private readonly LocaleService _localeService;
    private readonly AppController _controller;

    private WKWebView? _webView;
    private bool _isDarkTheme = true;

    public MainViewController()
    {
        var appSupport = NSSearchPath.GetDirectories(
            NSSearchPathDirectory.ApplicationSupportDirectory,
            NSSearchPathDomain.User,
            expandTilde: true).FirstOrDefault()
            ?? Environment.GetFolderPath(Environment.SpecialFolder.Personal);

        _appDataDir = Path.Combine(appSupport, "XboxAchievementHunter");
        _uiAssetsDir = Path.Combine(_appDataDir, "ui");
        _themePrefPath = Path.Combine(_appDataDir, "theme.txt");

        Directory.CreateDirectory(_appDataDir);
        Directory.CreateDirectory(_uiAssetsDir);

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
                Platform = "ios",
                SupportsLocalGames = false,
                OpenExternalUrl = OpenExternalUrl,
                RevealOrShareFile = ShareFile,
                OpenFolder = null
            });
    }

    public override UIStatusBarStyle PreferredStatusBarStyle() =>
        _isDarkTheme ? UIStatusBarStyle.LightContent : UIStatusBarStyle.DarkContent;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();

        ApplyNativeTheme(_isDarkTheme);
        ExtractEmbeddedUiAssets();

        var userContent = new WKUserContentController();
        userContent.AddScriptMessageHandler(new WeakScriptMessageHandler(this), BridgeHandlerName);
        userContent.AddUserScript(new WKUserScript(
            new NSString(BuildBridgePolyfillScript()),
            WKUserScriptInjectionTime.AtDocumentStart,
            forMainFrameOnly: false));

        var config = new WKWebViewConfiguration
        {
            UserContentController = userContent,
            AllowsInlineMediaPlayback = true,
            WebsiteDataStore = WKWebsiteDataStore.DefaultDataStore
        };
        config.SetUrlSchemeHandler(new AppUrlSchemeHandler(_uiAssetsDir), AppUrlSchemeHandler.Scheme);

        _webView = new WKWebView(View!.Bounds, config)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            Opaque = false,
            UIDelegate = new ExternalLinkUIDelegate(OpenExternalUrl),
            NavigationDelegate = new MainWebViewNavDelegate(OpenExternalUrl)
        };
        _webView.ScrollView.ContentInsetAdjustmentBehavior = UIScrollViewContentInsetAdjustmentBehavior.Never;
        _webView.ScrollView.Bounces = true;

        ApplyNativeTheme(_isDarkTheme);

        View.AddSubview(_webView);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            _webView.TopAnchor.ConstraintEqualTo(View.TopAnchor),
            _webView.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
            _webView.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),
            _webView.BottomAnchor.ConstraintEqualTo(View.BottomAnchor)
        });

        using var startUrl = new NSUrl(AppUrlSchemeHandler.StartUrl);
        _webView.LoadRequest(new NSUrlRequest(startUrl));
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
        var bg = isDark ? UIColor.FromRGB(11, 16, 14) : UIColor.FromRGB(243, 246, 244);

        if (View != null) View.BackgroundColor = bg;
        if (_webView != null)
        {
            _webView.BackgroundColor = bg;
            _webView.ScrollView.BackgroundColor = bg;
        }

        OverrideUserInterfaceStyle = isDark ? UIUserInterfaceStyle.Dark : UIUserInterfaceStyle.Light;
        SetNeedsStatusBarAppearanceUpdate();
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

    private static string BuildBridgePolyfillScript() => """
        (() => {
          if (window.chrome && window.chrome.webview) return;
          window.__XAH_PLATFORM = 'ios';
          const listeners = new Set();
          window.chrome = window.chrome || {};
          window.chrome.webview = {
            postMessage(payload) {
              const json = typeof payload === 'string' ? payload : JSON.stringify(payload);
              window.webkit.messageHandlers.xahBridge.postMessage(json);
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
              console.error('xahBridge decode error', e);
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
                InvokeOnMainThread(() => ApplyNativeTheme(isDark));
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
                _localeService.SaveLocaleCode(code);
                data = new { code };
            }
            else if (string.Equals(request.Action, "openLocalesFolder", StringComparison.OrdinalIgnoreCase))
            {
                data = new { ok = false };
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
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        var js = $"window.__xahReceiveBase64 && window.__xahReceiveBase64('{b64}');";
        InvokeOnMainThread(() => _webView?.EvaluateJavaScript(js, null));
    }

    private Task<(bool Success, string? Code, string? Error)> ShowInteractiveLoginAsync(string authorizeUrl)
    {
        var tcs = new TaskCompletionSource<(bool, string?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        InvokeOnMainThread(() =>
        {
            var loginVc = new XboxLoginViewController(
                authorizeUrl,
                (ok, code, err) => tcs.TrySetResult((ok, code, err)));
            var nav = CreateStyledModalNav(loginVc);
            if (nav.PresentationController != null)
            {
                nav.PresentationController.Delegate = new SheetDismissDelegate(loginVc.NotifyInteractiveDismiss);
            }
            PresentViewController(nav, animated: true, completionHandler: null);
        });
        return tcs.Task;
    }

    private Action OpenStoreInPrivateAuthWindow(
        string verificationUrl,
        string userCode,
        string? accountLabel,
        Action onUserCancelled)
    {
        StoreAuthViewController? storeVc = null;
        var ready = new ManualResetEventSlim(false);
        InvokeOnMainThread(() =>
        {
            try
            {
                storeVc = new StoreAuthViewController(verificationUrl, userCode, accountLabel, onUserCancelled);
                var nav = CreateStyledModalNav(storeVc);
                if (nav.PresentationController != null)
                {
                    nav.PresentationController.Delegate = new SheetDismissDelegate(storeVc.NotifyInteractiveDismiss);
                }
                PresentViewController(nav, animated: true, completionHandler: null);
            }
            finally
            {
                ready.Set();
            }
        });
        ready.Wait(TimeSpan.FromSeconds(5));

        return () =>
        {
            try { storeVc?.CloseFromHost(); } catch { }
        };
    }

    private static UINavigationController CreateStyledModalNav(UIViewController root)
    {
        var nav = new UINavigationController(root)
        {
            ModalPresentationStyle = UIModalPresentationStyle.PageSheet
        };
        var appearance = new UINavigationBarAppearance();
        appearance.ConfigureWithOpaqueBackground();
        appearance.BackgroundColor = UIColor.FromRGB(14, 21, 18);
        appearance.TitleTextAttributes = new UIStringAttributes
        {
            ForegroundColor = UIColor.FromRGB(230, 244, 236)
        };
        nav.NavigationBar.StandardAppearance = appearance;
        nav.NavigationBar.ScrollEdgeAppearance = appearance;
        nav.NavigationBar.TintColor = UIColor.FromRGB(52, 211, 153);
        return nav;
    }

    private void OpenExternalUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;

        InvokeOnMainThread(() =>
        {
            try
            {
                using var nsUrl = new NSUrl(uri.AbsoluteUri);
                UIApplication.SharedApplication.OpenUrl(nsUrl, new UIApplicationOpenUrlOptions(), null);
            }
            catch { }
        });
    }

    private void ShareFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        InvokeOnMainThread(() =>
        {
            try
            {
                var fileUrl = NSUrl.FromFilename(filePath);
                var activityVc = new UIActivityViewController(new NSObject[] { fileUrl }, null);
                if (activityVc.PopoverPresentationController != null && View != null)
                {
                    activityVc.PopoverPresentationController.SourceView = View;
                    activityVc.PopoverPresentationController.SourceRect = new CGRect(
                        View.Bounds.GetMidX(),
                        View.Bounds.GetMidY(),
                        1,
                        1);
                    activityVc.PopoverPresentationController.PermittedArrowDirections = (UIPopoverArrowDirection)0;
                }
                PresentViewController(activityVc, animated: true, completionHandler: null);
            }
            catch { }
        });
    }

    private sealed class WeakScriptMessageHandler : NSObject, IWKScriptMessageHandler
    {
        private readonly WeakReference<MainViewController> _owner;

        public WeakScriptMessageHandler(MainViewController owner)
        {
            _owner = new WeakReference<MainViewController>(owner);
        }

        public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
        {
            if (_owner.TryGetTarget(out var vc))
            {
                vc.OnScriptMessageReceived(message.Body?.ToString() ?? "");
            }
        }
    }

    private sealed class ExternalLinkUIDelegate : WKUIDelegate
    {
        private readonly Action<string> _openExternal;

        public ExternalLinkUIDelegate(Action<string> openExternal)
        {
            _openExternal = openExternal;
        }

        public override WKWebView? CreateWebView(
            WKWebView webView,
            WKWebViewConfiguration configuration,
            WKNavigationAction navigationAction,
            WKWindowFeatures windowFeatures)
        {
            var url = navigationAction.Request.Url?.AbsoluteString;
            if (!string.IsNullOrWhiteSpace(url))
            {
                _openExternal(url);
            }
            return null;
        }
    }

    private sealed class MainWebViewNavDelegate : WKNavigationDelegate
    {
        private readonly Action<string> _openExternal;

        public MainWebViewNavDelegate(Action<string> openExternal)
        {
            _openExternal = openExternal;
        }

        public override void DecidePolicy(
            WKWebView webView,
            WKNavigationAction navigationAction,
            Action<WKNavigationActionPolicy> decisionHandler)
        {
            var url = navigationAction.Request.Url?.AbsoluteString ?? "";
            if (url.StartsWith($"{AppUrlSchemeHandler.Scheme}://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                decisionHandler(WKNavigationActionPolicy.Allow);
                return;
            }

            if (navigationAction.NavigationType == WKNavigationType.LinkActivated &&
                (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                _openExternal(url);
                decisionHandler(WKNavigationActionPolicy.Cancel);
                return;
            }

            decisionHandler(WKNavigationActionPolicy.Allow);
        }
    }

    private sealed class SheetDismissDelegate : UIAdaptivePresentationControllerDelegate
    {
        private readonly Action _onDismiss;

        public SheetDismissDelegate(Action onDismiss)
        {
            _onDismiss = onDismiss;
        }

        public override void DidDismiss(UIPresentationController presentationController)
        {
            _onDismiss();
        }
    }
}
