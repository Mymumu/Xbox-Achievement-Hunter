using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using XboxAchievementHunter.Services;

namespace XboxAchievementHunter.Android;

/// <summary>
/// Fullscreen native Android Dialog hosting a WebView for Microsoft / Xbox Live OAuth2 login.
/// Intercepts the desktop redirect URI (https://login.live.com/oauth20_desktop.srf?code=...)
/// and resolves the authorization code back to AppController.
/// </summary>
internal sealed class XboxLoginDialog : Dialog
{
    private readonly string _authorizeUrl;
    private readonly Action<bool, string?, string?> _onCompleted;
    private global::Android.Webkit.WebView? _webView;
    private TextView? _statusLabel;
    private ProgressBar? _spinner;
    private bool _finished;

    public XboxLoginDialog(Activity owner, string authorizeUrl, Action<bool, string?, string?> onCompleted)
        : base(owner, global::Android.Resource.Style.ThemeDeviceDefaultNoActionBarFullscreen)
    {
        _authorizeUrl = authorizeUrl;
        _onCompleted = onCompleted;
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestWindowFeature((int)WindowFeatures.NoTitle);

        int dp(int v) => (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, v, Context.Resources!.DisplayMetrics!);

        var root = new LinearLayout(Context)
        {
            Orientation = Orientation.Vertical
        };
        root.SetBackgroundColor(Color.Rgb(11, 16, 14));
        root.SetFitsSystemWindows(true);

        // Top Bar
        var header = new LinearLayout(Context)
        {
            Orientation = Orientation.Horizontal
        };
        header.SetBackgroundColor(Color.Rgb(14, 21, 18));
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(dp(8), dp(8), dp(8), dp(8));

        var cancelBtn = new Button(Context) { Text = "取消" };
        cancelBtn.SetTextColor(Color.Rgb(52, 211, 153));
        cancelBtn.SetBackgroundColor(Color.Transparent);
        cancelBtn.Click += (_, _) => Finish(false, null, "已取消登录。", dismiss: true);

        var title = new TextView(Context)
        {
            Text = "登录 Xbox 账号",
            Gravity = GravityFlags.Center,
            TextSize = 16
        };
        title.SetTextColor(Color.Rgb(230, 244, 236));
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);

        var reloadBtn = new Button(Context) { Text = "刷新" };
        reloadBtn.SetTextColor(Color.Rgb(52, 211, 153));
        reloadBtn.SetBackgroundColor(Color.Transparent);
        reloadBtn.Click += (_, _) => ReloadPage();

        header.AddView(cancelBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        header.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        header.AddView(reloadBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        // Status Bar
        var statusBar = new LinearLayout(Context)
        {
            Orientation = Orientation.Horizontal
        };
        statusBar.SetBackgroundColor(Color.Rgb(18, 28, 23));
        statusBar.SetGravity(GravityFlags.CenterVertical);
        statusBar.SetPadding(dp(12), dp(6), dp(12), dp(6));

        _spinner = new ProgressBar(Context) { Indeterminate = true };
        var spLp = new LinearLayout.LayoutParams(dp(16), dp(16));
        spLp.RightMargin = dp(8);

        _statusLabel = new TextView(Context)
        {
            Text = "正在跳转到微软安全认证页...",
            TextSize = 12
        };
        _statusLabel.SetTextColor(Color.Rgb(178, 204, 190));

        statusBar.AddView(_spinner, spLp);
        statusBar.AddView(_statusLabel, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        // WebView
        _webView = new global::Android.Webkit.WebView(Context);
        _webView.SetBackgroundColor(Color.Rgb(11, 16, 14));
        var settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.SetSupportMultipleWindows(false);

        var cm = CookieManager.Instance;
        if (cm != null)
        {
            cm.SetAcceptCookie(true);
            cm.SetAcceptThirdPartyCookies(_webView, true);
        }

        _webView.SetWebViewClient(new LoginWebClient(this));

        root.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(statusBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(_webView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        SetContentView(root);
        CancelEvent += (_, _) => Finish(false, null, "已取消登录。", dismiss: false);

        ReloadPage();
    }

    private void ReloadPage()
    {
        if (_webView == null) return;
        if (_spinner != null) _spinner.Visibility = ViewStates.Visible;
        if (_statusLabel != null) _statusLabel.Text = "正在连接微软登录服务...";
        _webView.LoadUrl(_authorizeUrl);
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

        try { _webView?.StopLoading(); } catch { }
        if (dismiss)
        {
            try { Dismiss(); } catch { }
        }
        _onCompleted(success, code, error);
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query)) return dict;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0) continue;
            var k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
            var v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            dict[k] = v;
        }
        return dict;
    }

    private sealed class LoginWebClient : WebViewClient
    {
        private readonly XboxLoginDialog _owner;

        public LoginWebClient(XboxLoginDialog owner) => _owner = owner;

        public override bool ShouldOverrideUrlLoading(global::Android.Webkit.WebView? view, IWebResourceRequest? request)
        {
            var url = request?.Url?.ToString();
            return _owner.TryHandleCallbackUrl(url);
        }

        public override void OnPageStarted(global::Android.Webkit.WebView? view, string? url, Bitmap? favicon)
        {
            base.OnPageStarted(view, url, favicon);
            if (_owner.TryHandleCallbackUrl(url))
            {
                view?.StopLoading();
            }
        }

        public override void OnPageFinished(global::Android.Webkit.WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            if (_owner._spinner != null) _owner._spinner.Visibility = ViewStates.Gone;
            if (_owner.TryHandleCallbackUrl(url)) return;
            if (_owner._statusLabel != null)
                _owner._statusLabel.Text = "请登录你的 Xbox 微软账号（完成后将自动关闭）";
        }
    }
}

/// <summary>
/// Fullscreen native Android Dialog for Microsoft Store device-code authorization.
/// Auto-copies the verification code to clipboard and opens the device-login page.
/// </summary>
internal sealed class StoreAuthDialog : Dialog
{
    private readonly string _verificationUrl;
    private readonly string _userCode;
    private readonly string? _accountLabel;
    private readonly Action _onUserCancelled;
    private global::Android.Webkit.WebView? _webView;
    private bool _closedByHost;
    private bool _cancelledNotified;

    public StoreAuthDialog(
        Activity owner,
        string verificationUrl,
        string userCode,
        string? accountLabel,
        Action onUserCancelled)
        : base(owner, global::Android.Resource.Style.ThemeDeviceDefaultNoActionBarFullscreen)
    {
        _verificationUrl = verificationUrl;
        _userCode = userCode;
        _accountLabel = accountLabel;
        _onUserCancelled = onUserCancelled;
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestWindowFeature((int)WindowFeatures.NoTitle);

        int dp(int v) => (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, v, Context.Resources!.DisplayMetrics!);

        CopyCodeToClipboard();

        var root = new LinearLayout(Context)
        {
            Orientation = Orientation.Vertical
        };
        root.SetBackgroundColor(Color.Rgb(11, 16, 14));
        root.SetFitsSystemWindows(true);

        // Header
        var header = new LinearLayout(Context) { Orientation = Orientation.Horizontal };
        header.SetBackgroundColor(Color.Rgb(14, 21, 18));
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(dp(8), dp(8), dp(8), dp(8));

        var cancelBtn = new Button(Context) { Text = "取消" };
        cancelBtn.SetTextColor(Color.Rgb(52, 211, 153));
        cancelBtn.SetBackgroundColor(Color.Transparent);
        cancelBtn.Click += (_, _) =>
        {
            NotifyCancelled();
            try { Dismiss(); } catch { }
        };

        var title = new TextView(Context)
        {
            Text = string.IsNullOrWhiteSpace(_accountLabel) ? "商店库存授权" : $"授权：{_accountLabel}",
            Gravity = GravityFlags.Center,
            TextSize = 15
        };
        title.SetTextColor(Color.Rgb(230, 244, 236));
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);

        header.AddView(cancelBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        header.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        // Code Banner
        var banner = new LinearLayout(Context) { Orientation = Orientation.Vertical };
        banner.SetBackgroundColor(Color.Rgb(18, 30, 24));
        banner.SetPadding(dp(14), dp(10), dp(14), dp(10));

        var hint = new TextView(Context)
        {
            Text = "🕵️ 授权码已自动复制，请在下方页面登录对应微软账号并粘贴确认",
            TextSize = 12
        };
        hint.SetTextColor(Color.Rgb(165, 200, 180));

        var codeRow = new LinearLayout(Context) { Orientation = Orientation.Horizontal };
        codeRow.SetGravity(GravityFlags.CenterVertical);
        codeRow.SetPadding(0, dp(6), 0, 0);

        var codeText = new TextView(Context)
        {
            Text = _userCode,
            TextSize = 20
        };
        codeText.SetTextColor(Color.Rgb(52, 211, 153));
        codeText.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);

        var copyBtn = new Button(Context) { Text = "✅ 已复制" };
        copyBtn.SetBackgroundColor(Color.Rgb(16, 124, 16));
        copyBtn.SetTextColor(Color.White);
        copyBtn.Click += (_, _) =>
        {
            CopyCodeToClipboard();
            copyBtn.Text = "✅ 已复制";
        };

        codeRow.AddView(codeText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        codeRow.AddView(copyBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        banner.AddView(hint, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        banner.AddView(codeRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // WebView
        _webView = new global::Android.Webkit.WebView(Context);
        _webView.SetBackgroundColor(Color.Rgb(11, 16, 14));
        var settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.CacheMode = CacheModes.NoCache;
        _webView.SetWebViewClient(new WebViewClient());
        _webView.LoadUrl(_verificationUrl);

        root.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(banner, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(_webView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        SetContentView(root);
        CancelEvent += (_, _) => NotifyCancelled();
    }

    public void CloseFromHost()
    {
        _closedByHost = true;
        try { Dismiss(); } catch { }
    }

    private void NotifyCancelled()
    {
        if (_closedByHost || _cancelledNotified) return;
        _cancelledNotified = true;
        try { _onUserCancelled(); } catch { }
    }

    private void CopyCodeToClipboard()
    {
        try
        {
            if (Context.GetSystemService(Context.ClipboardService) is ClipboardManager cm)
            {
                cm.PrimaryClip = ClipData.NewPlainText("Xbox Store Code", _userCode);
            }
        }
        catch { }
    }
}
