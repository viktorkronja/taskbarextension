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
/// through to the taskbar. Pins are right-aligned against Start or against the notification area ("Show hidden
/// icons"), so they grow leftwards as items are added. Widgets dock to the left of the pins, and the weather
/// widget can instead sit at the taskbar's left end or next to the notification area.
/// </summary>
internal sealed class ExtensionWindow : Window
{
    private const int IconDip = 24;
    private const double FillInsetDip = 2;
    private const double WidgetGapDip = 2;
    private const string UnpinText = "Unpin from taskbar extension";

    private readonly Canvas _canvas = new() { ClipToBounds = true, AllowDrop = true };
    private readonly Border _emptySlot = new() { Background = TaskbarItem.HitBrush };
    // Keeps the pins' slots under the pointer while "show on hover" has faded the pins out.
    private readonly Border _pinZone = new() { Background = TaskbarItem.HitBrush };
    private readonly DispatcherTimer _concealTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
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
    // The pins' zone: they're right-aligned at _pinsRight, and anything left of _pinsLimit is hidden.
    private double _pinsRight, _pinsLimit;
    private bool _revealed;
    private int _slotPx, _heightPx, _iconPx;
    private LocationDialog? _locationDialog;

    private TaskbarItem? _hover, _pressed;
    private PinButton? _dropTarget;
    private MouseButton _pressedButton;
    private Point _downPos;
    private bool _dragging;
    private double _dragOffset;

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

        _canvas.Children.Add(_pinZone);
        _canvas.Children.Add(_emptySlot);
        _concealTimer.Tick += (_, _) =>
        {
            if (_hover is PinButton || _pressed != null)
                return;
            SetRevealed(false);
        };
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
        _canvas.DragLeave += (_, _) =>
        {
            SetDropTarget(null);
            ConcealSoon();
        };
        _canvas.Drop += OnDrop;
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

    /// <summary>Pins <paramref name="path"/> at a visual index (0 = leftmost). Returns the index after it.</summary>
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
            // Show where it landed, then fade out again.
            SetRevealed(true);
            ConcealSoon();
        }
        return index + 1;
    }

    private void AddButton(PinItem item, int index, bool animate)
    {
        var button = new PinButton(item);
        button.SetTheme(_theme);
        if (_settings.PinsOnHover && !_revealed)
            button.Opacity = 0;
        if (_iconPx > 0)
            button.Configure(_slot, _height, FillInsetDip, _iconPx, _scale);
        _buttons.Insert(index, button);
        _canvas.Children.Add(button);
        Canvas.SetTop(button, 0);
        Canvas.SetLeft(button, SlotX(index));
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
        _tracker.Dispose();
        CancelHoverTips();
        foreach (var widget in _widgets)
            widget.Stop();
        _locationDialog?.Close();
        Close();
        Application.Current.Shutdown();
    }

    // ───────────────────────────── Widgets ─────────────────────────────

    /// <summary>Creates/removes widgets to match the settings. Order: weather, then network.</summary>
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

    /// <summary>
    /// Docks the widgets to the left of the leftmost pin (weather closest, then network), so they travel with
    /// the pins as items are added or removed. A weather widget placed on its own is skipped (see LayoutButtons).
    /// </summary>
    private void LayoutWidgets(bool animate)
    {
        double right = _buttons.Count > 0 ? SlotX(0) : _pinsRight;
        foreach (var widget in _widgets)
        {
            if (widget is WeatherWidget && _settings.WeatherPlacement != WeatherPlacement.WithPins)
                continue;
            double x = right - WidgetGapDip - MeasureWidget(widget);
            PlaceWidget(widget, x, _pinsLimit, _pinsRight, animate);
            right = x;
        }
    }

    private double MeasureWidget(Widget widget)
    {
        widget.Height = _height;
        widget.Measure(new Size(double.PositiveInfinity, _height));
        return widget.DesiredSize.Width;
    }

    /// <summary>Moves a widget to <paramref name="x"/>, hiding it if it doesn't fit between min and max.</summary>
    private static void PlaceWidget(Widget widget, double x, double min, double max, bool animate)
    {
        // A widget that was just added has no position yet: place it rather than sliding it in from nowhere.
        MoveTo(widget, x, animate && widget.IsVisible && !double.IsNaN(Canvas.GetLeft(widget)));
        widget.Visibility = x >= min && x + widget.DesiredSize.Width <= max ? Visibility.Visible : Visibility.Hidden;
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

    private double SlotX(int index) => _pinsRight - (_buttons.Count - index) * _slot;

    /// <summary>
    /// Lays out everything: a weather widget placed on its own first (it narrows the pins' zone when it shares
    /// it), then the pins, then the widgets docked to them.
    /// </summary>
    private void LayoutButtons(bool animate)
    {
        bool trayPins = _settings.PinPlacement == PinPlacement.BesideTray;
        _pinsRight = trayPins ? _trayX : _startX;
        _pinsLimit = trayPins ? _groupRightX : 0;
        if (_widgets.OfType<WeatherWidget>().FirstOrDefault() is { } weather && _settings.WeatherPlacement != WeatherPlacement.WithPins)
        {
            double width = MeasureWidget(weather);
            if (_settings.WeatherPlacement == WeatherPlacement.TaskbarLeft)
            {
                PlaceWidget(weather, WidgetGapDip, 0, _startX, animate);
                if (!trayPins)
                    _pinsLimit = WidgetGapDip + width;
            }
            else
            {
                double x = _trayX - WidgetGapDip - width;
                PlaceWidget(weather, x, _groupRightX, _trayX, animate);
                if (trayPins)
                    _pinsRight = x - WidgetGapDip;
            }
        }

        for (int i = 0; i < _buttons.Count; i++)
        {
            var button = _buttons[i];
            if (_dragging && button == _pressed)
                continue;
            MoveTo(button, SlotX(i), animate);
        }

        // Pins that run off the left end (only with a lot of pins and a narrow taskbar) are hidden.
        foreach (var button in _buttons)
            button.Visibility = SlotX(_buttons.IndexOf(button)) >= _pinsLimit ? Visibility.Visible : Visibility.Hidden;

        _pinZone.Visibility = _settings.PinsOnHover && _buttons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_buttons.Count > 0)
        {
            double zoneLeft = FirstVisibleSlotX();
            Canvas.SetLeft(_pinZone, zoneLeft);
            _pinZone.Width = Math.Max(0, _pinsRight - zoneLeft);
            _pinZone.Height = _height;
        }

        // With nothing on the strip, keep one invisible slot so there's something to right-click or drop onto.
        _emptySlot.Visibility = _buttons.Count == 0 && _widgets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _emptySlot.Width = _slot;
        _emptySlot.Height = _height;
        Canvas.SetLeft(_emptySlot, _pinsRight - _slot);
        LayoutWidgets(animate);
    }

    private static void MoveTo(UIElement element, double x, bool animate)
    {
        if (animate)
        {
            element.BeginAnimation(Canvas.LeftProperty, TaskbarItem.Animate(x, 220), HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            element.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(element, x);
        }
    }

    private static double LeftOf(UIElement element) => (double)element.GetValue(Canvas.LeftProperty);

    private TaskbarItem? ItemAt(Point p)
    {
        if (p.Y < 0 || p.Y >= _height)
            return null;
        foreach (var widget in _widgets)
        {
            double left = LeftOf(widget);
            if (p.X >= left && p.X < left + widget.ActualWidth)
                return widget;
        }
        foreach (var button in _buttons)
        {
            if ((button == _pressed && _dragging) || button.Visibility != Visibility.Visible)
                continue;
            double left = LeftOf(button);
            if (p.X >= left && p.X < left + _slot)
                return button;
        }
        return null;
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
        if (item is PinButton)
            SetRevealed(true);
        else
            ConcealSoon();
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

        if (!_dragging && _pressed is PinButton && _pressedButton == MouseButton.Left && _buttons.Count > 1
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

    // ───────────────────────────── Show pins on hover ─────────────────────────────

    private void SetRevealed(bool revealed)
    {
        _concealTimer.Stop();
        if (_revealed == revealed)
            return;
        _revealed = revealed;
        UpdatePinOpacity();
    }

    private void ConcealSoon()
    {
        if (_settings.PinsOnHover && _revealed)
        {
            _concealTimer.Stop();
            _concealTimer.Start();
        }
    }

    private void UpdatePinOpacity()
    {
        bool visible = !_settings.PinsOnHover || _revealed;
        foreach (var button in _buttons)
            button.BeginAnimation(OpacityProperty, TaskbarItem.Animate(visible ? 1 : 0, visible ? 150 : 300));
    }

    private void BeginDrag()
    {
        var button = (PinButton)_pressed!;
        _dragging = true;
        CancelHoverTips();
        button.Pressed = false;
        button.Hover = true;
        double left = LeftOf(button);
        button.BeginAnimation(Canvas.LeftProperty, null);
        Canvas.SetLeft(button, left);
        Panel.SetZIndex(button, 1);
        _dragOffset = _downPos.X - left;
    }

    private void DragTo(double x)
    {
        var button = (PinButton)_pressed!;
        double min = FirstVisibleSlotX(), max = SlotX(_buttons.Count - 1);
        double left = Math.Clamp(x - _dragOffset, min, max);
        Canvas.SetLeft(button, left);

        int target = (int)Math.Round((left - SlotX(0)) / _slot);
        int current = _buttons.IndexOf(button);
        if (target != current)
        {
            _buttons.RemoveAt(current);
            _buttons.Insert(target, button);
            LayoutButtons(animate: true);
        }
    }

    private double FirstVisibleSlotX()
    {
        for (int i = 0; i < _buttons.Count; i++)
        {
            if (SlotX(i) >= _pinsLimit)
                return SlotX(i);
        }
        return SlotX(_buttons.Count - 1);
    }

    private void EndPress()
    {
        var item = _pressed;
        if (item == null)
            return;
        bool wasDragging = _dragging;
        _pressed = null;
        _dragging = false;
        ConcealSoon();
        if (_canvas.IsMouseCaptured)
            _canvas.ReleaseMouseCapture();

        item.Pressed = false;
        item.Hover = false;
        if (_hover == item)
            _hover = null;

        if (wasDragging && item is PinButton button)
        {
            MoveTo(button, SlotX(_buttons.IndexOf(button)), animate: true);
            Panel.SetZIndex(button, 0);
            Save();
        }
    }

    // ───────────────────────────── Menus ─────────────────────────────

    private void ShowMenu(TaskbarItem? item)
    {
        SetHover(item);
        CancelHoverTips();
        Native.GetCursorPos(out var pt);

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
        options.Add("Show pinned icons only on hover", () =>
        {
            _settings.PinsOnHover = !_settings.PinsOnHover;
            _settings.Save();
            _revealed = false;
            UpdatePinOpacity();
            LayoutButtons(animate: false);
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
        if (over != null)
            SetRevealed(true);
        else
            ConcealSoon();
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

        double x = e.GetPosition(_canvas).X;
        int index = _buttons.Count == 0 ? 0 : Math.Clamp((int)Math.Floor((x - SlotX(0)) / _slot + 0.5), 0, _buttons.Count);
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
