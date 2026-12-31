using System.IO;
using System.Windows;
using AetherMC.Native;
using AetherMC.Services;
using AetherMC.UI.Motion;
using Microsoft.Win32;

namespace AetherMC.UI.Windows;

public partial class ImportPackageWindow : Window
{
    private readonly PackageImportService _importService;

    public PackageInspectionResult? Inspection { get; private set; }
    public string CustomInstanceName => TxtTargetName.Text.Trim();
    public string? SelectedBundleVersion => CmbBundleVersions.SelectedItem as string;
    public bool ForceIsolation => ChkForceIsolation.IsChecked == true;
    public bool AutoCompleteFiles => ChkAutoComplete.IsChecked == true;

    public ImportPackageWindow(PackageImportService importService, string? initialPath = null)
    {
        InitializeComponent();
        _importService = importService;
        Loaded += (_, _) =>
        {
            DwmHelper.ApplyModernWindowStyle(this, VisualThemeEngine.CurrentPalette.IsDark);
            MotionHelper.AnimateFadeIn(RootGrid, 150);
            if (!string.IsNullOrWhiteSpace(initialPath))
                InspectPath(initialPath);
        };
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] items &&
            items.Length > 0)
        {
            InspectPath(items[0]);
        }
    }

    private void OnPickArchiveClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择整合包或版本压缩包",
            Filter = "整合包/压缩包 (*.mrpack;*.zip)|*.mrpack;*.zip|Modrinth (*.mrpack)|*.mrpack|ZIP (*.zip)|*.zip"
        };
        if (dlg.ShowDialog() == true)
            InspectPath(dlg.FileName);
    }

    private void OnPickFolderClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择本地版本目录" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            InspectPath(dlg.FolderName);
    }

    private void InspectPath(string path)
    {
        TxtSourcePath.Text = path;
        try
        {
            Inspection = Directory.Exists(path)
                ? _importService.InspectDirectory(path)
                : _importService.InspectArchive(path);

            TxtFormatBadge.Text = Inspection.KindDisplayName;
            if (Inspection.Kind == ImportPackageKind.Unknown)
            {
                TxtPreviewSummary.Text = "无法识别为有效的整合包或版本";
                TxtPreviewDesc.Text = Inspection.Description ?? "";
                PanelVersionPicker.Visibility = Visibility.Collapsed;
                BtnStartImport.IsEnabled = false;
                return;
            }

            TxtPreviewSummary.Text = Inspection.SummaryLine;
            TxtPreviewDesc.Text = Inspection.Description ?? "";
            TxtTargetName.Text = Inspection.SuggestedName;

            if (Inspection.DiscoveredVersions.Count > 1)
            {
                CmbBundleVersions.ItemsSource = Inspection.DiscoveredVersions;
                CmbBundleVersions.SelectedIndex = 0;
                PanelVersionPicker.Visibility = Visibility.Visible;
            }
            else
            {
                CmbBundleVersions.ItemsSource = Inspection.DiscoveredVersions;
                if (Inspection.DiscoveredVersions.Count == 1)
                    CmbBundleVersions.SelectedIndex = 0;
                PanelVersionPicker.Visibility = Visibility.Collapsed;
            }

            bool isBundleOrDir = Inspection.Kind == ImportPackageKind.MinecraftBundleArchive ||
                                 Inspection.Kind == ImportPackageKind.LocalVersionDirectory;
            ChkAutoComplete.Visibility = isBundleOrDir ? Visibility.Visible : Visibility.Collapsed;
            BtnStartImport.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Inspection = null;
            TxtFormatBadge.Text = "解析失败";
            TxtPreviewSummary.Text = ex.Message;
            TxtPreviewDesc.Text = "";
            PanelVersionPicker.Visibility = Visibility.Collapsed;
            BtnStartImport.IsEnabled = false;
        }
    }

    private void OnBundleVersionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CmbBundleVersions.SelectedItem is string ver)
            TxtTargetName.Text = GameInstallerService.SanitizeFolderName(ver);
    }

    private void OnStartImportClick(object sender, RoutedEventArgs e)
    {
        if (Inspection == null || Inspection.Kind == ImportPackageKind.Unknown) return;
        if (string.IsNullOrWhiteSpace(TxtTargetName.Text))
        {
            MessageBox.Show("请输入版本名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
        Close();
    }
}
