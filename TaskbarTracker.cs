using System.Windows.Automation;

namespace TaskbarExtension;

/// <summary>
/// Follows the primary taskbar and its Start button. With StartAllBack (or the Windows 10 taskbar) the Start
/// button is a real window, so we get precise location-change events for it. On the stock Windows 11 taskbar
/// it's XAML, so we fall back to UI Automation (polled).
/// </summary>
internal sealed class TaskbarTracker : IDisposable
{
    private readonly Native.WinEventProc _proc;
    private readonly IntPtr _foregroundHook;
    private IntPtr _locationHook;
    private IntPtr _start;
    private AutomationElement? _uiaStart;
    private long _nextUiaSearch;

    public TaskbarTracker()
    {
        _proc = OnWinEvent;
        _foregroundHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
    }

    public event Action? Changed;
    public event Action? ForegroundChanged;

    public IntPtr Tray { get; private set; }
    public RECT TrayRect { get; private set; }
    public RECT StartRect { get; private set; }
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

        Tray = Native.FindWindow("Shell_TrayWnd", null);
        _start = Tray != IntPtr.Zero ? Native.FindWindowEx(Tray, IntPtr.Zero, "Start", null) : IntPtr.Zero;
        _uiaStart = null;
        _nextUiaSearch = 0;

        if (Tray != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(Tray, out var pid);
            _locationHook = Native.SetWinEventHook(Native.EVENT_OBJECT_LOCATIONCHANGE, Native.EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, _proc, pid, 0, Native.WINEVENT_OUTOFCONTEXT);
        }
    }

    public void Update()
    {
        if (!Native.IsWindow(Tray) || (_start != IntPtr.Zero && !Native.IsWindow(_start)))
            Find();

        bool valid = false;
        RECT tray = default, start = default;
        if (Tray != IntPtr.Zero && Native.IsWindowVisible(Tray) && Native.GetWindowRect(Tray, out tray))
        {
            valid = _start != IntPtr.Zero
                ? Native.IsWindowVisible(_start) && Native.GetWindowRect(_start, out start)
                : TryGetUiaStart(out start);
        }
        valid &= start.Width > 0 && start.Height > 0;

        int dpi = Tray != IntPtr.Zero ? (int)Native.GetDpiForWindow(Tray) : 96;
        if (dpi <= 0)
            dpi = 96;

        if (valid == Valid && tray == TrayRect && start == StartRect && dpi == Dpi)
            return;

        Valid = valid;
        TrayRect = tray;
        StartRect = start;
        Dpi = dpi;
        Changed?.Invoke();
    }

    private bool TryGetUiaStart(out RECT rect)
    {
        rect = default;
        if (_uiaStart == null && Environment.TickCount64 >= _nextUiaSearch)
        {
            _nextUiaSearch = Environment.TickCount64 + 3000;
            try
            {
                _uiaStart = AutomationElement.FromHandle(Tray).FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "StartButton"));
            }
            catch
            {
                _uiaStart = null;
            }
        }
        if (_uiaStart == null)
            return false;

        try
        {
            var r = _uiaStart.Current.BoundingRectangle;
            if (r.IsEmpty)
                return false;
            rect = new RECT { Left = (int)r.Left, Top = (int)r.Top, Right = (int)r.Right, Bottom = (int)r.Bottom };
            return true;
        }
        catch
        {
            _uiaStart = null;
            return false;
        }
    }

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (evt == Native.EVENT_SYSTEM_FOREGROUND)
            ForegroundChanged?.Invoke();
        else if (idObject == Native.OBJID_WINDOW && hwnd != IntPtr.Zero && (hwnd == Tray || hwnd == _start))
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
