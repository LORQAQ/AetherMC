using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using AetherMC.Models;
using AetherMC.Native;
using AetherMC.Services;
using AetherMC.UI.Motion;
using Microsoft.Win32;

namespace AetherMC.UI.Windows;

public enum ModDetailAction
{
    None,
    Install,
    DownloadToLocal
}

public partial class ModDetailWindow : Window
{
    private static string? _lastSaveDirectory;
    private readonly ModrinthService _modrinth;
    private readonly CurseForgeService _curseForge;
    private readonly ModrinthProjectHit _project;
    private readonly List<LocalVersionInfo> _localVersions;
    private readonly bool _isCurseForge;
    private readonly bool _preferLocalDownload;

    public ModDetailAction SelectedAction { get; private set; } = ModDetailAction.None;
    public ModrinthProjectVersion? SelectedVersionToInstall { get; private set; }
    public LocalVersionInfo? SelectedTargetGameVersion { get; private set; }
    public string? CustomModpackInstanceName { get; private set; }
    public string? SelectedTargetWorldName { get; private set; }
    public string? CustomWorldMapName { get; private set; }
    public string? DownloadLocalFilePath { get; private set; }
    public bool InstallDependencies => !_isCurseForge && ChkAutoDeps.IsChecked == true;

    public ModDetailWindow(
        ModrinthService modrinth,
        CurseForgeService curseForge,
        ModrinthProjectHit project,
        List<LocalVersionInfo> localVersions,
        LocalVersionInfo? currentSelected,
        bool preferLocalDownload = false)
    {
        InitializeComponent();
        _modrinth = modrinth;
        _curseForge = curseForge;
        _project = project;
        _localVersions = localVersions;
        _isCurseForge = string.Equals(project.SourcePlatform, "CurseForge", StringComparison.OrdinalIgnoreCase);
        _preferLocalDownload = preferLocalDownload;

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
            _ = LoadIconViaMirrorAsync(project.IconUrl);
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

            if (project.ProjectType == "datapack")
            {
                PanelTargetWorld.Visibility = Visibility.Visible;
                BtnInstall.Content = "安装数据包";
                RefreshWorldSavesList();
            }
            else if (project.ProjectType == "world")
            {
                PanelWorldMapName.Visibility = Visibility.Visible;
                TxtWorldMapName.Text = GameInstallerService.SanitizeFolderName(project.Title);
                BtnInstall.Content = "安装地图";
            }
        }

        if (_preferLocalDownload)
        {
            Title = "下载到本地 — 选择版本";
            BtnDownloadLocal.Style = (Style)FindResource("PrimaryButton");
            BtnInstall.Style = (Style)FindResource("SecondaryButton");
        }

        Loaded += async (_, _) =>
        {
            DwmHelper.ApplyModernWindowStyle(this, VisualThemeEngine.CurrentPalette.IsDark);
            MotionHelper.AnimateFadeIn(RootGrid, 150);
            await LoadVersionsAsync();
        };
    }

    private async Task LoadIconViaMirrorAsync(string iconUrl)
    {
        try
        {
            var bytes = await HttpClientFactory.GetBytesWithProxyFallbackAsync(
                MirrorService.BuildModrinthCdnUrls(iconUrl), perUrlTimeoutSec: 6);
            if (bytes.Length == 0) return;

            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 64;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            await Dispatcher.InvokeAsync(() => ImgIcon.Source = bmp);
        }
        catch { }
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

    private void RefreshWorldSavesList()
    {
        if (_project.ProjectType != "datapack") return;
        var target = CmbTargetVersion.SelectedItem as LocalVersionInfo;
        var worlds = target != null ? ModrinthService.ListWorldSaves(target.GameDirectory) : new List<string>();
        CmbTargetWorld.ItemsSource = worlds;
        if (worlds.Count > 0)
        {
            CmbTargetWorld.SelectedIndex = 0;
            CmbTargetWorld.IsEnabled = true;
            TxtNoWorldHint.Visibility = Visibility.Collapsed;
        }
        else
        {
            CmbTargetWorld.SelectedIndex = -1;
            CmbTargetWorld.IsEnabled = false;
            TxtNoWorldHint.Visibility = Visibility.Visible;
        }
    }

    private async void OnTargetVersionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        RefreshWorldSavesList();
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
        {
            if (_preferLocalDownload) OnDownloadLocalClick(sender, e);
            else OnInstallClick(sender, e);
        }
    }

    private void OnDownloadLocalClick(object sender, RoutedEventArgs e)
    {
        if (LstVersions.SelectedItem is not ModrinthProjectVersion ver || ver.PrimaryFile == null)
        {
            MessageBox.Show("请先选择一个可下载的文件版本。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var safeFilename = GameInstallerService.SanitizeFolderName(ver.PrimaryFile.Filename);
        if (string.IsNullOrWhiteSpace(safeFilename))
            safeFilename = $"{GameInstallerService.SanitizeFolderName(_project.Title)}.jar";

        string ext = Path.GetExtension(safeFilename).ToLowerInvariant();
        string filter = ext switch
        {
            ".jar" => "模组文件 (*.jar)|*.jar|所有文件 (*.*)|*.*",
            ".mrpack" => "Modrinth 整合包 (*.mrpack)|*.mrpack|所有文件 (*.*)|*.*",
            ".zip" => "压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            _ => "所有文件 (*.*)|*.*"
        };

        var defaultDir = _lastSaveDirectory;
        if (string.IsNullOrWhiteSpace(defaultDir) || !Directory.Exists(defaultDir))
        {
            var userDownloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            defaultDir = Directory.Exists(userDownloads) ? userDownloads : Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        }

        var dlg = new SaveFileDialog
        {
            Title = $"下载 {_project.DisplayTitle} 到本地",
            FileName = safeFilename,
            Filter = filter,
            InitialDirectory = defaultDir,
            OverwritePrompt = true
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            _lastSaveDirectory = Path.GetDirectoryName(dlg.FileName);
            SelectedAction = ModDetailAction.DownloadToLocal;
            SelectedVersionToInstall = ver;
            DownloadLocalFilePath = dlg.FileName;
            DialogResult = true;
            Close();
        }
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
                MessageBox.Show("尚未安装任何游戏版本，请先在「下载」中安装一个版本，或点击「下载到本地」。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SelectedTargetGameVersion = target;
            if (_project.ProjectType == "datapack")
            {
                var world = CmbTargetWorld.SelectedItem as string;
                if (string.IsNullOrWhiteSpace(world))
                {
                    MessageBox.Show("当前版本下还没有游戏存档（saves），请先启动游戏新建一个世界，或点击「下载到本地」手动放入 datapacks 文件夹。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                SelectedTargetWorldName = world;
            }
            else if (_project.ProjectType == "world")
            {
                CustomWorldMapName = TxtWorldMapName.Text.Trim();
            }
        }
        else
        {
            CustomModpackInstanceName = TxtModpackName.Text.Trim();
        }

        SelectedAction = ModDetailAction.Install;
        SelectedVersionToInstall = ver;
        DialogResult = true;
        Close();
    }
}
