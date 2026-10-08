using System.Runtime.InteropServices;

namespace TaskbarExtension;

/// <summary>
/// The app's icon in the notification area: click it for the options, right-click for a menu. Its messages
/// arrive at the strip's window as <see cref="CallbackMessage"/>.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    public const int CallbackMessage = Native.WM_APP + 1;

    private readonly IntPtr _hwnd;
    private IntPtr _icon;
    private bool _added;

    public TrayIcon(IntPtr hwnd) => _hwnd = hwnd;

    /// <summary>Adds the icon, or refreshes it for a new DPI, or puts it back after Explorer restarted.</summary>
    public void Show(uint dpi)
    {
        var icon = Native.LoadAppIcon(dpi);
        if (icon != IntPtr.Zero)
        {
            if (_icon != IntPtr.Zero)
                Native.DestroyIcon(_icon);
            _icon = icon;
        }
        var data = Data();
        data.uFlags = Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP;
        // After an Explorer restart the old icon is gone and modifying it fails; add it anew.
        _added = (_added && Native.Shell_NotifyIcon(Native.NIM_MODIFY, ref data)) || Native.Shell_NotifyIcon(Native.NIM_ADD, ref data);
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = Data();
            Native.Shell_NotifyIcon(Native.NIM_DELETE, ref data);
            _added = false;
        }
        if (_icon != IntPtr.Zero)
        {
            Native.DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    private NOTIFYICONDATA Data() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = "Taskbar Extension",
        szInfo = "",
        szInfoTitle = "",
    };
}
