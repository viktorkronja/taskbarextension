using System.Windows.Automation;

namespace TaskbarExtension;

/// <summary>
/// Follows a taskbar (the primary one, or a secondary monitor's), its Start button and the notification area. With StartAllBack (or the Windows 10
/// taskbar) those are real windows, so we get precise location-change events for them. On the stock Windows 11
/// taskbar they're XAML, so we fall back to UI Automation (polled).
/// </summary>
internal sealed class TaskbarTracker : IDisposable
{
    private readonly Native.WinEventProc _proc;
    private readonly IntPtr _foregroundHook;
    private IntPtr _locationHook;
    private IntPtr _start;
    private IntPtr _notify;
    private IntPtr _chevron;
    private readonly UiaElement _uiaStart = new("StartButton");
    private readonly UiaElement _uiaChevron = new("SystemTrayIcon"); // "Show hidden icons"

    // A secondary monitor's taskbar (Shell_SecondaryTrayWnd) to follow; zero follows the primary one.
    private readonly IntPtr _fixedTray;

    public TaskbarTracker(IntPtr tray = default)
    {
        _fixedTray = tray;
        _proc = OnWinEvent;
        _foregroundHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
    }

    public event Action? Changed;
    public event Action? ForegroundChanged;

    public IntPtr Tray { get; private set; }
    public RECT TrayRect { get; private set; }
    public RECT StartRect { get; private set; }

    /// <summary>The notification area, starting at the "Show hidden icons" chevron.</summary>
    public RECT NotifyRect { get; private set; }

    /// <summary>The "Show hidden icons" button itself (a taskbar-height square at the tray's edge if not found).</summary>
    public RECT ChevronRect { get; private set; }
    public int Dpi { get; private set; } = 96;
    public bool Valid { get; private set; }

    /// <summary>Re-discovers the taskbar windows (call after Explorer restarts).</summary>
    public void Attach()
    {
        Find();
        Update();
    }

    private void Find()
    {
        if (_locationHook != IntPtr.Zero)
        {
            Native.UnhookWinEvent(_locationHook);
            _locationHook = IntPtr.Zero;
        }

        Tray = _fixedTray != IntPtr.Zero ? _fixedTray : Native.FindWindow("Shell_TrayWnd", null);
        if (!Native.IsWindow(Tray))
            Tray = IntPtr.Zero;
        _start = Tray != IntPtr.Zero ? Native.FindWindowEx(Tray, IntPtr.Zero, "Start", null) : IntPtr.Zero;
        _notify = Tray != IntPtr.Zero ? Native.FindWindowEx(Tray, IntPtr.Zero, "TrayNotifyWnd", null) : IntPtr.Zero;
        // StartAllBack's chevron, then the classic taskbar's.
        _chevron = _notify == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowEx(_notify, IntPtr.Zero, "SIBTrayButton", null);
        if (_chevron == IntPtr.Zero && _notify != IntPtr.Zero)
            _chevron = Native.FindWindowEx(_notify, IntPtr.Zero, "Button", null);
        _uiaStart.Reset();
        _uiaChevron.Reset();

        if (Tray != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(Tray, out var pid);
            _locationHook = Native.SetWinEventHook(Native.EVENT_OBJECT_LOCATIONCHANGE, Native.EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, _proc, pid, 0, Native.WINEVENT_OUTOFCONTEXT);
        }
    }

    public void Update()
    {
        // A secondary taskbar that's gone stays gone (its strip is closed); the primary one is looked up again.
        if (Native.IsWindow(Tray) ? _start != IntPtr.Zero && !Native.IsWindow(_start) : _fixedTray == IntPtr.Zero || Tray != IntPtr.Zero)
            Find();

        bool valid = false;
        RECT tray = default, start = default, notify = default, chevron = default;
        if (Tray != IntPtr.Zero && Native.IsWindowVisible(Tray) && Native.GetWindowRect(Tray, out tray))
        {
            valid = _start != IntPtr.Zero
                ? Native.IsWindowVisible(_start) && Native.GetWindowRect(_start, out start)
                : _uiaStart.TryGetRect(Tray, out start);
            bool hasNotify = _notify != IntPtr.Zero && Native.IsWindowVisible(_notify) && Native.GetWindowRect(_notify, out notify) && notify.Width > 0;
            if (!hasNotify && !_uiaChevron.TryGetRect(Tray, out notify))
                notify = tray with { Left = tray.Right }; // not found: treat the right end as the edge
            if (hasNotify && !(_chevron != IntPtr.Zero && Native.IsWindowVisible(_chevron) && Native.GetWindowRect(_chevron, out chevron) && chevron.Width > 0))
                chevron = notify with { Right = notify.Left + notify.Height };
            else if (!hasNotify)
                chevron = notify; // the UI Automation fallback found the chevron itself
        }
        valid &= start.Width > 0 && start.Height > 0;

        int dpi = Tray != IntPtr.Zero ? (int)Native.GetDpiForWindow(Tray) : 96;
        if (dpi <= 0)
            dpi = 96;

        if (valid == Valid && tray == TrayRect && start == StartRect && notify == NotifyRect && chevron == ChevronRect && dpi == Dpi)
            return;

        Valid = valid;
        TrayRect = tray;
        StartRect = start;
        NotifyRect = notify;
        ChevronRect = chevron;
        Dpi = dpi;
        Changed?.Invoke();
    }

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (evt == Native.EVENT_SYSTEM_FOREGROUND)
            ForegroundChanged?.Invoke();
        else if (idObject == Native.OBJID_WINDOW && hwnd != IntPtr.Zero && (hwnd == Tray || hwnd == _start || hwnd == _notify || hwnd == _chevron))
            Update();
    }

    public void Dispose()
    {
        if (_locationHook != IntPtr.Zero)
            Native.UnhookWinEvent(_locationHook);
        if (_foregroundHook != IntPtr.Zero)
            Native.UnhookWinEvent(_foregroundHook);
        _locationHook = IntPtr.Zero;
    }
}

/// <summary>A taskbar element found through UI Automation by its id; the search is retried every few seconds.</summary>
internal sealed class UiaElement(string automationId)
{
    private AutomationElement? _element;
    private long _nextSearch;

    public void Reset()
    {
        _element = null;
        _nextSearch = 0;
    }

    public bool TryGetRect(IntPtr tray, out RECT rect)
    {
        rect = default;
        if (_element == null && Environment.TickCount64 >= _nextSearch)
        {
            _nextSearch = Environment.TickCount64 + 3000;
            try
            {
                _element = AutomationElement.FromHandle(tray).FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
            }
            catch
            {
                _element = null;
            }
        }
        if (_element == null)
            return false;

        try
        {
            var r = _element.Current.BoundingRectangle;
            if (r.IsEmpty)
                return false;
            rect = new RECT { Left = (int)r.Left, Top = (int)r.Top, Right = (int)r.Right, Bottom = (int)r.Bottom };
            return true;
        }
        catch
        {
            _element = null;
            return false;
        }
    }
}
