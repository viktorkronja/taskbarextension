using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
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
/// any order. Pins can grow out of their anchor on hover or on a held key, and extra "key bars" of pins take the
/// main bar's place while their own key is held.
/// </summary>
internal sealed class ExtensionWindow : Window
{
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
    private readonly AppSettings _settings;
    private readonly TaskbarTracker _tracker;
    // One strip per taskbar. The primary taskbar's owns the pins file, the tray icon, the options and the other
    // monitors' strips (_secondaries); those point back at it (_primary) and mirror its pins and settings.
    private readonly ExtensionWindow? _primary;
    private readonly List<ExtensionWindow> _secondaries = new();
    private readonly HoverTip _tip = new();
    private readonly HoverFlyout _flyout = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly uint _taskbarCreatedMessage = Native.RegisterWindowMessage("TaskbarCreated");

    private IntPtr _hwnd;
    // The monitor the taskbar is on (its device name): what this strip's own settings are kept under.
    private string _monitor = "";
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

    // "Grow out": the grow path is the showing bar's run from its first pin outwards. While it's tucked away its
    // items are in _concealed (as are the pins of the other bars). When out, it spans _growStart (its anchor end)
    // to _growFar, NaN when there's nothing to tuck away. _pinEdge is where the showing bar's pins begin.
    private readonly DispatcherTimer _revealTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _concealTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly HashSet<TaskbarItem> _growing = new();
    private readonly HashSet<TaskbarItem> _concealed = new();
    private double _growStart = double.NaN, _growFar = double.NaN, _pinEdge;
    private bool _revealed;
    // The key bar showing in the main bar's place (PinGroup.Id), or null for the main bar.
    private string? _activeGroup;
    // Plain hover grows at normal speed; the deliberate gestures (moving onto the spot, a held key) twice as fast.
    private double _growSpeed = 1;
    // "Moving from the anchor onto them": the pointer has been on the anchor and hasn't left the run since.
    private bool _armed;
    private OptionsWindow? _options;
    private TrayIcon? _trayIcon;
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
        : this(null, AppSettings.Load(), IntPtr.Zero)
    {
    }

    private ExtensionWindow(ExtensionWindow? primary, AppSettings settings, IntPtr tray)
    {
        _primary = primary;
        _settings = settings;
        _tracker = new TaskbarTracker(tray);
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
        _concealTimer.Tick += (_, _) => Conceal();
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
        AppFont.Set(_settings.FontFamily);
        TextElement.SetFontFamily(_canvas, AppFont.Family);
        ResetReveal();
        foreach (var item in IsPrimary ? PinStore.Load() : Primary._buttons.Select(b => b.Item).ToList())
            AddButton(item, _buttons.Count, animate: false);
        if (IsPrimary)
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
        if (IsPrimary)
        {
            _trayIcon = new TrayIcon(_hwnd);
            _trayIcon.Show((uint)_tracker.Dpi);
        }

        _timer.Tick += (_, _) =>
        {
            _tracker.Update();
            Reposition();
            EnsureOnTop();
            if (IsPrimary)
                SyncSecondaries();
        };
        _timer.Start();
        _revealTimer.Start();
        if (IsPrimary)
            SyncSecondaries();
    }

    // ───────────────────────────── Other monitors ─────────────────────────────

    private bool IsPrimary => _primary == null;

    private ExtensionWindow Primary => _primary ?? this;

    /// <summary>Every strip: the primary taskbar's first.</summary>
    private List<ExtensionWindow> AllBars => [Primary, .. Primary._secondaries];

    /// <summary>What this strip's monitor is set to show, and where.</summary>
    private MonitorSettings Config => _settings.MonitorConfig(_monitor, IsPrimary);

    private bool ShowsWidgets => Config.Widgets;

    private bool ShowsPins => Config.Pins;

    /// <summary>Gives each secondary taskbar a strip (if its monitor shows anything), and closes those whose taskbar is gone.</summary>
    private void SyncSecondaries()
    {
        var trays = new List<IntPtr>();
        for (var h = Native.FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_SecondaryTrayWnd", null); h != IntPtr.Zero;
             h = Native.FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null))
        {
            if (_settings.MonitorConfig(Native.MonitorName(h), primary: false).Shown)
                trays.Add(h);
        }
        foreach (var bar in _secondaries.Where(b => !trays.Contains(b._tracker.Tray)).ToList())
        {
            _secondaries.Remove(bar);
            bar.Shutdown();
        }
        foreach (var tray in trays.Where(t => _secondaries.All(b => b._tracker.Tray != t)))
        {
            var bar = new ExtensionWindow(this, _settings, tray);
            _secondaries.Add(bar);
            bar.Start();
        }
    }

    /// <summary>Another strip changed the pins (added, removed, reordered or moved between bars): follow suit.</summary>
    private void SyncPins(List<PinItem> items)
    {
        if (_pressed != null)
        {
            _dragSequence = null; // the drag's run is out of date; drop it without saving
            EndPress();
        }
        foreach (var button in _buttons.Where(b => !items.Contains(b.Item)).ToList())
        {
            if (_hover == button)
                SetHover(null);
            if (_dropTarget == button)
                SetDropTarget(null);
            if (_shown)
                button.AnimateOut(() => _canvas.Children.Remove(button));
            else
                _canvas.Children.Remove(button);
        }
        var existing = _buttons.ToDictionary(b => b.Item);
        var added = new List<PinButton>();
        _buttons.Clear();
        foreach (var item in items)
        {
            if (!existing.TryGetValue(item, out var button))
                added.Add(button = CreateButton(item));
            _buttons.Add(button);
        }
        LayoutButtons(animate: _shown, growing: true);
        if (_shown)
            added.ForEach(b => b.AnimateIn());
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
                case "options":
                    Native.GetCursorPos(out var pt);
                    OpenOptions(pt);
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

    /// <summary>
    /// Pins <paramref name="path"/> at an index in the pin list (0 = leftmost), on a key bar or (null) the main bar.
    /// Returns the index after it.
    /// </summary>
    private int PinAt(string path, int index, string? group = null)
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
        item.Group = group;
        index = Math.Clamp(index, 0, _buttons.Count);
        AddButton(item, index, animate: _shown);
        Save();
        if (group != null || MainHideable)
        {
            // Show where it landed for a moment, even if its bar is tucked away.
            _holdRevealUntil = Environment.TickCount64 + 1500;
            Reveal(group, 1);
        }
        return index + 1;
    }

    private void AddButton(PinItem item, int index, bool animate)
    {
        var button = CreateButton(item);
        _buttons.Insert(index, button);
        LayoutButtons(animate);
        if (animate)
            button.AnimateIn();
    }

    /// <summary>A button for a pin, on the strip but not yet in the pin list.</summary>
    private PinButton CreateButton(PinItem item)
    {
        var button = new PinButton(item);
        button.SetTheme(_theme);
        if (_iconPx > 0)
            button.Configure(_slot, _height, FillInsetDip, _iconPx, _scale);
        _canvas.Children.Add(button);
        Canvas.SetTop(button, 0);
        return button;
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

    /// <summary>Writes the pin list, and has the other strips pick up the change.</summary>
    private void Save()
    {
        var items = _buttons.Select(b => b.Item).ToList();
        PinStore.Save(items);
        foreach (var bar in AllBars.Where(b => b != this))
            bar.SyncPins(items);
    }

    private void Exit()
    {
        if (!IsPrimary)
        {
            Primary.Exit();
            return;
        }
        foreach (var bar in _secondaries)
            bar.Shutdown();
        _secondaries.Clear();
        _locationDialog?.Close();
        _options?.Close();
        _trayIcon?.Dispose();
        Shutdown();
        Application.Current.Shutdown();
    }

    /// <summary>Closes this strip (on exit, or when its monitor's taskbar goes away).</summary>
    private void Shutdown()
    {
        _timer.Stop();
        _revealTimer.Stop();
        _concealTimer.Stop();
        _tracker.Dispose();
        CancelHoverTips();
        foreach (var widget in _widgets)
            widget.Stop();
        _flyout.Close();
        Close();
    }

    // ───────────────────────────── Widgets ─────────────────────────────

    /// <summary>Creates/removes widgets to match the settings. Default order beyond the pins: weather, then network.</summary>
    private void UpdateWidgets()
    {
        SyncWidgets();
        LayoutButtons(animate: true);
    }

    private void SyncWidgets()
    {
        SyncWidget<WeatherWidget>(ShowsWidgets && _settings.WeatherEnabled, () =>
        {
            var weather = new WeatherWidget(_settings);
            weather.LocationRequested += EditWeatherLocation;
            return weather;
        }, 0);
        SyncWidget<NetworkWidget>(ShowsWidgets && _settings.NetworkEnabled, () => new NetworkWidget(), 1);
    }

    private void ResetWeather()
    {
        foreach (var bar in AllBars)
            bar._widgets.OfType<WeatherWidget>().FirstOrDefault()?.Reset();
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
        if (!IsPrimary)
        {
            Primary.SetWidgetEnabled(key, enabled);
            return;
        }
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
        foreach (var bar in AllBars)
            bar.UpdateWidgets();
    }

    private void EditWeatherLocation()
    {
        if (!IsPrimary)
        {
            Primary.EditWeatherLocation();
            return;
        }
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
            foreach (var bar in AllBars)
                bar.UpdateWidgets();
            ResetWeather();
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

        // Which monitor's settings apply (known once the taskbar is found; it can also be moved to another).
        var monitor = Native.MonitorName(_tracker.Tray);
        if (monitor != _monitor)
        {
            _monitor = monitor;
            SyncWidgets();
            LayoutButtons(animate: false);
        }

        var tray = _tracker.TrayRect;
        var start = _tracker.StartRect;
        var notify = _tracker.NotifyRect;
        bool show = _tracker.Valid
            && Config.Shown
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
            _iconPx = (int)Math.Round(_settings.PinIconSize * scale);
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
        if (foreground == IntPtr.Zero)
            return true;
        var monitor = Native.MonitorFromWindow(foreground, Native.MONITOR_DEFAULTTONEAREST);
        if (monitor != Native.MonitorFromWindow(_tracker.Tray, Native.MONITOR_DEFAULTTONEAREST))
            return false;
        // The state stays "busy" while a full-screen app keeps a monitor, whichever window has the focus: a
        // borderless game on the main monitor with an ordinary window in front on this one. Only a foreground
        // window that fills this monitor itself hides this taskbar.
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        return state == 4
            || !Native.GetMonitorInfo(monitor, ref info)
            || !Native.GetWindowRect(foreground, out var r)
            || (r.Left <= info.rcMonitor.Left && r.Top <= info.rcMonitor.Top && r.Right >= info.rcMonitor.Right && r.Bottom >= info.rcMonitor.Bottom);
    }

    // ───────────────────────────── Layout ─────────────────────────────

    // This monitor's own positions, or the general ones.
    private PinPlacement PinPlace => Config.PinPlacement ?? _settings.PinPlacement;

    private WeatherPlacement WeatherPlace => Config.WeatherPlacement ?? _settings.WeatherPlacement;

    private Anchor PinAnchor => PinPlace switch
    {
        PinPlacement.BesideTray => Anchor.Tray,
        PinPlacement.TaskbarLeft => Anchor.TaskbarLeft,
        _ => Anchor.Start,
    };

    private Anchor AnchorOf(TaskbarItem item) => item is WeatherWidget
        ? WeatherPlace switch
        {
            WeatherPlacement.TaskbarLeft => Anchor.TaskbarLeft,
            WeatherPlacement.BesideTray => Anchor.Tray,
            _ => PinAnchor,
        }
        : PinAnchor;

    /// <summary>The key bar a pin belongs to, or null for the main bar (also when its bar was deleted).</summary>
    private string? GroupOf(PinButton button) =>
        button.Item.Group is { } id && _settings.PinGroups.Any(g => g.Id == id) ? id : null;

    /// <summary>Button runs go leftwards from their button (-1); the left-end run goes rightwards (+1).</summary>
    private static int Direction(Anchor anchor) => anchor == Anchor.TaskbarLeft ? 1 : -1;

    /// <summary>Where a run starts and how far it may reach.</summary>
    private (double Origin, double Limit) RunBounds(Anchor anchor) => anchor switch
    {
        Anchor.Tray => (_trayX, _groupRightX),
        Anchor.TaskbarLeft => (0, _startX),
        _ => (_startX, _startLimit),
    };

    /// <summary>
    /// The items docked at <paramref name="anchor"/>, nearest the anchor first: the showing bar's pins, with each
    /// widget at the slot it was dragged to. Widgets that were never dragged go beyond the pins, except the
    /// weather when it's placed at an anchor in its own right, which goes right next to it.
    /// </summary>
    private List<TaskbarItem> Sequence(Anchor anchor)
    {
        if (_dragSequence != null && anchor == _dragAnchor)
            return _dragSequence;
        var items = new List<TaskbarItem>();
        if (anchor == PinAnchor && ShowsPins)
        {
            var pins = _buttons.Where(b => GroupOf(b) == _activeGroup);
            items.AddRange(Direction(anchor) < 0 ? pins.Reverse() : pins);
        }
        var widgets = _widgets.Where(w => AnchorOf(w) == anchor).ToList();
        var slots = _settings.WidgetSlots;
        foreach (var widget in widgets.Where(w => slots.ContainsKey(w.Key)).OrderBy(w => slots[w.Key]))
            items.Insert(Math.Clamp(slots[widget.Key], 0, items.Count), widget);
        foreach (var widget in widgets.Where(w => !slots.ContainsKey(w.Key)))
        {
            if (widget is WeatherWidget && WeatherPlace != WeatherPlacement.WithPins)
                items.Insert(0, widget);
            else
                items.Add(widget);
        }
        return items;
    }

    /// <summary>The width an item takes in its run: a slot for pins; widgets get a small gap on each side.</summary>
    private double Footprint(TaskbarItem item) => item is Widget widget ? MeasureWidget(widget) + 2 * WidgetGapDip : _slot;

    /// <summary>
    /// Lays out every run. <paramref name="growing"/> is set when a bar grows out of (or back into) its anchor,
    /// for the staggered grow animation.
    /// </summary>
    private void LayoutButtons(bool animate, bool growing = false)
    {
        if (_activeGroup != null && _settings.PinGroups.All(g => g.Id != _activeGroup))
            _activeGroup = null;
        _growing.Clear();
        _concealed.Clear();
        _growStart = _growFar = double.NaN;

        // The left end first: the Start run may only reach as far as it ends.
        _startLimit = LayoutRun(Anchor.TaskbarLeft, animate, growing);
        LayoutRun(Anchor.Start, animate, growing);
        LayoutRun(Anchor.Tray, animate, growing);

        // The other bars' pins (every pin, on a monitor set to show none) wait, invisible, where the showing bar's pins begin.
        int dir = Direction(PinAnchor);
        foreach (var button in _buttons.Where(b => !ShowsPins || GroupOf(b) != _activeGroup))
        {
            _concealed.Add(button);
            PlaceGrowing(button, dir < 0 ? _pinEdge - _slot : _pinEdge, 0, true, animate, growing, 0);
        }

        // With nothing on the strip, keep one invisible slot so there's something to right-click or drop onto.
        _emptySlot.Visibility = _buttons.Count == 0 && _widgets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _emptySlot.Width = _slot;
        _emptySlot.Height = _height;
        double origin = RunBounds(PinAnchor).Origin;
        Canvas.SetLeft(_emptySlot, dir < 0 ? origin - _slot : origin);
    }

    /// <summary>
    /// Lays out a run from its anchor; whatever runs past the limit is hidden. When the showing bar can hide,
    /// everything from its first pin outwards is the grow path: while tucked away it waits, invisible, at the spot
    /// it grows out from, and it can't be clicked. Returns where the run ends.
    /// </summary>
    private double LayoutRun(Anchor anchor, bool animate, bool growing)
    {
        var (origin, limit) = RunBounds(anchor);
        int dir = Direction(anchor);
        var items = Sequence(anchor);
        bool pinsHere = anchor == PinAnchor;
        int firstPin = pinsHere ? items.FindIndex(i => i is PinButton) : -1;
        int growFrom = ActiveHideable ? firstPin : -1;
        double pos = origin, edge = origin;
        if (pinsHere)
            _pinEdge = origin;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            double footprint = Footprint(item), inset = item is Widget ? WidgetGapDip : 0;
            if (i == firstPin)
                edge = _pinEdge = pos;
            if (i == growFrom)
                _growStart = pos;
            double left = dir < 0 ? pos - footprint : pos;
            pos += dir * footprint;
            bool fits = dir < 0 ? left >= limit : left + footprint <= limit;
            double target = left + inset, opacity = 1, delay = 0;
            bool grows = growFrom >= 0 && i >= growFrom;
            if (grows)
            {
                _growing.Add(item);
                if (fits)
                    _growFar = dir < 0 ? left : left + footprint;
                if (!_revealed)
                {
                    _concealed.Add(item);
                    target = (dir < 0 ? edge - footprint : edge) + inset;
                    opacity = 0;
                }
                else if (growing)
                {
                    delay = (i - growFrom) * GrowStaggerMs / _growSpeed; // nearest the anchor first, like it's unrolling
                }
            }
            if (_dragging && item == _pressed)
                continue;
            PlaceGrowing(item, target, opacity, fits, animate, growing && grows, delay);
        }
        return pos;
    }

    /// <summary>Places an item, with the grow animation (slide out and fade in, or slide back and fade out) if asked.</summary>
    private void PlaceGrowing(TaskbarItem item, double x, double opacity, bool visible, bool animate, bool growing, double delay)
    {
        if (!growing)
        {
            Place(item, x, opacity, visible, animate);
            return;
        }
        item.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        if (opacity > 0)
        {
            AnimateTo(item, Canvas.LeftProperty, x, animate, GrowMs / _growSpeed, delay, new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut });
            AnimateTo(item, OpacityProperty, opacity, animate, FadeInMs / _growSpeed, delay, new QuadraticEase { EasingMode = EasingMode.EaseIn });
        }
        else
        {
            AnimateTo(item, Canvas.LeftProperty, x, animate, ShrinkMs, delay, new CubicEase { EasingMode = EasingMode.EaseIn });
            AnimateTo(item, OpacityProperty, opacity, animate, FadeOutMs, delay, new SineEase { EasingMode = EasingMode.EaseInOut });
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

    /// <summary>Whether the main bar hides at all: it grows out on hover, on its key, or either; else it's always out.</summary>
    private bool MainHideable => _settings.RevealOnHover || _settings.RevealOnKey;

    /// <summary>Key bars only ever show while summoned; the main bar as its settings say.</summary>
    private bool ActiveHideable => _activeGroup != null || MainHideable;

    /// <summary>
    /// The anchor buttons belong to Explorer and keys go to other apps, so watch the pointer and the keyboard.
    /// A key bar whose key is held (on its own) grows out in the main bar's place. The main bar grows out when the
    /// pointer is on its anchor (or, with "only when moving from it onto them", goes from the anchor on to where
    /// the icons appear), or while its own key is held. Whatever's out stays out while the pointer is anywhere
    /// between the anchor and the far end of the run (or something is in progress), and goes shortly after.
    /// </summary>
    private void PollReveal()
    {
        if (!_shown || _dragging)
            return;
        Native.GetCursorPos(out var pt);
        int Px(double x) => _rect.Left + (int)Math.Round(x * _scale);
        bool onStrip = pt.Y >= _rect.Top && pt.Y < _rect.Bottom;
        bool hasPath = !double.IsNaN(_growFar);
        bool leftward = Direction(PinAnchor) < 0;

        // The anchor, the grow path (where the icons appear), and the run (the path up to and including the anchor).
        RECT anchor;
        int pathLo, pathHi, runLo, runHi;
        if (leftward)
        {
            anchor = PinAnchor == Anchor.Tray ? _tracker.ChevronRect : _tracker.StartRect;
            pathLo = hasPath ? Px(_growFar) : anchor.Left;
            pathHi = hasPath ? Px(_growStart) : anchor.Left;
            (runLo, runHi) = (pathLo, anchor.Right);
        }
        else
        {
            // At the left end there's no button: their own spot is the anchor.
            pathLo = hasPath ? Px(_growStart) : _rect.Left;
            pathHi = hasPath ? Px(_growFar) : Px(_slot);
            (runLo, runHi) = (_rect.Left, pathHi);
            anchor = new RECT { Left = runLo, Top = _rect.Top, Right = runHi, Bottom = _rect.Bottom };
        }
        bool onAnchor = pt.X >= anchor.Left && pt.X < anchor.Right && pt.Y >= anchor.Top && pt.Y < anchor.Bottom;
        bool onRun = onStrip && pt.X >= runLo && pt.X < runHi;
        bool onPath = onStrip && pt.X >= pathLo && pt.X < pathHi;
        var tray = _tracker.TrayRect;
        bool onTaskbar = pt.X >= tray.Left && pt.X < tray.Right && pt.Y >= tray.Top && pt.Y < tray.Bottom;
        bool busy = _pressed != null || _menuOpen || Environment.TickCount64 < _holdRevealUntil
            || (_flyout.IsVisible && _flyout.Target is { } target && _growing.Contains(target));

        bool alone = !OtherKeysDown();
        bool Held(KeyTrigger trigger) => alone && IsDown(trigger.Key) && trigger.Scope switch
        {
            KeyScope.HoverAnchor => onAnchor,
            KeyScope.HoverTaskbar => onTaskbar,
            _ => true,
        };

        if (_settings.PinGroups.FirstOrDefault(g => Held(g.Trigger)) is { } summoned)
        {
            Reveal(summoned.Id, 2);
            return;
        }

        bool grow = false, quick = true;
        if (_activeGroup == null && MainHideable)
        {
            bool fromAnchor = _settings.RevealOnlyFromAnchor && leftward;
            _armed = onAnchor || (_armed && onRun);
            bool hover = _settings.RevealOnHover && (fromAnchor ? _armed && onPath : onAnchor);
            bool key = _settings.RevealOnKey && Held(_settings.RevealKey);
            grow = hover || key;
            quick = key || fromAnchor;
        }
        if (grow)
            Reveal(null, quick ? 2 : 1);
        else if ((_revealed && onRun) || busy)
            _concealTimer.Stop();
        else if (_revealed && ActiveHideable && !_concealTimer.IsEnabled)
            _concealTimer.Start();
    }

    /// <summary>Grows a bar out: a key bar (in the main bar's place) or, with null, the main bar.</summary>
    private void Reveal(string? group, double speed)
    {
        _concealTimer.Stop();
        if (_activeGroup == group && _revealed)
            return;
        _activeGroup = group;
        _revealed = true;
        _growSpeed = speed;
        LayoutButtons(animate: _shown, growing: true);
    }

    /// <summary>Tucks the showing bar away. A key bar hands back to the main bar, which comes back out if it's always shown.</summary>
    private void Conceal()
    {
        _concealTimer.Stop();
        if (!_revealed)
            return;
        _growSpeed = 1;
        if (_activeGroup != null)
        {
            _activeGroup = null;
            _revealed = !MainHideable;
        }
        else if (MainHideable)
        {
            _revealed = false;
        }
        else
        {
            return;
        }
        LayoutButtons(animate: _shown, growing: true);
    }

    /// <summary>The resting state: the main bar, out only if it's always shown.</summary>
    private void ResetReveal()
    {
        _activeGroup = null;
        _armed = false;
        _revealed = !MainHideable;
        _growSpeed = 1;
    }

    private static bool IsDown(ModifierKey key) => key switch
    {
        ModifierKey.Ctrl => Native.IsKeyDown(0x11),
        ModifierKey.LeftCtrl => Native.IsKeyDown(0xA2),
        ModifierKey.RightCtrl => Native.IsKeyDown(0xA3),
        ModifierKey.Alt => Native.IsKeyDown(0x12),
        ModifierKey.LeftAlt => Native.IsKeyDown(0xA4),
        ModifierKey.RightAlt => Native.IsKeyDown(0xA5),
        ModifierKey.Shift => Native.IsKeyDown(0x10),
        ModifierKey.LeftShift => Native.IsKeyDown(0xA0),
        ModifierKey.RightShift => Native.IsKeyDown(0xA1),
        _ => Native.IsKeyDown(0x5B) || Native.IsKeyDown(0x5C),
    };

    /// <summary>Some key besides the modifiers (and mouse buttons) is down: the modifier is part of a shortcut.</summary>
    private static bool OtherKeysDown()
    {
        for (int vk = 0x08; vk <= 0xFE; vk++)
        {
            if (vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5))
                continue;
            if (Native.IsKeyDown(vk))
                return true;
        }
        return false;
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
    private bool CanDrag(TaskbarItem item) => Sequence(AnchorOf(item)).Count > 1;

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
    }

    private void DragTo(double x)
    {
        var item = _pressed!;
        var items = _dragSequence!;
        var (origin, limit) = RunBounds(_dragAnchor);
        int dir = Direction(_dragAnchor);
        double width = item.ActualWidth, inset = item is Widget ? WidgetGapDip : 0, total = items.Sum(Footprint);
        double far = dir < 0 ? Math.Max(limit, origin - total) : Math.Min(limit, origin + total);
        double lo = Math.Min(origin, far) + inset, hi = Math.Max(origin, far) - width - inset;
        double left = Math.Clamp(x - _dragOffset, lo, Math.Max(lo, hi));
        Canvas.SetLeft(item, left);

        // Trade places with a neighbour once the dragged item's centre passes theirs.
        double center = left + width / 2, pos = origin;
        var centers = new List<double>(items.Count);
        foreach (var other in items)
        {
            double footprint = Footprint(other);
            centers.Add(pos + dir * footprint / 2);
            pos += dir * footprint;
        }
        int index = items.IndexOf(item);
        // Outward (away from the anchor) is leftwards for the button runs and rightwards at the left end.
        int swap = index + 1 < items.Count && dir * (center - centers[index + 1]) > 0 ? index + 1
            : index > 0 && dir * (center - centers[index - 1]) < 0 ? index - 1
            : -1;
        if (swap < 0)
            return;
        (items[index], items[swap]) = (items[swap], items[index]);
        LayoutButtons(animate: true);
    }

    /// <summary>
    /// Keeps a rearranged run: the showing bar's pins take the same places in the pin list in their new order,
    /// and each widget keeps its slot counted from the anchor.
    /// </summary>
    private void SaveOrder(Anchor anchor, List<TaskbarItem> items)
    {
        if (anchor == PinAnchor)
        {
            var moved = items.OfType<PinButton>().ToList();
            if (Direction(anchor) < 0)
                moved.Reverse();
            var places = _buttons.Select((b, i) => (b, i)).Where(p => moved.Contains(p.b)).Select(p => p.i).ToList();
            for (int k = 0; k < places.Count; k++)
                _buttons[places[k]] = moved[k];
        }
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is Widget widget)
                _settings.WidgetSlots[widget.Key] = i;
        }
        _settings.Save();
        Save(); // also lays out the other strips, for the widgets' new places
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
                    if (_settings.PinGroups.Count > 0)
                    {
                        var bars = menu.Submenu("Move to bar");
                        bars.Add("Main bar", () => MoveToBar(button, null), isChecked: GroupOf(button) == null);
                        foreach (var group in _settings.PinGroups)
                        {
                            string id = group.Id;
                            bars.Add(string.IsNullOrWhiteSpace(group.Name) ? "Unnamed bar" : group.Name, () => MoveToBar(button, id), isChecked: GroupOf(button) == id);
                        }
                    }
                    menu.Add(UnpinText, () => Unpin(button));
                    menu.Separator();
                }
                else if (item is Widget widget)
                {
                    widget.BuildMenu(menu);
                    menu.Separator();
                }

                menu.Add("Options…", () => OpenOptions(pt));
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

    /// <summary>The font or an icon size changed: redraw with them (widgets re-measure, and everything shifts to fit).</summary>
    private void ApplyAppearance()
    {
        AppFont.Set(_settings.FontFamily);
        TextElement.SetFontFamily(_canvas, AppFont.Family);
        _iconPx = (int)Math.Round(_settings.PinIconSize * _scale);
        foreach (var button in _buttons)
            button.Configure(_slot, _height, FillInsetDip, _iconPx, _scale);
        _widgets.OfType<WeatherWidget>().FirstOrDefault()?.ApplyIconSize();
        LayoutButtons(animate: true);
    }

    /// <summary>
    /// Moves a pin to a bar (null: the main bar) at a position among that bar's other pins, left to right, from the
    /// options. The pin list keeps one order for every bar, so it goes just before the pin it now precedes.
    /// </summary>
    private void MovePin(PinItem item, string? group, int index)
    {
        if (_buttons.FirstOrDefault(b => b.Item == item) is not { } button)
            return;
        _buttons.Remove(button);
        item.Group = group;
        var members = _buttons.Where(b => GroupOf(b) == group).ToList();
        int at = index < members.Count ? _buttons.IndexOf(members[index])
            : members.Count > 0 ? _buttons.IndexOf(members[^1]) + 1
            : _buttons.Count;
        _buttons.Insert(at, button);
        Save();
        LayoutButtons(animate: true, growing: true);
    }

    private void MoveToBar(PinButton button, string? group)
    {
        button.Item.Group = group;
        Save();
        LayoutButtons(animate: true, growing: true);
    }

    private void ShowTrayMenu(POINT at)
    {
        Action? chosen;
        _menuOpen = true;
        try
        {
            using var menu = new NativeMenu();
            menu.Add("Options…", () => OpenOptions(at), isDefault: true);
            menu.Add("Start with Windows", () => ShellIntegration.AutoStart = !ShellIntegration.AutoStart, isChecked: ShellIntegration.AutoStart);
            menu.Separator();
            menu.Add("Exit taskbar extension", Exit);
            chosen = menu.Show(_hwnd, at);
        }
        finally
        {
            _menuOpen = false;
        }
        chosen?.Invoke();
    }

    private void OpenOptions(POINT origin)
    {
        if (!IsPrimary)
        {
            Primary.OpenOptions(origin);
            return;
        }
        _options?.Close();
        var options = _options = new OptionsWindow(_settings, _theme, new OptionsActions(
            SetWidgetEnabled,
            EditWeatherLocation,
            ResetWeather,
            () =>
            {
                // Placement, reveal or monitor settings changed: back to the resting state, sliding everything into place.
                SyncSecondaries();
                foreach (var bar in AllBars)
                {
                    bar.ResetReveal();
                    bar.SyncWidgets();
                    bar.LayoutButtons(animate: true, growing: true);
                    bar.Reposition(); // the main taskbar's strip stays around, hidden, when its monitor shows nothing
                }
            },
            () => _buttons.Select(b => (b.Item, b.DisplayName)).ToList(),
            () =>
            {
                Save();
                LayoutButtons(animate: true, growing: true);
            },
            () => AllBars.ForEach(b => b.ApplyAppearance()),
            MovePin), origin);
        options.Closed += (_, _) =>
        {
            if (_options == options)
                _options = null;
        };
        options.Open();
    }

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

        // Insert into the bar that's showing, where it was dropped: after every pin whose middle is left of the drop.
        double x = e.GetPosition(_canvas).X;
        var shown = _buttons.Where(b => GroupOf(b) == _activeGroup).ToList();
        int before = shown.Count(b => b.Visibility == Visibility.Visible && !_concealed.Contains(b) && LeftOf(b) + _slot / 2 < x);
        int index = before < shown.Count ? _buttons.IndexOf(shown[before])
            : shown.Count > 0 ? _buttons.IndexOf(shown[^1]) + 1
            : _buttons.Count;
        foreach (var file in files)
            index = PinAt(file, index, _activeGroup);
    }

    // ───────────────────────────── Window messages / theme ─────────────────────────────

    private void ApplyTheme()
    {
        _theme = Theme.Load();
        _options?.Close();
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

            case TrayIcon.CallbackMessage:
                int mouse = (int)(lParam.ToInt64() & 0xFFFF);
                if (mouse is Native.WM_LBUTTONUP or Native.WM_RBUTTONUP)
                {
                    Native.GetCursorPos(out var at);
                    // Let the click finish first; the menu and the options take the foreground.
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (mouse == Native.WM_LBUTTONUP)
                            OpenOptions(at);
                        else
                            ShowTrayMenu(at);
                    });
                }
                handled = true;
                break;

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
                    _trayIcon?.Show((uint)_tracker.Dpi);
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
                        _trayIcon?.Show((uint)_tracker.Dpi);
                        if (IsPrimary)
                            SyncSecondaries();
                    });
                }
                break;
        }
        return IntPtr.Zero;
    }
}
