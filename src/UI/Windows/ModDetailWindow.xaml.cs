using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using AetherMC.Models;
using AetherMC.Native;
using AetherMC.Services;
using AetherMC.UI.Motion;

namespace AetherMC.UI.Windows;

public partial class ModDetailWindow : Window
{
    private readonly ModrinthService _modrinth;
    private readonly CurseForgeService _curseForge;
    private readonly ModrinthProjectHit _project;
    private readonly List<LocalVersionInfo> _localVersions;
    private readonly bool _isCurseForge;

    public ModrinthProjectVersion? SelectedVersionToInstall { get; private set; }
    public LocalVersionInfo? SelectedTargetGameVersion { get; private set; }
    public string? CustomModpackInstanceName { get; private set; }
    public bool InstallDependencies => !_isCurseForge && ChkAutoDeps.IsChecked == true;

    public ModDetailWindow(
        ModrinthService modrinth,
        CurseForgeService curseForge,
        ModrinthProjectHit project,
        List<LocalVersionInfo> localVersions,
        LocalVersionInfo? currentSelected)
    {
        InitializeComponent();
        _modrinth = modrinth;
        _curseForge = curseForge;
        _project = project;
        _localVersions = localVersions;
        _isCurseForge = string.Equals(project.SourcePlatform, "CurseForge", StringComparison.OrdinalIgnoreCase);

        TxtTitle.Text = project.DisplayTitle;
        TxtPlatformBadge.Text = project.SourcePlatform;
        TxtMeta.Text = $"{project.ProjectTypeLabel} · {project.Author} · {project.DownloadsText}";
        TxtDescription.Text = project.DisplayDescription;

        if (project.LoadedIcon != null)
        {
            ImgIcon.Source = project.LoadedIcon;
        }
        else if (!string.IsNullOrWhiteSpace(project.IconUrl))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(project.IconUrl);
                bmp.DecodePixelWidth = 64;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                ImgIcon.Source = bmp;
            }
            catch { }
        }

        if (project.ProjectType == "modpack")
        {
            PanelTargetVersion.Visibility = Visibility.Collapsed;
            PanelModpackName.Visibility = Visibility.Visible;
            ChkAutoDeps.Visibility = Visibility.Collapsed;
            TxtModpackName.Text = GameInstallerService.SanitizeFolderName(project.Title);
            BtnInstall.Content = "安装整合包";
        }
        else
        {
            CmbTargetVersion.ItemsSource = _localVersions;
            CmbTargetVersion.SelectedItem = currentSelected ?? _localVersions.FirstOrDefault();
            ChkAutoDeps.Visibility = (!_isCurseForge && project.ProjectType == "mod") ? Visibility.Visible : Visibility.Collapsed;
        }

        Loaded += async (_, _) =>
        {
            DwmHelper.ApplyModernWindowStyle(this, VisualThemeEngine.CurrentPalette.IsDark);
            MotionHelper.AnimateFadeIn(RootGrid, 150);
            await LoadVersionsAsync();
        };
    }

    private async Task LoadVersionsAsync()
    {
        TxtVersionHeader.Text = $"正在拉取 {_project.SourcePlatform} 版本...";
        LstVersions.ItemsSource = null;

        string? mcVer = null;
        string? loader = null;

        if (_project.ProjectType != "modpack" && ChkShowAllVersions.IsChecked != true && CmbTargetVersion.SelectedItem is LocalVersionInfo lv)
        {
            mcVer = lv.MinecraftVersion;
            if (_project.ProjectType == "mod" && !string.IsNullOrEmpty(lv.ModrinthLoaderSlug))
                loader = lv.ModrinthLoaderSlug;
        }

        try
        {
            List<ModrinthProjectVersion> versions = _isCurseForge
                ? await _curseForge.GetModFilesAsync(_project.ProjectId, mcVer, loader)
                : await _modrinth.GetProjectVersionsAsync(_project.ProjectId, mcVer, loader);

            if (versions.Count == 0 && (mcVer != null || loader != null))
            {
                versions = _isCurseForge
                    ? await _curseForge.GetModFilesAsync(_project.ProjectId, null, null)
                    : await _modrinth.GetProjectVersionsAsync(_project.ProjectId, null, null);
                TxtVersionHeader.Text = $"未匹配当前版本，已列出全部 {versions.Count} 个文件";
            }
            else
            {
                TxtVersionHeader.Text = $"可用文件 ({versions.Count})";
            }

            LstVersions.ItemsSource = versions;
            if (versions.Count > 0)
                LstVersions.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            TxtVersionHeader.Text = $"加载失败：{ex.Message}";
        }
    }

    private async void OnTargetVersionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            await LoadVersionsAsync();
    }

    private async void OnFilterAllToggle(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
            await LoadVersionsAsync();
    }

    private void OnVersionDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LstVersions.SelectedItem is ModrinthProjectVersion)
            OnInstallClick(sender, e);
    }

    private void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (LstVersions.SelectedItem is not ModrinthProjectVersion ver)
        {
            MessageBox.Show("请先选择一个文件版本。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_project.ProjectType != "modpack")
        {
            if (CmbTargetVersion.SelectedItem is not LocalVersionInfo target)
            {
                MessageBox.Show("尚未安装任何游戏版本，请先在「下载」中安装一个版本。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SelectedTargetGameVersion = target;
        }
        else
        {
            CustomModpackInstanceName = TxtModpackName.Text.Trim();
        }

        SelectedVersionToInstall = ver;
        DialogResult = true;
        Close();
    }
}
