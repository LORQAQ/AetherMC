using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AetherMC.UI.Rendering;

namespace AetherMC.UI.Controls;

/// <summary>
/// Interactive 360-degree rotatable 3D Minecraft character viewport.
/// Renders at 1.5x supersampled resolution (315x444) for razor-smooth anti-aliased voxel silhouettes,
/// supports inertial drag rotation, double-click pose reset, gentle idle breathing, and hover-to-walk ready stride.
/// Reuses a single WriteableBitmap + Z-buffer for zero GC allocations per frame.
/// </summary>
public class Skin3DViewportControl : Border
{
    private const int RenderW = 315;
    private const int RenderH = 444;

    private readonly Image _image;
    private WriteableBitmap? _bitmap;
    private byte[]? _pixels;
    private float[]? _zBuffer;
    private readonly DispatcherTimer _animTimer;

    private const double DefaultYaw = -24.0;
    private const double DefaultPitch = 7.5;

    private Skin3DRenderer.SkinData _skin;
    private bool _slimAlex;
    private double _yaw = DefaultYaw;
    private double _pitch = DefaultPitch;
    private double _yawVelocity;
    private double _idlePhase = 0.4;
    private double _walkBlend = 0.0;
    private bool _excitedWalk;
    private bool _resettingPose;
    private bool _isDragging;
    private Point _lastMouse;
    private bool _windowActive = true;

    public bool EnableIdleSway { get; set; } = false;

    public Skin3DViewportControl()
    {
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        ToolTip = "拖动旋转角色 · 双击复位";

        _image = new Image
        {
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        Child = _image;

        _skin = Skin3DRenderer.LoadOrDefault(null, false);

        _animTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _animTimer.Tick += OnAnimTick;

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        LostMouseCapture += (_, _) => _isDragging = false;

        Loaded += (_, _) => { if (IsVisible) RenderFrame(); UpdateTimer(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) RenderFrame(); UpdateTimer(); };
        Unloaded += (_, _) => _animTimer.Stop();
    }

    public void SetSkin(byte[]? pngBytes, bool slimAlex)
    {
        _slimAlex = slimAlex;
        _skin = Skin3DRenderer.LoadOrDefault(pngBytes, slimAlex);
        RenderFrame();
    }

    public void SetExcitedWalk(bool walking)
    {
        _excitedWalk = walking;
        _animTimer.Interval = TimeSpan.FromMilliseconds(walking || _resettingPose ? 33 : 50);
        UpdateTimer();
    }

    public void SetWindowActive(bool active)
    {
        _windowActive = active;
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        bool shouldRun = _windowActive && IsVisible && IsLoaded &&
                         (EnableIdleSway || _excitedWalk || _walkBlend > 0.01 || _resettingPose || Math.Abs(_yawVelocity) > 0.05);
        if (shouldRun) _animTimer.Start();
        else _animTimer.Stop();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            // Normalize yaw into [-180, 180] relative to DefaultYaw for shortest smooth spring-back arc
            double delta = ((_yaw - DefaultYaw + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
            _yaw = DefaultYaw + delta;
            _yawVelocity = 0;
            _resettingPose = true;
            _animTimer.Interval = TimeSpan.FromMilliseconds(25);
            UpdateTimer();
            e.Handled = true;
            return;
        }
        _resettingPose = false;
        _isDragging = true;
        _yawVelocity = 0;
        _lastMouse = e.GetPosition(this);
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        var pos = e.GetPosition(this);
        double dx = pos.X - _lastMouse.X;
        double dy = pos.Y - _lastMouse.Y;
        _lastMouse = pos;

        _yaw += dx * 0.85;
        _pitch = Math.Clamp(_pitch + dy * 0.45, -26.0, 32.0);
        _yawVelocity = dx * 0.55;
        RenderFrame();
        UpdateTimer();
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();
        UpdateTimer();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        bool dirty = false;
        if (_resettingPose && !_isDragging)
        {
            double dy = DefaultYaw - _yaw;
            double dp = DefaultPitch - _pitch;
            if (Math.Abs(dy) < 0.25 && Math.Abs(dp) < 0.15)
            {
                _yaw = DefaultYaw;
                _pitch = DefaultPitch;
                _resettingPose = false;
                _animTimer.Interval = TimeSpan.FromMilliseconds(_excitedWalk ? 33 : 50);
            }
            else
            {
                _yaw += dy * 0.24;
                _pitch += dp * 0.24;
            }
            dirty = true;
        }
        else if (!_isDragging && Math.Abs(_yawVelocity) > 0.04)
        {
            _yaw += _yawVelocity;
            _yawVelocity *= 0.88;
            dirty = true;
        }

        double targetBlend = _excitedWalk ? 1.0 : 0.0;
        if (Math.Abs(_walkBlend - targetBlend) > 0.01)
        {
            _walkBlend += (targetBlend - _walkBlend) * 0.18;
            dirty = true;
        }
        else _walkBlend = targetBlend;

        if ((EnableIdleSway || _excitedWalk || _walkBlend > 0.01) && !_isDragging)
        {
            _idlePhase += _excitedWalk ? 0.24 : (_walkBlend > 0.01 ? 0.14 : 0.055);
            dirty = true;
        }

        if (dirty) RenderFrame();
        else UpdateTimer();
    }

    private void RenderFrame()
    {
        if (!IsVisible && !IsLoaded) return;
        _pixels ??= new byte[RenderW * RenderH * 4];
        _zBuffer ??= new float[RenderW * RenderH];
        if (_bitmap == null)
        {
            _bitmap = new WriteableBitmap(RenderW, RenderH, 96, 96, PixelFormats.Bgra32, null);
            _image.Source = _bitmap;
        }

        double swayYaw = EnableIdleSway && !_isDragging ? Math.Sin(_idlePhase * 0.42) * (4.5 - _walkBlend * 2.0) : 0;
        double strideAmp = 1.0 + _walkBlend * 2.8;
        double limbPhase = (EnableIdleSway || _walkBlend > 0.005) ? _idlePhase : 0.35;

        Skin3DRenderer.RenderFullBody3DIntoBuffer(
            _skin, _slimAlex,
            _yaw + swayYaw, _pitch, limbPhase,
            _pixels, _zBuffer, RenderW, RenderH, strideAmp);

        _bitmap.WritePixels(new Int32Rect(0, 0, RenderW, RenderH), _pixels, RenderW * 4, 0);
    }
}
