using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AetherMC.UI.Motion;

/// <summary>
/// Lightweight GPU-composited UI animation helpers (TranslateTransform + Opacity only).
/// Keeps CPU/RAM minimal while delivering silky 60-144Hz transitions.
/// </summary>
public static class MotionHelper
{
    private static readonly CubicEase CubicOut = CreateCubicOut();
    private static readonly CubicEase CubicIn = CreateCubicIn();
    private static readonly QuinticEase QuintOut = CreateQuintOut();

    private static CubicEase CreateCubicOut() { var e = new CubicEase { EasingMode = EasingMode.EaseOut }; e.Freeze(); return e; }
    private static CubicEase CreateCubicIn() { var e = new CubicEase { EasingMode = EasingMode.EaseIn }; e.Freeze(); return e; }
    private static QuinticEase CreateQuintOut() { var e = new QuinticEase { EasingMode = EasingMode.EaseOut }; e.Freeze(); return e; }

    public static void AnimatePageEnter(UIElement element)
    {
        var transform = EnsureTranslateTransform(element);
        element.Opacity = 0;
        transform.Y = 12;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = CubicOut };
        var slide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = QuintOut };

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    public static void AnimateSubPanelEnter(UIElement element)
    {
        var transform = EnsureTranslateTransform(element);
        element.Opacity = 0;
        transform.Y = 7;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = CubicOut };
        var slide = new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(190)) { EasingFunction = CubicOut };

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    public static void AnimateFadeIn(UIElement element, int durationMs = 180)
    {
        element.Opacity = 0;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = CubicOut };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public static void AnimateToastIn(UIElement toast)
    {
        toast.Visibility = Visibility.Visible;
        var transform = EnsureTranslateTransform(toast);
        transform.X = 0;
        transform.Y = -14;
        toast.Opacity = 0;

        var slide = new DoubleAnimation(-14, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = QuintOut };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = CubicOut };

        transform.BeginAnimation(TranslateTransform.YProperty, slide);
        toast.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public static void AnimateToastOut(UIElement toast)
    {
        if (toast.Visibility != Visibility.Visible) return;
        var transform = EnsureTranslateTransform(toast);

        var slide = new DoubleAnimation(0, -10, TimeSpan.FromMilliseconds(170)) { EasingFunction = CubicIn };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = CubicIn };
        fade.Completed += (_, _) =>
        {
            if (toast.Opacity <= 0.05)
                toast.Visibility = Visibility.Collapsed;
        };

        transform.BeginAnimation(TranslateTransform.YProperty, slide);
        toast.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public static void AnimateDrawerOpen(UIElement drawer)
    {
        drawer.Visibility = Visibility.Visible;
        var transform = EnsureTranslateTransform(drawer);
        transform.X = 340;
        drawer.Opacity = 0;

        var slide = new DoubleAnimation(340, 0, TimeSpan.FromMilliseconds(250)) { EasingFunction = QuintOut };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = CubicOut };

        transform.BeginAnimation(TranslateTransform.XProperty, slide);
        drawer.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public static void AnimateDrawerClose(UIElement drawer)
    {
        if (drawer.Visibility != Visibility.Visible) return;
        var transform = EnsureTranslateTransform(drawer);

        var slide = new DoubleAnimation(0, 340, TimeSpan.FromMilliseconds(200)) { EasingFunction = CubicIn };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = CubicIn };
        fade.Completed += (_, _) =>
        {
            if (drawer.Opacity <= 0.05)
                drawer.Visibility = Visibility.Collapsed;
        };

        transform.BeginAnimation(TranslateTransform.XProperty, slide);
        drawer.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public static void AnimateProgress(ProgressBar bar, double targetValue)
    {
        var clamped = Math.Clamp(targetValue, bar.Minimum, bar.Maximum);
        var anim = new DoubleAnimation(clamped, TimeSpan.FromMilliseconds(180)) { EasingFunction = CubicOut };
        bar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, anim);
    }

    public static void AnimateTopCapsulePill(FrameworkElement pill, double targetX, double targetWidth, bool visible, bool instant = false)
    {
        var transform = EnsureTranslateTransform(pill);
        var dur = TimeSpan.FromMilliseconds(instant ? 0 : 280);
        if (instant)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            pill.BeginAnimation(FrameworkElement.WidthProperty, null);
            pill.BeginAnimation(UIElement.OpacityProperty, null);
            transform.X = targetX;
            pill.Width = targetWidth;
            pill.Opacity = visible ? 1.0 : 0.0;
            return;
        }

        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetX, dur) { EasingFunction = QuintOut });
        pill.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(targetWidth, dur) { EasingFunction = QuintOut });
        pill.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(visible ? 1.0 : 0.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = CubicOut });
    }

    private static TranslateTransform EnsureTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform tt && !tt.IsFrozen)
            return tt;
        var created = new TranslateTransform();
        element.RenderTransform = created;
        return created;
    }
}
