using System.Windows;
using System.Windows.Media;
using AetherMC.Models;
using AetherMC.Native;

namespace AetherMC.Services;

public record ThemePaletteDefinition(
    VisualThemePreset Preset,
    string DisplayName,
    string Subtitle,
    bool IsDark,
    bool UseMica,
    string DefaultAccentHex,
    string? WallpaperResourcePath,
    string BgWindow,
    string BgSidebar,
    string BgCard,
    string BgCardElevated,
    string BgGlassDock,
    string BgGlassSubpage,
    string BgTopNavCapsule,
    string BgInput,
    string BgButtonSecondary,
    string BgButtonSecondaryHover,
    string BgListItemHover,
    string BgDrawer,
    string BorderSubtle,
    string BorderLit,
    string GlassBorder,
    string TextPrimary,
    string TextSecondary,
    string TextMuted,
    string ScrollThumb,
    string ConsoleBg);

public static class VisualThemeEngine
{
    public static readonly IReadOnlyList<ThemePaletteDefinition> Themes = new[]
    {
        new ThemePaletteDefinition(
            VisualThemePreset.ObsidianFrost, "翡翠幽谷", "暮色松林 · 深色毛玻璃", IsDark: true, UseMica: false,
            DefaultAccentHex: "#10B981", WallpaperResourcePath: "src/Assets/Wallpapers/emerald_valley.jpg",
            BgWindow: "#0E1214", BgSidebar: "#CC12161A",
            BgCard: "#CC14191F", BgCardElevated: "#B81D242C",
            BgGlassDock: "#CC11161A", BgGlassSubpage: "#DC101419", BgTopNavCapsule: "#BA11161B",
            BgInput: "#B80F1317", BgButtonSecondary: "#22FFFFFF", BgButtonSecondaryHover: "#33FFFFFF",
            BgListItemHover: "#18FFFFFF", BgDrawer: "#EE12161C",
            BorderSubtle: "#1CFFFFFF", BorderLit: "#34FFFFFF", GlassBorder: "#2AFFFFFF",
            TextPrimary: "#F5F7FA", TextSecondary: "#B4BDC8", TextMuted: "#7E8997",
            ScrollThumb: "#3DFFFFFF", ConsoleBg: "#E60B0E12"),

        new ThemePaletteDefinition(
            VisualThemePreset.SakuraDawn, "绯樱庭院", "晨光浅色 · 透亮磨砂", IsDark: false, UseMica: false,
            DefaultAccentHex: "#E11D48", WallpaperResourcePath: "src/Assets/Wallpapers/sakura_pavilion.jpg",
            BgWindow: "#F7F3F5", BgSidebar: "#DDFDF9FB",
            BgCard: "#DEFFFFFF", BgCardElevated: "#CCFFFFFF",
            BgGlassDock: "#D9FFFFFF", BgGlassSubpage: "#E2F9F6F8", BgTopNavCapsule: "#D4FFFFFF",
            BgInput: "#E8FFFFFF", BgButtonSecondary: "#14000000", BgButtonSecondaryHover: "#22000000",
            BgListItemHover: "#10000000", BgDrawer: "#F2FFFFFF",
            BorderSubtle: "#18000000", BorderLit: "#30000000", GlassBorder: "#C8FFFFFF",
            TextPrimary: "#18181B", TextSecondary: "#52525B", TextMuted: "#7A7E8C",
            ScrollThumb: "#38000000", ConsoleBg: "#F016181F"),

        new ThemePaletteDefinition(
            VisualThemePreset.EnderTwilight, "末地星穹", "紫晶星云 · 深邃暗夜", IsDark: true, UseMica: false,
            DefaultAccentHex: "#A855F7", WallpaperResourcePath: "src/Assets/Wallpapers/ender_citadel.jpg",
            BgWindow: "#0E0B16", BgSidebar: "#CC140F22",
            BgCard: "#CC171226", BgCardElevated: "#B8221B36",
            BgGlassDock: "#CC130E20", BgGlassSubpage: "#DC110D1C", BgTopNavCapsule: "#BA130E22",
            BgInput: "#B8100C1C", BgButtonSecondary: "#22FFFFFF", BgButtonSecondaryHover: "#33FFFFFF",
            BgListItemHover: "#18FFFFFF", BgDrawer: "#EE130F21",
            BorderSubtle: "#1EFFFFFF", BorderLit: "#38FFFFFF", GlassBorder: "#2CFFFFFF",
            TextPrimary: "#F5F3FF", TextSecondary: "#BDB4D6", TextMuted: "#867CA3",
            ScrollThumb: "#3DFFFFFF", ConsoleBg: "#E60A0812"),

        new ThemePaletteDefinition(
            VisualThemePreset.OceanMonument, "深海神殿", "棱晶光柱 · 静谧碧蓝", IsDark: true, UseMica: false,
            DefaultAccentHex: "#14B8A6", WallpaperResourcePath: "src/Assets/Wallpapers/ocean_prism.jpg",
            BgWindow: "#091318", BgSidebar: "#CC0D1A21",
            BgCard: "#CC102028", BgCardElevated: "#B8182F3A",
            BgGlassDock: "#CC0C1920", BgGlassSubpage: "#DC0A161D", BgTopNavCapsule: "#BA0C1921",
            BgInput: "#B80A141A", BgButtonSecondary: "#22FFFFFF", BgButtonSecondaryHover: "#33FFFFFF",
            BgListItemHover: "#18FFFFFF", BgDrawer: "#EE0C1820",
            BorderSubtle: "#1EFFFFFF", BorderLit: "#36FFFFFF", GlassBorder: "#2AFFFFFF",
            TextPrimary: "#F0FDFA", TextSecondary: "#A2C2CB", TextMuted: "#6F919C",
            ScrollThumb: "#3DFFFFFF", ConsoleBg: "#E6070F14"),

        new ThemePaletteDefinition(
            VisualThemePreset.MicaNative, "Win11 云母", "原生云母 · 极简通透", IsDark: true, UseMica: true,
            DefaultAccentHex: "#38BDF8", WallpaperResourcePath: null,
            BgWindow: "#CC14161B", BgSidebar: "#B8171920",
            BgCard: "#CC1C1F27", BgCardElevated: "#D6242832",
            BgGlassDock: "#D41A1D25", BgGlassSubpage: "#C814161C", BgTopNavCapsule: "#CC1B1E27",
            BgInput: "#CC13151B", BgButtonSecondary: "#22FFFFFF", BgButtonSecondaryHover: "#33FFFFFF",
            BgListItemHover: "#18FFFFFF", BgDrawer: "#EE16181F",
            BorderSubtle: "#1EFFFFFF", BorderLit: "#36FFFFFF", GlassBorder: "#2AFFFFFF",
            TextPrimary: "#F4F5F7", TextSecondary: "#A8B0BE", TextMuted: "#767F8F",
            ScrollThumb: "#3DFFFFFF", ConsoleBg: "#E60D0F14")
    };

    public static ThemePaletteDefinition CurrentPalette { get; private set; } = Themes[0];

    public static ThemePaletteDefinition GetPalette(VisualThemePreset preset) =>
        Themes.FirstOrDefault(t => t.Preset == preset) ?? Themes[0];

    public static Color ApplyTheme(VisualThemePreset preset, string? accentOverrideHex, Window? targetWindow = null)
    {
        var p = GetPalette(preset);
        CurrentPalette = p;
        var res = Application.Current.Resources;

        static SolidColorBrush FrozenBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        res["BgWindowBrush"] = FrozenBrush(p.BgWindow);
        res["BgSidebarBrush"] = FrozenBrush(p.BgSidebar);
        res["BgCardBrush"] = FrozenBrush(p.BgCard);
        res["BgCardElevatedBrush"] = FrozenBrush(p.BgCardElevated);
        res["BgGlassDockBrush"] = FrozenBrush(p.BgGlassDock);
        res["BgGlassSubpageBrush"] = FrozenBrush(p.BgGlassSubpage);
        res["TopNavCapsuleBrush"] = FrozenBrush(p.BgTopNavCapsule);
        res["BgInputBrush"] = FrozenBrush(p.BgInput);
        res["ButtonSecondaryBgBrush"] = FrozenBrush(p.BgButtonSecondary);
        res["ButtonSecondaryHoverBrush"] = FrozenBrush(p.BgButtonSecondaryHover);
        res["ListItemBgBrush"] = Brushes.Transparent;
        res["ListItemHoverBrush"] = FrozenBrush(p.BgListItemHover);
        res["BgDrawerBrush"] = FrozenBrush(p.BgDrawer);
        res["BorderSubtleBrush"] = FrozenBrush(p.BorderSubtle);
        res["BorderLitBrush"] = FrozenBrush(p.BorderLit);
        res["GlassBorderBrush"] = FrozenBrush(p.GlassBorder);
        res["TextPrimaryBrush"] = FrozenBrush(p.TextPrimary);
        res["TextSecondaryBrush"] = FrozenBrush(p.TextSecondary);
        res["TextMutedBrush"] = FrozenBrush(p.TextMuted);
        res["ScrollThumbBrush"] = FrozenBrush(p.ScrollThumb);
        res["ConsoleBgBrush"] = FrozenBrush(p.ConsoleBg);

        // Specular top-lit glass hairline
        var hairline = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(p.GlassBorder),
            (Color)ColorConverter.ConvertFromString(p.BorderSubtle),
            90);
        hairline.Freeze();
        res["CardHairlineBrush"] = hairline;

        // Soft feathered scrims for effortless Home hero legibility over full-bleed artwork
        var scrimColor = p.IsDark ? Color.FromRgb(10, 14, 18) : Color.FromRgb(255, 250, 252);
        var topScrim = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(p.IsDark ? (byte)165 : (byte)175, scrimColor.R, scrimColor.G, scrimColor.B), 0),
                new(Color.FromArgb(0, scrimColor.R, scrimColor.G, scrimColor.B), 1)
            }
        };
        topScrim.Freeze();
        res["HeroTopScrimBrush"] = topScrim;

        var bottomScrim = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(0, scrimColor.R, scrimColor.G, scrimColor.B), 0),
                new(Color.FromArgb(p.IsDark ? (byte)185 : (byte)185, scrimColor.R, scrimColor.G, scrimColor.B), 1)
            }
        };
        bottomScrim.Freeze();
        res["HeroBottomScrimBrush"] = bottomScrim;

        // Apply Accent Color
        string accentHex = string.IsNullOrWhiteSpace(accentOverrideHex) ? p.DefaultAccentHex : accentOverrideHex;
        Color accentColor;
        try { accentColor = (Color)ColorConverter.ConvertFromString(accentHex); }
        catch { accentColor = (Color)ColorConverter.ConvertFromString(p.DefaultAccentHex); }

        var darker = Color.FromRgb(
            (byte)Math.Max(0, accentColor.R - 26),
            (byte)Math.Max(0, accentColor.G - 22),
            (byte)Math.Max(0, accentColor.B - 14));
        var lighter = Color.FromRgb(
            (byte)Math.Min(255, accentColor.R + 24),
            (byte)Math.Min(255, accentColor.G + 24),
            (byte)Math.Min(255, accentColor.B + 22));

        var accentBrush = new SolidColorBrush(accentColor); accentBrush.Freeze();
        var accentHover = new SolidColorBrush(darker); accentHover.Freeze();
        var accentSoft = new SolidColorBrush(Color.FromArgb(p.IsDark ? (byte)42 : (byte)30, accentColor.R, accentColor.G, accentColor.B)); accentSoft.Freeze();
        var listSelected = new SolidColorBrush(Color.FromArgb(p.IsDark ? (byte)36 : (byte)26, accentColor.R, accentColor.G, accentColor.B)); listSelected.Freeze();

        var grad = new LinearGradientBrush(lighter, darker, 45); grad.Freeze();
        var gradHover = new LinearGradientBrush(
            Color.FromRgb((byte)Math.Min(255, accentColor.R + 36), (byte)Math.Min(255, accentColor.G + 32), (byte)Math.Min(255, accentColor.B + 28)),
            accentColor, 45);
        gradHover.Freeze();

        res["AccentColor"] = accentColor;
        res["AccentBrush"] = accentBrush;
        res["AccentHoverBrush"] = accentHover;
        res["AccentSoftBrush"] = accentSoft;
        res["ListItemSelectedBrush"] = listSelected;
        res["AccentGradientBrush"] = grad;
        res["AccentGradientHoverBrush"] = gradHover;

        if (targetWindow != null)
            DwmHelper.ApplyModernWindowStyle(targetWindow, p.IsDark, p.UseMica);

        return accentColor;
    }
}
