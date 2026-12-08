using System.IO;
using System.Web;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using XboxAchievementHunter.Services;

namespace XboxAchievementHunter;

public partial class LoginWindow : Window
{
    private readonly string _authorizeUrl;
    private readonly string _userDataFolder;
    private bool _completed;

    public string? AuthorizationCode { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool LoginSucceeded => _completed && !string.IsNullOrWhiteSpace(AuthorizationCode);

    public LoginWindow(string authorizeUrl, string userDataFolder)
    {
        InitializeComponent();
        WindowThemeHelper.ApplyDarkTitleBar(this);
        _authorizeUrl = authorizeUrl;
        _userDataFolder = userDataFolder;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_userDataFolder);
            var options = new CoreWebView2EnvironmentOptions
            {
                AllowSingleSignOnUsingOSPrimaryAccount = true
            };
            var env = await CoreWebView2Environment.CreateAsync(null, _userDataFolder, options);
            await LoginWebView.EnsureCoreWebView2Async(env);

            var core = LoginWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.NavigationStarting += OnNavigationStarting;
            core.SourceChanged += OnSourceChanged;
            core.NavigationCompleted += OnNavigationCompleted;

            StatusText.Text = "正在跳转到微软安全认证页...";
            core.Navigate(_authorizeUrl);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"无法初始化登录窗口: {ex.Message}";
            LoadingDetailText.Text = ErrorMessage;
            StatusText.Text = "登录窗口初始化失败";
        }
    }

    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (LoginWebView.CoreWebView2 != null)
        {
            LoadingOverlay.Visibility = Visibility.Visible;
            StatusText.Text = "正在重新加载登录页...";
            LoginWebView.CoreWebView2.Navigate(_authorizeUrl);
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (TryHandleCallbackUrl(e.Uri))
        {
            e.Cancel = true;
        }
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        TryHandleCallbackUrl(LoginWebView.Source?.AbsoluteUri);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_completed) return;

        if (TryHandleCallbackUrl(LoginWebView.Source?.AbsoluteUri))
            return;

        if (e.IsSuccess)
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            StatusText.Text = "请确认或登录你的 Xbox 微软账号（完成后自动关闭并永久记住）";
        }
        else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
        {
            LoadingOverlay.Visibility = Visibility.Visible;
            StatusText.Text = $"加载异常: {e.WebErrorStatus}";
            LoadingDetailText.Text = $"无法连接到微软登录页 ({e.WebErrorStatus})，请检查网络或代理后点击右上角「刷新」重试。";
        }
    }

    private bool TryHandleCallbackUrl(string? url)
    {
        if (_completed || string.IsNullOrWhiteSpace(url))
            return false;

        if (!url.StartsWith(XboxAuthService.RedirectUri, StringComparison.OrdinalIgnoreCase))
            return false;

        var uri = new Uri(url);
        var query = HttpUtility.ParseQueryString(uri.Query);
        var code = query["code"];
        var error = query["error"];
        var errorDesc = query["error_description"];

        if (!string.IsNullOrEmpty(code))
        {
            _completed = true;
            AuthorizationCode = code;
            StatusText.Text = "认证成功，正在交换 Xbox Live 令牌...";
            Dispatcher.BeginInvoke(Close);
            return true;
        }

        if (!string.IsNullOrEmpty(error))
        {
            _completed = true;
            ErrorMessage = string.IsNullOrWhiteSpace(errorDesc) ? error : $"{error}: {errorDesc}";
            Dispatcher.BeginInvoke(Close);
            return true;
        }

        return false;
    }
}
