using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AetherMC.Models;
using AetherMC.Native;
using AetherMC.Services;
using AetherMC.UI.Motion;
using AetherMC.UI.Rendering;
using AetherMC.UI.Windows;
using Microsoft.Win32;

namespace AetherMC.UI;

public partial class MainWindow : Window
{
    private sealed record PaletteCommandItem(string Title, string Category, string Keywords, Action Execute);

    private readonly CryptoStorageService _storage = new();
    private readonly MirrorService _mirror = new();
    private readonly DownloadEngine _downloader = new();
    private readonly AuthService _auth = new();
    private readonly SkinAvatarService _avatars = new();
    private readonly ThumbnailCacheService _thumbnails;
    private readonly VersionService _versionService = new();
    private readonly JavaService _javaService;
    private readonly GameInstallerService _installer;
    private readonly ModrinthService _modrinth;
    private readonly CurseForgeService _curseForge;
    private readonly PackageImportService _packageImporter;
    private readonly GameLauncherService _launcher;
    private readonly DownloadQueueManager _queue;
    private readonly FriendMultiplayerService _friendMp = new();
    private readonly UpdateService _updater;
    private UpdateCheckResult? _latestUpdateResult;

    private AppConfig _config = new();
    private List<Account> _accounts = new();
    private List<LocalVersionInfo> _localVersions = new();
    private List<LocalModItem> _allModsOfSelectedVersion = new();
    private List<JavaRuntimeInfo> _javaRuntimes = new();
    private List<RemoteVersionEntry> _allRemoteVersions = new();
    private readonly ObservableCollection<BundledAddonSelection> _bundledAddons = new();
    private readonly ObservableCollection<ConsoleLogLine> _visibleLogs = new();
    private readonly List<ConsoleLogLine> _allLogEntries = new(2048);

    private CancellationTokenSource? _iconLoadCts;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly DispatcherTimer _roomUptimeTimer;
    private CrashDiagnosis? _lastCrashDiagnosis;
    private ManagedDownloadTask? _observedActiveTask;
    private LanWorldInfo? _latestDetectedLan;
    private DecodedRoomInvite? _decodedJoinInvite;

    private bool _isInitializing = true;
    private bool _isSyncingMcDirs = false;
    private string? _renamingMcDirPath;
    private DailyQuote? _currentHomeQuote;
    private int _homeQuoteSwitchCount = 0;
    private bool _isFetchingHomeQuote = false;
    private bool _isCoreManifestLoaded = false;
    private bool _themeThumbsLoaded = false;
    private bool _mpIllustrationsLoaded = false;
    private bool _studioBackdropLoaded = false;
    private DateTime _lastParallaxUtc = DateTime.MinValue;
    private string _currentModrinthType = "mod";
    private bool _useCurseForgeSource = false;
    private bool _isUpdatingDownloadTab = false;
    private int _modrinthPageIndex = 0;
    private int _modrinthTotalHits = 0;
    private const int ModrinthPageSize = 20;

    public MainWindow()
    {
        InitializeComponent();

        _thumbnails = new ThumbnailCacheService(_storage);
        _javaService = new JavaService(_storage, _downloader);
        _installer = new GameInstallerService(_mirror, _downloader, _versionService, _storage);
        _modrinth = new ModrinthService(_downloader, _installer, _storage);
        _curseForge = new CurseForgeService(_downloader, _storage);
        _packageImporter = new PackageImportService(_downloader, _installer, _modrinth, _versionService);
        _launcher = new GameLauncherService(_versionService, _installer, _auth, _mirror, _downloader, _storage);
        _queue = new DownloadQueueManager(act => Dispatcher.BeginInvoke(act));
        _updater = new UpdateService(_downloader);

        LstDownloadQueue.ItemsSource = _queue.Tasks;
        LstBundledAddons.ItemsSource = _bundledAddons;
        LstConsoleLogs.ItemsSource = _visibleLogs;
        _visibleLogs.CollectionChanged += (_, _) =>
        {
            if (TxtConsoleEmptyHint != null)
                TxtConsoleEmptyHint.Visibility = _visibleLogs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        };

        _bundledAddons.CollectionChanged += (_, _) =>
        {
            UpdateBundledAddonsHeader();
            RebuildQuickAddonPresetChips();
        };

        _queue.Tasks.CollectionChanged += (_, _) => UpdateQueueUiIndicators();
        _queue.ActiveTaskChanged += OnQueueActiveTaskChanged;
        _queue.TaskCompleted += _ =>
        {
            UpdateQueueUiIndicators();
            UpdateCacheSizeLabel();
            OptimizationService.TrimLauncherMemory();
            UpdateMemoryTelemetry();
        };
        _queue.TaskCanceled += task =>
        {
            UpdateQueueUiIndicators();
            UpdateCacheSizeLabel();
            RefreshLocalVersions();
            ShowToast($"已取消「{task.Title}」并清理已下载文件");
        };
        _queue.TaskFailed += (task, ex) =>
        {
            UpdateQueueUiIndicators();
            MessageBox.Show($"{task.Title} 失败：\n{ex.Message}", "失败", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        _launcher.LogLineReceived += OnGameLogLineReceived;
        _launcher.GameExited += OnGameProcessExited;

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _telemetryTimer.Tick += (_, _) => UpdateMemoryTelemetry();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); MotionHelper.AnimateToastOut(PanelToast); };

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            if (DlPanelModrinth?.Visibility == Visibility.Visible)
            {
                _modrinthPageIndex = 0;
                _ = SearchResourcesAsync();
            }
        };

        _roomUptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _roomUptimeTimer.Tick += (_, _) => UpdateHostUptimeLabel();

        _friendMp.LanWorldsUpdated += OnLanWorldsUpdated;
        _friendMp.HostTunnelUnexpectedlyStopped += msg => Dispatcher.Invoke(() =>
        {
            _roomUptimeTimer.Stop();
            SyncHostRoomUi();
            ShowToast(msg);
        });

        Loaded += OnWindowLoaded;
        StateChanged += OnWindowStateChanged;
        NavCapsuleHost.SizeChanged += (_, _) => UpdateTopNavGlidePill(instant: true);
        Activated += (_, _) => SetAmbientMotionActive(true);
        Deactivated += (_, _) => SetAmbientMotionActive(false);
        Closing += (_, _) =>
        {
            _telemetryTimer.Stop();
            _toastTimer.Stop();
            _searchDebounceTimer.Stop();
            _roomUptimeTimer.Stop();
            _iconLoadCts?.Cancel();
            _friendMp.Dispose();
            SetAmbientMotionActive(false);
        };
    }

    private void SetAmbientMotionActive(bool active)
    {
        bool onHome = PageHome?.Visibility == Visibility.Visible;
        HomeBiomeBackdrop?.SetActive(active && onHome);
        HomeSkin3D?.SetWindowActive(active && onHome);
        AccountsSkin3D?.SetWindowActive(active && PageAccounts?.Visibility == Visibility.Visible);
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _config = _storage.LoadConfig();
        _accounts = _storage.LoadAccounts();
        _mirror.ConfiguredMode = _config.MirrorMode;

        DwmHelper.InstallBorderlessMaximizeWorkAreaHook(this);
        ApplyActiveVisualTheme();
        MotionHelper.AnimateFadeIn(RootFrame, 180);
        Dispatcher.BeginInvoke(() => UpdateTopNavGlidePill(instant: true), DispatcherPriority.Loaded);

        PopulateSettingsControls();
        RefreshAccountsUi();
        RefreshLocalVersions();
        RefreshServersListUi();
        UpdateQuickPlayBadge();
        ShowHomeQuote(DailyQuoteService.GetNextLocalQuote(), animate: false);
        DailyQuoteService.PrefetchOnlineQuotesInBackground();
        RebuildQuickAddonPresetChips();
        UpdateQueueUiIndicators();
        UpdateMemoryTelemetry();
        _telemetryTimer.Start();
        SetAmbientMotionActive(true);

        _isInitializing = false;

        _ = Task.Run(async () =>
        {
            var javas = await _javaService.ScanInstalledJavasAsync();
            Dispatcher.Invoke(() =>
            {
                _javaRuntimes = javas;
                RefreshJavaUi();
            });
            await Task.Delay(350);
            OptimizationService.TrimLauncherMemory();
            Dispatcher.Invoke(UpdateMemoryTelemetry);
        });

        _ = Task.Run(async () =>
        {
            var pings = await _mirror.MeasureMirrorsAsync();
            Dispatcher.Invoke(() => UpdateMirrorUi(pings));
            await Task.Delay(300);
            OptimizationService.TrimLauncherMemory();
            Dispatcher.Invoke(UpdateMemoryTelemetry);
        });

        _ = Task.Run(UpdateService.CleanupOldUpdateBackups);

        var updatedFrom = UpdateService.GetUpdatedFromArg();
        if (!string.IsNullOrWhiteSpace(updatedFrom))
        {
            Dispatcher.BeginInvoke(() =>
            {
                ShowToast($"已更新至 AetherMC v{UpdateService.CurrentVersion}");
                OpenUpdateDialog(autoCheckIfNull: false);
            }, DispatcherPriority.ApplicationIdle);
        }
        else if (_config.AutoCheckUpdates)
        {
            _ = CheckForUpdatesSilentlyAsync();
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool isMax = WindowState == WindowState.Maximized;
        RootFrame.Margin = new Thickness(0);
        RootFrame.BorderThickness = isMax ? new Thickness(0) : new Thickness(1);
        BtnMaxRestore.Content = isMax ? "❐" : "☐";

        if (WindowState == WindowState.Minimized)
        {
            _telemetryTimer.Stop();
            SetAmbientMotionActive(false);
            OptimizationService.TrimLauncherMemory();
        }
        else
        {
            UpdateMemoryTelemetry();
            _telemetryTimer.Start();
            SetAmbientMotionActive(true);
            Dispatcher.BeginInvoke(() => UpdateTopNavGlidePill(instant: true), DispatcherPriority.Loaded);
            if (!isMax)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(350);
                    OptimizationService.TrimLauncherMemory();
                    _ = Dispatcher.BeginInvoke(UpdateMemoryTelemetry, DispatcherPriority.Background);
                });
            }
        }
    }

    private void ApplyActiveVisualTheme()
    {
        var accentColor = VisualThemeEngine.ApplyTheme(_config.ThemePreset, _config.AccentColorHex, this);
        HomeBiomeBackdrop.ApplyTheme(_config.ThemePreset, accentColor);
        ApplyThemeAndCustomWallpapers();
        SyncThemeRadioCards();
    }

    private void ApplyThemeAndCustomWallpapers()
    {
        var palette = VisualThemeEngine.GetPalette(_config.ThemePreset);
        BitmapSource? activeWallpaper = null;

        if (!string.IsNullOrWhiteSpace(palette.WallpaperResourcePath))
            activeWallpaper = BackdropArtHelper.LoadResourceBitmap(palette.WallpaperResourcePath, decodeWidth: 1180);

        ImgThemeWallpaper.Source = activeWallpaper;
        if (!_isInitializing && activeWallpaper != null)
        {
            ImgThemeWallpaper.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ParallaxEase });
        }

        BitmapSource? customBmp = null;
        if (!string.IsNullOrWhiteSpace(_config.CustomBackgroundImagePath) && File.Exists(_config.CustomBackgroundImagePath))
        {
            customBmp = BackdropArtHelper.LoadFileBitmap(_config.CustomBackgroundImagePath, decodeWidth: 1280);
            ImgCustomBg.Source = customBmp;
            ImgCustomBg.Opacity = Math.Clamp(_config.BackgroundOpacity, 0.15, 1.0);
            ImgThumbCustom.Source = BackdropArtHelper.LoadFileBitmap(_config.CustomBackgroundImagePath, decodeWidth: 260);
            PanelCustomThumbPlaceholder.Visibility = Visibility.Collapsed;
            PanelCustomBgControls.Visibility = Visibility.Visible;
        }
        else
        {
            ImgCustomBg.Source = null;
            ImgThumbCustom.Source = null;
            PanelCustomThumbPlaceholder.Visibility = Visibility.Visible;
            PanelCustomBgControls.Visibility = Visibility.Collapsed;
        }

        // Pre-compute ultra-lightweight (~50 KB) frosted blurred backdrop for sub-pages
        var blurSource = customBmp ?? activeWallpaper;
        ImgBlurredBackdrop.Source = blurSource != null ? BackdropArtHelper.CreateSoftBlurredBackdrop(blurSource) : null;

        // Quietly reclaim previous wallpaper unmanaged buffers after theme switch
        if (!_isInitializing)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(350);
                OptimizationService.TrimLauncherMemory();
                _ = Dispatcher.BeginInvoke(UpdateMemoryTelemetry, DispatcherPriority.Background);
            });
        }
    }

    private void EnsureThemeThumbnailsLoaded()
    {
        if (_themeThumbsLoaded) return;
        _themeThumbsLoaded = true;
        ImgThumbObsidian.Source = BackdropArtHelper.LoadResourceBitmap("src/Assets/Wallpapers/emerald_valley.jpg", decodeWidth: 240);
        ImgThumbSakura.Source = BackdropArtHelper.LoadResourceBitmap("src/Assets/Wallpapers/sakura_pavilion.jpg", decodeWidth: 240);
        ImgThumbEnder.Source = BackdropArtHelper.LoadResourceBitmap("src/Assets/Wallpapers/ender_citadel.jpg", decodeWidth: 240);
        ImgThumbOcean.Source = BackdropArtHelper.LoadResourceBitmap("src/Assets/Wallpapers/ocean_prism.jpg", decodeWidth: 240);
    }

    private void ClearThemeThumbnails()
    {
        if (!_themeThumbsLoaded) return;
        _themeThumbsLoaded = false;
        ImgThumbObsidian.Source = null;
        ImgThumbSakura.Source = null;
        ImgThumbEnder.Source = null;
        ImgThumbOcean.Source = null;
    }

    private void SyncThemeRadioCards()
    {
        if (ThemeObsidian == null) return;
        bool prev = _isInitializing;
        _isInitializing = true;
        ThemeObsidian.IsChecked = _config.ThemePreset == VisualThemePreset.ObsidianFrost;
        ThemeSakura.IsChecked = _config.ThemePreset == VisualThemePreset.SakuraDawn;
        ThemeEnder.IsChecked = _config.ThemePreset == VisualThemePreset.EnderTwilight;
        ThemeOcean.IsChecked = _config.ThemePreset == VisualThemePreset.OceanMonument;
        ThemeMica.IsChecked = _config.ThemePreset == VisualThemePreset.MicaNative;
        _isInitializing = prev;
    }

    #region Chrome, Navigation, Toast & Queue Drawer

    private void ShowToast(string message)
    {
        Dispatcher.Invoke(() =>
        {
            TxtToastMessage.Text = message;
            MotionHelper.AnimateToastIn(PanelToast);
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    private void OnQuickToggleLightDarkClick(object sender, RoutedEventArgs e)
    {
        if (_config.ThemePreset == VisualThemePreset.SakuraDawn)
        {
            _config.ThemePreset = VisualThemePreset.ObsidianFrost;
            _config.AccentColorHex = "#10B981";
        }
        else
        {
            _config.ThemePreset = VisualThemePreset.SakuraDawn;
            _config.AccentColorHex = "#E11D48";
        }
        ApplyActiveVisualTheme();
        _storage.SaveConfig(_config);
        ShowToast(VisualThemeEngine.GetPalette(_config.ThemePreset).DisplayName);
    }

    private void OnToggleQueueDrawerClick(object sender, RoutedEventArgs e)
    {
        if (DrawerQueue.Visibility == Visibility.Visible) MotionHelper.AnimateDrawerClose(DrawerQueue);
        else MotionHelper.AnimateDrawerOpen(DrawerQueue);
    }

    private void OnDownloadStripClick(object sender, MouseButtonEventArgs e)
    {
        if (DrawerQueue.Visibility != Visibility.Visible) MotionHelper.AnimateDrawerOpen(DrawerQueue);
    }

    private void OnClearFinishedTasksClick(object sender, RoutedEventArgs e) { _queue.ClearFinished(); UpdateQueueUiIndicators(); }
    private void OnCancelSingleTaskClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is ManagedDownloadTask t) _queue.CancelTask(t); }
    private void OnCancelDownloadClick(object sender, RoutedEventArgs e) { if (_queue.ActiveTask != null) _queue.CancelTask(_queue.ActiveTask); }

    private void OnQueueActiveTaskChanged(ManagedDownloadTask? task)
    {
        if (_observedActiveTask != null) _observedActiveTask.PropertyChanged -= OnActiveTaskPropertyChanged;
        _observedActiveTask = task;
        UpdateQueueUiIndicators();

        if (task == null) { PanelDownloadBar.Visibility = Visibility.Collapsed; return; }
        task.PropertyChanged += OnActiveTaskPropertyChanged;
        PanelDownloadBar.Visibility = Visibility.Visible;
        SyncActiveTaskStrip(task);
    }

    private void OnActiveTaskPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is ManagedDownloadTask t) SyncActiveTaskStrip(t);
    }

    private void SyncActiveTaskStrip(ManagedDownloadTask task)
    {
        TxtDlTaskName.Text = task.Title;
        TxtDlStage.Text = task.Stage;
        TxtDlCount.Text = task.CountText;
        TxtDlSpeed.Text = task.SpeedText;
        TxtDlPercent.Text = task.PercentText;
        MotionHelper.AnimateProgress(PrgDlBar, task.Percent);
    }

    private void UpdateQueueUiIndicators()
    {
        int active = _queue.ActiveOrQueuedCount;
        TxtQueuePill.Text = active > 0 ? active.ToString() : "";
        TxtQueuePill.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtQueueEmpty.Visibility = _queue.Tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && PanelCommandPalette.Visibility == Visibility.Visible)
        {
            CloseCommandPalette();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.K:
                    if (PanelCommandPalette.Visibility == Visibility.Visible) CloseCommandPalette();
                    else OpenCommandPalette();
                    e.Handled = true;
                    break;
                case Key.D1: NavHome.IsChecked = true; e.Handled = true; break;
                case Key.D2: NavVersions.IsChecked = true; e.Handled = true; break;
                case Key.D3: NavDownloads.IsChecked = true; e.Handled = true; break;
                case Key.D4: NavServers.IsChecked = true; e.Handled = true; break;
                case Key.D5: NavSettings.IsChecked = true; e.Handled = true; break;
                case Key.D6: NavAccounts.IsChecked = true; e.Handled = true; break;
                case Key.D7:
                case Key.L: NavConsole.IsChecked = true; e.Handled = true; break;
            }
        }
        else if (e.Key == Key.F5)
        {
            if (NavVersions.IsChecked == true || NavHome.IsChecked == true) { RefreshLocalVersions(); ShowToast("已刷新"); }
            else if (NavServers.IsChecked == true) _ = PingAllServersAsync();
        }
    }

    private void OpenCommandPalette()
    {
        PanelCommandPalette.Visibility = Visibility.Visible;
        TxtPaletteQuery.Text = "";
        RefreshPaletteItems("");
        MotionHelper.AnimateSubPanelEnter(PanelCommandPalette);
        Dispatcher.BeginInvoke(() => TxtPaletteQuery.Focus(), DispatcherPriority.Input);
    }

    private void CloseCommandPalette() => PanelCommandPalette.Visibility = Visibility.Collapsed;
    private void OnCommandPaletteBackdropClick(object sender, MouseButtonEventArgs e) => CloseCommandPalette();
    private void OnCommandPaletteCardClick(object sender, MouseButtonEventArgs e) => e.Handled = true;
    private void OnPaletteQueryChanged(object sender, TextChangedEventArgs e) => RefreshPaletteItems(TxtPaletteQuery.Text.Trim());

    private void RefreshPaletteItems(string query)
    {
        var all = new List<PaletteCommandItem>();

        foreach (var v in _localVersions)
            all.Add(new($"启动 {v.Id}", "版本", $"{v.Id} {v.ShortLoaderName} launch 启动", () =>
            {
                _config.SelectedVersionId = v.Id;
                _storage.SaveConfig(_config);
                CmbHomeVersions.SelectedItem = v;
                NavHome.IsChecked = true;
                _ = LaunchGameCoreAsync(_config.QuickPlayServerAddress);
            }));

        foreach (var s in _config.FavoriteServers)
            all.Add(new($"直连 {s.Name} ({s.Address})", "服务器", $"{s.Name} {s.Address} server 联机", () =>
            {
                NavHome.IsChecked = true;
                _ = LaunchGameCoreAsync(s.Address);
            }));

        foreach (var t in VisualThemeEngine.Themes)
            all.Add(new($"切换主题 · {t.DisplayName}", "外观", $"{t.DisplayName} theme 主题 皮肤 外观", () =>
            {
                _config.ThemePreset = t.Preset;
                _config.AccentColorHex = t.DefaultAccentHex;
                ApplyActiveVisualTheme();
                _storage.SaveConfig(_config);
                ShowToast(t.DisplayName);
            }));

        all.Add(new("好友联机 · 创建 / 加入房间", "联机", "friend room coop lan 好友 联机 开房 进房", () =>
        {
            NavServers.IsChecked = true;
            MpTabFriendRoom.IsChecked = true;
        }));
        all.Add(new("导入整合包 / 本地版本", "操作", "import mrpack zip 导入 整合包", () => _ = OpenUniversalImportDialogAsync(null)));
        all.Add(new("微软正版登录", "账号", "microsoft login 微软 登录 正版", () => OpenAccountDialog(0)));
        all.Add(new("添加离线账号", "账号", "offline login 离线 登录", () => OpenAccountDialog(1)));
        all.Add(new("打开游戏目录", "操作", "folder dir 目录 文件夹", () => OpenFolderInExplorer(GetSelectedVersion()?.GameDirectory ?? _config.MinecraftDirectory)));
        all.Add(new("查看运行日志与崩溃诊断", "工具", "console log crash 日志 崩溃", () => NavConsole.IsChecked = true));
        all.Add(new("释放启动器闲置内存", "性能", "ram memory trim 内存 清理 释放", () => OnTrimMemoryClick(this, new RoutedEventArgs())));

        List<PaletteCommandItem> filtered;
        if (string.IsNullOrWhiteSpace(query))
        {
            filtered = all.Take(10).ToList();
        }
        else
        {
            filtered = all.Where(x =>
                x.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                x.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(8).ToList();

            filtered.Add(new($"在模组库中搜索「{query}」", "下载", query, () =>
            {
                NavDownloads.IsChecked = true;
                DlTabMods.IsChecked = true;
                TxtModrinthSearch.Text = query;
                _searchDebounceTimer.Stop();
                _modrinthPageIndex = 0;
                _ = SearchResourcesAsync();
            }));
        }

        LstPaletteItems.ItemsSource = filtered;
        if (filtered.Count > 0) LstPaletteItems.SelectedIndex = 0;
    }

    private void OnPaletteKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && LstPaletteItems.Items.Count > 0)
        {
            LstPaletteItems.SelectedIndex = (LstPaletteItems.SelectedIndex + 1) % LstPaletteItems.Items.Count;
            LstPaletteItems.ScrollIntoView(LstPaletteItems.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && LstPaletteItems.Items.Count > 0)
        {
            LstPaletteItems.SelectedIndex = (LstPaletteItems.SelectedIndex - 1 + LstPaletteItems.Items.Count) % LstPaletteItems.Items.Count;
            LstPaletteItems.ScrollIntoView(LstPaletteItems.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && LstPaletteItems.SelectedItem is PaletteCommandItem item)
        {
            CloseCommandPalette();
            item.Execute();
            e.Handled = true;
        }
    }

    private void OnPaletteItemClick(object sender, MouseButtonEventArgs e)
    {
        if (LstPaletteItems.SelectedItem is PaletteCommandItem item)
        {
            CloseCommandPalette();
            item.Execute();
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        bool canDrop = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        if (canDrop && DragDropOverlay.Visibility != Visibility.Visible)
            DragDropOverlay.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        DragDropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        DragDropOverlay.Visibility = Visibility.Collapsed;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        var droppedDir = files.FirstOrDefault(Directory.Exists);
        if (droppedDir != null) { await OpenUniversalImportDialogAsync(droppedDir); return; }

        var mrpack = files.FirstOrDefault(f => f.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase));
        if (mrpack != null) { await OpenUniversalImportDialogAsync(mrpack); return; }

        var jars = files.Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)).ToList();
        if (jars.Count > 0)
        {
            var ver = GetSelectedVersion();
            if (ver == null) { ShowToast("请先安装一个版本"); return; }
            var modsDir = Path.Combine(ver.GameDirectory, "mods");
            Directory.CreateDirectory(modsDir);
            foreach (var j in jars) File.Copy(j, Path.Combine(modsDir, Path.GetFileName(j)), overwrite: true);
            RefreshLocalVersions();
            ShowToast($"已放入 {jars.Count} 个模组");
            return;
        }

        var zips = files.Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
        if (zips.Count > 0)
        {
            if (zips.Count == 1)
            {
                try
                {
                    if (_packageImporter.InspectArchive(zips[0]).Kind != ImportPackageKind.Unknown)
                    {
                        await OpenUniversalImportDialogAsync(zips[0]);
                        return;
                    }
                }
                catch { }
            }
            var ver = GetSelectedVersion();
            if (ver == null) { ShowToast("请先安装一个版本"); return; }
            var choice = MessageBox.Show("「是」放入光影 (shaderpacks)，「否」放入资源包 (resourcepacks)。", "安装 ZIP", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel) return;
            string sub = choice == MessageBoxResult.Yes ? "shaderpacks" : "resourcepacks";
            var dest = Path.Combine(ver.GameDirectory, sub);
            Directory.CreateDirectory(dest);
            foreach (var z in zips) File.Copy(z, Path.Combine(dest, Path.GetFileName(z)), overwrite: true);
            RefreshLocalVersions();
            ShowToast($"已放入 {sub}");
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaxRestoreClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        BtnMaxRestore.Content = WindowState == WindowState.Maximized ? "❐" : "☐";
    }
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (PageHome == null) return;
        bool wasDownloads = PageDownloads.Visibility == Visibility.Visible;

        UIElement? incoming = null;
        void Toggle(UIElement page, bool active) { page.Visibility = active ? Visibility.Visible : Visibility.Collapsed; if (active) incoming = page; }

        bool isHome = NavHome.IsChecked == true;
        Toggle(PageHome, isHome);
        Toggle(PageVersions, NavVersions.IsChecked == true);
        Toggle(PageDownloads, NavDownloads.IsChecked == true);
        Toggle(PageServers, NavServers.IsChecked == true);
        Toggle(PageAccounts, NavAccounts.IsChecked == true);
        Toggle(PageSettings, NavSettings.IsChecked == true);
        Toggle(PageConsole, NavConsole.IsChecked == true);

        // Smoothly crossfade frosted atmospheric blurred backdrop for sub-pages vs pure clear panorama on Home!
        if (IsLoaded)
        {
            var fade = new DoubleAnimation(isHome ? 0.0 : 1.0, TimeSpan.FromMilliseconds(220));
            SubpageBackdropLayer.BeginAnimation(OpacityProperty, fade);
            HeroScrimLayer.Visibility = isHome ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            SubpageBackdropLayer.Opacity = isHome ? 0.0 : 1.0;
            HeroScrimLayer.Visibility = isHome ? Visibility.Visible : Visibility.Collapsed;
        }

        if (incoming != null && IsLoaded)
            MotionHelper.AnimatePageEnter(incoming);

        UpdateTopNavGlidePill(instant: !IsLoaded);
        if (!isHome) ResetParallax();

        SetAmbientMotionActive(IsActive || IsLoaded);

        if (wasDownloads && NavDownloads.IsChecked != true)
        {
            _iconLoadCts?.Cancel();
            _thumbnails.ClearMemoryCache();
            OptimizationService.TrimLauncherMemory();
            UpdateMemoryTelemetry();
        }

        if (NavSettings.IsChecked != true)
            ClearThemeThumbnails();

        if (NavServers.IsChecked == true)
        {
            EnsureMultiplayerIllustrationsLoaded();
            _friendMp.StartLanScanning();
            SyncMpAccountChipUi();
            UpdateOfflineHelperStatusUi();
            SyncHostRoomUi();
            SyncGuestRoomUi();
            _ = RefreshHostModeHintAsync();
            if (MpTabServers?.IsChecked == true && _config.FavoriteServers.Count > 0) _ = PingAllServersAsync();
        }
        else
        {
            ClearMultiplayerIllustrations();
            _friendMp.StopLanScanning();
        }

        if (NavAccounts.IsChecked == true)
        {
            EnsureStudioBackdropLoaded();
            _ = SyncAccount3DPreviewAsync(LstAccounts.SelectedItem as Account ?? GetActiveAccount());
        }
        else
        {
            ClearStudioBackdrop();
        }

        if (NavDownloads.IsChecked == true && !_isCoreManifestLoaded) _ = LoadCoreManifestAsync();
        if (NavSettings.IsChecked == true) { EnsureThemeThumbnailsLoaded(); UpdateCacheSizeLabel(); UpdateMemoryTelemetry(); }
    }

    private void EnsureMultiplayerIllustrationsLoaded()
    {
        if (_mpIllustrationsLoaded) return;
        _mpIllustrationsLoaded = true;
        BrushCoopHostHero.ImageSource = BackdropArtHelper.LoadResourceBitmap("src/Assets/Illustrations/coop_host_camp.jpg", decodeWidth: 560);
        BrushCoopJoinHero.ImageSource = BackdropArtHelper.LoadResourceBitmap("src/Assets/Illustrations/coop_join_portal.jpg", decodeWidth: 560);
    }

    private void ClearMultiplayerIllustrations()
    {
        if (!_mpIllustrationsLoaded) return;
        _mpIllustrationsLoaded = false;
        BrushCoopHostHero.ImageSource = null;
        BrushCoopJoinHero.ImageSource = null;
    }

    private void EnsureStudioBackdropLoaded()
    {
        if (_studioBackdropLoaded) return;
        _studioBackdropLoaded = true;
        BrushStudioBackdrop.ImageSource = BackdropArtHelper.LoadResourceBitmap("src/Assets/Illustrations/studio_conservatory.jpg", decodeWidth: 480);
    }

    private void ClearStudioBackdrop()
    {
        if (!_studioBackdropLoaded) return;
        _studioBackdropLoaded = false;
        BrushStudioBackdrop.ImageSource = null;
    }

    private void ShowHomeQuote(DailyQuote quote, bool animate)
    {
        _currentHomeQuote = quote;
        if (TxtHomeQuoteText == null || TxtHomeQuoteAuthor == null || TxtHomeQuoteTag == null) return;

        void ApplyText()
        {
            TxtHomeQuoteText.Text = quote.Text;
            TxtHomeQuoteAuthor.Text = $"—— {quote.Author}";
            TxtHomeQuoteTag.Text = quote.Tag;
        }

        if (!animate || HomeQuoteContent == null)
        {
            ApplyText();
            return;
        }

        var fadeOut = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (_, _) =>
        {
            ApplyText();
            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            HomeQuoteContent.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeQuoteContent.BeginAnimation(OpacityProperty, fadeOut);
    }

    private async Task SwitchNextHomeQuoteAsync()
    {
        if (_isFetchingHomeQuote) return;
        _isFetchingHomeQuote = true;
        try
        {
            _homeQuoteSwitchCount++;
            DailyQuote? next = null;
            // Every 4th click sprinkles a curated Minecraft/End Poem quote; all other clicks prefer unlimited online Hitokoto quotes (instant via background prefetch!)
            if (_homeQuoteSwitchCount % 4 != 0)
            {
                if (!DailyQuoteService.TryDequeuePrefetchedOnlineQuote(out next))
                {
                    next = await DailyQuoteService.TryFetchOnlineHitokotoAsync();
                    DailyQuoteService.PrefetchOnlineQuotesInBackground();
                }
            }
            next ??= DailyQuoteService.GetNextLocalQuote();
            ShowHomeQuote(next, animate: true);
        }
        finally
        {
            _isFetchingHomeQuote = false;
        }
    }

    private async void OnNextHomeQuoteClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        await SwitchNextHomeQuoteAsync();
    }

    private async void OnNextHomeQuoteButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await SwitchNextHomeQuoteAsync();
    }

    private void OnCopyHomeQuoteClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_currentHomeQuote == null) return;
        try
        {
            Clipboard.SetText($"「{_currentHomeQuote.Text}」—— {_currentHomeQuote.Author}");
            ShowToast("已复制名言到剪贴板");
        }
        catch { }
    }

    private void UpdateTopNavGlidePill(bool instant = false)
    {
        if (TopNavGlidePill == null || NavCapsuleHost == null) return;
        RadioButton? activeTab = NavHome.IsChecked == true ? NavHome
            : NavVersions.IsChecked == true ? NavVersions
            : NavDownloads.IsChecked == true ? NavDownloads
            : NavServers.IsChecked == true ? NavServers
            : NavSettings.IsChecked == true ? NavSettings
            : null;

        if (activeTab == null || activeTab.ActualWidth < 1)
        {
            MotionHelper.AnimateTopCapsulePill(TopNavGlidePill, 0, TopNavGlidePill.Width, visible: false, instant: instant);
            return;
        }

        var pt = activeTab.TranslatePoint(new Point(0, 0), NavCapsuleHost);
        MotionHelper.AnimateTopCapsulePill(TopNavGlidePill, pt.X, activeTab.ActualWidth, visible: true, instant: instant);
    }

    private static readonly CubicEase ParallaxEase = CreateFrozenEase();
    private static CubicEase CreateFrozenEase() { var e = new CubicEase { EasingMode = EasingMode.EaseOut }; e.Freeze(); return e; }

    private void OnWindowMouseMove(object sender, MouseEventArgs e)
    {
        if (PageHome?.Visibility != Visibility.Visible || !IsActive) return;
        var now = DateTime.UtcNow;
        if ((now - _lastParallaxUtc).TotalMilliseconds < 32) return;
        _lastParallaxUtc = now;

        var pos = e.GetPosition(this);
        double nx = Math.Clamp((pos.X / Math.Max(1, ActualWidth) - 0.5) * 2.0, -1, 1);
        double ny = Math.Clamp((pos.Y / Math.Max(1, ActualHeight) - 0.5) * 2.0, -1, 1);

        var dur = TimeSpan.FromMilliseconds(260);
        WallpaperParallaxShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(-nx * 9.0, dur) { EasingFunction = ParallaxEase });
        WallpaperParallaxShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(-ny * 6.0, dur) { EasingFunction = ParallaxEase });
        ParticlesParallaxShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(-nx * 16.0, dur) { EasingFunction = ParallaxEase });
        ParticlesParallaxShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(-ny * 10.0, dur) { EasingFunction = ParallaxEase });
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e) => ResetParallax();

    private void ResetParallax()
    {
        var dur = TimeSpan.FromMilliseconds(420);
        WallpaperParallaxShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(0, dur) { EasingFunction = ParallaxEase });
        WallpaperParallaxShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0, dur) { EasingFunction = ParallaxEase });
        ParticlesParallaxShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(0, dur) { EasingFunction = ParallaxEase });
        ParticlesParallaxShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0, dur) { EasingFunction = ParallaxEase });
    }

    private void OnLaunchBtnMouseEnter(object sender, MouseEventArgs e) => HomeSkin3D.SetExcitedWalk(true);
    private void OnLaunchBtnMouseLeave(object sender, MouseEventArgs e) => HomeSkin3D.SetExcitedWalk(false);

    private void OnOpenAccountsPageClick(object sender, RoutedEventArgs e) => NavAccounts.IsChecked = true;
    private void OnHomeAccountHeaderClick(object sender, MouseButtonEventArgs e) => NavAccounts.IsChecked = true;
    private void OnOpenConsolePageClick(object sender, RoutedEventArgs e) => NavConsole.IsChecked = true;
    private void OnGoDownloadCoreClick(object sender, RoutedEventArgs e) { NavDownloads.IsChecked = true; DlTabCore.IsChecked = true; }
    private void OnGoDownloadModsClick(object sender, RoutedEventArgs e) { NavDownloads.IsChecked = true; DlTabMods.IsChecked = true; }

    #endregion

    #region Telemetry

    private void UpdateMemoryTelemetry()
    {
        var snap = OptimizationService.GetMemorySnapshot();
        TxtSettingsRamTelemetry.Text = $"系统可用 {snap.AvailablePhysicalMb} / {snap.TotalPhysicalMb} MB · 启动器 {snap.LauncherWorkingSetMb} MB";
    }

    private void OnTrimMemoryClick(object sender, RoutedEventArgs e)
    {
        _avatars.ClearMemoryCache();
        _thumbnails.ClearMemoryCache();
        OptimizationService.TrimLauncherMemory();
        UpdateMemoryTelemetry();
        ShowToast($"已释放内存 ({OptimizationService.GetMemorySnapshot().LauncherWorkingSetMb} MB)");
    }

    private void UpdateCacheSizeLabel() =>
        TxtCacheSize.Text = $"{_storage.GetCacheSizeBytes() / (1024.0 * 1024.0):F1} MB";

    #endregion

    #region Accounts & Interactive 360° 3D Character Studio

    private Account? GetActiveAccount()
    {
        if (!string.IsNullOrEmpty(_config.SelectedAccountId))
        {
            var found = _accounts.FirstOrDefault(a => a.Id == _config.SelectedAccountId);
            if (found != null) return found;
        }
        return _accounts.FirstOrDefault();
    }

    private async void RefreshAccountsUi()
    {
        bool prev = _isInitializing;
        _isInitializing = true;

        var active = GetActiveAccount();
        if (active != null) _config.SelectedAccountId = active.Id;

        LstAccounts.ItemsSource = null;
        LstAccounts.ItemsSource = _accounts;
        LstAccounts.SelectedItem = active;
        PanelEmptyAccountsCards.Visibility = _accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelAccountHeaderActions.Visibility = _accounts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        CmbHomeAccounts.ItemsSource = null;
        CmbHomeAccounts.ItemsSource = _accounts;
        CmbHomeAccounts.SelectedItem = active;

        if (active != null)
        {
            TxtHomeAccountName.Text = active.Username;
            TxtHomeAccountBadge.Text = active.TypeDisplayName;
            BadgeHomeAccountType.Visibility = Visibility.Visible;
            PanelHomeQuickLoginPills.Visibility = Visibility.Collapsed;
            PanelHomeAccountSwitch.Visibility = Visibility.Visible;
            CmbHomeAccounts.Visibility = _accounts.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            PanelQuickOfflineBar.Visibility = Visibility.Collapsed;
            TxtTopAccountName.Text = active.Username;
        }
        else
        {
            TxtHomeAccountName.Text = "未登录";
            BadgeHomeAccountType.Visibility = Visibility.Collapsed;
            PanelHomeQuickLoginPills.Visibility = Visibility.Visible;
            PanelHomeAccountSwitch.Visibility = Visibility.Collapsed;
            TxtTopAccountName.Text = "登录";
        }

        _isInitializing = prev;

        ImgTopAvatar.Source = await _avatars.GetAvatarAsync(active);
        var rawSkin = await _avatars.GetRawSkinBytesAsync(active);
        HomeSkin3D.SetSkin(rawSkin, active?.UseSlimSkin ?? false);
        SyncMpAccountChipUi();
        await SyncAccount3DPreviewAsync(active);
    }

    private async Task SyncAccount3DPreviewAsync(Account? acc)
    {
        TxtPreviewAccountName.Text = acc?.Username ?? "Steve";
        bool prev = _isInitializing;
        _isInitializing = true;
        if (ChkAccountSlimModel != null)
        {
            ChkAccountSlimModel.Visibility = acc != null ? Visibility.Visible : Visibility.Collapsed;
            ChkAccountSlimModel.IsChecked = acc?.UseSlimSkin ?? false;
        }
        if (PanelOfflineRenameRow != null)
        {
            bool isOffline = acc != null && acc.Type == AccountType.Offline;
            PanelOfflineRenameRow.Visibility = isOffline ? Visibility.Visible : Visibility.Collapsed;
            TxtRenameOfflineAcc.Text = isOffline ? acc!.Username : "";
        }
        _isInitializing = prev;

        var rawSkin = await _avatars.GetRawSkinBytesAsync(acc);
        AccountsSkin3D.SetSkin(rawSkin, acc?.UseSlimSkin ?? false);
    }

    private async void OnAccountSlimModelToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        var acc = LstAccounts.SelectedItem as Account ?? GetActiveAccount();
        if (acc == null) return;
        acc.UseSlimSkin = ChkAccountSlimModel.IsChecked == true;
        _storage.SaveAccounts(_accounts);
        _avatars.ClearMemoryCache();
        var rawSkin = await _avatars.GetRawSkinBytesAsync(acc);
        AccountsSkin3D.SetSkin(rawSkin, acc.UseSlimSkin);
        if (GetActiveAccount()?.Id == acc.Id)
        {
            HomeSkin3D.SetSkin(rawSkin, acc.UseSlimSkin);
            ImgTopAvatar.Source = await _avatars.GetAvatarAsync(acc);
        }
    }

    private void OnFetchSkinKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnFetchOnlineSkinClick(sender, e);
    }

    private async void OnAccountSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        await SyncAccount3DPreviewAsync(LstAccounts.SelectedItem as Account ?? GetActiveAccount());
    }

    private void AddOrUpdateAccount(Account acc)
    {
        var existing = _accounts.FirstOrDefault(a =>
            a.Type == acc.Type &&
            (string.Equals(a.Uuid, acc.Uuid, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(a.Username, acc.Username, StringComparison.OrdinalIgnoreCase)));
        if (existing != null) _accounts.Remove(existing);

        _accounts.Insert(0, acc);
        _config.SelectedAccountId = acc.Id;
        _storage.SaveAccounts(_accounts);
        _storage.SaveConfig(_config);
        RefreshAccountsUi();
        ShowToast($"已登录 {acc.Username}");
    }

    private void OnHomeAccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (CmbHomeAccounts.SelectedItem is Account acc)
        {
            _config.SelectedAccountId = acc.Id;
            _storage.SaveConfig(_config);
            RefreshAccountsUi();
            ShowToast($"已切换至 {acc.Username}");
        }
    }

    private void OnToggleQuickOfflineBarClick(object sender, RoutedEventArgs e)
    {
        if (PanelQuickOfflineBar.Visibility == Visibility.Visible) PanelQuickOfflineBar.Visibility = Visibility.Collapsed;
        else { PanelQuickOfflineBar.Visibility = Visibility.Visible; MotionHelper.AnimateSubPanelEnter(PanelQuickOfflineBar); TxtQuickOfflineName.Focus(); }
    }

    private void OnQuickMicrosoftLoginClick(object sender, RoutedEventArgs e) => OpenAccountDialog(0);
    private void OnAddOfflineDialogClick(object sender, RoutedEventArgs e) => OpenAccountDialog(1);
    private void OnQuickYggdrasilLoginClick(object sender, RoutedEventArgs e) => OpenAccountDialog(2);

    private void OpenAccountDialog(int tabIndex)
    {
        var dlg = new AccountDialog(_auth, _storage, _config.CustomMicrosoftClientId, tabIndex) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.CreatedAccount != null) AddOrUpdateAccount(dlg.CreatedAccount);
    }

    private void OnQuickOfflineKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnQuickOfflineLoginClick(sender, e); }

    private void OnQuickOfflineLoginClick(object sender, RoutedEventArgs e)
    {
        var name = TxtQuickOfflineName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) { TxtQuickOfflineName.Focus(); return; }
        if (!AuthService.IsValidMinecraftUsername(name))
        {
            var suggested = AuthService.SuggestValidUsername(name);
            var choice = MessageBox.Show(
                $"离线名「{name}」包含中文或非法字符，联机时会报 Invalid characters in username。\n\n点「是」改用合法英文名「{suggested}」；点「否」保留原名（仅适合单人）。",
                "联机用户名提醒",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);
            if (choice == MessageBoxResult.Cancel) return;
            if (choice == MessageBoxResult.Yes) name = suggested;
        }
        AddOrUpdateAccount(AuthService.CreateOfflineAccount(name));
        TxtQuickOfflineName.Text = "";
    }

    private void OnRenameOfflineAccountClick(object sender, RoutedEventArgs e)
    {
        var acc = LstAccounts.SelectedItem as Account ?? GetActiveAccount();
        if (acc == null || acc.Type != AccountType.Offline) return;

        var newName = TxtRenameOfflineAcc.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName)) return;
        if (!AuthService.IsValidMinecraftUsername(newName))
        {
            ShowToast("请使用 3~16 位英文、数字或下划线");
            return;
        }

        acc.Username = newName;
        acc.Uuid = AuthService.GenerateOfflineUuid(newName);
        _storage.SaveAccounts(_accounts);
        RefreshAccountsUi();
        ShowToast($"已改名为 {newName}");
    }

    private void OnSetActiveAccountClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is Account acc)
        {
            _config.SelectedAccountId = acc.Id;
            _storage.SaveConfig(_config);
            RefreshAccountsUi();
            ShowToast($"当前账号：{acc.Username}");
        }
    }

    private void OnSetSelectedAccountLocalSkinClick(object sender, RoutedEventArgs e)
    {
        var acc = LstAccounts.SelectedItem as Account ?? GetActiveAccount();
        if (acc == null) { ShowToast("请先添加一个账号"); return; }
        var dlg = new OpenFileDialog { Filter = "PNG 皮肤 (*.png)|*.png", Title = "选择皮肤" };
        if (dlg.ShowDialog() == true)
        {
            acc.SkinUrl = dlg.FileName;
            _avatars.ClearMemoryCache();
            _storage.SaveAccounts(_accounts);
            RefreshAccountsUi();
            ShowToast("皮肤已更新");
        }
    }

    private async void OnFetchOnlineSkinClick(object sender, RoutedEventArgs e)
    {
        var acc = LstAccounts.SelectedItem as Account ?? GetActiveAccount();
        if (acc == null) { ShowToast("请先添加一个账号"); return; }
        var name = TxtFetchSkinName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = acc.Username;

        ShowToast($"正在获取 {name} 的皮肤...");
        var (url, slim) = await Skin3DRenderer.TryFetchMojangSkinByUsernameAsync(name);
        if (string.IsNullOrWhiteSpace(url)) { ShowToast("未找到该正版玩家皮肤"); return; }

        acc.SkinUrl = url;
        acc.UseSlimSkin = slim;
        _avatars.ClearMemoryCache();
        _storage.SaveAccounts(_accounts);
        RefreshAccountsUi();
        ShowToast($"已应用 {name} 的皮肤");
    }

    private async void OnRefreshAccountTokenClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Account acc) return;
        try
        {
            if (acc.Type == AccountType.Microsoft) AddOrUpdateAccount(await _auth.RefreshMicrosoftAccountAsync(acc, _config.CustomMicrosoftClientId));
            else if (acc.Type == AccountType.AuthlibInjector)
            {
                bool ok = await _auth.RefreshYggdrasilIfNeededAsync(acc);
                _storage.SaveAccounts(_accounts);
                ShowToast(ok ? "令牌已刷新" : "令牌失效，请重新登录");
            }
            else ShowToast("离线账号无需刷新");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "刷新失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OnDeleteAccountClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is Account acc)
        {
            _accounts.Remove(acc);
            if (_config.SelectedAccountId == acc.Id) _config.SelectedAccountId = _accounts.FirstOrDefault()?.Id;
            _storage.SaveAccounts(_accounts);
            _storage.SaveConfig(_config);
            RefreshAccountsUi();
        }
    }

    #endregion

    #region Versions, Mods & Screenshots

    private LocalVersionInfo? GetSelectedVersion()
    {
        if (!string.IsNullOrEmpty(_config.SelectedVersionId))
        {
            var found = _localVersions.FirstOrDefault(v => string.Equals(v.Id, _config.SelectedVersionId, StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }
        return _localVersions.FirstOrDefault();
    }

    private void RefreshLocalVersions()
    {
        bool prev = _isInitializing;
        _isInitializing = true;

        _localVersions = _versionService.ScanLocalVersions(_config);
        SyncMcDirDisplayUi();

        var selected = GetSelectedVersion();
        if (selected != null) _config.SelectedVersionId = selected.Id;

        CmbHomeVersions.ItemsSource = null;
        CmbHomeVersions.ItemsSource = _localVersions;
        CmbHomeVersions.SelectedItem = selected;
        CmbHomeVersions.Visibility = _localVersions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnHomeQuickInstallLatest.Visibility = _localVersions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        LstLocalVersions.ItemsSource = null;
        LstLocalVersions.ItemsSource = _localVersions;
        LstLocalVersions.SelectedItem = selected;
        PanelEmptyVersionsHint.Visibility = _localVersions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateHomeVersionBanner(selected);
        UpdateVersionDetailPanel(selected);
        UpdateOfflineHelperStatusUi();
        RefreshJavaUi();
        UpdateMemoryTelemetry();

        _isInitializing = prev;
    }

    private void UpdateHomeVersionBanner(LocalVersionInfo? ver)
    {
        if (ver == null)
        {
            TxtHomeVersionSub.Text = "点击安装或拖入整合包";
            return;
        }
        TxtHomeVersionSub.Text = ver.CompactSubtitle;
    }

    private void OnOpenVersionMoreMenuClick(object sender, RoutedEventArgs e)
    {
        if (BtnVerMoreActions.ContextMenu != null)
        {
            BtnVerMoreActions.ContextMenu.PlacementTarget = BtnVerMoreActions;
            BtnVerMoreActions.ContextMenu.IsOpen = true;
        }
    }

    private void OnOpenModsMoreMenuClick(object sender, RoutedEventArgs e)
    {
        if (BtnModsMore.ContextMenu != null)
        {
            BtnModsMore.ContextMenu.PlacementTarget = BtnModsMore;
            BtnModsMore.ContextMenu.IsOpen = true;
        }
    }

    private async void OnQuickInstallLatestReleaseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var manifest = await _installer.FetchVersionManifestAsync();
            var latest = manifest.Latest.Release;
            if (string.IsNullOrWhiteSpace(latest)) return;

            _queue.Enqueue($"安装 {latest}", async (progress, ct) =>
            {
                var id = await _installer.InstallGameAsync(
                    _config.MinecraftDirectory, latest, ModLoaderType.Vanilla, null, latest,
                    _config.MaxDownloadConcurrency, _config.EnableChunkedDownload, null, progress, ct);
                Dispatcher.Invoke(() =>
                {
                    _config.SelectedVersionId = id;
                    _storage.SaveConfig(_config);
                    RefreshLocalVersions();
                    ShowToast($"{id} 安装完成");
                });
            });
            ShowToast($"已加入队列：{latest}");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OnHomeVersionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (CmbHomeVersions.SelectedItem is LocalVersionInfo ver)
        {
            _config.SelectedVersionId = ver.Id;
            _storage.SaveConfig(_config);
            UpdateHomeVersionBanner(ver);
            LstLocalVersions.SelectedItem = ver;
            RefreshJavaUi();
            UpdateMemoryTelemetry();
        }
    }

    private void SyncMcDirDisplayUi()
    {
        _config.EnsureDirectoryListInitialized();
        var dirs = _config.MinecraftDirectories.ToList();
        var active = dirs.FirstOrDefault(x => x.IsActive) ?? dirs.FirstOrDefault();
        var activeLabel = active?.DisplayName ?? "游戏目录";
        var activePath = active?.Path ?? _config.MinecraftDirectory;

        if (TxtHomeMcDirName != null) TxtHomeMcDirName.Text = activeLabel;
        if (BtnHomeMcDirSwitch != null) BtnHomeMcDirSwitch.ToolTip = $"当前游戏目录：{activeLabel}\n{activePath}\n点击切换或添加 .minecraft 目录";
        if (TxtVerMcDirShort != null) TxtVerMcDirShort.Text = activeLabel;
        if (BtnSwitchMcDir != null) BtnSwitchMcDir.ToolTip = $"当前游戏目录：{activeLabel}\n{activePath}\n点击快速切换或添加目录";
        if (TxtDlMcDirShort != null) TxtDlMcDirShort.Text = activeLabel;
        if (BtnDlPickMcDir != null) BtnDlPickMcDir.ToolTip = $"当前下载目录：{activeLabel}\n{activePath}\n点击快速切换或添加目录";
        if (TxtMcDirListSummary != null) TxtMcDirListSummary.Text = $"共 {dirs.Count} 个游戏目录 · 当前：{activeLabel}（点击任意目录立即切换）";

        if (LstSettingsMcDirs != null)
        {
            LstSettingsMcDirs.ItemsSource = null;
            LstSettingsMcDirs.ItemsSource = dirs;
        }

        if (CmbVersionsMcDir != null)
        {
            _isSyncingMcDirs = true;
            try
            {
                CmbVersionsMcDir.ItemsSource = dirs;
                CmbVersionsMcDir.SelectedItem = active;
            }
            finally
            {
                _isSyncingMcDirs = false;
            }
        }
    }

    private void SwitchActiveMinecraftDirectory(string targetPath, bool showToast = true)
    {
        var entry = _config.AddOrActivateDirectory(targetPath, activate: true);
        _storage.SaveConfig(_config);
        RefreshLocalVersions();
        if (showToast)
            ShowToast($"已切换游戏目录：{entry.DisplayName}（{entry.VersionCountBadge}）");
    }

    private void OnShowMcDirMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        _config.EnsureDirectoryListInitialized();

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = ReferenceEquals(anchor, BtnHomeMcDirSwitch)
                ? System.Windows.Controls.Primitives.PlacementMode.Top
                : System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        foreach (var entry in _config.MinecraftDirectories)
        {
            var item = new MenuItem
            {
                Header = $"{(entry.IsActive ? "✓ " : "    ")}{entry.DisplayName}  ({entry.VersionCountBadge})",
                ToolTip = entry.Path,
                FontWeight = entry.IsActive ? FontWeights.SemiBold : FontWeights.Normal
            };
            var capturedPath = entry.Path;
            item.Click += (_, _) =>
            {
                if (!string.Equals(capturedPath, _config.MinecraftDirectory, StringComparison.OrdinalIgnoreCase))
                    SwitchActiveMinecraftDirectory(capturedPath);
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator { Margin = new Thickness(6, 4, 6, 4) });

        var addItem = new MenuItem { Header = "+ 添加新的 .minecraft 目录..." };
        addItem.Click += (s, ev) => OnAddMcDirClick(s, ev);
        menu.Items.Add(addItem);

        var openCurItem = new MenuItem { Header = "在资源管理器中打开当前目录" };
        openCurItem.Click += (_, _) => OpenFolderInExplorer(_config.MinecraftDirectory);
        menu.Items.Add(openCurItem);

        var manageItem = new MenuItem { Header = "管理游戏目录列表..." };
        manageItem.Click += (_, _) =>
        {
            NavSettings.IsChecked = true;
            SetTabDownload.IsChecked = true;
            SyncMcDirDisplayUi();
        };
        menu.Items.Add(manageItem);

        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void OnVersionsMcDirComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isSyncingMcDirs) return;
        if (CmbVersionsMcDir?.SelectedItem is MinecraftDirectoryProfile entry &&
            !string.Equals(entry.Path, _config.MinecraftDirectory, StringComparison.OrdinalIgnoreCase))
        {
            SwitchActiveMinecraftDirectory(entry.Path);
        }
    }

    private void OnAddMcDirClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "添加游戏目录 (.minecraft)",
            InitialDirectory = Directory.Exists(_config.MinecraftDirectory) ? _config.MinecraftDirectory : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            var resolved = AppConfig.ResolveMinecraftDirectorySelection(dlg.FolderName);
            bool autoInner = !string.Equals(AppConfig.NormalizeDirectoryPath(dlg.FolderName), resolved, StringComparison.OrdinalIgnoreCase);
            var entry = _config.AddOrActivateDirectory(resolved, activate: true);
            _storage.SaveConfig(_config);
            RefreshLocalVersions();
            ShowToast(autoInner
                ? $"已自动识别 .minecraft 并切换：{entry.DisplayName}（{entry.VersionCountBadge}）"
                : $"已添加并切换目录：{entry.DisplayName}（{entry.VersionCountBadge}）");
        }
    }

    private void OnResetMcDirDefaultClick(object sender, RoutedEventArgs e)
    {
        SwitchActiveMinecraftDirectory(AppConfig.GetDefaultMinecraftDir(), showToast: false);
        ShowToast("已切换到官方默认 .minecraft 目录");
    }

    private void OnMcDirCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is MinecraftDirectoryProfile entry && !entry.IsActive)
            SwitchActiveMinecraftDirectory(entry.Path);
    }

    private void OnActivateMcDirItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is MinecraftDirectoryProfile entry && !entry.IsActive)
            SwitchActiveMinecraftDirectory(entry.Path);
    }

    private void OnOpenMcDirItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is MinecraftDirectoryProfile entry)
            OpenFolderInExplorer(entry.Path);
    }

    private void OnStartRenameMcDirClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not MinecraftDirectoryProfile entry) return;
        _renamingMcDirPath = entry.Path;
        TxtRenameMcDirPath.Text = $"重命名目录：{entry.Path}";
        TxtRenameMcDirInput.Text = entry.DisplayName;
        PanelRenameMcDirRow.Visibility = Visibility.Visible;
        TxtRenameMcDirInput.Focus();
        TxtRenameMcDirInput.SelectAll();
    }

    private void OnConfirmRenameMcDirClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_renamingMcDirPath)) return;
        var newName = TxtRenameMcDirInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            ShowToast("请输入有效的目录名称");
            return;
        }
        if (_config.RenameDirectory(_renamingMcDirPath, newName))
        {
            _storage.SaveConfig(_config);
            SyncMcDirDisplayUi();
            ShowToast($"目录已重命名为：{newName}");
        }
        _renamingMcDirPath = null;
        PanelRenameMcDirRow.Visibility = Visibility.Collapsed;
    }

    private void OnRenameMcDirKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { OnConfirmRenameMcDirClick(sender, e); e.Handled = true; }
        else if (e.Key == Key.Escape) { OnCancelRenameMcDirClick(sender, e); e.Handled = true; }
    }

    private void OnCancelRenameMcDirClick(object sender, RoutedEventArgs e)
    {
        _renamingMcDirPath = null;
        PanelRenameMcDirRow.Visibility = Visibility.Collapsed;
    }

    private void OnRemoveMcDirItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not MinecraftDirectoryProfile entry) return;
        if (_config.RemoveDirectory(entry.Path))
        {
            if (string.Equals(_renamingMcDirPath, entry.Path, StringComparison.OrdinalIgnoreCase))
            {
                _renamingMcDirPath = null;
                PanelRenameMcDirRow.Visibility = Visibility.Collapsed;
            }
            _storage.SaveConfig(_config);
            RefreshLocalVersions();
            ShowToast($"已从列表移除「{entry.DisplayName}」（磁盘文件未删除）");
        }
    }

    private void OnRefreshVersionsClick(object sender, RoutedEventArgs e) { RefreshLocalVersions(); ShowToast("已刷新"); }
    private void OnLocalVersionSelected(object sender, SelectionChangedEventArgs e) => UpdateVersionDetailPanel(LstLocalVersions.SelectedItem as LocalVersionInfo);

    private void UpdateVersionDetailPanel(LocalVersionInfo? ver)
    {
        if (ver == null)
        {
            TxtSelectedVerTitle.Text = "暂无版本";
            TxtSelectedVerMeta.Text = "";
            _allModsOfSelectedVersion = new();
            LstVersionMods.ItemsSource = null;
            LstVersionSaves.ItemsSource = null;
            LstResourcePacks.ItemsSource = null;
            LstShaderPacks.ItemsSource = null;
            LstScreenshots.ItemsSource = null;
            return;
        }

        TxtSelectedVerTitle.Text = ver.Id;
        TxtSelectedVerMeta.Text = ver.CompactSubtitle;
        TxtVerRename.Text = ver.Id;

        _allModsOfSelectedVersion = VersionService.GetLocalMods(ver);
        BtnUpdateAllMods.Visibility = Visibility.Collapsed;
        ApplyLocalModFilter();

        var saves = VersionService.GetLocalSaves(ver);
        LstVersionSaves.ItemsSource = saves;
        TxtEmptySavesHint.Visibility = saves.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var resPacks = VersionService.GetLocalPacks(ver, "resourcepacks");
        LstResourcePacks.ItemsSource = resPacks;
        TxtEmptyResourcePacksHint.Visibility = resPacks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var shPacks = VersionService.GetLocalPacks(ver, "shaderpacks");
        LstShaderPacks.ItemsSource = shPacks;
        TxtEmptyShaderPacksHint.Visibility = shPacks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (VerTabShots.IsChecked == true) LoadScreenshotsForSelected(ver);

        var cfg = VersionService.LoadVersionCustomConfig(ver.VersionDirectory);
        ChkVerIsolate.IsChecked = cfg.IsolateOverride ?? ver.IsIsolated;
        TxtVerMaxMem.Text = cfg.MaxMemoryMbOverride?.ToString() ?? "";
        TxtVerExtraJvm.Text = cfg.ExtraJvmArgsOverride ?? "";
        PopulateVersionJavaOverrideCombo(cfg.CustomJavaPathOverride);
    }

    private void PopulateVersionJavaOverrideCombo(string? currentOverridePath)
    {
        var options = new List<object> { "跟随全局" };
        options.AddRange(_javaRuntimes);
        CmbVerJavaOverride.ItemsSource = options;
        if (!string.IsNullOrWhiteSpace(currentOverridePath))
        {
            var found = _javaRuntimes.FirstOrDefault(j => string.Equals(j.JavaExePath, currentOverridePath, StringComparison.OrdinalIgnoreCase));
            CmbVerJavaOverride.SelectedItem = found ?? (object)"跟随全局";
        }
        else CmbVerJavaOverride.SelectedIndex = 0;
    }

    private void LoadScreenshotsForSelected(LocalVersionInfo? ver)
    {
        if (ver == null) { LstScreenshots.ItemsSource = null; TxtEmptyShotsHint.Visibility = Visibility.Visible; return; }
        var shots = VersionService.GetLocalScreenshots(ver);
        LstScreenshots.ItemsSource = shots;
        TxtEmptyShotsHint.Visibility = shots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpenScreenshotClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LocalScreenshotItem shot && File.Exists(shot.FullPath))
        {
            try { Process.Start(new ProcessStartInfo(shot.FullPath) { UseShellExecute = true }); } catch { }
        }
    }

    private void ApplyLocalModFilter()
    {
        var q = TxtLocalModFilter?.Text.Trim() ?? "";
        var filtered = string.IsNullOrEmpty(q)
            ? _allModsOfSelectedVersion
            : _allModsOfSelectedVersion.Where(m =>
                m.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.FileName.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        LstVersionMods.ItemsSource = filtered;
        PanelEmptyModsHint.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLocalModFilterChanged(object sender, TextChangedEventArgs e) => ApplyLocalModFilter();

    private void OnEnableAllModsClick(object sender, RoutedEventArgs e)
    {
        foreach (var m in _allModsOfSelectedVersion.Where(x => !x.IsEnabled)) VersionService.ToggleModEnabled(m);
        UpdateVersionDetailPanel(LstLocalVersions.SelectedItem as LocalVersionInfo);
        ShowToast("已全部启用");
    }

    private void OnDisableAllModsClick(object sender, RoutedEventArgs e)
    {
        foreach (var m in _allModsOfSelectedVersion.Where(x => x.IsEnabled)) VersionService.ToggleModEnabled(m);
        UpdateVersionDetailPanel(LstLocalVersions.SelectedItem as LocalVersionInfo);
        ShowToast("已全部禁用");
    }

    private void OnVerSubTabChanged(object sender, RoutedEventArgs e)
    {
        if (VerPanelMods == null) return;
        UIElement? active = null;
        void Show(UIElement el, bool on) { el.Visibility = on ? Visibility.Visible : Visibility.Collapsed; if (on) active = el; }
        Show(VerPanelMods, VerTabMods.IsChecked == true);
        Show(VerPanelSaves, VerTabSaves.IsChecked == true);
        Show(VerPanelPacks, VerTabPacks.IsChecked == true);
        Show(VerPanelShots, VerTabShots.IsChecked == true);
        Show(VerPanelSettings, VerTabSettings.IsChecked == true);

        if (VerTabShots.IsChecked == true)
            LoadScreenshotsForSelected(LstLocalVersions.SelectedItem as LocalVersionInfo);

        if (active != null && IsLoaded) MotionHelper.AnimateSubPanelEnter(active);
    }

    private void OnLaunchSelectedVersionClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is LocalVersionInfo ver)
        {
            _config.SelectedVersionId = ver.Id;
            _storage.SaveConfig(_config);
            CmbHomeVersions.SelectedItem = ver;
            NavHome.IsChecked = true;
            OnLaunchGameClick(sender, e);
        }
    }

    private void OnRepairSelectedVersionClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        _queue.Enqueue($"补全 {ver.Id}", async (progress, ct) =>
        {
            await _installer.CompleteVersionFilesAsync(_config.MinecraftDirectory, ver.Id, _config.MaxDownloadConcurrency, _config.EnableChunkedDownload, progress, ct);
            ShowToast($"{ver.Id} 文件完整");
        });
        ShowToast($"已开始补全 {ver.Id}");
    }

    private void OnExportVersionZipClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        var includeSaves = MessageBox.Show("导出便携 ZIP 整合包，是否包含存档 (saves)？", "导出", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (includeSaves == MessageBoxResult.Cancel) return;
        var dlg = new SaveFileDialog { Filter = "ZIP (*.zip)|*.zip", FileName = $"{GameInstallerService.SanitizeFolderName(ver.Id)}_Pack.zip" };
        if (dlg.ShowDialog() != true) return;
        _queue.Enqueue($"打包 {ver.Id}", async (progress, ct) =>
        {
            progress.Report(new DownloadProgressSnapshot { CurrentStage = "正在压缩...", Percent = 40 });
            await PackageImportService.ExportVersionAsZipAsync(ver, dlg.FileName, includeSaves == MessageBoxResult.Yes, ct);
            ShowToast($"已导出 {Path.GetFileName(dlg.FileName)}");
        });
    }

    private void OnExportBatScriptClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        var java = ResolveJavaForLaunch(ver);
        if (java == null) { ShowToast("未找到可用 Java"); return; }
        var acc = GetActiveAccount() ?? AuthService.CreateOfflineAccount("Player");
        var dlg = new SaveFileDialog { Filter = "批处理 (*.bat)|*.bat", FileName = $"Launch_{GameInstallerService.SanitizeFolderName(ver.Id)}.bat" };
        if (dlg.ShowDialog() == true)
        {
            try { File.WriteAllText(dlg.FileName, _launcher.ExportLaunchScript(_config, ver, acc, java, _config.QuickPlayServerAddress), new UTF8Encoding(false)); ShowToast("脚本已导出"); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }

    private void OnRenameVersionClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        var newName = TxtVerRename.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, ver.Id, StringComparison.Ordinal)) return;
        try
        {
            var newId = VersionService.RenameVersion(_config.MinecraftDirectory, ver, newName);
            _config.SelectedVersionId = newId;
            _storage.SaveConfig(_config);
            RefreshLocalVersions();
            ShowToast($"已重命名为 {newId}");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OnOpenSelectedGameDirClick(object sender, RoutedEventArgs e) { if (LstLocalVersions.SelectedItem is LocalVersionInfo ver) OpenFolderInExplorer(ver.GameDirectory); }

    private void OnDuplicateSelectedVersionClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        try
        {
            var cloneId = VersionService.DuplicateVersion(_config.MinecraftDirectory, ver, $"{ver.Id}-副本");
            _config.SelectedVersionId = cloneId;
            _storage.SaveConfig(_config);
            RefreshLocalVersions();
            ShowToast($"已复制为 {cloneId}");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "复制失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void OnOpenLatestCrashReportClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        var report = VersionService.GetLatestCrashReportPath(ver);
        if (string.IsNullOrEmpty(report))
        {
            ShowToast("此版本暂无崩溃报告");
            return;
        }
        try { Process.Start(new ProcessStartInfo(report) { UseShellExecute = true }); }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private void OnDeleteSelectedVersionClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        if (MessageBox.Show($"确定彻底删除「{ver.Id}」？", "删除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { VersionService.DeleteVersion(ver); RefreshLocalVersions(); ShowToast($"已删除 {ver.Id}"); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void OnImportModClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        var dlg = new OpenFileDialog { Filter = "模组 (*.jar)|*.jar", Multiselect = true };
        if (dlg.ShowDialog() == true)
        {
            var modsDir = Path.Combine(ver.GameDirectory, "mods");
            Directory.CreateDirectory(modsDir);
            foreach (var f in dlg.FileNames) File.Copy(f, Path.Combine(modsDir, Path.GetFileName(f)), overwrite: true);
            RefreshLocalVersions();
            ShowToast($"已导入 {dlg.FileNames.Length} 个模组");
        }
    }

    private void OnToggleModClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LocalModItem mod)
        {
            VersionService.ToggleModEnabled(mod);
            UpdateVersionDetailPanel(LstLocalVersions.SelectedItem as LocalVersionInfo);
        }
    }

    private void OnDeleteModClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LocalModItem mod)
        {
            if (File.Exists(mod.FullPath)) File.Delete(mod.FullPath);
            RefreshLocalVersions();
        }
    }

    private async void OnCheckModUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        if (_allModsOfSelectedVersion.Count == 0) { ShowToast("暂无模组可检查"); return; }

        ShowToast($"正在检查 {_allModsOfSelectedVersion.Count} 个模组更新...");
        try
        {
            int count = await _modrinth.CheckModUpdatesBySha1Async(
                _allModsOfSelectedVersion, ver.MinecraftVersion, ver.ModrinthLoaderSlug);
            ApplyLocalModFilter();
            BtnUpdateAllMods.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowToast(count > 0 ? $"发现 {count} 个模组可更新" : "全部模组均已是最新");
        }
        catch (Exception ex) { ShowToast($"检查失败：{ex.Message}"); }
    }

    private void OnUpdateSingleModClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LocalModItem mod || !mod.HasUpdate) return;
        _queue.Enqueue($"更新 {mod.DisplayName}", async (progress, ct) =>
        {
            progress.Report(new DownloadProgressSnapshot { CurrentStage = $"正在下载 {mod.LatestFileName}...", Percent = 35 });
            await _modrinth.ApplyModUpdateAsync(mod, _config.EnableChunkedDownload, ct);
            Dispatcher.Invoke(() => { RefreshLocalVersions(); ShowToast($"{mod.DisplayName} 已更新"); });
        });
    }

    private void OnUpdateAllModsClick(object sender, RoutedEventArgs e)
    {
        var updatable = _allModsOfSelectedVersion.Where(m => m.HasUpdate).ToList();
        if (updatable.Count == 0) return;

        _queue.Enqueue($"更新 {updatable.Count} 个模组", async (progress, ct) =>
        {
            for (int i = 0; i < updatable.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var m = updatable[i];
                progress.Report(new DownloadProgressSnapshot
                {
                    CurrentStage = $"正在更新 {m.DisplayName}...",
                    CompletedFiles = i,
                    TotalFiles = updatable.Count,
                    Percent = (i * 100.0) / updatable.Count
                });
                await _modrinth.ApplyModUpdateAsync(m, _config.EnableChunkedDownload, ct);
            }
            Dispatcher.Invoke(() => { RefreshLocalVersions(); ShowToast($"已完成 {updatable.Count} 个模组更新"); });
        });
    }

    private async void OnBackupSaveClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LocalSaveItem save) return;
        var dlg = new SaveFileDialog { Filter = "ZIP (*.zip)|*.zip", FileName = $"{save.FolderName}_{DateTime.Now:yyyyMMdd_HHmm}.zip" };
        if (dlg.ShowDialog() == true)
        {
            try { await VersionService.BackupSaveToZipAsync(save, dlg.FileName); ShowToast($"已备份 {save.FolderName}"); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }

    private void OnOpenModsFolderClick(object sender, RoutedEventArgs e) => OpenSubFolderOfSelected("mods");
    private void OnOpenSavesFolderClick(object sender, RoutedEventArgs e) => OpenSubFolderOfSelected("saves");
    private void OnOpenResourcePacksFolderClick(object sender, RoutedEventArgs e) => OpenSubFolderOfSelected("resourcepacks");
    private void OnOpenShaderPacksFolderClick(object sender, RoutedEventArgs e) => OpenSubFolderOfSelected("shaderpacks");
    private void OnOpenScreenshotsFolderClick(object sender, RoutedEventArgs e) => OpenSubFolderOfSelected("screenshots");

    private void OpenSubFolderOfSelected(string sub)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        var dir = Path.Combine(ver.GameDirectory, sub);
        Directory.CreateDirectory(dir);
        OpenFolderInExplorer(dir);
    }

    private void OnSaveVersionSettingsClick(object sender, RoutedEventArgs e)
    {
        if (LstLocalVersions.SelectedItem is not LocalVersionInfo ver) return;
        var cfg = VersionService.LoadVersionCustomConfig(ver.VersionDirectory);
        cfg.IsolateOverride = ChkVerIsolate.IsChecked == true;
        cfg.MaxMemoryMbOverride = int.TryParse(TxtVerMaxMem.Text.Trim(), out int mem) && mem >= 512 ? mem : null;
        cfg.ExtraJvmArgsOverride = string.IsNullOrWhiteSpace(TxtVerExtraJvm.Text) ? null : TxtVerExtraJvm.Text.Trim();
        cfg.CustomJavaPathOverride = CmbVerJavaOverride.SelectedItem is JavaRuntimeInfo jOverride ? jOverride.JavaExePath : null;
        VersionService.SaveVersionCustomConfig(ver.VersionDirectory, cfg);
        RefreshLocalVersions();
        ShowToast("已保存");
    }

    #endregion

    #region Download Center (Core+Mod Bundler & Modrinth/CurseForge Dual-Source)

    private void OnDlTabChanged(object sender, RoutedEventArgs e)
    {
        if (DlPanelCore == null) return;
        bool isCore = DlTabCore.IsChecked == true;
        DlPanelCore.Visibility = isCore ? Visibility.Visible : Visibility.Collapsed;
        DlPanelModrinth.Visibility = isCore ? Visibility.Collapsed : Visibility.Visible;
        PanelSourceSwitch.Visibility = isCore ? Visibility.Collapsed : Visibility.Visible;

        if (IsLoaded) MotionHelper.AnimateSubPanelEnter(isCore ? DlPanelCore : DlPanelModrinth);

        if (!isCore)
        {
            _currentModrinthType = DlTabModpacks.IsChecked == true ? "modpack"
                : DlTabResourcePacks.IsChecked == true ? "resourcepack"
                : DlTabShaders.IsChecked == true ? "shader"
                : DlTabDatapacks.IsChecked == true ? "datapack"
                : DlTabWorlds.IsChecked == true ? "world" : "mod";

            // Modrinth does not host World/Map saves yet -> seamlessly lock to CurseForge on the 地图 tab!
            _isUpdatingDownloadTab = true;
            try
            {
                if (_currentModrinthType == "world")
                {
                    SrcModrinth.IsEnabled = false;
                    SrcModrinth.ToolTip = "Modrinth 暂未收录地图存档，已自动切换 CurseForge（国内 MCIM 镜像直连）";
                    if (SrcCurseForge.IsChecked != true)
                    {
                        SrcCurseForge.IsChecked = true;
                        _useCurseForgeSource = true;
                    }
                }
                else
                {
                    SrcModrinth.IsEnabled = true;
                    SrcModrinth.ToolTip = null;
                }
            }
            finally { _isUpdatingDownloadTab = false; }

            CmbModrinthLoader.Visibility = (_currentModrinthType == "mod" || _currentModrinthType == "modpack") ? Visibility.Visible : Visibility.Collapsed;
            RebuildResourceQuickChips();
            _modrinthPageIndex = 0;
            PopulateModrinthMcVersionFilter();
            _ = SearchResourcesAsync();
        }
    }

    private void RebuildResourceQuickChips()
    {
        if (PanelResourceQuickChips == null) return;
        PanelResourceQuickChips.Children.Clear();

        (string Label, string Query)[] chips = _currentModrinthType switch
        {
            "modpack" => [("性能优化", "优化"), ("史诗冒险", "冒险"), ("丧尸惊变", "惊变"), ("空岛生存", "空岛")],
            "resourcepack" => [("原版高清", "高清"), ("生物动画", "动画"), ("宣传片风", "卡通"), ("暗黑界面", "暗黑")],
            "shader" => [("低配流畅", "低配"), ("互补光影", "互补"), ("电影写实", "写实"), ("体素光追", "光追")],
            "datapack" => [("地形重塑", "地形"), ("地牢结构", "地牢"), ("下界重塑", "下界"), ("末地重塑", "末地"), ("连锁挖矿", "连锁")],
            "world" => [("空岛生存", "空岛"), ("单方块", "单方块"), ("跑酷挑战", "跑酷"), ("冒险解谜", "冒险"), ("恐怖逃脱", "恐怖"), ("现代城市", "城市")],
            _ => [("性能优化", "钠"), ("机械动力", "机械动力"), ("拔刀剑", "拔刀剑"), ("小地图", "小地图")]
        };

        var style = (Style)FindResource("ChipButton");
        foreach (var (label, query) in chips)
        {
            var btn = new Button { Content = label, Tag = query, Style = style, Margin = new Thickness(0, 0, 6, 0) };
            btn.Click += OnModrinthQuickTagClick;
            PanelResourceQuickChips.Children.Add(btn);
        }
    }

    private void OnResourceSourceChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingDownloadTab || SrcCurseForge == null) return;
        _useCurseForgeSource = SrcCurseForge.IsChecked == true;
        _modrinthPageIndex = 0;
        if (DlPanelModrinth.Visibility == Visibility.Visible)
            _ = SearchResourcesAsync();
    }

    private void PopulateModrinthMcVersionFilter()
    {
        if (CmbModrinthMcVer.Items.Count > 0) return;
        var list = new List<string> { "全部版本" };
        if (_allRemoteVersions.Count > 0) list.AddRange(_allRemoteVersions.Where(v => v.Type == "release").Take(18).Select(v => v.Id));
        else list.AddRange(new[] { "1.21.4", "1.21.1", "1.20.6", "1.20.4", "1.20.1", "1.19.4", "1.19.2", "1.18.2", "1.16.5", "1.12.2" });

        var cur = GetSelectedVersion()?.MinecraftVersion;
        if (!string.IsNullOrWhiteSpace(cur) && !list.Contains(cur)) list.Insert(1, cur);
        CmbModrinthMcVer.ItemsSource = list;
        CmbModrinthMcVer.SelectedIndex = 0;
    }

    private async Task LoadCoreManifestAsync(bool forceRefresh = false)
    {
        try
        {
            TxtSelectedCoreLabel.Text = "加载中...";
            var manifest = await _installer.FetchVersionManifestAsync(forceRefresh);
            _allRemoteVersions = manifest.Versions;
            _isCoreManifestLoaded = true;
            ApplyCoreVersionFilter();
            if (LstRemoteVersions.Items.Count > 0 && LstRemoteVersions.SelectedIndex < 0) LstRemoteVersions.SelectedIndex = 0;
            _ = Task.Run(async () =>
            {
                await Task.Delay(350);
                OptimizationService.TrimLauncherMemory();
                _ = Dispatcher.BeginInvoke(UpdateMemoryTelemetry, DispatcherPriority.Background);
            });
        }
        catch (Exception ex) { TxtSelectedCoreLabel.Text = ex.Message; }
    }

    private void ApplyCoreVersionFilter()
    {
        if (_allRemoteVersions.Count == 0) return;
        var q = TxtCoreSearch.Text.Trim();
        var typeChoice = (CmbCoreTypeFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "正式版";

        IEnumerable<RemoteVersionEntry> seq = _allRemoteVersions;
        if (typeChoice == "正式版") seq = seq.Where(v => v.Type == "release");
        else if (typeChoice == "快照") seq = seq.Where(v => v.Type == "snapshot");
        else if (typeChoice == "远古") seq = seq.Where(v => v.Type.StartsWith("old_"));

        if (!string.IsNullOrWhiteSpace(q))
            seq = seq.Where(v => v.Id.Contains(q, StringComparison.OrdinalIgnoreCase));

        LstRemoteVersions.ItemsSource = seq.Take(150).ToList();
    }

    private void OnCoreFilterChanged(object sender, EventArgs e) => ApplyCoreVersionFilter();
    private async void OnRefreshCoreManifestClick(object sender, RoutedEventArgs e) { await LoadCoreManifestAsync(true); ShowToast("已刷新"); }

    private void OnQuickCoreVersionJump(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string ver)
        {
            TxtCoreSearch.Text = ver;
            if (LstRemoteVersions.Items.Count > 0) LstRemoteVersions.SelectedIndex = 0;
        }
    }

    private async void OnRemoteVersionSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LstRemoteVersions.SelectedItem is not RemoteVersionEntry entry) return;
        TxtSelectedCoreLabel.Text = $"Minecraft {entry.Id}";
        UpdateSuggestedInstallName();
        await RefreshLoaderVersionsForSelectedCoreAsync();
    }

    private async void OnLoaderCardChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildQuickAddonPresetChips();
        await RefreshLoaderVersionsForSelectedCoreAsync();
        UpdateSuggestedInstallName();
    }

    private void OnLoaderVersionPicked(object sender, SelectionChangedEventArgs e) => UpdateSuggestedInstallName();

    private ModLoaderType GetSelectedInstallLoader()
    {
        if (LdFabric?.IsChecked == true) return ModLoaderType.Fabric;
        if (LdNeoForge?.IsChecked == true) return ModLoaderType.NeoForge;
        if (LdForge?.IsChecked == true) return ModLoaderType.Forge;
        if (LdQuilt?.IsChecked == true) return ModLoaderType.Quilt;
        if (LdOptiFine?.IsChecked == true) return ModLoaderType.OptiFine;
        return ModLoaderType.Vanilla;
    }

    private void RebuildQuickAddonPresetChips()
    {
        if (PanelQuickPresets == null) return;
        PanelQuickPresets.Children.Clear();
        var presets = ModrinthService.GetQuickPresetAddons(GetSelectedInstallLoader());
        foreach (var preset in presets)
        {
            bool selected = _bundledAddons.Any(a => string.Equals(a.Slug, preset.Slug, StringComparison.OrdinalIgnoreCase));
            var btn = new Button
            {
                Content = selected ? $"✓ {preset.Title}" : $"+ {preset.Title}",
                Style = (Style)FindResource(selected ? "ActiveChipButton" : "ChipButton"),
                Margin = new Thickness(0, 0, 6, 6),
                Tag = preset
            };
            btn.Click += (_, _) => ToggleBundledAddon(preset);
            PanelQuickPresets.Children.Add(btn);
        }
    }

    private void ToggleBundledAddon(BundledAddonSelection item)
    {
        var existing = _bundledAddons.FirstOrDefault(a =>
            string.Equals(a.Slug, item.Slug, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.ProjectId, item.ProjectId, StringComparison.OrdinalIgnoreCase));
        if (existing != null) _bundledAddons.Remove(existing);
        else _bundledAddons.Add(item);
    }

    private void UpdateBundledAddonsHeader()
    {
        int n = _bundledAddons.Count;
        TxtBundledHeader.Text = n > 0 ? $"附带模组 / 光影 / 资源包 ({n})" : "附带模组 / 光影 / 资源包";
        BtnClearBundled.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnStartCoreInstall.Content = n > 0 ? $"安装核心 + {n} 项附加内容" : "开始安装";
    }

    private void OnClearBundledAddonsClick(object sender, RoutedEventArgs e) => _bundledAddons.Clear();
    private void OnRemoveBundledAddonClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is BundledAddonSelection item) _bundledAddons.Remove(item); }
    private void OnInlineAddonKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnInlineAddonSearchClick(sender, e); }

    private async void OnInlineAddonSearchClick(object sender, RoutedEventArgs e)
    {
        var query = TxtInlineAddonSearch.Text.Trim();
        var type = (CmbInlineAddonType.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "mod";
        var mcVer = (LstRemoteVersions.SelectedItem as RemoteVersionEntry)?.Id;
        var loader = GetSelectedInstallLoader();
        string? loaderSlug = type == "mod" && loader != ModLoaderType.Vanilla && loader != ModLoaderType.OptiFine
            ? loader.ToString().ToLowerInvariant() : null;

        try
        {
            var res = await _modrinth.SearchAsync(query, type, mcVer, loaderSlug, string.IsNullOrEmpty(query) ? "downloads" : "relevance", 0, 6);
            if (res.Hits.Count == 0 && mcVer != null)
                res = await _modrinth.SearchAsync(query, type, null, loaderSlug, "downloads", 0, 6);

            LstInlineAddonResults.ItemsSource = res.Hits;
            LstInlineAddonResults.Visibility = res.Hits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (res.Hits.Count == 0) ShowToast("未找到匹配项");

            _ = Task.Run(async () =>
            {
                foreach (var hit in res.Hits)
                {
                    var bmp = await _thumbnails.GetIconAsync(hit.SafeIconUrl, 48);
                    if (bmp != null) _ = Dispatcher.BeginInvoke(() => hit.LoadedIcon = bmp, DispatcherPriority.Background);
                }
            });
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private void OnAddInlineAddonClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ModrinthProjectHit hit) return;
        if (hit.ProjectType == "mod" && GetSelectedInstallLoader() == ModLoaderType.Vanilla)
        {
            LdFabric.IsChecked = true;
            ShowToast("已自动切换至 Fabric 以加载模组");
        }
        ToggleBundledAddon(new BundledAddonSelection
        {
            ProjectId = hit.ProjectId,
            Slug = hit.Slug,
            Title = ModChineseNameService.GetChineseName(hit.Slug, hit.Title) ?? hit.Title,
            ProjectType = hit.ProjectType,
            IconUrl = hit.SafeIconUrl
        });
    }

    private async Task RefreshLoaderVersionsForSelectedCoreAsync()
    {
        var loader = GetSelectedInstallLoader();
        if (loader == ModLoaderType.Vanilla || LstRemoteVersions.SelectedItem is not RemoteVersionEntry entry)
        {
            PanelLoaderVersionPicker.Visibility = Visibility.Collapsed;
            return;
        }

        PanelLoaderVersionPicker.Visibility = Visibility.Visible;
        TxtLoaderVerLabel.Text = $"加载 {loader}...";
        CmbLoaderVersions.ItemsSource = null;

        var list = await _installer.GetLoaderVersionsAsync(loader, entry.Id);
        CmbLoaderVersions.ItemsSource = list;
        if (list.Count > 0) { CmbLoaderVersions.SelectedIndex = 0; TxtLoaderVerLabel.Text = $"{loader} 版本"; }
        else TxtLoaderVerLabel.Text = $"此版本暂无 {loader}";
        UpdateSuggestedInstallName();
    }

    private void UpdateSuggestedInstallName()
    {
        if (LstRemoteVersions.SelectedItem is not RemoteVersionEntry entry) return;
        var loader = GetSelectedInstallLoader();
        TxtCustomInstallName.Text = loader == ModLoaderType.Vanilla ? entry.Id : $"{entry.Id}-{loader}";
    }

    private async void OnStartCoreInstallClick(object sender, RoutedEventArgs e)
    {
        if (LstRemoteVersions.SelectedItem is not RemoteVersionEntry entry) { ShowToast("请先选择版本"); return; }
        var loader = GetSelectedInstallLoader();
        var loaderOpt = CmbLoaderVersions.SelectedItem as LoaderVersionOption;
        if (loader != ModLoaderType.Vanilla && loaderOpt == null) { ShowToast($"无可用 {loader} 版本"); return; }

        string? javaExe = null;
        if (loader == ModLoaderType.Forge || loader == ModLoaderType.NeoForge)
        {
            int reqJava = JavaService.GetRecommendedJavaMajorVersion(entry.Id);
            var bestJava = JavaService.SelectBestJavaForVersion(_javaRuntimes, reqJava);
            if (bestJava == null)
            {
                if (MessageBox.Show($"安装 {loader} 需要 Java，是否先下载便携版 Java {reqJava}？", "需要 Java", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    bestJava = await QueuePortableJavaInstallAsync(reqJava);
                else return;
            }
            javaExe = bestJava?.JavaExePath;
        }

        var customName = TxtCustomInstallName.Text.Trim();
        var addonsSnapshot = _bundledAddons.ToList();
        string taskTitle = addonsSnapshot.Count > 0 ? $"安装 {customName} (+{addonsSnapshot.Count})" : $"安装 {customName}";

        _queue.Enqueue(taskTitle, async (progress, ct) =>
        {
            var mcDirSnapshot = _config.MinecraftDirectory;
            var plannedId = !string.IsNullOrWhiteSpace(customName)
                ? GameInstallerService.SanitizeFolderName(customName)
                : loader == ModLoaderType.Vanilla
                    ? entry.Id
                    : GameInstallerService.SanitizeFolderName($"{entry.Id}-{loader}-{loaderOpt?.Version ?? "latest"}");
            var plannedDir = Path.Combine(mcDirSnapshot, "versions", plannedId);
            bool existedBefore = Directory.Exists(plannedDir);

            try
            {
                var installedId = await _installer.InstallGameAsync(
                    mcDirSnapshot, entry.Id, loader, loaderOpt, customName,
                    _config.MaxDownloadConcurrency, _config.EnableChunkedDownload, javaExe, progress, ct);

                int addonFiles = 0;
                List<string> skipped = new();
                if (addonsSnapshot.Count > 0)
                {
                    (addonFiles, skipped) = await _modrinth.InstallBundledAddonsAsync(
                        mcDirSnapshot, installedId, entry.Id, loader, addonsSnapshot,
                        _config.MaxDownloadConcurrency, _config.EnableChunkedDownload, progress, ct);
                }

                Dispatcher.Invoke(() =>
                {
                    _config.SelectedVersionId = installedId;
                    _storage.SaveConfig(_config);
                    RefreshLocalVersions();
                    if (skipped.Count > 0)
                        MessageBox.Show($"「{installedId}」已完成（附带安装 {addonFiles} 个文件）。\n未匹配已跳过：\n" + string.Join("\n", skipped), "安装完成", MessageBoxButton.OK, MessageBoxImage.Information);
                    else
                        ShowToast(addonFiles > 0 ? $"{installedId} 及 {addonFiles} 个附加文件完成" : $"{installedId} 安装完成");
                });
            }
            catch (OperationCanceledException)
            {
                if (!existedBefore)
                    DownloadEngine.TryDeleteDirectoryQuietly(plannedDir);
                throw;
            }
        });

        ShowToast($"已加入队列：{customName}");
    }

    private void OnModrinthSearchKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { _searchDebounceTimer.Stop(); _modrinthPageIndex = 0; _ = SearchResourcesAsync(); } }
    private void OnModrinthSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || DlPanelModrinth?.Visibility != Visibility.Visible) return;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }
    private void OnModrinthSearchClick(object sender, RoutedEventArgs e) { _searchDebounceTimer.Stop(); _modrinthPageIndex = 0; _ = SearchResourcesAsync(); }

    private void OnMatchCurrentVersionChipClick(object sender, RoutedEventArgs e)
    {
        var cur = GetSelectedVersion();
        if (cur == null) { ShowToast("尚未安装版本"); return; }
        var verList = (CmbModrinthMcVer.ItemsSource as IEnumerable<string>)?.ToList() ?? new List<string> { "全部" };
        if (!verList.Contains(cur.MinecraftVersion)) { verList.Insert(1, cur.MinecraftVersion); CmbModrinthMcVer.ItemsSource = verList; }
        CmbModrinthMcVer.SelectedItem = cur.MinecraftVersion;
        if (!string.IsNullOrEmpty(cur.ModrinthLoaderSlug))
        {
            foreach (ComboBoxItem item in CmbModrinthLoader.Items)
                if (string.Equals(item.Content?.ToString(), cur.ModrinthLoaderSlug, StringComparison.OrdinalIgnoreCase)) { CmbModrinthLoader.SelectedItem = item; break; }
        }
        _modrinthPageIndex = 0;
        _ = SearchResourcesAsync();
        ShowToast($"已匹配 {cur.MinecraftVersion}");
    }

    private void OnModrinthQuickTagClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string q) { TxtModrinthSearch.Text = q; _modrinthPageIndex = 0; _ = SearchResourcesAsync(); } }

    private void OnResetModrinthFiltersClick(object sender, RoutedEventArgs e)
    {
        TxtModrinthSearch.Text = "";
        CmbModrinthMcVer.SelectedIndex = 0;
        CmbModrinthLoader.SelectedIndex = 0;
        _modrinthPageIndex = 0;
        _ = SearchResourcesAsync();
    }

    private void OnModrinthPrevPageClick(object sender, RoutedEventArgs e) { if (_modrinthPageIndex > 0) { _modrinthPageIndex--; _ = SearchResourcesAsync(); } }
    private void OnModrinthNextPageClick(object sender, RoutedEventArgs e) { if ((_modrinthPageIndex + 1) * ModrinthPageSize < _modrinthTotalHits) { _modrinthPageIndex++; _ = SearchResourcesAsync(); } }

    private async Task SearchResourcesAsync()
    {
        _iconLoadCts?.Cancel();
        _iconLoadCts = new CancellationTokenSource();
        var iconCt = _iconLoadCts.Token;

        TxtModrinthEmptyHint.Text = "加载中...";
        TxtModrinthEmptyHint.Visibility = Visibility.Visible;
        LstModrinthResults.ItemsSource = null;

        try
        {
            var query = TxtModrinthSearch.Text.Trim();
            var rawMcVer = CmbModrinthMcVer.SelectedItem?.ToString();
            var mcVer = (rawMcVer == "全部版本" || rawMcVer == "全部") ? null : rawMcVer;
            var loader = (CmbModrinthLoader.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (string.IsNullOrWhiteSpace(loader) || (_currentModrinthType != "mod" && _currentModrinthType != "modpack")) loader = null;
            var sort = (CmbModrinthSort.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "downloads";

            var res = _useCurseForgeSource
                ? await _curseForge.SearchAsync(query, _currentModrinthType, mcVer, loader, sort, _modrinthPageIndex * ModrinthPageSize, ModrinthPageSize, iconCt)
                : await _modrinth.SearchAsync(query, _currentModrinthType, mcVer, loader, sort, _modrinthPageIndex * ModrinthPageSize, ModrinthPageSize, iconCt);

            _modrinthTotalHits = res.TotalHits;
            int totalPages = Math.Max(1, (int)Math.Ceiling(_modrinthTotalHits / (double)ModrinthPageSize));
            TxtModrinthPageInfo.Text = $"{(_useCurseForgeSource ? "CurseForge" : "Modrinth")} · {_modrinthPageIndex + 1} / {totalPages} 页 · {_modrinthTotalHits:N0} 项";
            BtnModrinthPrev.IsEnabled = _modrinthPageIndex > 0;
            BtnModrinthNext.IsEnabled = (_modrinthPageIndex + 1) < totalPages;

            LstModrinthResults.ItemsSource = res.Hits;
            TxtModrinthEmptyHint.Visibility = res.Hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (res.Hits.Count == 0) TxtModrinthEmptyHint.Text = "未找到匹配资源";

            _ = Task.Run(async () =>
            {
                await Parallel.ForEachAsync(res.Hits, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = iconCt },
                    async (hit, token) =>
                    {
                        var bmp = await _thumbnails.GetIconAsync(hit.SafeIconUrl, 48, token);
                        if (bmp != null && !token.IsCancellationRequested)
                            _ = Dispatcher.BeginInvoke(() => hit.LoadedIcon = bmp, DispatcherPriority.Background);
                    });
                // Reclaim transient JSON/HTTP buffers quietly after batch icon load
                await Task.Delay(150, iconCt);
                OptimizationService.TrimLauncherMemory();
                _ = Dispatcher.BeginInvoke(UpdateMemoryTelemetry, DispatcherPriority.Background);
            }, iconCt);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { TxtModrinthEmptyHint.Text = ex.Message; TxtModrinthEmptyHint.Visibility = Visibility.Visible; }
    }

    private void OnModrinthItemDoubleClick(object sender, MouseButtonEventArgs e) { if (LstModrinthResults.SelectedItem is ModrinthProjectHit hit) OpenModDetailAndInstall(hit, preferLocalDownload: false); }
    private void OnOpenModDetailClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is ModrinthProjectHit hit) OpenModDetailAndInstall(hit, preferLocalDownload: false); }
    private void OnDownloadModLocalClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is ModrinthProjectHit hit) OpenModDetailAndInstall(hit, preferLocalDownload: true); }

    private void OpenModDetailAndInstall(ModrinthProjectHit project, bool preferLocalDownload = false)
    {
        var dlg = new ModDetailWindow(_modrinth, _curseForge, project, _localVersions, GetSelectedVersion(), preferLocalDownload) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedVersionToInstall == null) return;

        // Direct "Download to Local" flow (works for Mod, Shader, ResourcePack, AND Modpack, even with 0 versions installed!)
        if (dlg.SelectedAction == ModDetailAction.DownloadToLocal && !string.IsNullOrWhiteSpace(dlg.DownloadLocalFilePath))
        {
            var destPath = dlg.DownloadLocalFilePath;
            var selectedVer = dlg.SelectedVersionToInstall;
            var fileName = selectedVer.PrimaryFile?.Filename ?? Path.GetFileName(destPath);
            _queue.Enqueue($"下载 {fileName}", async (progress, ct) =>
            {
                await _modrinth.DownloadResourceToFileAsync(selectedVer, destPath, _config.EnableChunkedDownload, progress, ct);
                Dispatcher.Invoke(() => ShowToast($"已下载到本地：{fileName}"));
            });
            ShowToast($"开始下载到本地：{fileName}");
            return;
        }

        bool isCf = string.Equals(project.SourcePlatform, "CurseForge", StringComparison.OrdinalIgnoreCase);

        if (project.ProjectType == "modpack")
        {
            var java = JavaService.SelectBestJavaForVersion(_javaRuntimes, 21) ?? _javaRuntimes.FirstOrDefault();
            _queue.Enqueue($"整合包 {project.Title}", async (progress, ct) =>
            {
                string id;
                if (isCf)
                {
                    string? cfZipPath = null;
                    try
                    {
                        cfZipPath = await _curseForge.DownloadCurseForgeArchiveToCacheAsync(dlg.SelectedVersionToInstall, progress, ct);
                        var info = _packageImporter.InspectArchive(cfZipPath);
                        var r = await _packageImporter.ImportAsync(info, _config.MinecraftDirectory, dlg.CustomModpackInstanceName ?? project.Title, null, true, true, _config.MaxDownloadConcurrency, _config.EnableChunkedDownload, java?.JavaExePath, progress, ct);
                        id = r.InstalledVersionId;
                    }
                    catch (OperationCanceledException)
                    {
                        DownloadEngine.TryDeleteQuietly(cfZipPath);
                        throw;
                    }
                }
                else
                {
                    id = await _modrinth.InstallModpackFromModrinthAsync(
                        dlg.SelectedVersionToInstall, _config.MinecraftDirectory, dlg.CustomModpackInstanceName,
                        _config.MaxDownloadConcurrency, _config.EnableChunkedDownload, java?.JavaExePath, progress, ct);
                }

                Dispatcher.Invoke(() =>
                {
                    _config.SelectedVersionId = id;
                    _storage.SaveConfig(_config);
                    RefreshLocalVersions();
                    ShowToast($"整合包 {id} 安装完成");
                });
            });
            ShowToast($"已加入队列：{project.Title}");
        }
        else if (dlg.SelectedTargetGameVersion != null)
        {
            var target = dlg.SelectedTargetGameVersion;
            if (project.ProjectType == "datapack" && !string.IsNullOrWhiteSpace(dlg.SelectedTargetWorldName))
            {
                var worldName = dlg.SelectedTargetWorldName;
                _queue.Enqueue($"数据包 {project.Title}", async (progress, ct) =>
                {
                    await _modrinth.InstallDatapackAsync(dlg.SelectedVersionToInstall, target, worldName, _config.EnableChunkedDownload, progress, ct);
                    Dispatcher.Invoke(() => ShowToast($"{project.Title} 已安装到存档「{worldName}」"));
                });
                ShowToast($"正在安装数据包到「{worldName}」");
            }
            else if (project.ProjectType == "world")
            {
                var customMapName = dlg.CustomWorldMapName ?? project.Title;
                _queue.Enqueue($"地图 {project.Title}", async (progress, ct) =>
                {
                    var installedWorld = await _modrinth.InstallWorldMapAsync(dlg.SelectedVersionToInstall, target, customMapName, _config.EnableChunkedDownload, progress, ct);
                    Dispatcher.Invoke(() => ShowToast($"地图「{installedWorld}」已解压至 saves，进游戏单人模式即可游玩"));
                });
                ShowToast($"正在安装地图 {project.Title}");
            }
            else
            {
                _queue.Enqueue($"安装 {project.Title}", async (progress, ct) =>
                {
                    int count = await _modrinth.InstallResourceAsync(
                        dlg.SelectedVersionToInstall, project.ProjectType, target,
                        !isCf && dlg.InstallDependencies, _config.MaxDownloadConcurrency, _config.EnableChunkedDownload, progress, ct);
                    Dispatcher.Invoke(() => { RefreshLocalVersions(); ShowToast($"{project.Title} 已安装 ({count} 个文件)"); });
                });
                ShowToast($"正在安装 {project.Title}");
            }
        }
    }

    private async void OnOpenUniversalImportClick(object sender, RoutedEventArgs e) => await OpenUniversalImportDialogAsync(null);

    private async Task OpenUniversalImportDialogAsync(string? initialPath)
    {
        var dlg = new ImportPackageWindow(_packageImporter, initialPath) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Inspection == null) return;

        var info = dlg.Inspection;
        string? javaExe = null;
        if (info.LoaderType == ModLoaderType.Forge || info.LoaderType == ModLoaderType.NeoForge)
        {
            int reqJava = JavaService.GetRecommendedJavaMajorVersion(info.MinecraftVersion ?? "1.20.1");
            var bestJava = JavaService.SelectBestJavaForVersion(_javaRuntimes, reqJava) ?? _javaRuntimes.FirstOrDefault();
            if (bestJava == null)
            {
                if (MessageBox.Show($"导入 {info.LoaderType} 需要 Java，是否先下载便携版 Java {reqJava}？", "需要 Java", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    bestJava = await QueuePortableJavaInstallAsync(reqJava);
                else return;
            }
            javaExe = bestJava?.JavaExePath;
        }

        var name = dlg.CustomInstanceName;
        var bundleVer = dlg.SelectedBundleVersion;
        bool isolate = dlg.ForceIsolation;
        bool autoComplete = dlg.AutoCompleteFiles;

        _queue.Enqueue($"导入 {name}", async (progress, ct) =>
        {
            var result = await _packageImporter.ImportAsync(
                info, _config.MinecraftDirectory, name, bundleVer, isolate, autoComplete,
                _config.MaxDownloadConcurrency, _config.EnableChunkedDownload, javaExe, progress, ct);

            Dispatcher.Invoke(() =>
            {
                _config.SelectedVersionId = result.InstalledVersionId;
                _storage.SaveConfig(_config);
                RefreshLocalVersions();
                if (result.FailedFiles.Count > 0)
                    MessageBox.Show($"「{result.InstalledVersionId}」导入完成（已下 {result.DownloadedModsCount} 个，{result.FailedFiles.Count} 个第三方源不可用已跳过）：\n" + string.Join("\n", result.FailedFiles.Take(10)), "导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
                else
                    ShowToast($"已导入 {result.InstalledVersionId}");
            });
        });

        ShowToast($"已加入导入队列：{name}");
    }

    #endregion

    #region Multiplayer (Friend Co-op Rooms + Favorite Servers)

    private void OnMpSubTabChanged(object sender, RoutedEventArgs e)
    {
        if (MpPanelFriendRoom == null) return;
        bool isRoom = MpTabFriendRoom.IsChecked == true;
        MpPanelFriendRoom.Visibility = isRoom ? Visibility.Visible : Visibility.Collapsed;
        MpPanelServers.Visibility = isRoom ? Visibility.Collapsed : Visibility.Visible;
        BtnRefreshServersTop.Visibility = isRoom ? Visibility.Collapsed : Visibility.Visible;

        if (IsLoaded) MotionHelper.AnimateSubPanelEnter(isRoom ? MpPanelFriendRoom : MpPanelServers);
        if (!isRoom && _config.FavoriteServers.Count > 0) _ = PingAllServersAsync();
    }

    private void SyncMpAccountChipUi()
    {
        if (TxtMpAccountChip == null) return;
        var acc = GetActiveAccount();
        if (acc == null)
        {
            TxtMpAccountChip.Text = "未登录 · 点击添加账号";
            DotMpAccountStatus.Fill = System.Windows.Media.Brushes.SlateGray;
            return;
        }
        var tag = acc.Type switch
        {
            AccountType.Microsoft => "微软正版",
            AccountType.AuthlibInjector => "外置皮肤站",
            _ => "离线账号"
        };
        TxtMpAccountChip.Text = $"{tag} · {acc.Username}";
        DotMpAccountStatus.Fill = acc.Type == AccountType.Microsoft
            ? new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981"))
            : new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#38BDF8"));

        if (PanelMpInvalidNameBanner != null)
        {
            bool invalidOffline = acc.Type == AccountType.Offline && !AuthService.IsValidMinecraftUsername(acc.Username);
            PanelMpInvalidNameBanner.Visibility = invalidOffline ? Visibility.Visible : Visibility.Collapsed;
            if (invalidOffline)
                TxtMpInvalidNameWarn.Text = $"当前离线名「{acc.Username}」含中文或非法字符，联机将报 Invalid characters in username";
        }
    }

    private void OnFixInvalidMpUsernameClick(object sender, RoutedEventArgs e)
    {
        var acc = GetActiveAccount();
        if (acc == null || acc.Type != AccountType.Offline) return;
        var suggested = AuthService.SuggestValidUsername(acc.Username);
        acc.Username = suggested;
        acc.Uuid = AuthService.GenerateOfflineUuid(suggested);
        _storage.SaveAccounts(_accounts);
        RefreshAccountsUi();
        ShowToast($"已改为合法英文名：{suggested}，现在可以正常联机");
    }

    private void OnHostOfflineToggleChanged(object sender, RoutedEventArgs e)
    {
        if (PanelOfflineHelperRow == null) return;
        PanelOfflineHelperRow.Visibility = ChkHostAllowOffline.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UpdateOfflineHelperStatusUi();
    }

    private void UpdateOfflineHelperStatusUi()
    {
        if (TxtOfflineHelperStatus == null || BtnInstallOfflineHelper == null) return;
        if (ChkHostAllowOffline?.IsChecked != true)
        {
            PanelOfflineHelperRow.Visibility = Visibility.Collapsed;
            return;
        }
        PanelOfflineHelperRow.Visibility = Visibility.Visible;

        var ver = GetSelectedVersion();
        if (ver == null)
        {
            TxtOfflineHelperStatus.Text = "本地开服时设 online-mode=false，或安装带加载器版本后一键装互通组件";
            BtnInstallOfflineHelper.Visibility = Visibility.Collapsed;
            return;
        }

        if (ver.LoaderType == ModLoaderType.Vanilla || ver.LoaderType == ModLoaderType.OptiFine)
        {
            TxtOfflineHelperStatus.Text = $"当前为原版 {ver.Id}，局域网离线互通需使用 Fabric / NeoForge / Forge";
            BtnInstallOfflineHelper.Content = "去装 Fabric";
            BtnInstallOfflineHelper.Visibility = Visibility.Visible;
            return;
        }

        if (FriendMultiplayerService.IsOfflineLanHelperInstalled(ver))
        {
            TxtOfflineHelperStatus.Text = $"✓ {ver.Id} 已就绪：游戏内「对局域网开放」关闭正版验证即可混玩";
            BtnInstallOfflineHelper.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtOfflineHelperStatus.Text = $"为 {ver.Id} 安装局域网离线互通组件，让正版与离线好友免验证同玩";
            BtnInstallOfflineHelper.Content = "一键安装";
            BtnInstallOfflineHelper.Visibility = Visibility.Visible;
        }
    }

    private void OnInstallOfflineLanHelperClick(object sender, RoutedEventArgs e)
    {
        var ver = GetSelectedVersion();
        if (ver == null || ver.LoaderType == ModLoaderType.Vanilla || ver.LoaderType == ModLoaderType.OptiFine)
        {
            NavDownloads.IsChecked = true;
            DlTabCore.IsChecked = true;
            LdFabric.IsChecked = true;
            ShowToast("选择一个版本安装 Fabric 即可加载离线互通组件");
            return;
        }

        _queue.Enqueue($"安装离线互通组件 ({ver.Id})", async (progress, ct) =>
        {
            var modTitle = await FriendMultiplayerService.InstallOfflineLanHelperModAsync(
                _modrinth, ver, _config.EnableChunkedDownload, progress, ct);
            Dispatcher.Invoke(() =>
            {
                RefreshLocalVersions();
                UpdateOfflineHelperStatusUi();
                ShowToast($"已安装 {modTitle}");
            });
        });
        ShowToast("正在下载局域网离线互通组件...");
    }

    private void OnLanWorldsUpdated(IReadOnlyList<LanWorldInfo> worlds)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _latestDetectedLan = worlds.FirstOrDefault();
            if (_latestDetectedLan != null)
            {
                DotLanScan.Fill = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981"));
                TxtDetectedLanTitle.Text = $"已发现局域网世界：{_latestDetectedLan.DisplayTitle}";
                TxtDetectedLanSub.Text = $"端口 {_latestDetectedLan.Port} · 点击填入或直接开房";
                BtnUseDetectedLan.Visibility = Visibility.Visible;

                if (_friendMp.ActiveHostSession == null &&
                    (string.IsNullOrWhiteSpace(TxtHostLocalPort.Text) || TxtHostLocalPort.Text.Trim() == "25565"))
                {
                    TxtHostLocalPort.Text = _latestDetectedLan.Port.ToString();
                    if (string.IsNullOrWhiteSpace(TxtHostRoomName.Text))
                        TxtHostRoomName.Text = _latestDetectedLan.Motd;
                }
            }
            else
            {
                DotLanScan.Fill = System.Windows.Media.Brushes.SlateGray;
                TxtDetectedLanTitle.Text = "正在监听游戏内局域网世界...";
                TxtDetectedLanSub.Text = "进游戏点「对局域网开放」将自动填入端口，也可手动输入";
                BtnUseDetectedLan.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void OnUseDetectedLanPortClick(object sender, RoutedEventArgs e)
    {
        if (_latestDetectedLan == null) return;
        TxtHostLocalPort.Text = _latestDetectedLan.Port.ToString();
        if (!string.IsNullOrWhiteSpace(_latestDetectedLan.Motd))
            TxtHostRoomName.Text = _latestDetectedLan.Motd;
        ShowToast($"已填入端口 {_latestDetectedLan.Port}");
    }

    private FriendRoomTransportMode GetSelectedHostMode()
    {
        if (ModeIpv6?.IsChecked == true) return FriendRoomTransportMode.Ipv6Direct;
        if (ModeRelay?.IsChecked == true) return FriendRoomTransportMode.PublicRelay;
        return FriendRoomTransportMode.EasyTierP2P;
    }

    private void OnHostModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _ = RefreshHostModeHintAsync();
    }

    private async Task RefreshHostModeHintAsync()
    {
        if (TxtHostModeHint == null) return;
        var mode = GetSelectedHostMode();
        if (mode == FriendRoomTransportMode.Ipv6Direct)
        {
            var v6 = FriendMultiplayerService.GetPrimaryGlobalIpv6();
            TxtHostModeHint.Text = !string.IsNullOrWhiteSpace(v6) ? "公网 IPv6 就绪 · 零中转" : "未检测到公网 IPv6";
            return;
        }
        if (mode == FriendRoomTransportMode.PublicRelay)
        {
            TxtHostModeHint.Text = "免下载 443 穿透 · 跨国兜底";
            return;
        }

        TxtHostModeHint.Text = "正在测速国内节点...";
        var nodes = await _friendMp.DiscoverFastChinaNodesAsync();
        if (GetSelectedHostMode() != FriendRoomTransportMode.EasyTierP2P) return;

        bool hasBin = FriendMultiplayerService.IsEasyTierInstalled(_storage);
        if (nodes.Count > 0)
            TxtHostModeHint.Text = hasBin ? $"国内节点 {nodes[0].LatencyMs} ms · 已就绪" : $"国内节点 {nodes[0].LatencyMs} ms · 首次自动下载引擎";
        else
            TxtHostModeHint.Text = "国内节点测速失败 · 可切 IPv6/中转";
    }

    private async void OnStartHostRoomClick(object sender, RoutedEventArgs e) => await StartOrRefreshHostRoomAsync();
    private async void OnRefreshHostRoomClick(object sender, RoutedEventArgs e) => await StartOrRefreshHostRoomAsync();

    private async Task StartOrRefreshHostRoomAsync()
    {
        int port;
        if (!int.TryParse(TxtHostLocalPort.Text.Trim(), out port) || port <= 0 || port > 65535)
        {
            if (_latestDetectedLan != null)
            {
                port = _latestDetectedLan.Port;
                TxtHostLocalPort.Text = port.ToString();
            }
            else
            {
                ShowToast("请先输入有效端口号（或在游戏内点击「对局域网开放」）");
                TxtHostLocalPort.Focus();
                return;
            }
        }

        var mode = GetSelectedHostMode();
        bool allowOffline = ChkHostAllowOffline.IsChecked == true;
        var roomName = TxtHostRoomName.Text.Trim();
        if (string.IsNullOrWhiteSpace(roomName))
            roomName = _latestDetectedLan?.Motd ?? $"{GetActiveAccount()?.Username ?? "玩家"} 的世界";

        BtnStartHostRoom.IsEnabled = false;
        TxtStartHostBtnLabel.Text = mode == FriendRoomTransportMode.EasyTierP2P ? "正在启动国内 P2P..." : "正在建立联机通道...";
        TxtHostLiveBadge.Text = "连接中...";
        DotHostLive.Fill = System.Windows.Media.Brushes.Gold;

        var progress = new Progress<DownloadProgressSnapshot>(snap =>
        {
            Dispatcher.BeginInvoke(() => TxtStartHostBtnLabel.Text = $"{snap.CurrentStage} ({snap.Percent:F0}%)");
        });

        try
        {
            var session = await _friendMp.StartHostRoomAsync(
                mode, port, roomName, allowOffline, _storage, _downloader, null, progress);
            SyncHostRoomUi();
            _roomUptimeTimer.Start();
            try { Clipboard.SetText(FriendMultiplayerService.BuildShareMessage(session)); } catch { }
            ShowToast("联机房间已开启，邀请文案已复制到剪贴板");
        }
        catch (Exception ex)
        {
            SyncHostRoomUi();
            MessageBox.Show(ex.Message, "创建房间失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnStartHostRoom.IsEnabled = true;
            TxtStartHostBtnLabel.Text = "一键开启联机房间";
            _ = RefreshHostModeHintAsync();
        }
    }

    private void OnStopHostRoomClick(object sender, RoutedEventArgs e)
    {
        _roomUptimeTimer.Stop();
        _friendMp.StopHostRoom();
        SyncHostRoomUi();
        ShowToast("已关闭联机房间");
    }

    private void SyncHostRoomUi()
    {
        var s = _friendMp.ActiveHostSession;
        if (s == null)
        {
            PanelHostSetup.Visibility = Visibility.Visible;
            PanelHostActive.Visibility = Visibility.Collapsed;
            TxtHostLiveBadge.Text = "等待开房";
            DotHostLive.Fill = System.Windows.Media.Brushes.SlateGray;
            return;
        }

        PanelHostSetup.Visibility = Visibility.Collapsed;
        PanelHostActive.Visibility = Visibility.Visible;
        TxtHostLiveBadge.Text = "房间在线";
        DotHostLive.Fill = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981"));
        TxtHostInviteCode.Text = s.InviteCode;
        TxtHostPublicAddr.Text = s.PublicAddress;
        TxtHostLanAddr.Text = s.LocalLanAddress;
        UpdateHostUptimeLabel();
    }

    private void UpdateHostUptimeLabel()
    {
        var s = _friendMp.ActiveHostSession;
        if (s == null) return;
        var elapsed = DateTime.UtcNow - s.StartedAtUtc;
        var mode = s.OfflineCompatible ? "正版 / 离线互通" : "仅正版验证";
        TxtHostRoomMeta.Text = $"{s.WorldName} · {s.TransportSummary} · {mode} · 已运行 {elapsed:mm\\:ss}";
    }

    private void OnCopyHostInviteClick(object sender, RoutedEventArgs e)
    {
        var s = _friendMp.ActiveHostSession;
        if (s == null) return;
        try { Clipboard.SetText(FriendMultiplayerService.BuildShareMessage(s)); ShowToast("邀请文案与邀请码已复制，发给好友即可"); }
        catch { }
    }

    private void OnCopyHostPublicAddrClick(object sender, RoutedEventArgs e)
    {
        var s = _friendMp.ActiveHostSession;
        if (s == null) return;
        try { Clipboard.SetText(s.PublicAddress); ShowToast("已复制公网直连地址"); } catch { }
    }

    private void OnCopyHostLanAddrClick(object sender, RoutedEventArgs e)
    {
        var s = _friendMp.ActiveHostSession;
        if (s == null) return;
        try { Clipboard.SetText(s.LocalLanAddress); ShowToast("已复制局域网直连地址"); } catch { }
    }

    private void OnPasteInviteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                TxtJoinInviteInput.Text = Clipboard.GetText().Trim();
                if (_decodedJoinInvite != null) _ = ProbeJoinInviteAsync();
            }
        }
        catch { }
    }

    private void OnJoinInviteKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnJoinAndLaunchClick(sender, e);
    }

    private void OnJoinInviteInputChanged(object sender, TextChangedEventArgs e)
    {
        var raw = TxtJoinInviteInput.Text.Trim();
        if (FriendMultiplayerService.TryDecodeInviteCode(raw, out var decoded) && decoded != null)
        {
            _decodedJoinInvite = decoded;
            PanelJoinPreview.Visibility = Visibility.Visible;
            TxtJoinDecodedAddr.Text = decoded.DisplayAddress;
            var authHint = decoded.OfflineCompatibleHint ? "正版与离线均可加入" : "房主开启了正版验证";
            TxtJoinDecodedMeta.Text = $"{decoded.ModeLabel} · {authHint}";
        }
        else
        {
            _decodedJoinInvite = null;
            PanelJoinPreview.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnProbeJoinInviteClick(object sender, RoutedEventArgs e) => await ProbeJoinInviteAsync();

    private async Task ProbeJoinInviteAsync()
    {
        if (_decodedJoinInvite == null) return;
        if (_decodedJoinInvite.Mode == FriendRoomTransportMode.EasyTierP2P)
        {
            if (_friendMp.ActiveJoinedSession != null)
            {
                TxtJoinDecodedMeta.Text = "正在通过国内 P2P 通道测速...";
                var p2pProbe = new FavoriteServer { Name = "P2P 房间", Address = _friendMp.ActiveJoinedSession.LocalDirectAddress };
                await ServerPingService.PingAsync(p2pProbe);
                TxtJoinDecodedMeta.Text = p2pProbe.IsOnline
                    ? $"国内 P2P 在线 · {p2pProbe.LatencyMs} ms · 玩家 {p2pProbe.PlayersText}"
                    : "P2P 通道已就绪（等待房主开启世界后可直连）";
            }
            else
            {
                TxtJoinDecodedMeta.Text = "国内 P2P 房间 · 点击下方连接后即可自动打洞直连";
            }
            return;
        }

        TxtJoinDecodedMeta.Text = "正在探测房间延迟与在线状态...";
        var probe = new FavoriteServer { Name = "好友房间", Address = _decodedJoinInvite.DisplayAddress };
        await ServerPingService.PingAsync(probe);
        if (_decodedJoinInvite == null) return;

        TxtJoinDecodedMeta.Text = probe.IsOnline
            ? $"在线 · {probe.LatencyMs} ms · 玩家 {probe.PlayersText} · {probe.MotdText}"
            : "暂未探测到世界响应（若房主刚开启局域网可直接尝试连接）";
    }

    private async void OnConnectGuestBridgeClick(object sender, RoutedEventArgs e)
    {
        if (_decodedJoinInvite == null)
        {
            ShowToast("请先粘贴好友的邀请码或联机地址");
            TxtJoinInviteInput.Focus();
            return;
        }

        BtnConnectLanBridge.IsEnabled = false;
        BtnJoinAndLaunch.IsEnabled = false;
        var progress = new Progress<DownloadProgressSnapshot>(snap =>
            Dispatcher.BeginInvoke(() => TxtJoinLaunchBtnLabel.Text = $"{snap.CurrentStage} ({snap.Percent:F0}%)"));

        try
        {
            await _friendMp.JoinRoomAsync(_decodedJoinInvite, _storage, _downloader, progress);
            SyncGuestRoomUi();
            ShowToast(_decodedJoinInvite.Mode == FriendRoomTransportMode.EasyTierP2P
                ? "国内 P2P 已打通并映射到本机局域网，打开游戏「多人游戏」即可看到房间"
                : "已映射到本机局域网，打开游戏「多人游戏」即可看到房间");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "连接失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally
        {
            BtnConnectLanBridge.IsEnabled = true;
            BtnJoinAndLaunch.IsEnabled = true;
            TxtJoinLaunchBtnLabel.Text = "启动游戏并直连进房";
        }
    }

    private void OnStopJoinedRoomClick(object sender, RoutedEventArgs e)
    {
        _friendMp.StopJoinedRoom();
        SyncGuestRoomUi();
        ShowToast("已断开房间映射");
    }

    private void SyncGuestRoomUi()
    {
        var g = _friendMp.ActiveJoinedSession;
        if (g == null)
        {
            PanelGuestActive.Visibility = Visibility.Collapsed;
            TxtGuestLiveBadge.Text = "等待加入";
            DotGuestLive.Fill = System.Windows.Media.Brushes.SlateGray;
            return;
        }

        PanelGuestActive.Visibility = Visibility.Visible;
        TxtGuestLiveBadge.Text = g.Target.Mode == FriendRoomTransportMode.EasyTierP2P ? "P2P 已连通" : "已连通";
        DotGuestLive.Fill = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981"));
        TxtGuestBridgeAddr.Text = $"本地直连 {g.LocalDirectAddress}  ·  {g.Target.ModeLabel}";
    }

    private async void OnJoinAndLaunchClick(object sender, RoutedEventArgs e)
    {
        if (_decodedJoinInvite == null)
        {
            ShowToast("请先粘贴好友的邀请码或联机地址");
            TxtJoinInviteInput.Focus();
            return;
        }

        var target = _decodedJoinInvite;
        if (!target.OfflineCompatibleHint && GetActiveAccount()?.Type == AccountType.Offline)
            ShowToast("提示：房主房间标记为正版验证，离线账号可能被拒绝");

        BtnJoinAndLaunch.IsEnabled = false;
        BtnConnectLanBridge.IsEnabled = false;
        var progress = new Progress<DownloadProgressSnapshot>(snap =>
            Dispatcher.BeginInvoke(() => TxtJoinLaunchBtnLabel.Text = $"{snap.CurrentStage} ({snap.Percent:F0}%)"));

        try
        {
            var joined = await _friendMp.JoinRoomAsync(target, _storage, _downloader, progress);
            SyncGuestRoomUi();

            NavHome.IsChecked = true;
            // Always connect via LocalDirectAddress (127.0.0.1:port) so EasyTier P2P AND IPv6 work even with IPv4-only JVMs!
            _ = LaunchGameCoreAsync(joined.LocalDirectAddress);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "加入房间失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnJoinAndLaunch.IsEnabled = true;
            BtnConnectLanBridge.IsEnabled = true;
            TxtJoinLaunchBtnLabel.Text = "启动游戏并直连进房";
        }
    }

    private async void OnSaveInviteToServersClick(object sender, RoutedEventArgs e)
    {
        if (_decodedJoinInvite == null) { ShowToast("请先输入有效的邀请码或地址"); return; }
        var addr = _decodedJoinInvite.DisplayAddress;
        var srv = new FavoriteServer { Name = "好友联机房间", Address = addr, LatencyMs = -2 };
        _config.FavoriteServers.Insert(0, srv);
        _storage.SaveConfig(_config);
        RefreshServersListUi();
        ShowToast("已收藏到「服务器」列表");
        await ServerPingService.PingAsync(srv);
        RefreshServersListUi();
    }

    private void RefreshServersListUi()
    {
        LstServers.ItemsSource = null;
        LstServers.ItemsSource = _config.FavoriteServers;
        TxtServersEmptyHint.Visibility = _config.FavoriteServers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateQuickPlayBadge()
    {
        if (string.IsNullOrWhiteSpace(_config.QuickPlayServerAddress)) BadgeQuickPlay.Visibility = Visibility.Collapsed;
        else { BadgeQuickPlay.Visibility = Visibility.Visible; TxtQuickPlayBadge.Text = $"直连 {_config.QuickPlayServerAddress}"; }
    }

    private void OnClearQuickPlayClick(object sender, RoutedEventArgs e) { _config.QuickPlayServerAddress = null; _storage.SaveConfig(_config); UpdateQuickPlayBadge(); }
    private void OnNewServerKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnAddServerClick(sender, e); }

    private async void OnAddPresetServerClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string raw) return;
        var parts = raw.Split('|');
        if (parts.Length != 2) return;
        var srv = new FavoriteServer { Name = parts[0], Address = parts[1], LatencyMs = -2 };
        _config.FavoriteServers.Insert(0, srv);
        _storage.SaveConfig(_config);
        RefreshServersListUi();
        await ServerPingService.PingAsync(srv);
        RefreshServersListUi();
        ShowToast($"已添加 {srv.Name}");
    }

    private async void OnAddServerClick(object sender, RoutedEventArgs e)
    {
        var addr = TxtNewServerAddr.Text.Trim();
        if (string.IsNullOrWhiteSpace(addr)) { TxtNewServerAddr.Focus(); return; }
        var name = string.IsNullOrWhiteSpace(TxtNewServerName.Text) ? addr : TxtNewServerName.Text.Trim();
        var srv = new FavoriteServer { Name = name, Address = addr, LatencyMs = -2 };
        _config.FavoriteServers.Insert(0, srv);
        _storage.SaveConfig(_config);
        TxtNewServerName.Text = "";
        TxtNewServerAddr.Text = "";
        RefreshServersListUi();

        await ServerPingService.PingAsync(srv);
        RefreshServersListUi();
        ShowToast($"已添加 {srv.Name}");
    }

    private async void OnPingAllServersClick(object sender, RoutedEventArgs e) { await PingAllServersAsync(); ShowToast("已刷新"); }

    private async Task PingAllServersAsync()
    {
        if (_config.FavoriteServers.Count == 0) return;
        foreach (var s in _config.FavoriteServers) s.LatencyMs = -2;
        RefreshServersListUi();
        await Task.WhenAll(_config.FavoriteServers.Select(s => ServerPingService.PingAsync(s)));
        Dispatcher.Invoke(RefreshServersListUi);
    }

    private void OnPinServerQuickPlayClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FavoriteServer srv)
        {
            _config.QuickPlayServerAddress = srv.Address;
            _storage.SaveConfig(_config);
            UpdateQuickPlayBadge();
            ShowToast($"默认直连：{srv.Name}");
        }
    }

    private void OnDeleteServerClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FavoriteServer srv)
        {
            _config.FavoriteServers.Remove(srv);
            if (string.Equals(_config.QuickPlayServerAddress, srv.Address, StringComparison.OrdinalIgnoreCase)) { _config.QuickPlayServerAddress = null; UpdateQuickPlayBadge(); }
            _storage.SaveConfig(_config);
            RefreshServersListUi();
        }
    }

    private void OnDirectJoinServerClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FavoriteServer srv)
        {
            NavHome.IsChecked = true;
            _ = LaunchGameCoreAsync(srv.Address);
        }
    }

    #endregion

    #region Launch & Color-Coded Console + 1-Click Crash Fix

    private async void OnLaunchGameClick(object sender, RoutedEventArgs e) => await LaunchGameCoreAsync(_config.QuickPlayServerAddress);

    private async Task LaunchGameCoreAsync(string? directServerAddress)
    {
        if (_launcher.IsGameRunning) { ShowToast("游戏已在运行中"); return; }
        var version = GetSelectedVersion();
        if (version == null) { NavDownloads.IsChecked = true; return; }

        var account = GetActiveAccount();
        if (account == null)
        {
            OpenAccountDialog(0);
            account = GetActiveAccount();
            if (account == null) return;
        }

        // Prevent Minecraft 1.20.5+ / 26.x "Invalid characters in username" kick when joining multiplayer with Chinese offline name!
        bool joiningMultiplayer = !string.IsNullOrWhiteSpace(directServerAddress) || _friendMp.ActiveJoinedSession != null || _friendMp.ActiveHostSession != null;
        if (joiningMultiplayer && account.Type == AccountType.Offline && !AuthService.IsValidMinecraftUsername(account.Username))
        {
            var suggested = AuthService.SuggestValidUsername(account.Username);
            var fixChoice = MessageBox.Show(
                $"检测到当前离线用户名「{account.Username}」包含中文或非法字符，直接联机会被游戏踢出并报错：\nInvalid characters in username\n\n是否一键改为合法英文名「{suggested}」后再立即启动进房？",
                "联机用户名自动修复",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);
            if (fixChoice == MessageBoxResult.Cancel) return;
            if (fixChoice == MessageBoxResult.Yes)
            {
                account.Username = suggested;
                account.Uuid = AuthService.GenerateOfflineUuid(suggested);
                _storage.SaveAccounts(_accounts);
                RefreshAccountsUi();
                ShowToast($"已改为合法联机名：{suggested}");
            }
        }

        var java = ResolveJavaForLaunch(version);
        if (java == null || !JavaService.IsStrictlyCompatible(java, version.RequiredJavaVersion))
        {
            string msg = java == null
                ? $"此版本需要 Java {version.RequiredJavaVersion}，未检测到可用 Java。\n是否立即下载便携版 Java {version.RequiredJavaVersion}？"
                : $"此版本需要 Java {version.RequiredJavaVersion}，当前本机仅有 Java {java.MajorVersion}。\n是否立即下载便携版 Java {version.RequiredJavaVersion}？（点「否」尝试继续启动）";

            var res = MessageBox.Show(msg, "Java 版本", java == null ? MessageBoxButton.YesNo : MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (res == MessageBoxResult.Cancel || (java == null && res != MessageBoxResult.Yes)) return;
            if (res == MessageBoxResult.Yes)
            {
                java = await QueuePortableJavaInstallAsync(version.RequiredJavaVersion);
                if (java == null) return;
            }
        }

        BtnLaunchGame.IsEnabled = false;
        TxtLaunchBtnLabel.Text = "准备中...";
        PanelHomeLaunchProgress.Visibility = Visibility.Visible;
        PanelCrashBanner.Visibility = Visibility.Collapsed;
        _allLogEntries.Clear();
        _visibleLogs.Clear();

        var progress = new Progress<DownloadProgressSnapshot>(snap =>
        {
            TxtHomeLaunchStage.Text = string.IsNullOrEmpty(snap.CountText) ? snap.CurrentStage : $"{snap.CurrentStage} ({snap.CountText} · {snap.SpeedText})";
            TxtHomeLaunchPercent.Text = $"{snap.Percent:F0}%";
            MotionHelper.AnimateProgress(PrgHomeLaunch, snap.Percent);
        });

        try
        {
            await _launcher.LaunchAsync(_config, version, account, java!, progress, directServerAddress);
            _storage.SaveAccounts(_accounts);
            TxtLaunchBtnLabel.Text = "运行中";
            BtnKillGame.Visibility = Visibility.Visible;
            BtnConsoleToggle.Visibility = Visibility.Visible;
            PanelHomeLaunchProgress.Visibility = Visibility.Collapsed;

            if (_config.AfterLaunch == AfterLaunchAction.MinimizeAndTrimMemory)
            {
                _avatars.ClearMemoryCache();
                _thumbnails.ClearMemoryCache();
                OptimizationService.TrimLauncherMemory();
                WindowState = WindowState.Minimized;
            }
            else if (_config.AfterLaunch == AfterLaunchAction.ExitLauncher) Close();
        }
        catch (Exception ex)
        {
            PanelHomeLaunchProgress.Visibility = Visibility.Collapsed;
            BtnLaunchGame.IsEnabled = true;
            TxtLaunchBtnLabel.Text = "启动游戏";
            MessageBox.Show(ex.Message, "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private JavaRuntimeInfo? ResolveJavaForLaunch(LocalVersionInfo ver)
    {
        var custom = VersionService.LoadVersionCustomConfig(ver.VersionDirectory);
        if (!string.IsNullOrWhiteSpace(custom.CustomJavaPathOverride) && File.Exists(custom.CustomJavaPathOverride))
            return _javaRuntimes.FirstOrDefault(j => string.Equals(j.JavaExePath, custom.CustomJavaPathOverride, StringComparison.OrdinalIgnoreCase))
                   ?? new JavaRuntimeInfo { JavaExePath = custom.CustomJavaPathOverride, JavawExePath = custom.CustomJavaPathOverride, MajorVersion = ver.RequiredJavaVersion };

        if (!_config.AutoSelectJava && !string.IsNullOrWhiteSpace(_config.CustomJavaPath))
        {
            var chosen = _javaRuntimes.FirstOrDefault(j => string.Equals(j.JavaExePath, _config.CustomJavaPath, StringComparison.OrdinalIgnoreCase));
            if (chosen != null) return chosen;
        }
        return JavaService.SelectBestJavaForVersion(_javaRuntimes, ver.RequiredJavaVersion);
    }

    private void OnKillGameClick(object sender, RoutedEventArgs e) { _launcher.KillRunningGame(); ShowToast("已终止游戏"); }

    private void OnGameLogLineReceived(string line, bool isError)
    {
        bool isErr = isError || line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || line.Contains("Exception", StringComparison.OrdinalIgnoreCase) || line.Contains("FATAL", StringComparison.OrdinalIgnoreCase);
        bool isWarn = !isErr && line.Contains("WARN", StringComparison.OrdinalIgnoreCase);
        string color = isErr ? "#F87171" : isWarn ? "#FBBF24" : line.StartsWith("[AetherMC]") ? "#34D399" : "#CBD5E1";
        var entry = new ConsoleLogLine { Text = line, ColorHex = color, IsWarningOrError = isErr || isWarn };

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_allLogEntries.Count >= 2000) _allLogEntries.RemoveAt(0);
            _allLogEntries.Add(entry);

            if (ChkLogErrorsOnly.IsChecked != true || entry.IsWarningOrError)
            {
                if (_visibleLogs.Count >= 2000) _visibleLogs.RemoveAt(0);
                _visibleLogs.Add(entry);
                if (_visibleLogs.Count > 0) LstConsoleLogs.ScrollIntoView(_visibleLogs[^1]);
            }
        }, DispatcherPriority.Background);
    }

    private void OnGameProcessExited(int exitCode, CrashDiagnosis? diagnosis)
    {
        Dispatcher.Invoke(() =>
        {
            BtnLaunchGame.IsEnabled = true;
            TxtLaunchBtnLabel.Text = "启动游戏";
            BtnKillGame.Visibility = Visibility.Collapsed;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            RefreshLocalVersions();

            if (exitCode != 0 && diagnosis != null)
            {
                _lastCrashDiagnosis = diagnosis;
                TxtCrashTitle.Text = diagnosis.Title;
                TxtCrashExplain.Text = diagnosis.Explanation;
                TxtCrashFix.Text = diagnosis.SuggestedFix;

                if (diagnosis.RecommendedJavaVersion.HasValue)
                {
                    BtnCrashQuickFix.Content = $"安装 Java {diagnosis.RecommendedJavaVersion.Value}";
                    BtnCrashQuickFix.Visibility = Visibility.Visible;
                }
                else if (diagnosis.SuggestMoreMemory)
                {
                    BtnCrashQuickFix.Content = "调高内存至 6144 MB";
                    BtnCrashQuickFix.Visibility = Visibility.Visible;
                }
                else BtnCrashQuickFix.Visibility = Visibility.Collapsed;

                PanelCrashBanner.Visibility = Visibility.Visible;
                BtnConsoleToggle.Visibility = Visibility.Visible;
                NavConsole.IsChecked = true;
            }
            else
            {
                BtnConsoleToggle.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void OnCrashQuickFixClick(object sender, RoutedEventArgs e)
    {
        if (_lastCrashDiagnosis?.RecommendedJavaVersion is int jv)
            _ = QueuePortableJavaInstallAsync(jv);
        else if (_lastCrashDiagnosis?.SuggestMoreMemory == true)
        {
            _config.AutoMemoryAllocation = false;
            _config.MaxMemoryMb = 6144;
            _storage.SaveConfig(_config);
            PopulateSettingsControls();
            UpdateMemoryTelemetry();
            ShowToast("已将最大内存调整为 6144 MB");
        }
    }

    private void OnLogFilterChanged(object sender, RoutedEventArgs e)
    {
        bool errOnly = ChkLogErrorsOnly.IsChecked == true;
        _visibleLogs.Clear();
        foreach (var item in _allLogEntries)
            if (!errOnly || item.IsWarningOrError) _visibleLogs.Add(item);
        if (_visibleLogs.Count > 0) LstConsoleLogs.ScrollIntoView(_visibleLogs[^1]);
    }

    private void OnCopyLogsClick(object sender, RoutedEventArgs e) { try { Clipboard.SetText(string.Join(Environment.NewLine, _launcher.GetRecentLogs())); ShowToast("已复制"); } catch { } }

    private void OnExportLogsClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "日志 (*.log)|*.log", FileName = $"AetherMC_{DateTime.Now:yyyyMMdd_HHmmss}.log" };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, string.Join(Environment.NewLine, _launcher.GetRecentLogs()), Encoding.UTF8);
            ShowToast("已导出日志");
        }
    }

    private void OnClearLogsClick(object sender, RoutedEventArgs e)
    {
        _launcher.ClearLogs();
        _allLogEntries.Clear();
        _visibleLogs.Clear();
        PanelCrashBanner.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Settings & Theme Switching

    private void OnSettingsTabChanged(object sender, RoutedEventArgs e)
    {
        if (SetPanelTheme == null) return;
        UIElement? active = null;
        void Show(UIElement el, bool on) { el.Visibility = on ? Visibility.Visible : Visibility.Collapsed; if (on) active = el; }
        Show(SetPanelTheme, SetTabTheme.IsChecked == true);
        Show(SetPanelJavaMem, SetTabJavaMem.IsChecked == true);
        Show(SetPanelDownload, SetTabDownload.IsChecked == true);
        Show(SetPanelGame, SetTabGame.IsChecked == true);
        Show(SetPanelAbout, SetTabAbout.IsChecked == true);
        if (SetTabDownload.IsChecked == true && !_isInitializing) SyncMcDirDisplayUi();
        if (active != null && IsLoaded) MotionHelper.AnimateSubPanelEnter(active);
    }

    private void OnSelectThemePresetChecked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if ((sender as FrameworkElement)?.Tag is string tag && Enum.TryParse<VisualThemePreset>(tag, out var preset))
        {
            _config.ThemePreset = preset;
            _config.AccentColorHex = VisualThemeEngine.GetPalette(preset).DefaultAccentHex;
            ApplyActiveVisualTheme();
            _storage.SaveConfig(_config);
            ShowToast($"已切换：{VisualThemeEngine.GetPalette(preset).DisplayName}");
        }
    }

    private void OnBgOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || ImgCustomBg == null) return;
        _config.BackgroundOpacity = e.NewValue;
        ImgCustomBg.Opacity = e.NewValue;
        _storage.SaveConfig(_config);
    }

    private Task<JavaRuntimeInfo?> QueuePortableJavaInstallAsync(int featureVersion)
    {
        var tcs = new TaskCompletionSource<JavaRuntimeInfo?>();
        _queue.Enqueue($"安装 Java {featureVersion}", async (progress, ct) =>
        {
            try
            {
                var installed = await _javaService.DownloadPortableJavaAsync(featureVersion, progress, ct);
                var rescanned = await _javaService.ScanInstalledJavasAsync(ct);
                Dispatcher.Invoke(() => { _javaRuntimes = rescanned; RefreshJavaUi(); ShowToast($"Java {installed.MajorVersion} 已就绪"); });
                tcs.TrySetResult(installed);
            }
            catch { tcs.TrySetResult(null); throw; }
        });
        ShowToast($"正在下载 Java {featureVersion}");
        return tcs.Task;
    }

    private void OnQuickInstallJava25Click(object sender, RoutedEventArgs e) => _ = QueuePortableJavaInstallAsync(25);
    private void OnQuickInstallJava21Click(object sender, RoutedEventArgs e) => _ = QueuePortableJavaInstallAsync(21);
    private void OnQuickInstallJava17Click(object sender, RoutedEventArgs e) => _ = QueuePortableJavaInstallAsync(17);
    private void OnQuickInstallJava8Click(object sender, RoutedEventArgs e) => _ = QueuePortableJavaInstallAsync(8);

    private void PopulateSettingsControls()
    {
        ChkAutoJava.IsChecked = _config.AutoSelectJava;
        ChkAutoMemory.IsChecked = _config.AutoMemoryAllocation;
        SldMaxMemory.Value = Math.Clamp(_config.MaxMemoryMb, 1024, 16384);
        TxtMaxMemoryVal.Text = $"{_config.MaxMemoryMb} MB";
        PanelManualMemory.Visibility = _config.AutoMemoryAllocation ? Visibility.Collapsed : Visibility.Visible;
        CmbJavaList.Visibility = _config.AutoSelectJava ? Visibility.Collapsed : Visibility.Visible;
        TxtAutoJavaSummary.Visibility = _config.AutoSelectJava ? Visibility.Visible : Visibility.Collapsed;
        SldBgOpacity.Value = Math.Clamp(_config.BackgroundOpacity < 0.3 ? 0.85 : _config.BackgroundOpacity, 0.15, 1.0);

        SelectComboByTag(CmbJvmPreset, _config.JvmPreset.ToString());
        TxtExtraJvmArgs.Text = _config.ExtraJvmArgs;
        SelectComboByTag(CmbMirrorMode, _config.MirrorMode.ToString());
        SldConcurrency.Value = Math.Clamp(_config.MaxDownloadConcurrency, 8, 128);
        TxtConcurrencyVal.Text = _config.MaxDownloadConcurrency.ToString();
        ChkChunkedDownload.IsChecked = _config.EnableChunkedDownload;

        SelectComboByTag(CmbIsolationMode, _config.IsolationMode.ToString());
        SelectComboByTag(CmbAfterLaunch, _config.AfterLaunch.ToString());
        TxtWinWidth.Text = _config.WindowWidth.ToString();
        TxtWinHeight.Text = _config.WindowHeight.ToString();
        ChkFullscreen.IsChecked = _config.Fullscreen;
        TxtCustomAzureId.Text = _config.CustomMicrosoftClientId;
        ChkAutoCheckUpdates.IsChecked = _config.AutoCheckUpdates;
        TxtAboutVersion.Text = $"v{UpdateService.CurrentVersion}";
        LstAboutChangelog.ItemsSource = _latestUpdateResult?.History is { Count: > 0 }
            ? _latestUpdateResult.History
            : UpdateService.BuiltInHistory;
        UpdateCacheSizeLabel();
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase)) { combo.SelectedItem = item; return; }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void RefreshJavaUi()
    {
        bool prev = _isInitializing;
        _isInitializing = true;

        CmbJavaList.ItemsSource = null;
        CmbJavaList.ItemsSource = _javaRuntimes;

        var selectedVer = GetSelectedVersion();
        int needed = selectedVer?.RequiredJavaVersion ?? 21;
        var matched = JavaService.SelectBestJavaForVersion(_javaRuntimes, needed);

        CmbJavaList.SelectedItem = !string.IsNullOrEmpty(_config.CustomJavaPath)
            ? (_javaRuntimes.FirstOrDefault(j => string.Equals(j.JavaExePath, _config.CustomJavaPath, StringComparison.OrdinalIgnoreCase)) ?? matched)
            : matched;

        TxtAutoJavaSummary.Text = matched != null
            ? $"当前自动选择：{matched.DisplayName}"
            : (_javaRuntimes.Count > 0 ? $"已检测到 {_javaRuntimes.Count} 个 Java（缺少推荐的 Java {needed}）" : "未检测到本机 Java，可在下方一键安装便携版");

        BtnJava25.Content = _javaRuntimes.Any(j => j.MajorVersion == 25) ? "✓ Java 25" : "Java 25";
        BtnJava21.Content = _javaRuntimes.Any(j => j.MajorVersion == 21) ? "✓ Java 21" : "Java 21";
        BtnJava17.Content = _javaRuntimes.Any(j => j.MajorVersion == 17) ? "✓ Java 17" : "Java 17";
        BtnJava8.Content = _javaRuntimes.Any(j => j.MajorVersion == 8) ? "✓ Java 8" : "Java 8";

        _isInitializing = prev;
    }

    private void OnAutoJavaToggle(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _config.AutoSelectJava = ChkAutoJava.IsChecked == true;
        CmbJavaList.Visibility = _config.AutoSelectJava ? Visibility.Collapsed : Visibility.Visible;
        TxtAutoJavaSummary.Visibility = _config.AutoSelectJava ? Visibility.Visible : Visibility.Collapsed;
        _storage.SaveConfig(_config);
    }

    private async void OnScanJavaClick(object sender, RoutedEventArgs e)
    {
        _javaRuntimes = await _javaService.ScanInstalledJavasAsync();
        RefreshJavaUi();
        ShowToast($"发现 {_javaRuntimes.Count} 个 Java");
    }

    private async void OnBrowseJavaClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Java (java.exe;javaw.exe)|java.exe;javaw.exe" };
        if (dlg.ShowDialog() == true)
        {
            var probePath = dlg.FileName.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(Path.GetDirectoryName(dlg.FileName)!, "java.exe") : dlg.FileName;
            var info = await _javaService.ProbeJavaExecutableAsync(File.Exists(probePath) ? probePath : dlg.FileName);
            if (info == null) { ShowToast("无效的 Java"); return; }
            info.SourceTag = "手动";
            _javaRuntimes.Insert(0, info);
            _config.CustomJavaPath = info.JavaExePath;
            _config.AutoSelectJava = false;
            ChkAutoJava.IsChecked = false;
            _storage.SaveConfig(_config);
            RefreshJavaUi();
        }
    }

    private void OnJavaSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (CmbJavaList.SelectedItem is JavaRuntimeInfo info) { _config.CustomJavaPath = info.JavaExePath; _storage.SaveConfig(_config); }
    }

    private void UpdateMirrorUi(List<MirrorPingResult> results)
    {
        TxtMirrorPingDetail.Text = string.Join(" · ", results.Select(r => r.DisplayText));
    }

    private async void OnTestMirrorsClick(object sender, RoutedEventArgs e)
    {
        BtnTestMirrors.IsEnabled = false;
        try { var res = await _mirror.MeasureMirrorsAsync(); UpdateMirrorUi(res); ShowToast("测速完成"); }
        finally { BtnTestMirrors.IsEnabled = true; }
    }

    private void OnAutoMemoryToggle(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _config.AutoMemoryAllocation = ChkAutoMemory.IsChecked == true;
        PanelManualMemory.Visibility = _config.AutoMemoryAllocation ? Visibility.Collapsed : Visibility.Visible;
        _storage.SaveConfig(_config);
        UpdateMemoryTelemetry();
    }

    private void OnMaxMemorySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtMaxMemoryVal == null) return;
        int val = (int)e.NewValue;
        TxtMaxMemoryVal.Text = $"{val} MB";
        if (_isInitializing) return;
        _config.MaxMemoryMb = val;
        _storage.SaveConfig(_config);
        UpdateMemoryTelemetry();
    }

    private void OnJvmPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || CmbJvmPreset.SelectedItem is not ComboBoxItem item) return;
        if (Enum.TryParse<JvmOptimizationPreset>(item.Tag?.ToString(), out var preset)) { _config.JvmPreset = preset; _storage.SaveConfig(_config); }
    }

    private void OnMirrorModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || CmbMirrorMode.SelectedItem is not ComboBoxItem item) return;
        if (Enum.TryParse<MirrorSourceMode>(item.Tag?.ToString(), out var mode))
        {
            _config.MirrorMode = mode;
            _mirror.ConfiguredMode = mode;
            _storage.SaveConfig(_config);
        }
    }

    private void OnConcurrencyChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtConcurrencyVal == null) return;
        int val = (int)e.NewValue;
        TxtConcurrencyVal.Text = val.ToString();
        if (_isInitializing) return;
        _config.MaxDownloadConcurrency = val;
        _storage.SaveConfig(_config);
    }

    private void OnIsolationModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || CmbIsolationMode.SelectedItem is not ComboBoxItem item) return;
        if (Enum.TryParse<VersionIsolationMode>(item.Tag?.ToString(), out var mode)) { _config.IsolationMode = mode; _storage.SaveConfig(_config); RefreshLocalVersions(); }
    }

    private void OnAfterLaunchChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || CmbAfterLaunch.SelectedItem is not ComboBoxItem item) return;
        if (Enum.TryParse<AfterLaunchAction>(item.Tag?.ToString(), out var act)) { _config.AfterLaunch = act; _storage.SaveConfig(_config); }
    }

    private void OnSettingsAutoSave(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _config.AutoSelectJava = ChkAutoJava.IsChecked == true;
        _config.EnableChunkedDownload = ChkChunkedDownload.IsChecked == true;
        _config.Fullscreen = ChkFullscreen.IsChecked == true;
        _config.AutoCheckUpdates = ChkAutoCheckUpdates.IsChecked == true;
        _storage.SaveConfig(_config);
    }

    private void OnSettingsTextLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _config.ExtraJvmArgs = TxtExtraJvmArgs.Text.Trim();
        _config.CustomMicrosoftClientId = TxtCustomAzureId.Text.Trim();
        if (int.TryParse(TxtWinWidth.Text.Trim(), out int w) && w >= 640) _config.WindowWidth = w;
        if (int.TryParse(TxtWinHeight.Text.Trim(), out int h) && h >= 480) _config.WindowHeight = h;
        _storage.SaveConfig(_config);
    }

    private void OnAccentColorClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string hex)
        {
            _config.AccentColorHex = hex;
            ApplyActiveVisualTheme();
            _storage.SaveConfig(_config);
        }
    }

    private void OnChooseBgImageClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "图片 (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp" };
        if (dlg.ShowDialog() == true) { _config.CustomBackgroundImagePath = dlg.FileName; _storage.SaveConfig(_config); ApplyThemeAndCustomWallpapers(); ShowToast("自定义壁纸已应用"); }
    }

    private void OnClearBgImageClick(object sender, RoutedEventArgs e)
    {
        _config.CustomBackgroundImagePath = null;
        _storage.SaveConfig(_config);
        ApplyThemeAndCustomWallpapers();
        OptimizationService.TrimLauncherMemory();
        ShowToast("已恢复主题壁纸");
    }

    private void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        _thumbnails.ClearMemoryCache();
        _storage.ClearCache();
        UpdateCacheSizeLabel();
        OptimizationService.TrimLauncherMemory();
        UpdateMemoryTelemetry();
        ShowToast("缓存已清理");
    }

    private static void OpenFolderInExplorer(string path) { try { Directory.CreateDirectory(path); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); } catch { } }

    #region In-App Update Check & Changelog

    private async Task CheckForUpdatesSilentlyAsync()
    {
        try
        {
            await Task.Delay(2200);
            var res = await _updater.CheckForUpdatesAsync();
            _latestUpdateResult = res;
            Dispatcher.Invoke(() => ApplyUpdateCheckResultToMainUi(res));
        }
        catch { }
    }

    private void ApplyUpdateCheckResultToMainUi(UpdateCheckResult res)
    {
        LstAboutChangelog.ItemsSource = res.History.Count > 0 ? res.History : UpdateService.BuiltInHistory;
        if (res.HasUpdate)
        {
            BtnTopUpdatePill.Content = $"新版本 v{res.LatestVersion}";
            BtnTopUpdatePill.Visibility = Visibility.Visible;
            BtnAboutApplyUpdate.Visibility = Visibility.Visible;
            BtnAboutCheckUpdate.Style = (Style)FindResource("SecondaryButton");
            TxtAboutUpdateStatus.Text = $"发现新版本 v{res.LatestVersion}（{res.PublishedAt}）· 点击「一键更新」通过国内镜像自动升级";
        }
        else
        {
            BtnTopUpdatePill.Visibility = Visibility.Collapsed;
            BtnAboutApplyUpdate.Visibility = Visibility.Collapsed;
            BtnAboutCheckUpdate.Style = (Style)FindResource("PrimaryButton");
            TxtAboutUpdateStatus.Text = $"当前已是最新版本 v{res.CurrentVersion}（检查源：{res.SourceTag}）";
        }
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        BtnAboutCheckUpdate.IsEnabled = false;
        TxtAboutUpdateStatus.Text = "正在通过国内镜像检查最新版本...";
        try
        {
            var res = await _updater.CheckForUpdatesAsync();
            _latestUpdateResult = res;
            ApplyUpdateCheckResultToMainUi(res);
            if (res.HasUpdate)
            {
                ShowToast($"发现新版本 v{res.LatestVersion}");
                OpenUpdateDialog(autoCheckIfNull: false);
            }
            else
            {
                ShowToast($"已是最新版本 v{res.CurrentVersion}");
            }
        }
        catch (Exception ex)
        {
            TxtAboutUpdateStatus.Text = $"检查更新失败：{ex.Message}";
            ShowToast("检查更新失败，请稍后重试");
        }
        finally
        {
            BtnAboutCheckUpdate.IsEnabled = true;
        }
    }

    private void OnOpenUpdateDialogClick(object sender, RoutedEventArgs e) => OpenUpdateDialog(autoCheckIfNull: true);

    private void OpenUpdateDialog(bool autoCheckIfNull)
    {
        var dlg = new UpdateDialog(_updater, _latestUpdateResult, autoCheckIfNull) { Owner = this };
        dlg.ShowDialog();
        if (dlg.UpdateAppliedAndRestarting)
        {
            Application.Current.Shutdown();
        }
    }

    private void OnOpenGitHubRepoClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(UpdateService.GitHubRepoUrl) { UseShellExecute = true }); } catch { }
    }

    #endregion

    #endregion
}
