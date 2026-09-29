using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TaskbarExtension;

/// <summary>Anything on the strip that reacts like a taskbar button: pins and widgets.</summary>
internal abstract class TaskbarItem : Grid
{
    /// <summary>
    /// Nearly transparent, but non-zero alpha: a layered window lets clicks through fully transparent pixels,
    /// so this is what makes an item clickable without being visible.
    /// </summary>
    public static readonly Brush HitBrush = CreateHitBrush();

    private readonly Border _fill = new() { Opacity = 0, IsHitTestVisible = false, CornerRadius = new CornerRadius(3) };
    private bool _hover, _pressed;

    protected TaskbarItem()
    {
        Background = HitBrush;
        Children.Add(_fill);
    }

    protected Theme? Theme { get; private set; }
    protected Border Fill => _fill;

    public abstract string? TooltipText { get; }

    public double FillInset
    {
        set => _fill.Margin = new Thickness(value, 0, value, 0);
    }

    public virtual void SetTheme(Theme theme)
    {
        Theme = theme;
        _fill.Background = _pressed ? theme.PressedFill : theme.HoverFill;
    }

    public bool Hover
    {
        get => _hover;
        set
        {
            if (_hover == value)
                return;
            _hover = value;
            UpdateFill();
        }
    }

    public bool Pressed
    {
        get => _pressed;
        set
        {
            if (_pressed == value)
                return;
            _pressed = value;
            OnPressedChanged(value);
            UpdateFill();
        }
    }

    protected virtual void OnPressedChanged(bool pressed)
    {
    }

    private void UpdateFill()
    {
        if (Theme != null)
            _fill.Background = _pressed ? Theme.PressedFill : Theme.HoverFill;
        bool on = _hover || _pressed;
        _fill.BeginAnimation(OpacityProperty, Animate(on ? 1 : 0, on ? 80 : 160));
    }

    public static DoubleAnimation Animate(double to, double ms, IEasingFunction? ease = null) =>
        new(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease ?? new CubicEase { EasingMode = EasingMode.EaseOut } };

    private static Brush CreateHitBrush()
    {
        var brush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        brush.Freeze();
        return brush;
    }
}

internal sealed class PinButton : TaskbarItem
{
    private readonly Image _icon = new()
    {
        IsHitTestVisible = false,
        Stretch = Stretch.Fill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        RenderTransformOrigin = new Point(0.5, 0.5),
    };
    private readonly ScaleTransform _iconScale = new(1, 1);
    private readonly ScaleTransform _scale = new(1, 1);
    private bool _appResolved;
    private AppTarget? _app;
    private int _iconPx;

    public PinButton(PinItem item)
    {
        Item = item;
        DisplayName = ShellItems.GetDisplayName(item.Path);
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _scale;
        _icon.RenderTransform = _iconScale;
        RenderOptions.SetBitmapScalingMode(_icon, BitmapScalingMode.HighQuality);
        Children.Add(_icon);
    }

    public PinItem Item { get; }
    public string DisplayName { get; }
    public override string? TooltipText => DisplayName;

    /// <summary>The executable behind this pin, if any (for dropping documents onto it).</summary>
    public AppTarget? App
    {
        get
        {
            if (!_appResolved)
            {
                _app = Launcher.ResolveApp(Item.Path);
                _appResolved = true;
            }
            return _app;
        }
    }

    public void Configure(double width, double height, double fillInset, int iconPx, double scale)
    {
        Width = width;
        Height = height;
        FillInset = fillInset;
        _icon.Width = _icon.Height = iconPx / scale;
        if (iconPx != _iconPx)
        {
            _iconPx = iconPx;
            _icon.Source = ShellItems.GetIcon(Item.Path, iconPx);
        }
    }

    protected override void OnPressedChanged(bool pressed)
    {
        // Icon shrinks while held and springs back on release, like the Windows 11 taskbar.
        var animation = pressed
            ? Animate(0.86, 90)
            : Animate(1, 280, new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut });
        _iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        _iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    /// <summary>Brief flash, used when something that's already pinned is pinned again.</summary>
    public void Pulse()
    {
        var animation = new DoubleAnimationUsingKeyFrames();
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420))));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(Hover ? 1 : 0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(700))));
        Fill.BeginAnimation(OpacityProperty, animation);
    }

    public void AnimateIn()
    {
        Opacity = 0;
        BeginAnimation(OpacityProperty, Animate(1, 180));
        var grow = new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut } };
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    public void AnimateOut(Action completed)
    {
        IsHitTestVisible = false;
        var fade = Animate(0, 160);
        fade.Completed += (_, _) => completed();
        BeginAnimation(OpacityProperty, fade);
        var shrink = Animate(0.4, 160, new CubicEase { EasingMode = EasingMode.EaseIn });
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
    }
}

/// <summary>Taskbar-style tooltip: appears above the item after a short delay, instantly when moving between items.</summary>
internal sealed class HoverTip
{
    private const double GapDip = 8;
    private readonly Popup _popup;
    private readonly Border _border;
    private readonly TextBlock _text;
    private readonly DispatcherTimer _showTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _coolTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private FrameworkElement? _target;
    private bool _warm;

    public HoverTip()
    {
        _text = new TextBlock
        {
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
        };
        _border = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5, 8, 6),
            Child = _text,
        };
        _popup = new Popup
        {
            Child = _border,
            AllowsTransparency = true,
            Focusable = false,
            Placement = PlacementMode.Custom,
            PopupAnimation = PopupAnimation.Fade,
            CustomPopupPlacementCallback = Place,
        };
        _showTimer.Tick += (_, _) =>
        {
            _showTimer.Stop();
            Open();
        };
        _coolTimer.Tick += (_, _) =>
        {
            _coolTimer.Stop();
            _warm = false;
        };
    }

    public void Apply(Theme theme)
    {
        _border.Background = theme.TipBackground;
        _border.BorderBrush = theme.TipBorder;
        _text.Foreground = theme.TipText;
    }

    public void Hover(FrameworkElement? target, string? text)
    {
        if (target == _target)
            return;
        _target = target;
        _showTimer.Stop();
        _popup.IsOpen = false;
        if (target == null || string.IsNullOrEmpty(text))
        {
            _coolTimer.Start();
            return;
        }
        _coolTimer.Stop();
        _text.Text = text;
        if (_warm)
            Open();
        else
            _showTimer.Start();
    }

    /// <summary>Live-updates the text if <paramref name="target"/> is the item currently hovered.</summary>
    public void Refresh(FrameworkElement target, string? text)
    {
        if (target == _target && !string.IsNullOrEmpty(text))
            _text.Text = text;
    }

    public void Cancel()
    {
        _showTimer.Stop();
        _popup.IsOpen = false;
        _target = null;
    }

    private void Open()
    {
        if (_target == null)
            return;
        _popup.PlacementTarget = _target;
        _popup.IsOpen = true;
        _warm = true;
    }

    private CustomPopupPlacement[] Place(Size popup, Size target, Point offset)
    {
        // Sizes arrive in device pixels; derive the scale from the target so the gap stays 8 DIPs.
        double scale = _target is { ActualWidth: > 0 } t ? target.Width / t.ActualWidth : 1;
        return [new CustomPopupPlacement(new Point((target.Width - popup.Width) / 2, -popup.Height - GapDip * scale), PopupPrimaryAxis.Horizontal)];
    }
}
