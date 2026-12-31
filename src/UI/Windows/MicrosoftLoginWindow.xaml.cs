using System.Diagnostics;
using System.IO;
using System.Web;
using System.Windows;
using AetherMC.Native;
using AetherMC.Services;
using Microsoft.Web.WebView2.Core;

namespace AetherMC.UI.Windows;

public partial class MicrosoftLoginWindow : Window
{
    private readonly string _webViewDataDir;
    private bool _completed;
    public string? AuthorizationCode { get; private set; }
    public bool RequestedExternalFallback { get; private set; }

    public MicrosoftLoginWindow(string cacheDirectory)
    {
        InitializeComponent();
        _webViewDataDir = Path.Combine(cacheDirectory, "webview2_auth");
        Loaded += OnLoaded;
        Closed += OnWindowClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        DwmHelper.ApplyModernWindowStyle(this, VisualThemeEngine.CurrentPalette.IsDark);
        try
        {
            Directory.CreateDirectory(_webViewDataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, _webViewDataDir);
            await BrowserView.EnsureCoreWebView2Async(env);

            BrowserView.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (CheckCallbackUrl(args.Uri))
                    args.Cancel = true;
            };
            BrowserView.CoreWebView2.NavigationCompleted += (_, _) => CheckCallbackUrl(BrowserView.Source?.ToString());
            BrowserView.CoreWebView2.HistoryChanged += (_, _) => CheckCallbackUrl(BrowserView.Source?.ToString());
            BrowserView.SourceChanged += (_, _) => CheckCallbackUrl(BrowserView.Source?.ToString());

            BrowserView.CoreWebView2.Navigate(AuthService.BuildMicrosoftAuthorizeUrl());
        }
        catch (Exception ex)
        {
            StatusText.Text = $"内置浏览器初始化失败 ({ex.Message})，建议使用「浏览器验证码登录」。";
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        // Explicitly dispose WebView2 so helper processes exit immediately with 0 residual RAM
        try { BrowserView.Dispose(); } catch { }
        OptimizationService.TrimLauncherMemory();
    }

    private bool CheckCallbackUrl(string? uriString)
    {
        if (_completed || string.IsNullOrWhiteSpace(uriString)) return false;
        if (!uriString.StartsWith(AuthService.OfficialLiveRedirectUri, StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var uri = new Uri(uriString);
            var query = HttpUtility.ParseQueryString(uri.Query);
            var code = query["code"];
            var err = query["error"];

            if (!string.IsNullOrWhiteSpace(code))
            {
                _completed = true;
                AuthorizationCode = code;
                // Defer DialogResult/Close out of WebView2 COM callback to prevent re-entrancy failure!
                Dispatcher.BeginInvoke(() =>
                {
                    try { DialogResult = true; Close(); } catch { }
                });
                return true;
            }
            if (!string.IsNullOrWhiteSpace(err))
            {
                _completed = true;
                var desc = query["error_description"] ?? err;
                Dispatcher.BeginInvoke(() =>
                {
                    MessageBox.Show($"微软登录被取消或拒绝: {desc}", "登录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                    try { DialogResult = false; Close(); } catch { }
                });
                return true;
            }
        }
        catch { }
        return false;
    }

    private void OnExternalBrowserFallbackClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(AuthService.BuildMicrosoftAuthorizeUrl()) { UseShellExecute = true });
        }
        catch { }
        RequestedExternalFallback = true;
        DialogResult = false;
        Close();
    }
}
