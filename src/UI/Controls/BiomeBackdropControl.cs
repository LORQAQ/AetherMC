using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AetherMC.Models;

namespace AetherMC.UI.Controls;

/// <summary>
/// Delicate transparent atmospheric particle overlay (golden dusk fireflies, drifting sakura petals,
/// violet end stardust, or rising prismarine bubbles) designed to float gracefully over full-bleed
/// panoramic Minecraft shader artwork with zero GC allocations per frame and auto-pause when inactive.
/// </summary>
public class BiomeBackdropControl : FrameworkElement
{
    private struct Particle
    {
        public double X;
        public double Y;
        public double SpeedX;
        public double SpeedY;
        public double Radius;
        public double Phase;
    }

    private readonly Particle[] _particles = new Particle[26];
    private readonly DispatcherTimer _timer;
    private VisualThemePreset _theme = VisualThemePreset.ObsidianFrost;
    private Color _accentColor = (Color)ColorConverter.ConvertFromString("#10B981");
    private double _tick;
    private bool _isRunning;
    private SolidColorBrush[] _particleBins = Array.Empty<SolidColorBrush>();
    private SolidColorBrush[] _glowBins = Array.Empty<SolidColorBrush>();

    public BiomeBackdropControl()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;

        var rng = new Random(2026);
        for (int i = 0; i < _particles.Length; i++)
        {
            _particles[i] = new Particle
            {
                X = rng.NextDouble(),
                Y = rng.NextDouble(),
                SpeedX = (rng.NextDouble() - 0.35) * 0.0012,
                SpeedY = -(0.0006 + rng.NextDouble() * 0.0014),
                Radius = 1.3 + rng.NextDouble() * 2.2,
                Phase = rng.NextDouble() * Math.PI * 2
            };
        }

        RebuildBrushes();

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += OnFrameTick;

        IsVisibleChanged += (_, _) => UpdateTimerState();
        Loaded += (_, _) => UpdateTimerState();
        Unloaded += (_, _) => _timer.Stop();
    }

    public void ApplyTheme(VisualThemePreset preset, Color accent)
    {
        _theme = preset;
        _accentColor = accent;
        RebuildBrushes();
        InvalidateVisual();
    }

    public void SetActive(bool active)
    {
        _isRunning = active;
        UpdateTimerState();
    }

    private void UpdateTimerState()
    {
        if (_isRunning && IsVisible && IsLoaded)
            _timer.Start();
        else
            _timer.Stop();
    }

    private void RebuildBrushes()
    {
        Color coreColor = _theme switch
        {
            VisualThemePreset.SakuraDawn => Color.FromArgb(175, 255, 192, 214),
            VisualThemePreset.EnderTwilight => Color.FromArgb(185, 216, 180, 254),
            VisualThemePreset.OceanMonument => Color.FromArgb(155, 153, 246, 228),
            VisualThemePreset.MicaNative => Color.FromArgb(145, _accentColor.R, _accentColor.G, _accentColor.B),
            _ => Color.FromArgb(180, 253, 224, 150) // Warm golden dusk fireflies over Emerald Valley!
        };

        _particleBins = new SolidColorBrush[8];
        _glowBins = new SolidColorBrush[8];
        for (int i = 0; i < 8; i++)
        {
            double frac = 0.25 + (i / 7.0) * 0.75;
            var pb = new SolidColorBrush(Color.FromArgb((byte)(coreColor.A * frac), coreColor.R, coreColor.G, coreColor.B));
            pb.Freeze();
            _particleBins[i] = pb;

            var gb = new SolidColorBrush(Color.FromArgb((byte)(coreColor.A * frac * 0.28), coreColor.R, coreColor.G, coreColor.B));
            gb.Freeze();
            _glowBins[i] = gb;
        }
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        _tick += 0.055;
        bool fallDown = _theme == VisualThemePreset.SakuraDawn;
        for (int i = 0; i < _particles.Length; i++)
        {
            ref var p = ref _particles[i];
            p.X += p.SpeedX + Math.Sin(_tick + p.Phase) * 0.00055;
            p.Y += fallDown ? Math.Abs(p.SpeedY) * 1.05 : p.SpeedY;

            if (p.Y < -0.05) { p.Y = 1.05; p.X = (p.X + 0.37) % 1.0; }
            if (p.Y > 1.05) { p.Y = -0.05; p.X = (p.X + 0.29) % 1.0; }
            if (p.X < -0.05) p.X = 1.05;
            if (p.X > 1.05) p.X = -0.05;
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        bool isSakura = _theme == VisualThemePreset.SakuraDawn;
        bool isOcean = _theme == VisualThemePreset.OceanMonument;

        foreach (var p in _particles)
        {
            double twinkle = 0.5 + 0.5 * Math.Sin(_tick * 1.3 + p.Phase);
            int bin = Math.Clamp((int)(twinkle * 7.0), 0, 7);
            double px = p.X * w;
            double py = p.Y * h;

            if (isSakura)
            {
                dc.DrawEllipse(_particleBins[bin], null, new Point(px, py), p.Radius * 1.8, p.Radius * 0.95);
            }
            else if (isOcean)
            {
                dc.DrawEllipse(_glowBins[bin], null, new Point(px, py), p.Radius * 2.0, p.Radius * 2.0);
                dc.DrawEllipse(_particleBins[bin], null, new Point(px - p.Radius * 0.35, py - p.Radius * 0.35), p.Radius * 0.55, p.Radius * 0.55);
            }
            else
            {
                dc.DrawEllipse(_glowBins[bin], null, new Point(px, py), p.Radius * 3.0, p.Radius * 3.0);
                dc.DrawRectangle(_particleBins[bin], null, new Rect(px - p.Radius * 0.65, py - p.Radius * 0.65, p.Radius * 1.3, p.Radius * 1.3));
            }
        }
    }
}
