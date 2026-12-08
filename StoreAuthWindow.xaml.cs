using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using XboxAchievementHunter.Services;

namespace XboxAchievementHunter;

public partial class StoreAuthWindow : Window
{
    private readonly string _verificationUrl;
    private readonly string _userCode;
    private readonly string _tempDataDir;
    private readonly Action _onUserCancelled;
    private bool _closedByHost;

    public StoreAuthWindow(string verificationUrl, string userCode, string? accountLabel, Action onUserCancelled)
    {
        InitializeComponent();
        WindowThemeHelper.ApplyDarkTitleBar(this);

        _verificationUrl = verificationUrl;
        _userCode = userCode;
        _tempDataDir = Path.Combine(Path.GetTempPath(), $"XboxAchHunter_InPrivate_{Guid.NewGuid():N}");
        _onUserCancelled = onUserCancelled;

        CodeTextBox.Text = userCode;
        if (!string.IsNullOrWhiteSpace(accountLabel))
        {
            Title = $"微软商店库存授权：{accountLabel}（隐私隔离）";
            HeaderTitleText.Text = $"🕵️ 授权「{accountLabel}」商店库存 · 纯隐私隔离窗口";
        }

        try
        {
            Clipboard.SetText(userCode);
            CopyCodeBtn.Content = "✅ 已自动复制";
        }
        catch { }

        Loaded += OnLoaded;
        Closed += OnWindowClosed;
    }

    public void CloseFromHost()
    {
        _closedByHost = true;
        if (Dispatcher.CheckAccess())
        {
            Close();
        }
        else
        {
            Dispatcher.BeginInvoke(Close);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_tempDataDir);

            // CRITICAL: Disable OS Primary Account SSO AND enable InPrivate mode so main account / Windows SSO is NEVER touched!
            var envOptions = new CoreWebView2EnvironmentOptions
            {
                AllowSingleSignOnUsingOSPrimaryAccount = false
            };
            var env = await CoreWebView2Environment.CreateAsync(null, _tempDataDir, envOptions);
            var ctrlOptions = env.CreateCoreWebView2ControllerOptions();
            ctrlOptions.IsInPrivateModeEnabled = true;

            await AuthWebView.EnsureCoreWebView2Async(env, ctrlOptions);

            var core = AuthWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess)
                {
                    LoadingOverlay.Visibility = Visibility.Collapsed;
                }
                else if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    LoadingOverlay.Visibility = Visibility.Visible;
                    LoadingDetailText.Text = $"页面加载异常 ({args.WebErrorStatus})，请检查网络或点击右上角「刷新」。";
                }
            };

            core.Navigate(_verificationUrl);
        }
        catch (Exception ex)
        {
            LoadingOverlay.Visibility = Visibility.Visible;
            LoadingDetailText.Text = $"初始化隐私窗口失败：{ex.Message}\n您也可以在任意浏览器无痕窗口打开 {_verificationUrl} 并输入授权码 {_userCode}";
        }
    }

    private void OnCopyCodeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_userCode);
            CopyCodeBtn.Content = "✅ 已复制";
        }
        catch { }
    }

    private void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (AuthWebView.CoreWebView2 != null)
        {
            LoadingOverlay.Visibility = Visibility.Visible;
            AuthWebView.CoreWebView2.Navigate(_verificationUrl);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (!_closedByHost)
        {
            try { _onUserCancelled(); } catch { }
        }

        try { AuthWebView.Dispose(); } catch { }

        var dirToDelete = _tempDataDir;
        _ = Task.Run(async () =>
        {
            // Give WebView2 child processes a moment to release file handles before wiping temp profile
            for (int i = 0; i < 6; i++)
            {
                await Task.Delay(500);
                try
                {
                    if (Directory.Exists(dirToDelete))
                        Directory.Delete(dirToDelete, recursive: true);
                    break;
                }
                catch { }
            }
        });
    }
}
