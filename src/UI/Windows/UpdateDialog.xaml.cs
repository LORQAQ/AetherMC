using System.Diagnostics;
using System.Windows;
using AetherMC.Models;
using AetherMC.Native;
using AetherMC.Services;
using AetherMC.UI.Motion;

namespace AetherMC.UI.Windows;

public partial class UpdateDialog : Window
{
    private readonly UpdateService _updateService;
    private UpdateCheckResult? _latestResult;
    private CancellationTokenSource? _dlCts;

    public bool UpdateAppliedAndRestarting { get; private set; }

    public UpdateDialog(UpdateService updateService, UpdateCheckResult? initialResult = null, bool autoCheckIfNull = false)
    {
        InitializeComponent();
        _updateService = updateService;
        _latestResult = initialResult;

        TxtVersionLine.Text = $"当前版本 v{UpdateService.CurrentVersion}";
        ApplyResultToUi(initialResult);

        Loaded += async (_, _) =>
        {
            DwmHelper.ApplyModernWindowStyle(this, VisualThemeEngine.CurrentPalette.IsDark);
            MotionHelper.AnimateFadeIn(RootGrid, 150);
            if (autoCheckIfNull && _latestResult == null)
                await RunCheckAsync();
        };

        Closing += (_, _) =>
        {
            _dlCts?.Cancel();
            _dlCts?.Dispose();
        };
    }

    private void ApplyResultToUi(UpdateCheckResult? res)
    {
        if (res == null)
        {
            LstChangelog.ItemsSource = UpdateService.BuiltInHistory;
            TxtStatusBadge.Text = $"v{UpdateService.CurrentVersion}";
            PanelNewVersionBanner.Visibility = Visibility.Collapsed;
            return;
        }

        LstChangelog.ItemsSource = res.History.Count > 0 ? res.History : UpdateService.BuiltInHistory;
        if (res.HasUpdate)
        {
            TxtDialogTitle.Text = $"发现新版本 v{res.LatestVersion}";
            TxtVersionLine.Text = $"当前 v{res.CurrentVersion}  →  最新 v{res.LatestVersion}" +
                                  (string.IsNullOrWhiteSpace(res.PublishedAt) ? "" : $"  ({res.PublishedAt})");
            TxtStatusBadge.Text = $"可更新 v{res.LatestVersion}";
            TxtNewVersionHeadline.Text = $"AetherMC v{res.LatestVersion} 已发布";
            TxtNewVersionSub.Text = res.FileSizeBytes > 0
                ? $"单文件 {res.FileSizeBytes / (1024.0 * 1024.0):F2} MB · 国内镜像高速直下"
                : "国内镜像高速直下 · 自动校验并平滑重启";
            PanelNewVersionBanner.Visibility = Visibility.Visible;
        }
        else
        {
            TxtDialogTitle.Text = "AetherMC 更新日志";
            TxtVersionLine.Text = $"当前版本 v{res.CurrentVersion} · 已是最新版本" +
                                  (string.IsNullOrWhiteSpace(res.SourceTag) ? "" : $" ({res.SourceTag})");
            TxtStatusBadge.Text = "已是最新";
            PanelNewVersionBanner.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RunCheckAsync()
    {
        BtnRecheck.IsEnabled = false;
        TxtStatusBadge.Text = "检查中...";
        try
        {
            _latestResult = await _updateService.CheckForUpdatesAsync();
            ApplyResultToUi(_latestResult);
        }
        catch (Exception ex)
        {
            TxtStatusBadge.Text = "检查失败";
            TxtVersionLine.Text = $"当前版本 v{UpdateService.CurrentVersion} · 检查失败：{ex.Message}";
        }
        finally
        {
            BtnRecheck.IsEnabled = true;
        }
    }

    private async void OnRecheckClick(object sender, RoutedEventArgs e) => await RunCheckAsync();

    private async void OnUpdateNowClick(object sender, RoutedEventArgs e)
    {
        if (_latestResult == null || !_latestResult.HasUpdate) return;

        BtnUpdateNow.IsEnabled = false;
        BtnRecheck.IsEnabled = false;
        PanelUpdateProgress.Visibility = Visibility.Visible;
        BtnClose.Content = "取消";

        _dlCts?.Cancel();
        _dlCts = new CancellationTokenSource();

        var progress = new Progress<DownloadProgressSnapshot>(snap =>
        {
            TxtProgressStage.Text = snap.CurrentStage;
            PrgUpdate.Value = snap.Percent;
            TxtProgressSpeed.Text = snap.BytesPerSecond >= 1024 * 1024
                ? $"{snap.BytesPerSecond / (1024.0 * 1024.0):F2} MB/s"
                : (snap.BytesPerSecond >= 1024 ? $"{snap.BytesPerSecond / 1024.0:F0} KB/s" : $"{snap.Percent:F0}%");
        });

        try
        {
            bool ok = await _updateService.DownloadAndApplyUpdateAsync(_latestResult, progress, _dlCts.Token);
            if (ok)
            {
                UpdateAppliedAndRestarting = true;
                DialogResult = true;
                Close();
            }
        }
        catch (OperationCanceledException)
        {
            TxtProgressStage.Text = "已取消更新";
            TxtProgressSpeed.Text = "";
        }
        catch (Exception ex)
        {
            TxtProgressStage.Text = $"更新失败：{ex.Message}";
            MessageBox.Show($"自动更新失败：{ex.Message}\n\n您也可以点击「GitHub Releases」手动下载最新版本。", "更新提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnUpdateNow.IsEnabled = true;
            BtnRecheck.IsEnabled = true;
            BtnClose.Content = "关闭";
        }
    }

    private void OnOpenGitHubClick(object sender, RoutedEventArgs e)
    {
        var url = _latestResult?.ReleasePageUrl ?? UpdateService.GitHubReleasesUrl;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        _dlCts?.Cancel();
        Close();
    }
}
