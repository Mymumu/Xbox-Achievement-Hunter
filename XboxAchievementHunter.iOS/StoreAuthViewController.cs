using CoreGraphics;
using Foundation;
using UIKit;
using WebKit;

namespace XboxAchievementHunter.iOS;

/// <summary>
/// Isolated InPrivate (NonPersistentDataStore) WKWebView sheet for Microsoft Store
/// device-code authorization (supports linking primary + secondary/regional accounts
/// without touching main Xbox login cookies).
/// </summary>
public sealed class StoreAuthViewController : UIViewController
{
    private readonly string _verificationUrl;
    private readonly string _userCode;
    private readonly string? _accountLabel;
    private readonly Action _onUserCancelled;
    private WKWebView? _webView;
    private UIButton? _copyBtn;
    private bool _closedByHost;
    private bool _cancelledNotified;

    public StoreAuthViewController(
        string verificationUrl,
        string userCode,
        string? accountLabel,
        Action onUserCancelled)
    {
        _verificationUrl = verificationUrl;
        _userCode = userCode;
        _accountLabel = accountLabel;
        _onUserCancelled = onUserCancelled;
        Title = string.IsNullOrWhiteSpace(accountLabel)
            ? "商店库存授权（隐私隔离）"
            : $"授权：{accountLabel}";
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.FromRGB(11, 16, 14);

        NavigationItem.LeftBarButtonItem = new UIBarButtonItem(
            "取消",
            UIBarButtonItemStyle.Plain,
            (_, _) =>
            {
                NotifyCancelled();
                DismissSelf();
            });

        // Auto-copy device code for effortless paste
        try { UIPasteboard.General.String = _userCode; } catch { }

        var banner = new UIView
        {
            BackgroundColor = UIColor.FromRGB(18, 30, 24),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var hintLabel = new UILabel
        {
            Text = "🕵️ 纯隐私隔离窗口 · 授权码已自动复制，请在下方页面登录对应微软账号并确认",
            TextColor = UIColor.FromRGB(165, 200, 180),
            Font = UIFont.SystemFontOfSize(12f),
            Lines = 2,
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var codeLabel = new UILabel
        {
            Text = _userCode,
            TextColor = UIColor.FromRGB(52, 211, 153),
            Font = UIFont.FromName("Menlo-Bold", 20f) ?? UIFont.BoldSystemFontOfSize(20f),
            TranslatesAutoresizingMaskIntoConstraints = false
        };

        var btnCfg = UIButtonConfiguration.FilledButtonConfiguration;
        btnCfg.Title = "✅ 已复制";
        btnCfg.BaseBackgroundColor = UIColor.FromRGB(16, 124, 16);
        btnCfg.BaseForegroundColor = UIColor.White;
        btnCfg.CornerStyle = UIButtonConfigurationCornerStyle.Medium;
        btnCfg.ContentInsets = new NSDirectionalEdgeInsets(6, 12, 6, 12);

        _copyBtn = UIButton.FromType(UIButtonType.System);
        _copyBtn.Configuration = btnCfg;
        _copyBtn.TranslatesAutoresizingMaskIntoConstraints = false;
        _copyBtn.TouchUpInside += (_, _) =>
        {
            try
            {
                UIPasteboard.General.String = _userCode;
                var updated = _copyBtn.Configuration;
                if (updated != null)
                {
                    updated.Title = "✅ 已复制";
                    _copyBtn.Configuration = updated;
                }
            }
            catch { }
        };

        banner.AddSubview(hintLabel);
        banner.AddSubview(codeLabel);
        banner.AddSubview(_copyBtn);

        // NonPersistentDataStore guarantees 100% InPrivate cookie isolation
        var config = new WKWebViewConfiguration
        {
            WebsiteDataStore = WKWebsiteDataStore.NonPersistentDataStore
        };

        _webView = new WKWebView(CGRect.Empty, config)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            BackgroundColor = UIColor.FromRGB(11, 16, 14)
        };

        View.AddSubview(banner);
        View.AddSubview(_webView);

        var safe = View.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            banner.TopAnchor.ConstraintEqualTo(safe.TopAnchor),
            banner.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
            banner.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),

            hintLabel.TopAnchor.ConstraintEqualTo(banner.TopAnchor, 10),
            hintLabel.LeadingAnchor.ConstraintEqualTo(banner.LeadingAnchor, 14),
            hintLabel.TrailingAnchor.ConstraintEqualTo(banner.TrailingAnchor, -14),

            codeLabel.TopAnchor.ConstraintEqualTo(hintLabel.BottomAnchor, 8),
            codeLabel.LeadingAnchor.ConstraintEqualTo(banner.LeadingAnchor, 14),
            codeLabel.BottomAnchor.ConstraintEqualTo(banner.BottomAnchor, -10),

            _copyBtn.CenterYAnchor.ConstraintEqualTo(codeLabel.CenterYAnchor),
            _copyBtn.TrailingAnchor.ConstraintEqualTo(banner.TrailingAnchor, -14),

            _webView.TopAnchor.ConstraintEqualTo(banner.BottomAnchor),
            _webView.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
            _webView.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),
            _webView.BottomAnchor.ConstraintEqualTo(View.BottomAnchor)
        });

        using var url = new NSUrl(_verificationUrl);
        _webView.LoadRequest(new NSUrlRequest(url));
    }

    public void CloseFromHost()
    {
        _closedByHost = true;
        DismissSelf();
    }

    public void NotifyInteractiveDismiss()
    {
        NotifyCancelled();
    }

    private void NotifyCancelled()
    {
        if (_closedByHost || _cancelledNotified) return;
        _cancelledNotified = true;
        try { _onUserCancelled(); } catch { }
    }

    private void DismissSelf()
    {
        InvokeOnMainThread(() =>
        {
            if (NavigationController != null)
                NavigationController.DismissViewController(true, null);
            else
                DismissViewController(true, null);
        });
    }
}
