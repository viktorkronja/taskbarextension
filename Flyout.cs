using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TaskbarExtension;

/// <summary>
/// The look shared by the hover card and the options: a borderless window with acrylic behind it (the blurred
/// desktop shows through), a light tint, a faint sheen and a brighter top edge so it reads as glass.
/// </summary>
internal static class Glass
{
    /// <summary>Call once the window has a handle: WPF clears to transparent so the acrylic shows through.</summary>
    public static void Prepare(IntPtr hwnd)
    {
        HwndSource.FromHwnd(hwnd)!.CompositionTarget.BackgroundColor = Colors.Transparent;
        Native.SetDwmAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, Native.DWMWCP_ROUND);
    }

    /// <summary>Tints the acrylic for the theme and styles <paramref name="host"/>, the window's root element.</summary>
    public static void Apply(IntPtr hwnd, Border host, Theme theme)
    {
        // Dark mode gives the DWM border its dark colour. If acrylic isn't available, use the tooltip colours.
        Native.SetDwmAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, theme.Light ? 0 : 1);
        if (!Native.EnableAcrylic(hwnd, theme.Light ? 0x60F3F3F3u : 0x50141414u))
        {
            host.Background = theme.TipBackground;
            return;
        }
        host.CornerRadius = new CornerRadius(8);
        host.BorderThickness = new Thickness(1);
        host.Background = Gradient(Color.FromArgb(theme.Light ? (byte)0x30 : (byte)0x16, 255, 255, 255), Color.FromArgb(0, 255, 255, 255));
        host.BorderBrush = Gradient(Color.FromArgb(theme.Light ? (byte)0x90 : (byte)0x38, 255, 255, 255), Color.FromArgb(theme.Light ? (byte)0x30 : (byte)0x0C, 255, 255, 255));
    }

    private static Brush Gradient(Color from, Color to)
    {
        var brush = new LinearGradientBrush(from, to, new Point(0, 0), new Point(0.6, 1));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// A widget's hover card: a borderless window with the system acrylic backdrop (the blurred desktop shows
/// through), popping up above the widget after a short delay. It stays open while the cursor moves onto it,
/// and clicking it does what clicking the widget does.
/// </summary>
internal sealed class HoverFlyout : Window
{
    private const double GapDip = 10;
    private const double SlideDip = 12;

    private readonly Border _host = new() { RenderTransform = new TranslateTransform() };
    private readonly DispatcherTimer _showTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly IntPtr _hwnd;
    private bool _above = true;

    public HoverFlyout()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent;
        UseLayoutRounding = true;
        Content = _host;

        _showTimer.Tick += (_, _) => Open();
        _hideTimer.Tick += (_, _) =>
        {
            // Mouse events between the two windows can arrive in either order; go by where the cursor really is.
            if (IsMouseOver || Target?.IsMouseOver == true)
                _hideTimer.Stop();
            else
                Dismiss();
        };
        MouseEnter += (_, _) => _hideTimer.Stop();
        MouseLeave += (_, _) =>
        {
            if (IsVisible)
                _hideTimer.Start();
        };
        MouseLeftButtonUp += (_, _) =>
        {
            if (Target is { } target)
            {
                Dismiss();
                Clicked?.Invoke(target);
            }
        };

        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        var exStyle = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, (IntPtr)(exStyle | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
        HwndSource.FromHwnd(_hwnd)!.AddHook(WndProc);
        Glass.Prepare(_hwnd);
    }

    public event Action<Widget>? Clicked;

    /// <summary>The widget the flyout is showing (or about to show) for.</summary>
    public Widget? Target { get; private set; }

    public void Apply(Theme theme)
    {
        Dismiss();
        Glass.Apply(_hwnd, _host, theme);
    }

    /// <summary>Follows the hovered item. <paramref name="content"/> is null for items that have no flyout.</summary>
    public void Hover(Widget? target, FrameworkElement? content)
    {
        if (target == null || content == null)
        {
            _showTimer.Stop();
            if (IsVisible)
                _hideTimer.Start();
            else
                Target = null;
            return;
        }

        _hideTimer.Stop();
        if (target == Target)
            return; // e.g. back from the flyout onto its widget
        Target = target;
        _host.Child = content;
        if (IsVisible)
            Place();
        else
            _showTimer.Start();
    }

    /// <summary>Replaces the content if the flyout belongs to <paramref name="target"/> (its data changed).</summary>
    public void Refresh(Widget target, Func<FrameworkElement?> content)
    {
        if (target != Target)
            return;
        if (content() is not { } element)
        {
            Dismiss();
            return;
        }
        _host.Child = element;
        if (IsVisible)
            Dispatcher.BeginInvoke(Place, DispatcherPriority.Loaded);
    }

    public void Dismiss()
    {
        _showTimer.Stop();
        _hideTimer.Stop();
        Target = null;
        if (IsVisible)
            Hide();
    }

    private void Open()
    {
        _showTimer.Stop();
        if (Target == null || PresentationSource.FromVisual(Target) == null)
            return;
        Place();
        Show();

        // Content eases in from the taskbar side, like the shell's own flyouts.
        var slide = new DoubleAnimation(_above ? SlideDip : -SlideDip, 0, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        _host.RenderTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        _host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
    }

    /// <summary>Centres the flyout over its widget, on the far side from the taskbar edge, within the work area.</summary>
    private void Place()
    {
        if (Target is not { } target || PresentationSource.FromVisual(target) == null)
            return;
        double scale = VisualTreeHelper.GetDpi(target).DpiScaleX;
        _host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        int width = (int)Math.Ceiling(_host.DesiredSize.Width * scale);
        int height = (int)Math.Ceiling(_host.DesiredSize.Height * scale);
        int gap = (int)Math.Round(GapDip * scale);

        var topLeft = target.PointToScreen(new Point(0, 0));
        var bottomRight = target.PointToScreen(new Point(target.ActualWidth, target.ActualHeight));
        var center = new POINT { X = (int)((topLeft.X + bottomRight.X) / 2), Y = (int)((topLeft.Y + bottomRight.Y) / 2) };
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        Native.GetMonitorInfo(Native.MonitorFromPoint(center, Native.MONITOR_DEFAULTTONEAREST), ref info);

        _above = center.Y > (info.rcMonitor.Top + info.rcMonitor.Bottom) / 2;
        int x = Math.Clamp(center.X - width / 2, info.rcWork.Left + gap, Math.Max(info.rcWork.Left + gap, info.rcWork.Right - width - gap));
        int y = _above ? (int)topLeft.Y - height - gap : (int)bottomRight.Y + gap;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, width, height, Native.SWP_NOACTIVATE);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE)
        {
            handled = true;
            return Native.MA_NOACTIVATE;
        }
        return IntPtr.Zero;
    }
}
