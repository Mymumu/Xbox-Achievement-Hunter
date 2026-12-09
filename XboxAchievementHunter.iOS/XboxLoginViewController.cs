using CoreGraphics;
using Foundation;
using UIKit;
using WebKit;
using XboxAchievementHunter.Services;

namespace XboxAchievementHunter.iOS;

/// <summary>
/// Native iOS modal WKWebView sheet for Microsoft / Xbox Live OAuth2 login.
/// Intercepts the desktop redirect URI (https://login.live.com/oauth20_desktop.srf?code=...)
/// and returns the authorization code back to AppController.
/// </summary>
public sealed class XboxLoginViewController : UIViewController
{
    private readonly string _authorizeUrl;
    private readonly Action<bool, string?, string?> _onCompleted;
    private WKWebView? _webView;
    private UIActivityIndicatorView? _spinner;
    private UILabel? _statusLabel;
    private bool _finished;

    public XboxLoginViewController(string authorizeUrl, Action<bool, string?, string?> onCompleted)
    {
        _authorizeUrl = authorizeUrl;
        _onCompleted = onCompleted;
        Title = "登录 Xbox 账号";
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();

        View!.BackgroundColor = UIColor.FromRGB(11, 16, 14);

        NavigationItem.LeftBarButtonItem = new UIBarButtonItem(
            "取消",
            UIBarButtonItemStyle.Plain,
            (_, _) => Finish(false, null, "已取消登录。", dismiss: true));

        NavigationItem.RightBarButtonItem = new UIBarButtonItem(
            "刷新",
            UIBarButtonItemStyle.Plain,
            (_, _) => ReloadLoginPage());

        var statusBar = new UIView
        {
            BackgroundColor = UIColor.FromRGB(18, 28, 23),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        _spinner = new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium)
        {
            Color = UIColor.FromRGB(52, 211, 153),
            HidesWhenStopped = true,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        _statusLabel = new UILabel
        {
            Text = "正在跳转到微软安全认证页...",
            TextColor = UIColor.FromRGB(178, 204, 190),
            Font = UIFont.SystemFontOfSize(12.5f),
            Lines = 1,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        statusBar.AddSubview(_spinner);
        statusBar.AddSubview(_statusLabel);

        var config = new WKWebViewConfiguration
        {
            WebsiteDataStore = WKWebsiteDataStore.DefaultDataStore
        };

        _webView = new WKWebView(CGRect.Empty, config)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            BackgroundColor = UIColor.FromRGB(11, 16, 14),
            NavigationDelegate = new LoginNavDelegate(this)
        };

        View.AddSubview(statusBar);
        View.AddSubview(_webView);

        var safe = View.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            statusBar.TopAnchor.ConstraintEqualTo(safe.TopAnchor),
            statusBar.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
            statusBar.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),
            statusBar.HeightAnchor.ConstraintEqualTo(36),

            _spinner.LeadingAnchor.ConstraintEqualTo(statusBar.LeadingAnchor, 12),
            _spinner.CenterYAnchor.ConstraintEqualTo(statusBar.CenterYAnchor),

            _statusLabel.LeadingAnchor.ConstraintEqualTo(_spinner.TrailingAnchor, 8),
            _statusLabel.TrailingAnchor.ConstraintEqualTo(statusBar.TrailingAnchor, -12),
            _statusLabel.CenterYAnchor.ConstraintEqualTo(statusBar.CenterYAnchor),

            _webView.TopAnchor.ConstraintEqualTo(statusBar.BottomAnchor),
            _webView.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
            _webView.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),
            _webView.BottomAnchor.ConstraintEqualTo(View.BottomAnchor)
        });

        ReloadLoginPage();
    }

    public void NotifyInteractiveDismiss()
    {
        Finish(false, null, "已取消登录。", dismiss: false);
    }

    private void ReloadLoginPage()
    {
        if (_webView == null) return;
        _spinner?.StartAnimating();
        if (_statusLabel != null) _statusLabel.Text = "正在连接微软登录服务...";
        using var url = new NSUrl(_authorizeUrl);
        _webView.LoadRequest(new NSUrlRequest(url));
    }

    private bool TryHandleCallbackUrl(string? url)
    {
        if (_finished || string.IsNullOrWhiteSpace(url))
            return false;

        if (!url.StartsWith(XboxAuthService.RedirectUri, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        var query = ParseQueryString(uri.Query);
        if (!query.ContainsKey("code") && !string.IsNullOrWhiteSpace(uri.Fragment))
        {
            var frag = ParseQueryString(uri.Fragment.TrimStart('#'));
            foreach (var kv in frag) query.TryAdd(kv.Key, kv.Value);
        }

        if (query.TryGetValue("code", out var code) && !string.IsNullOrWhiteSpace(code))
        {
            if (_statusLabel != null) _statusLabel.Text = "认证成功，正在交换 Xbox Live 令牌...";
            Finish(true, code, null, dismiss: true);
            return true;
        }

        if (query.TryGetValue("error", out var err) && !string.IsNullOrWhiteSpace(err))
        {
            query.TryGetValue("error_description", out var desc);
            var msg = string.IsNullOrWhiteSpace(desc) ? err : $"{err}: {desc}";
            Finish(false, null, msg, dismiss: true);
            return true;
        }

        return false;
    }

    private void Finish(bool success, string? code, string? error, bool dismiss)
    {
        if (_finished) return;
        _finished = true;

        void Notify() => _onCompleted(success, code, error);

        if (dismiss)
        {
            InvokeOnMainThread(() =>
            {
                if (NavigationController != null)
                    NavigationController.DismissViewController(true, Notify);
                else
                    DismissViewController(true, Notify);
            });
        }
        else
        {
            Notify();
        }
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query)) return dict;
        var span = query.TrimStart('?');
        foreach (var pair in span.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0) continue;
            var k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
            var v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            dict[k] = v;
        }
        return dict;
    }

    private sealed class LoginNavDelegate : WKNavigationDelegate
    {
        private readonly WeakReference<XboxLoginViewController> _owner;

        public LoginNavDelegate(XboxLoginViewController owner)
        {
            _owner = new WeakReference<XboxLoginViewController>(owner);
        }

        public override void DecidePolicy(
            WKWebView webView,
            WKNavigationAction navigationAction,
            Action<WKNavigationActionPolicy> decisionHandler)
        {
            var url = navigationAction.Request.Url?.AbsoluteString;
            if (_owner.TryGetTarget(out var vc) && vc.TryHandleCallbackUrl(url))
            {
                decisionHandler(WKNavigationActionPolicy.Cancel);
                return;
            }
            decisionHandler(WKNavigationActionPolicy.Allow);
        }

        public override void DidFinishNavigation(WKWebView webView, WKNavigation navigation)
        {
            if (!_owner.TryGetTarget(out var vc)) return;
            vc._spinner?.StopAnimating();
            if (vc.TryHandleCallbackUrl(webView.Url?.AbsoluteString)) return;
            if (vc._statusLabel != null)
                vc._statusLabel.Text = "请登录你的 Xbox 微软账号（完成后将自动关闭）";
        }

        public override void DidFailNavigation(WKWebView webView, WKNavigation navigation, NSError error)
        {
            HandleError(error);
        }

        public override void DidFailProvisionalNavigation(WKWebView webView, WKNavigation navigation, NSError error)
        {
            HandleError(error);
        }

        private void HandleError(NSError error)
        {
            if (!_owner.TryGetTarget(out var vc) || vc._finished) return;
            // Code -999 is NSURLErrorCancelled (normal when we cancel the redirect URL)
            if (error.Code == -999) return;
            vc._spinner?.StopAnimating();
            if (vc._statusLabel != null)
                vc._statusLabel.Text = $"加载异常：{error.LocalizedDescription}（可点击右上角刷新）";
        }
    }
}
