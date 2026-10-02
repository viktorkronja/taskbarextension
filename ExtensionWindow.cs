using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TaskbarExtension;

/// <summary>
/// A transparent, topmost strip laid over the whole taskbar; only the items are drawn, and clicks anywhere else go
/// through to the taskbar. Items dock in runs: leftwards from Start, leftwards from the notification area ("Show
/// hidden icons"), or rightwards from the taskbar's left end. Pins and widgets sharing a run can be dragged into
/// any order, and with "show on hover" the pins (and anything beyond them) slide out from their anchor button.
/// </summary>
internal sealed class ExtensionWindow : Window
{
    private const int IconDip = 24;
    private const double FillInsetDip = 2;
    private const double WidgetGapDip = 2;
    // Pins sliding out of their anchor (each a little after the one before) and back in. The fade outlasts the
    // slide so it reads: items come out faint and solidify after landing, and dissolve all the way back in.
    private const double GrowMs = 200, GrowStaggerMs = 20, FadeInMs = 400;
    private const double ShrinkMs = 160, FadeOutMs = 200;
    private const string UnpinText = "Unpin from taskbar extension";

    /// <summary>Where a run of items is docked. Start and Tray runs grow leftwards; the left-end run grows rightwards.</summary>
    private enum Anchor
    {
        Start,
        Tray,
        TaskbarLeft,
    }

    private readonly Canvas _canvas = new() { ClipToBounds = true, AllowDrop = true };
    private readonly Border _emptySlot = new() { Background = TaskbarItem.HitBrush };
    private readonly List<PinButton> _buttons = new();
    private readonly List<Widget> _widgets = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly TaskbarTracker _tracker = new();
    private readonly HoverTip _tip = new();
    private readonly HoverFlyout _flyout = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly uint _taskbarCreatedMessage = Native.RegisterWindowMessage("TaskbarCreated");

    private IntPtr _hwnd;
    private Theme _theme = Theme.Load();
    private RECT _rect;
    private bool _shown;
    private double _scale = 1, _slot = 48, _height = 40, _width;
    // Taskbar landmarks, in DIPs from the strip's left edge: Start's left edge, the right end of Start and the
    // app buttons, and the notification area's left edge.
    private double _startX, _groupRightX, _trayX;
    // How far the Start run may grow before running into the left-end run.
    private double _startLimit;
    private int _slotPx, _heightPx, _iconPx;
    private LocationDialog? _locationDialog;

    // "Show on hover": the grow path is the pins' run from its first pin outwards. While it's tucked away its
    // items are in _concealed; _growLeftX is its left edge when out (NaN when there's nothing to tuck away).
    private readonly DispatcherTimer _revealTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _concealTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly HashSet<TaskbarItem> _growing = new();
    private readonly HashSet<TaskbarItem> _concealed = new();
    private double _growLeftX = double.NaN;
    private bool _revealed;
    private bool _menuOpen;
    private long _holdRevealUntil;

    private TaskbarItem? _hover, _pressed;
    private PinButton? _dropTarget;
    private MouseButton _pressedButton;
    private Point _downPos;
    private bool _dragging;
    private double _dragOffset;
    // While dragging, the run being rearranged (nearest the anchor first); saved when the drag ends.
    private List<TaskbarItem>? _dragSequence;
    private Anchor _dragAnchor;

    public ExtensionWindow()
    {
        Title = "Taskbar Extension";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        Content = _canvas;

        _canvas.Children.Add(_emptySlot);
        _canvas.MouseDown += OnMouseDown;
        _canvas.MouseMove += OnMouseMove;
        _canvas.MouseUp += OnMouseUp;
        _canvas.MouseLeave += (_, _) =>
        {
            if (_pressed == null)
                SetHover(null);
        };
        _canvas.LostMouseCapture += (_, _) => EndPress();
        _canvas.DragEnter += OnDragOver;
        _canvas.DragOver += OnDragOver;
        _canvas.DragLeave += (_, _) => SetDropTarget(null);
        _canvas.Drop += OnDrop;
        _revealTimer.Tick += (_, _) => PollReveal();
        _concealTimer.Tick += (_, _) => SetRevealed(false);
    }

    public void Start()
    {
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        var exStyle = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, (IntPtr)(exStyle | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
        HwndSource.FromHwnd(_hwnd)!.AddHook(WndProc);

        _flyout.Clicked += widget =>
        {
            Native.AllowSetForegroundWindow(-1);
            widget.Activate();
        };
        ApplyTheme();
        foreach (var item in PinStore.Load())
            AddButton(item, _buttons.Count, animate: false);
        Save(); // refreshes pinned.txt for the Explorer menu handler
        UpdateWidgets();

        _tracker.Changed += Reposition;
        _tracker.ForegroundChanged += () =>
        {
            Reposition();
            EnsureOnTop();
            // The taskbar may re-order itself just after activation; check again once things settle.
            Dispatcher.BeginInvoke(EnsureOnTop, DispatcherPriority.Background);
        };
        _tracker.Attach();
        Reposition();

        _timer.Tick += (_, _) =>
        {
            _tracker.Update();
            Reposition();
            EnsureOnTop();
        };
        _timer.Start();
        _revealTimer.Start();
    }

    // ───────────────────────────── Commands ─────────────────────────────

    public void HandleMessage(string message)
    {
        foreach (var line in message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int tab = line.IndexOf('\t');
            var verb = tab < 0 ? line : line[..tab];
            var arg = tab < 0 ? "" : line[(tab + 1)..];
            switch (verb)
            {
                case "pin":
                    PinAt(arg, 0);
                    break;
                case "unpin":
                    if (Find(Normalize(arg)) is { } button)
                        Unpin(button);
                    break;
                case "exit":
                    Exit();
                    break;
            }
        }
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch
        {
            return path;
        }
    }

    private PinButton? Find(string path) => _buttons.FirstOrDefault(b =>
        b.Item.Source.Equals(path, StringComparison.OrdinalIgnoreCase) || b.Item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Pins <paramref name="path"/> at a visual index (0 = leftmost pin). Returns the index after it.</summary>
    private int PinAt(string path, int index)
    {
        path = Normalize(path);
        if (Find(path) is { } existing)
        {
            existing.Pulse();
            return index;
        }
        var item = PinStore.Create(path);
        if (item == null)
            return index;
        index = Math.Clamp(index, 0, _buttons.Count);
        AddButton(item, index, animate: _shown);
        Save();
        if (_settings.PinsOnHover)
        {
            // Show where it landed for a moment, even if the pins are tucked away.
            _holdRevealUntil = Environment.TickCount64 + 1500;
            SetRevealed(true);
        }
        return index + 1;
    }

    private void AddButton(PinItem item, int index, bool animate)
    {
        var button = new PinButton(item);
        button.SetTheme(_theme);
        if (_iconPx > 0)
            button.Configure(_slot, _height, FillInsetDip, _iconPx, _scale);
        _buttons.Insert(index, button);
        _canvas.Children.Add(button);
        Canvas.SetTop(button, 0);
        LayoutButtons(animate);
        if (animate)
            button.AnimateIn();
    }

    private void Unpin(PinButton button)
    {
        if (_pressed == button)
            EndPress();
        if (_hover == button)
            SetHover(null);
        CancelHoverTips();
        _buttons.Remove(button);
        button.AnimateOut(() => _canvas.Children.Remove(button));
        LayoutButtons(animate: true);
        PinStore.Release(button.Item);
        Save();
    }

    private void Save() => PinStore.Save(_buttons.Select(b => b.Item));

    private void Exit()
    {
        _timer.Stop();
        _revealTimer.Stop();
        _concealTimer.Stop();
        _tracker.Dispose();
        CancelHoverTips();
        foreach (var widget in _widgets)
            widget.Stop();
        _locationDialog?.Close();
        Close();
        Application.Current.Shutdown();
    }

    // ───────────────────────────── Widgets ─────────────────────────────

    /// <summary>Creates/removes widgets to match the settings. Default order beyond the pins: weather, then network.</summary>
    private void UpdateWidgets()
    {
        SyncWidget<WeatherWidget>(_settings.WeatherEnabled, () =>
        {
            var weather = new WeatherWidget(_settings);
            weather.LocationRequested += EditWeatherLocation;
            return weather;
        }, 0);
        SyncWidget<NetworkWidget>(_settings.NetworkEnabled, () => new NetworkWidget(), 1);
        LayoutButtons(animate: true);
    }

    private void SyncWidget<T>(bool enabled, Func<T> create, int order) where T : Widget
    {
        var existing = _widgets.OfType<T>().FirstOrDefault();
        if (enabled && existing == null)
        {
            var widget = create();
            widget.SetTheme(_theme);
            widget.FillInset = FillInsetDip;
            widget.Height = _height;
            widget.SetScale(_scale);
            widget.TooltipChanged += w =>
            {
                _tip.Refresh(w, w.TooltipText);
                _flyout.Refresh(w, () => w.CreateFlyout(_theme));
            };
            widget.HideRequested += w => SetWidgetEnabled(w.Key, false);
            widget.SizeChanged += (_, _) => LayoutButtons(animate: false);
            _widgets.Insert(Math.Min(order, _widgets.Count), widget);
            _canvas.Children.Add(widget);
            Canvas.SetTop(widget, 0);
        }
        else if (!enabled && existing != null)
        {
            if (_hover == existing)
                SetHover(null);
            if (_pressed == existing)
                EndPress();
            existing.Stop();
            _widgets.Remove(existing);
            _canvas.Children.Remove(existing);
        }
    }

    private void SetWidgetEnabled(string key, bool enabled)
    {
        if (key == "weather")
        {
            if (enabled && _settings.WeatherLocation == null)
            {
                // Nothing to show yet: ask for the city first, and turn the widget on once there is one.
                EditWeatherLocation();
                return;
            }
            _settings.WeatherEnabled = enabled;
        }
        else if (key == "network")
        {
            _settings.NetworkEnabled = enabled;
        }
        _settings.Save();
        UpdateWidgets();
    }

    private void EditWeatherLocation()
    {
        if (_locationDialog != null)
        {
            _locationDialog.Activate();
            return;
        }
        var dialog = _locationDialog = new LocationDialog(_settings.WeatherLocation);
        dialog.Closed += (_, _) =>
        {
            _locationDialog = null;
            if (dialog.Result is not { } location)
                return;
            _settings.WeatherLocation = location;
            _settings.WeatherEnabled = true;
            _settings.Save();
            UpdateWidgets();
            _widgets.OfType<WeatherWidget>().FirstOrDefault()?.Reset();
        };
        dialog.Show();
        dialog.Activate();
    }

    private double MeasureWidget(Widget widget)
    {
        widget.Height = _height;
        widget.Measure(new Size(double.PositiveInfinity, _height));
        return widget.DesiredSize.Width;
    }

    // ───────────────────────────── Placement ─────────────────────────────

    private void Reposition()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        var tray = _tracker.TrayRect;
        var start = _tracker.StartRect;
        var notify = _tracker.NotifyRect;
        bool show = _tracker.Valid
            && tray.Width > tray.Height // horizontal taskbar only
            && !IsFullscreenAppActive()
            && !IsTaskbarCovered();

        if (!show)
        {
            if (_shown)
            {
                _shown = false;
                CancelHoverTips();
                Hide();
            }
            return;
        }

        double scale = _tracker.Dpi / 96.0;
        bool metricsChanged = scale != _scale || start.Width != _slotPx || start.Height != _heightPx;
        if (metricsChanged)
        {
            _scale = scale;
            _slotPx = start.Width;
            _heightPx = start.Height;
            _slot = _slotPx / scale;
            _height = _heightPx / scale;
            _iconPx = (int)Math.Round(IconDip * scale);
            foreach (var button in _buttons)
                button.Configure(_slot, _height, FillInsetDip, _iconPx, _scale);
            foreach (var widget in _widgets)
                widget.SetScale(_scale);
        }

        // Start and the app buttons are centred as a group, so the group's right end mirrors Start's left edge.
        // A left-aligned taskbar has no such mirror; then all we know is where Start ends.
        int groupRight = tray.Right - (start.Left - tray.Left);
        if (groupRight >= notify.Left)
            groupRight = start.Right;
        double startX = (start.Left - tray.Left) / scale;
        double groupRightX = (groupRight - tray.Left) / scale;
        double trayX = (notify.Left - tray.Left) / scale;
        bool anchorsChanged = startX != _startX || groupRightX != _groupRightX || trayX != _trayX;
        (_startX, _groupRightX, _trayX) = (startX, groupRightX, trayX);

        var rect = new RECT { Left = tray.Left, Top = start.Top, Right = tray.Right, Bottom = start.Bottom };
        bool resized = rect != _rect;
        if (resized || metricsChanged)
        {
            _rect = rect;
            _width = rect.Width / scale;
            _canvas.Width = _width;
            _canvas.Height = _height;
            Native.SetWindowPos(_hwnd, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }
        if (resized || metricsChanged || anchorsChanged)
            LayoutButtons(animate: false);

        if (!_shown)
        {
            _shown = true;
            Show();
            // WPF may apply its own size on first show; make sure ours wins.
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height, Native.SWP_NOACTIVATE);
        }
    }

    /// <summary>The taskbar jumps above us whenever it's activated; put ourselves back on top of it.</summary>
    private void EnsureOnTop()
    {
        if (!_shown || _tracker.Tray == IntPtr.Zero)
            return;
        bool topmost = ((long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE) & Native.WS_EX_TOPMOST) != 0;
        bool trayAbove = false;
        for (var h = Native.GetWindow(_hwnd, Native.GW_HWNDPREV); h != IntPtr.Zero; h = Native.GetWindow(h, Native.GW_HWNDPREV))
        {
            if (h == _tracker.Tray)
            {
                trayAbove = true;
                break;
            }
        }
        if (trayAbove || !topmost)
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    /// <summary>
    /// Whether a window stacked above the taskbar covers its whole monitor, i.e. a full-screen app the taskbar has
    /// dropped behind. Unlike the notification state (IsFullscreenAppActive), this stays true when focus moves to
    /// a window on another monitor, while the full-screen app keeps hiding the taskbar.
    /// </summary>
    private bool IsTaskbarCovered()
    {
        var tray = _tracker.Tray;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!Native.GetMonitorInfo(Native.MonitorFromWindow(tray, Native.MONITOR_DEFAULTTONEAREST), ref info))
            return false;
        var monitor = info.rcMonitor;
        int self = Environment.ProcessId;
        for (var h = Native.GetTopWindow(IntPtr.Zero); h != IntPtr.Zero && h != tray; h = Native.GetWindow(h, Native.GW_HWNDNEXT))
        {
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h) || Native.IsCloaked(h))
                continue;
            Native.GetWindowThreadProcessId(h, out uint pid);
            // Click-through overlays (game/GPU overlays, screen recorders) span the screen but hide nothing.
            if (pid == self || ((long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE) & Native.WS_EX_TRANSPARENT) != 0)
                continue;
            if (Native.GetWindowRect(h, out var r)
                && r.Left <= monitor.Left && r.Top <= monitor.Top && r.Right >= monitor.Right && r.Bottom >= monitor.Bottom)
                return true;
        }
        return false;
    }

    private bool IsFullscreenAppActive()
    {
        // QUNS_BUSY (2), QUNS_RUNNING_D3D_FULL_SCREEN (3), QUNS_PRESENTATION_MODE (4)
        if (Native.SHQueryUserNotificationState(out int state) != 0 || state is not (2 or 3 or 4))
            return false;
        var foreground = Native.GetForegroundWindow();
        return foreground == IntPtr.Zero
            || Native.MonitorFromWindow(foreground, Native.MONITOR_DEFAULTTONEAREST) == Native.MonitorFromWindow(_tracker.Tray, Native.MONITOR_DEFAULTTONEAREST);
    }

    // ───────────────────────────── Layout ─────────────────────────────

    private Anchor PinAnchor => _settings.PinPlacement == PinPlacement.BesideTray ? Anchor.Tray : Anchor.Start;

    private Anchor AnchorOf(TaskbarItem item) => item is WeatherWidget
        ? _settings.WeatherPlacement switch
        {
            WeatherPlacement.TaskbarLeft => Anchor.TaskbarLeft,
            WeatherPlacement.BesideTray => Anchor.Tray,
            _ => PinAnchor,
        }
        : PinAnchor;

    /// <summary>
    /// The items docked at <paramref name="anchor"/>, nearest the anchor first: the pins, with each widget at the
    /// slot it was dragged to, and widgets that were never dragged beyond the pins.
    /// </summary>
    private List<TaskbarItem> Sequence(Anchor anchor)
    {
        if (_dragSequence != null && anchor == _dragAnchor)
            return _dragSequence;
        var items = new List<TaskbarItem>();
        if (anchor == PinAnchor)
        {
            for (int i = _buttons.Count - 1; i >= 0; i--)
                items.Add(_buttons[i]);
        }
        var widgets = _widgets.Where(w => AnchorOf(w) == anchor).ToList();
        var slots = _settings.WidgetSlots;
        foreach (var widget in widgets.Where(w => slots.ContainsKey(w.Key)).OrderBy(w => slots[w.Key]))
            items.Insert(Math.Clamp(slots[widget.Key], 0, items.Count), widget);
        items.AddRange(widgets.Where(w => !slots.ContainsKey(w.Key)));
        return items;
    }

    /// <summary>The width an item takes in its run: a slot for pins; widgets get a small gap on each side.</summary>
    private double Footprint(TaskbarItem item) => item is Widget widget ? MeasureWidget(widget) + 2 * WidgetGapDip : _slot;

    private (double Right, double Limit) RunBounds(Anchor anchor) =>
        anchor == Anchor.Tray ? (_trayX, _groupRightX) : (_startX, _startLimit);

    /// <summary>
    /// Lays out every run. <paramref name="growing"/> is set when the pins slide out of (or back into) their
    /// anchor, for the staggered grow animation.
    /// </summary>
    private void LayoutButtons(bool animate, bool growing = false)
    {
        _growing.Clear();
        _concealed.Clear();
        _growLeftX = double.NaN;

        // The left end of the taskbar: rightwards from the edge, up to Start.
        double x = 0;
        foreach (var item in Sequence(Anchor.TaskbarLeft))
        {
            double footprint = Footprint(item);
            Place(item, x + WidgetGapDip, 1, x + footprint <= _startX, animate);
            x += footprint;
        }
        _startLimit = x;
        LayoutRun(Anchor.Start, animate, growing);
        LayoutRun(Anchor.Tray, animate, growing);

        // With nothing on the strip, keep one invisible slot so there's something to right-click or drop onto.
        _emptySlot.Visibility = _buttons.Count == 0 && _widgets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _emptySlot.Width = _slot;
        _emptySlot.Height = _height;
        Canvas.SetLeft(_emptySlot, RunBounds(PinAnchor).Right - _slot);
    }

    /// <summary>
    /// Lays out a run leftwards from its anchor; whatever runs past the limit is hidden. With "show on hover",
    /// everything from the first pin outwards is the grow path: while tucked away it waits, invisible, at the
    /// spot it slides out from (just left of whatever stays visible), and it can't be clicked.
    /// </summary>
    private void LayoutRun(Anchor anchor, bool animate, bool growing)
    {
        var (right, limit) = RunBounds(anchor);
        var items = Sequence(anchor);
        int firstPin = _settings.PinsOnHover ? items.FindIndex(i => i is PinButton) : -1;
        double x = right, edge = right;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            double footprint = Footprint(item), inset = item is Widget ? WidgetGapDip : 0;
            if (i == firstPin)
                edge = x;
            x -= footprint;
            bool fits = x >= limit;
            double target = x + inset, opacity = 1, delay = 0;
            if (firstPin >= 0 && i >= firstPin)
            {
                _growing.Add(item);
                if (fits)
                    _growLeftX = x;
                if (!_revealed)
                {
                    _concealed.Add(item);
                    target = edge - footprint + inset;
                    opacity = 0;
                }
                else if (growing)
                {
                    delay = (i - firstPin) * GrowStaggerMs; // nearest the anchor first, like it's unrolling
                }
            }
            if (_dragging && item == _pressed)
                continue;
            if (growing && _growing.Contains(item))
            {
                item.Visibility = fits ? Visibility.Visible : Visibility.Hidden;
                if (_revealed)
                {
                    AnimateTo(item, Canvas.LeftProperty, target, animate, GrowMs, delay, new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut });
                    AnimateTo(item, OpacityProperty, opacity, animate, FadeInMs, delay, new QuadraticEase { EasingMode = EasingMode.EaseIn });
                }
                else
                {
                    AnimateTo(item, Canvas.LeftProperty, target, animate, ShrinkMs, delay, new CubicEase { EasingMode = EasingMode.EaseIn });
                    AnimateTo(item, OpacityProperty, opacity, animate, FadeOutMs, delay, new SineEase { EasingMode = EasingMode.EaseInOut });
                }
            }
            else
            {
                Place(item, target, opacity, fits, animate);
            }
        }
    }

    private static void Place(TaskbarItem item, double x, double opacity, bool visible, bool animate,
        double ms = 220, double delay = 0, IEasingFunction? ease = null)
    {
        item.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        AnimateTo(item, Canvas.LeftProperty, x, animate, ms, delay, ease);
        AnimateTo(item, OpacityProperty, opacity, animate, ms, delay, ease);
    }

    /// <summary>Moves a property to a value, smoothly from wherever it is now (even mid-animation).</summary>
    private static void AnimateTo(UIElement element, DependencyProperty property, double to, bool animate,
        double ms = 220, double delay = 0, IEasingFunction? ease = null)
    {
        double from = (double)element.GetValue(property);
        if (from == to)
            return;
        element.BeginAnimation(property, null);
        // Something that was just added has no position yet: place it rather than sliding it in from nowhere.
        if (!animate || double.IsNaN(from))
        {
            element.SetValue(property, to);
            return;
        }
        // Hold the current value through any delay before the animation starts.
        element.SetValue(property, from);
        var animation = TaskbarItem.Animate(to, ms, ease);
        animation.BeginTime = TimeSpan.FromMilliseconds(delay);
        element.BeginAnimation(property, animation);
    }

    private static double LeftOf(UIElement element) => (double)element.GetValue(Canvas.LeftProperty);

    private TaskbarItem? ItemAt(Point p)
    {
        if (p.Y < 0 || p.Y >= _height)
            return null;
        foreach (var item in _widgets.Concat<TaskbarItem>(_buttons))
        {
            if ((item == _pressed && _dragging) || item.Visibility != Visibility.Visible || _concealed.Contains(item))
                continue;
            double left = LeftOf(item);
            if (p.X >= left && p.X < left + item.ActualWidth)
                return item;
        }
        return null;
    }

    // ───────────────────────────── Show on hover ─────────────────────────────

    /// <summary>
    /// The anchor buttons belong to Explorer, so watch the pointer: on the anchor, the grow path slides out; it
    /// stays out while the pointer is anywhere between the anchor and the far end of the run (or something is
    /// in progress there), and tucks back in shortly after it leaves.
    /// </summary>
    private void PollReveal()
    {
        if (!_shown || double.IsNaN(_growLeftX))
            return;
        Native.GetCursorPos(out var pt);
        var anchor = PinAnchor == Anchor.Tray ? _tracker.ChevronRect : _tracker.StartRect;
        bool onAnchor = pt.X >= anchor.Left && pt.X < anchor.Right && pt.Y >= anchor.Top && pt.Y < anchor.Bottom;
        bool onRun = _revealed && pt.Y >= _rect.Top && pt.Y < _rect.Bottom
            && pt.X >= _rect.Left + _growLeftX * _scale && pt.X < anchor.Right;
        bool busy = _pressed != null || _menuOpen || Environment.TickCount64 < _holdRevealUntil
            || (_flyout.IsVisible && _flyout.Target is { } target && _growing.Contains(target));

        if (onAnchor)
            SetRevealed(true);
        else if (onRun || busy)
            _concealTimer.Stop();
        else if (_revealed && !_concealTimer.IsEnabled)
            _concealTimer.Start();
    }

    private void SetRevealed(bool revealed)
    {
        _concealTimer.Stop();
        if (_revealed == revealed)
            return;
        _revealed = revealed;
        LayoutButtons(animate: _shown, growing: true);
    }

    // ───────────────────────────── Mouse ─────────────────────────────

    private void SetHover(TaskbarItem? item)
    {
        if (_hover == item)
            return;
        if (_hover != null)
            _hover.Hover = false;
        _hover = item;
        if (item != null)
            item.Hover = true;
        var flyout = (item as Widget)?.CreateFlyout(_theme);
        _flyout.Hover(item as Widget, flyout);
        _tip.Hover(flyout == null ? item : null, item?.TooltipText);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Middle) || _pressed != null)
            return;
        var p = e.GetPosition(_canvas);
        if (ItemAt(p) is not { } item)
            return;
        e.Handled = true;
        _pressed = item;
        _pressedButton = e.ChangedButton;
        _downPos = p;
        SetHover(item);
        CancelHoverTips();
        item.Pressed = true;
        _canvas.CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(_canvas);
        if (_pressed == null)
        {
            SetHover(ItemAt(p));
            return;
        }

        if (!_dragging && _pressedButton == MouseButton.Left && CanDrag(_pressed)
            && Math.Abs(p.X - _downPos.X) >= SystemParameters.MinimumHorizontalDragDistance)
            BeginDrag();

        if (_dragging)
        {
            DragTo(p.X);
            return;
        }

        // Standard button behaviour: only looks pressed while the pointer is still over it.
        bool over = ItemAt(p) == _pressed;
        _pressed.Pressed = over;
        _pressed.Hover = over;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Right)
        {
            if (_pressed == null)
            {
                e.Handled = true;
                ShowMenu(ItemAt(e.GetPosition(_canvas)));
            }
            return;
        }

        if (_pressed == null || e.ChangedButton != _pressedButton)
            return;
        e.Handled = true;
        var item = _pressed;
        bool wasDragging = _dragging;
        var p = e.GetPosition(_canvas);
        EndPress();

        if (!wasDragging && ItemAt(p) == item)
        {
            if (item is PinButton button)
            {
                bool elevated = Native.IsKeyDown(Native.VK_CONTROL) && Native.IsKeyDown(Native.VK_SHIFT);
                Launcher.Open(button.Item.Path, elevated && Launcher.CanElevate(button.Item.Path));
            }
            else if (item is Widget widget)
            {
                Native.AllowSetForegroundWindow(-1);
                widget.Activate();
            }
        }
        SetHover(ItemAt(p));
    }

    // ───────────────────────────── Rearranging ─────────────────────────────

    /// <summary>Pins and widgets can be dragged into any order among the items sharing their run.</summary>
    private bool CanDrag(TaskbarItem item)
    {
        var anchor = AnchorOf(item);
        return anchor != Anchor.TaskbarLeft && Sequence(anchor).Count > 1;
    }

    private void BeginDrag()
    {
        var item = _pressed!;
        _dragAnchor = AnchorOf(item);
        _dragSequence = Sequence(_dragAnchor);
        _dragging = true;
        CancelHoverTips();
        item.Pressed = false;
        item.Hover = true;
        double left = LeftOf(item);
        item.BeginAnimation(Canvas.LeftProperty, null);
        Canvas.SetLeft(item, left);
        Panel.SetZIndex(item, 1);
        _dragOffset = _downPos.X - left;
        if (_settings.PinsOnHover && _dragAnchor == PinAnchor)
            SetRevealed(true);
    }

    private void DragTo(double x)
    {
        var item = _pressed!;
        var items = _dragSequence!;
        var (right, limit) = RunBounds(_dragAnchor);
        double width = item.ActualWidth, inset = item is Widget ? WidgetGapDip : 0;
        double runLeft = Math.Max(limit, right - items.Sum(Footprint)) + inset;
        double left = Math.Clamp(x - _dragOffset, runLeft, Math.Max(runLeft, right - width - inset));
        Canvas.SetLeft(item, left);

        // Trade places with a neighbour once the dragged item's centre passes theirs.
        double center = left + width / 2;
        var centers = new List<double>(items.Count);
        foreach (var other in items)
        {
            double footprint = Footprint(other);
            right -= footprint;
            centers.Add(right + footprint / 2);
        }
        int index = items.IndexOf(item);
        int swap = index + 1 < items.Count && center < centers[index + 1] ? index + 1
            : index > 0 && center > centers[index - 1] ? index - 1
            : -1;
        if (swap < 0)
            return;
        (items[index], items[swap]) = (items[swap], items[index]);
        LayoutButtons(animate: true);
    }

    /// <summary>Keeps a rearranged run: the pins' order, and each widget's slot counted from the anchor.</summary>
    private void SaveOrder(Anchor anchor, List<TaskbarItem> items)
    {
        if (anchor == PinAnchor)
        {
            var pins = items.OfType<PinButton>().Reverse().ToList();
            _buttons.Clear();
            _buttons.AddRange(pins);
            Save();
        }
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is Widget widget)
                _settings.WidgetSlots[widget.Key] = i;
        }
        _settings.Save();
    }

    private void EndPress()
    {
        var item = _pressed;
        if (item == null)
            return;
        bool wasDragging = _dragging;
        _pressed = null;
        _dragging = false;
        if (_canvas.IsMouseCaptured)
            _canvas.ReleaseMouseCapture();

        item.Pressed = false;
        item.Hover = false;
        if (_hover == item)
            _hover = null;

        if (wasDragging && _dragSequence != null)
        {
            SaveOrder(_dragAnchor, _dragSequence);
            _dragSequence = null;
            Panel.SetZIndex(item, 0);
            LayoutButtons(animate: true);
        }
    }

    // ───────────────────────────── Menus ─────────────────────────────

    private void ShowMenu(TaskbarItem? item)
    {
        SetHover(item);
        CancelHoverTips();
        Native.GetCursorPos(out var pt);
        _menuOpen = true;
        try
        {
            if (item is PinButton pin && Native.IsKeyDown(Native.VK_SHIFT))
            {
                // Explorer's own menu; our shell extension contributes "Unpin from taskbar extension" to it.
                ShellContextMenu.Show(_hwnd, pin.Item.Path, pt);
                SetHover(null);
                return;
            }

            Action? chosen;
            using (var menu = new NativeMenu())
            {
                if (item is PinButton button)
                {
                    var icon = ShellItems.GetIconBitmap(button.Item.Path, (int)Math.Round(16 * _scale));
                    menu.Add(button.DisplayName, () => Launcher.Open(button.Item.Path), isDefault: true, bitmap: icon);
                    if (Launcher.CanElevate(button.Item.Path))
                        menu.Add("Run as administrator", () => Launcher.Open(button.Item.Path, elevated: true));
                    menu.Add("Open file location", () => Launcher.ShowInFolder(button.Item.Path));
                    menu.Separator();
                    menu.Add(UnpinText, () => Unpin(button));
                    menu.Separator();
                }
                else if (item is Widget widget)
                {
                    widget.BuildMenu(menu);
                    menu.Separator();
                }

                menu.Add("Start taskbar extension with Windows", () => ShellIntegration.AutoStart = !ShellIntegration.AutoStart,
                    isChecked: ShellIntegration.AutoStart);
                BuildOptionsMenu(menu.Submenu("Options"));
                menu.Add("Exit taskbar extension", Exit);
                chosen = menu.Show(_hwnd, pt);
            }
            SetHover(null);
            chosen?.Invoke();
        }
        finally
        {
            _menuOpen = false;
        }
    }

    private void BuildOptionsMenu(NativeMenu options)
    {
        options.Add("Weather widget", () => SetWidgetEnabled("weather", !_settings.WeatherEnabled), isChecked: _settings.WeatherEnabled);
        var location = _settings.WeatherLocation;
        options.Add(location == null ? "Set weather location…" : $"Weather location: {location.Name}…", EditWeatherLocation);
        options.Add("Show temperature in °F", () =>
        {
            _settings.Fahrenheit = !_settings.UseFahrenheit;
            _settings.Save();
            _widgets.OfType<WeatherWidget>().FirstOrDefault()?.Reset();
        }, isChecked: _settings.UseFahrenheit);
        var weatherPosition = options.Submenu("Weather position");
        AddChoice(weatherPosition, "Next to pinned icons", WeatherPlacement.WithPins, _settings.WeatherPlacement, v => _settings.WeatherPlacement = v);
        AddChoice(weatherPosition, "Left end of the taskbar", WeatherPlacement.TaskbarLeft, _settings.WeatherPlacement, v => _settings.WeatherPlacement = v);
        AddChoice(weatherPosition, "Left of \"Show hidden icons\"", WeatherPlacement.BesideTray, _settings.WeatherPlacement, v => _settings.WeatherPlacement = v);
        options.Separator();
        options.Add("Network traffic widget", () => SetWidgetEnabled("network", !_settings.NetworkEnabled), isChecked: _settings.NetworkEnabled);
        options.Separator();
        var pinPosition = options.Submenu("Pinned icons position");
        AddChoice(pinPosition, "Left of Start", PinPlacement.BesideStart, _settings.PinPlacement, v => _settings.PinPlacement = v);
        AddChoice(pinPosition, "Left of \"Show hidden icons\"", PinPlacement.BesideTray, _settings.PinPlacement, v => _settings.PinPlacement = v);
        options.Add(_settings.PinPlacement == PinPlacement.BesideTray ? "Show pinned icons only when hovering \"Show hidden icons\"" : "Show pinned icons only when hovering Start", () =>
        {
            _settings.PinsOnHover = !_settings.PinsOnHover;
            _settings.Save();
            _revealed = false;
            LayoutButtons(animate: true, growing: true);
        }, isChecked: _settings.PinsOnHover);
    }

    /// <summary>One option of a pick-one submenu; choosing it saves the setting and moves things into place.</summary>
    private void AddChoice<T>(NativeMenu menu, string text, T value, T current, Action<T> set) where T : struct, Enum =>
        menu.Add(text, () =>
        {
            set(value);
            _settings.Save();
            LayoutButtons(animate: true);
        }, isChecked: EqualityComparer<T>.Default.Equals(value, current));

    // ───────────────────────────── Drag & drop from Explorer ─────────────────────────────

    private static string[]? GetFiles(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var files = GetFiles(e);
        if (files is not { Length: > 0 })
        {
            e.Effects = DragDropEffects.None;
            SetDropTarget(null);
            return;
        }

        // Like the taskbar: documents dropped on an app open with it; apps/shortcuts get pinned.
        var over = ItemAt(e.GetPosition(_canvas)) as PinButton;
        if (over?.App != null && !files.All(Launcher.IsAppFile))
        {
            SetDropTarget(over);
            e.Effects = Pick(e.AllowedEffects, DragDropEffects.Copy);
        }
        else
        {
            SetDropTarget(null);
            e.Effects = Pick(e.AllowedEffects, DragDropEffects.Link);
        }
    }

    private static DragDropEffects Pick(DragDropEffects allowed, DragDropEffects preferred)
    {
        if ((allowed & preferred) != 0)
            return preferred;
        foreach (var effect in new[] { DragDropEffects.Link, DragDropEffects.Copy, DragDropEffects.Move })
        {
            if ((allowed & effect) != 0)
                return effect;
        }
        return DragDropEffects.None;
    }

    private void SetDropTarget(PinButton? button)
    {
        if (_dropTarget == button)
            return;
        if (_dropTarget != null && _dropTarget != _hover)
            _dropTarget.Hover = false;
        _dropTarget = button;
        if (button != null)
            button.Hover = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var files = GetFiles(e);
        var target = _dropTarget;
        SetDropTarget(null);
        if (files is not { Length: > 0 })
            return;

        if (target?.App is { } app && !files.All(Launcher.IsAppFile))
        {
            Launcher.OpenWith(app, files);
            return;
        }

        // Insert among the pins where it was dropped: after every pin whose middle is to the left of the drop.
        double x = e.GetPosition(_canvas).X;
        int index = _buttons.Count(b => b.Visibility == Visibility.Visible && !_concealed.Contains(b) && LeftOf(b) + _slot / 2 < x);
        foreach (var file in files)
            index = PinAt(file, index);
    }

    // ───────────────────────────── Window messages / theme ─────────────────────────────

    private void ApplyTheme()
    {
        _theme = Theme.Load();
        _tip.Apply(_theme);
        _flyout.Apply(_theme);
        NativeMenu.ApplyTheme(_hwnd, _theme.Light);
        foreach (var button in _buttons)
            button.SetTheme(_theme);
        foreach (var widget in _widgets)
            widget.SetTheme(_theme);
    }

    private void CancelHoverTips()
    {
        _tip.Cancel();
        _flyout.Dismiss();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (ShellContextMenu.TryHandleMessage(msg, wParam, lParam, out var result))
        {
            handled = true;
            return result;
        }

        switch (msg)
        {
            case Native.WM_MOUSEACTIVATE:
                handled = true;
                return Native.MA_NOACTIVATE;

            case Native.WM_SETTINGCHANGE:
                if (lParam != IntPtr.Zero && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
                    ApplyTheme();
                Dispatcher.BeginInvoke(() => { _tracker.Update(); Reposition(); });
                break;

            case Native.WM_DISPLAYCHANGE:
            case Native.WM_DPICHANGED:
                Dispatcher.BeginInvoke(() =>
                {
                    _rect = default;
                    _tracker.Update();
                    Reposition();
                }, DispatcherPriority.Background);
                break;

            default:
                if (msg == (int)_taskbarCreatedMessage)
                {
                    // Explorer restarted: find the new taskbar.
                    Dispatcher.BeginInvoke(() =>
                    {
                        _rect = default;
                        _tracker.Attach();
                        Reposition();
                    });
                }
                break;
        }
        return IntPtr.Zero;
    }
}
