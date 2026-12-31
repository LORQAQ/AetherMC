using System.Diagnostics;
using System.IO;
using System.Web;
using System.Windows;
using AetherMC.Models;
using AetherMC.Native;
using AetherMC.Services;
using AetherMC.UI.Motion;
using AetherMC.UI.Rendering;
using Microsoft.Win32;

namespace AetherMC.UI.Windows;

public partial class AccountDialog : Window
{
    private readonly AuthService _authService;
    private readonly CryptoStorageService _storage;
    private readonly string _customAzureClientId;
    private YggdrasilAuthResult? _pendingYggResult;
    private string? _pickedOfflineSkinPath;
    private CancellationTokenSource? _deviceCts;
    private DeviceCodeInfo? _activeDeviceCode;

    public Account? CreatedAccount { get; private set; }

    public AccountDialog(AuthService authService, CryptoStorageService storage, string customAzureClientId = "", int initialTabIndex = 0)
    {
        InitializeComponent();
        _authService = authService;
        _storage = storage;
        _customAzureClientId = customAzureClientId;

        Loaded += (_, _) =>
        {
            DwmHelper.ApplyModernWindowStyle(this, VisualThemeEngine.CurrentPalette.IsDark);
            MotionHelper.AnimateFadeIn(RootGrid, 150);
            RefreshOfflineHeadPreview();
            if (initialTabIndex == 1) TabOffline.IsChecked = true;
            else if (initialTabIndex == 2) TabYggdrasil.IsChecked = true;
            else TabMicrosoft.IsChecked = true;
        };
        Closed += (_, _) =>
        {
            _deviceCts?.Cancel();
            _deviceCts?.Dispose();
        };
    }

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (PanelMicrosoft == null) return;
        PanelMicrosoft.Visibility = TabMicrosoft.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelOffline.Visibility = TabOffline.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelYggdrasil.Visibility = TabYggdrasil.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnMsWebLoginClick(object sender, RoutedEventArgs e)
    {
        var popup = new MicrosoftLoginWindow(_storage.CacheDirectory) { Owner = this };
        bool? ok = popup.ShowDialog();
        if (ok == true && !string.IsNullOrWhiteSpace(popup.AuthorizationCode))
        {
            await FinishMicrosoftWithCodeAsync(popup.AuthorizationCode);
        }
        else if (popup.RequestedExternalFallback)
        {
            TxtMsStatus.Text = "请在外部浏览器登录后复制地址栏完整链接粘贴到上方。";
        }
    }

    private async void OnMsDeviceCodeClick(object sender, RoutedEventArgs e)
    {
        _deviceCts?.Cancel();
        _deviceCts = new CancellationTokenSource();
        BtnMsDeviceCode.IsEnabled = false;
        BtnMsWebLogin.IsEnabled = false;
        try
        {
            TxtMsStatus.Text = "正在向微软申请登录验证码...";
            var info = await _authService.RequestMicrosoftDeviceCodeAsync(_customAzureClientId, _deviceCts.Token);
            _activeDeviceCode = info;
            TxtMsDeviceCodeValue.Text = info.UserCode;
            PanelMsDeviceCodeBox.Visibility = Visibility.Visible;

            try { Clipboard.SetText(info.UserCode); } catch { }
            try { Process.Start(new ProcessStartInfo(info.VerificationUri) { UseShellExecute = true }); } catch { }

            TxtMsStatus.Text = "验证码已自动复制并打开微软验证网页，粘贴确认后此处会自动完成登录...";
            CreatedAccount = await _authService.PollMicrosoftDeviceCodeAsync(_customAzureClientId, info, _deviceCts.Token);
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TxtMsStatus.Text = $"失败：{ex.Message}";
        }
        finally
        {
            BtnMsDeviceCode.IsEnabled = true;
            BtnMsWebLogin.IsEnabled = true;
        }
    }

    private void OnCopyMsDeviceCodeClick(object sender, RoutedEventArgs e)
    {
        if (_activeDeviceCode == null) return;
        try { Clipboard.SetText(_activeDeviceCode.UserCode); TxtMsStatus.Text = $"已复制验证码：{_activeDeviceCode.UserCode}"; } catch { }
    }

    private void OnReopenMsLinkClick(object sender, RoutedEventArgs e)
    {
        var url = _activeDeviceCode?.VerificationUri ?? "https://www.microsoft.com/link";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private async void OnMsManualCodeClick(object sender, RoutedEventArgs e)
    {
        var raw = TxtMsCallbackUrl.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            TxtMsStatus.Text = "请先粘贴回调链接或授权码。";
            return;
        }

        string code = raw;
        if (raw.Contains("code=", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var uri = new Uri(raw);
                code = HttpUtility.ParseQueryString(uri.Query)["code"] ?? raw;
            }
            catch { }
        }
        await FinishMicrosoftWithCodeAsync(code);
    }

    private async Task FinishMicrosoftWithCodeAsync(string authCode)
    {
        BtnMsWebLogin.IsEnabled = false;
        TxtMsStatus.Text = "正在完成 Xbox / Minecraft 验证...";
        try
        {
            CreatedAccount = await _authService.CompleteMicrosoftLiveCodeLoginAsync(authCode);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            TxtMsStatus.Text = $"登录失败：{ex.Message}";
        }
        finally
        {
            BtnMsWebLogin.IsEnabled = true;
        }
    }

    private void RefreshOfflineHeadPreview()
    {
        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(_pickedOfflineSkinPath) && File.Exists(_pickedOfflineSkinPath))
        {
            try { bytes = File.ReadAllBytes(_pickedOfflineSkinPath); } catch { }
        }
        ImgOfflineHeadPreview.Source = Skin3DRenderer.RenderIsometricHead(bytes, ChkSlimSkin.IsChecked == true, 96);
    }

    private void OnOfflineSkinOptionChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RefreshOfflineHeadPreview();
    }

    private void OnOfflineNameChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        var name = TxtOfflineName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            TxtOfflineUuidPreview.Text = "UUID: -";
            TxtOfflineNameWarn.Visibility = Visibility.Collapsed;
            return;
        }
        var u = AuthService.GenerateOfflineUuid(name);
        TxtOfflineUuidPreview.Text = $"UUID: {u[..8]}-{u[8..12]}-{u[12..16]}-{u[16..20]}-{u[20..]}";

        if (!AuthService.IsValidMinecraftUsername(name))
        {
            TxtOfflineNameWarn.Text = "含中文或非规范字符，联机时会报 Invalid characters in username（需 3~16 位英文/数字/下划线）";
            TxtOfflineNameWarn.Visibility = Visibility.Visible;
        }
        else
        {
            TxtOfflineNameWarn.Visibility = Visibility.Collapsed;
        }
    }

    private void OnGenerateOfflineNameClick(object sender, RoutedEventArgs e)
    {
        TxtOfflineName.Text = AuthService.SuggestValidUsername(TxtOfflineName.Text);
    }

    private void OnPickOfflineSkinClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Minecraft 皮肤 PNG (*.png)|*.png", Title = "选择皮肤" };
        if (dlg.ShowDialog() == true)
        {
            _pickedOfflineSkinPath = dlg.FileName;
            TxtOfflineSkinFile.Text = Path.GetFileName(dlg.FileName);
            RefreshOfflineHeadPreview();
        }
    }

    private void OnOfflineCreateClick(object sender, RoutedEventArgs e)
    {
        var name = TxtOfflineName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("请输入玩家名。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!AuthService.IsValidMinecraftUsername(name))
        {
            var suggested = AuthService.SuggestValidUsername(name);
            var choice = MessageBox.Show(
                $"离线名「{name}」包含中文或非法字符，新版 Minecraft 联机时会直接报错断开 (Invalid characters in username)。\n\n点击「是」自动改用合法英文名「{suggested}」；\n点击「否」保留原名（仅适合单人模式）。",
                "联机用户名提醒",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);
            if (choice == MessageBoxResult.Cancel) return;
            if (choice == MessageBoxResult.Yes) name = suggested;
        }

        CreatedAccount = AuthService.CreateOfflineAccount(name, ChkSlimSkin.IsChecked == true);
        if (!string.IsNullOrWhiteSpace(_pickedOfflineSkinPath))
            CreatedAccount.SkinUrl = _pickedOfflineSkinPath;
        DialogResult = true;
        Close();
    }

    private void OnPresetLittleSkin(object sender, RoutedEventArgs e) => TxtYggUrl.Text = "https://littleskin.cn/api/yggdrasil";
    private void OnPresetRedstone(object sender, RoutedEventArgs e) => TxtYggUrl.Text = "https://skin.redstone.moe/api/yggdrasil";

    private async void OnYggAuthenticateClick(object sender, RoutedEventArgs e)
    {
        var url = TxtYggUrl.Text.Trim();
        var email = TxtYggEmail.Text.Trim();
        var pwd = TxtYggPassword.Password;

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pwd))
        {
            TxtYggStatus.Text = "请填写完整信息。";
            return;
        }

        BtnYggAuth.IsEnabled = false;
        TxtYggStatus.Text = "正在验证...";
        try
        {
            var result = await _authService.AuthenticateYggdrasilAsync(url, email, pwd);
            _pendingYggResult = result;

            if (result.Profiles.Count == 1)
            {
                CreatedAccount = _authService.BuildYggdrasilAccount(result, result.Profiles[0], email);
                DialogResult = true;
                Close();
                return;
            }

            CmbYggProfiles.ItemsSource = result.Profiles;
            CmbYggProfiles.SelectedItem = result.SelectedProfile ?? result.Profiles[0];
            PanelYggProfiles.Visibility = Visibility.Visible;
            TxtYggStatus.Text = $"验证成功 ({result.ServerName})，共 {result.Profiles.Count} 个角色";
        }
        catch (Exception ex)
        {
            TxtYggStatus.Text = $"认证失败：{ex.Message}";
        }
        finally
        {
            BtnYggAuth.IsEnabled = true;
        }
    }

    private void OnYggConfirmProfileClick(object sender, RoutedEventArgs e)
    {
        if (_pendingYggResult == null || CmbYggProfiles.SelectedItem is not YggdrasilProfileOption profile)
            return;

        CreatedAccount = _authService.BuildYggdrasilAccount(_pendingYggResult, profile, TxtYggEmail.Text.Trim());
        DialogResult = true;
        Close();
    }
}
