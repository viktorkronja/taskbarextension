using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaskbarExtension;

[ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    void BindToHandler(IntPtr pbc, [In] ref Guid bhid, [In] ref Guid riid, out IntPtr ppv);
    void GetParent(out IShellItem parent);
    void GetDisplayName(uint sigdn, out IntPtr name);
    void GetAttributes(uint mask, out uint attributes);
    void Compare(IShellItem other, uint hint, out int order);
}

[ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItemImageFactory
{
    [PreserveSig]
    int GetImage(SIZE size, int flags, out IntPtr hbitmap);
}

[ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellLinkW
{
    void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr findData, uint flags);
    void GetIDList(out IntPtr pidl);
    void SetIDList(IntPtr pidl);
    void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
    void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
    void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
    void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
    void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
    void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
    void GetHotkey(out short hotkey);
    void SetHotkey(short hotkey);
    void GetShowCmd(out int showCmd);
    void SetShowCmd(int showCmd);
    void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int cch, out int iconIndex);
    void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
    void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
    void Resolve(IntPtr hwnd, uint flags);
    void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
}

[ComImport, Guid("00021401-0000-0000-C000-000000000046"), ClassInterface(ClassInterfaceType.None)]
internal class ShellLinkObject;

[ComImport, Guid("000214e4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IContextMenu
{
    [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
    [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX info);
    [PreserveSig] int GetCommandString(UIntPtr cmd, uint type, IntPtr reserved, IntPtr name, uint cch);
}

[ComImport, Guid("000214f4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IContextMenu2
{
    [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
    [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX info);
    [PreserveSig] int GetCommandString(UIntPtr cmd, uint type, IntPtr reserved, IntPtr name, uint cch);
    [PreserveSig] int HandleMenuMsg(uint msg, IntPtr wParam, IntPtr lParam);
}

[ComImport, Guid("bcfce0a0-ec17-11d0-8d10-00a0c90f2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IContextMenu3
{
    [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
    [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX info);
    [PreserveSig] int GetCommandString(UIntPtr cmd, uint type, IntPtr reserved, IntPtr name, uint cch);
    [PreserveSig] int HandleMenuMsg(uint msg, IntPtr wParam, IntPtr lParam);
    [PreserveSig] int HandleMenuMsg2(uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result);
}

[StructLayout(LayoutKind.Sequential)]
internal struct CMINVOKECOMMANDINFOEX
{
    public int cbSize;
    public uint fMask;
    public IntPtr hwnd;
    public IntPtr lpVerb;
    public IntPtr lpParameters;
    public IntPtr lpDirectory;
    public int nShow;
    public uint dwHotKey;
    public IntPtr hIcon;
    public IntPtr lpTitle;
    public IntPtr lpVerbW;
    public IntPtr lpParametersW;
    public IntPtr lpDirectoryW;
    public IntPtr lpTitleW;
    public POINT ptInvoke;
}

/// <summary>An executable a pinned item launches, used for "open with" drops.</summary>
internal sealed record AppTarget(string Exe, string Arguments, string? WorkingDirectory);

internal static class ShellItems
{
    private const int SIIGBF_ICONONLY = 0x4;
    private const uint SIGDN_NORMALDISPLAY = 0;
    private static readonly Guid IID_IShellItem = typeof(IShellItem).GUID;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    [return: MarshalAs(UnmanagedType.Interface)]
    private static extern IShellItem SHCreateItemFromParsingName(string path, IntPtr bindCtx, [In] ref Guid riid);

    public static IShellItem? Create(string path)
    {
        try
        {
            var iid = IID_IShellItem;
            return SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Returns a 32bpp premultiplied HBITMAP of the item's icon; the caller owns it.</summary>
    public static IntPtr GetIconBitmap(string path, int px)
    {
        var item = Create(path);
        if (item == null)
            return IntPtr.Zero;
        try
        {
            var factory = (IShellItemImageFactory)item;
            return factory.GetImage(new SIZE { cx = px, cy = px }, SIIGBF_ICONONLY, out var hbitmap) == 0 ? hbitmap : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    public static ImageSource? GetIcon(string path, int px)
    {
        var hbitmap = GetIconBitmap(path, px);
        if (hbitmap == IntPtr.Zero)
            return GetFallbackIcon(path, px);
        try
        {
            return ToBitmapSource(hbitmap);
        }
        finally
        {
            Native.DeleteObject(hbitmap);
        }
    }

    private static ImageSource? GetFallbackIcon(string path, int px)
    {
        // Missing targets still get a sensible generic icon, like a broken taskbar pin.
        var generic = Directory.Exists(path) || path.EndsWith('\\') ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : Path.Combine(Environment.SystemDirectory, "shell32.dll");
        return path.Equals(generic, StringComparison.OrdinalIgnoreCase) ? null : GetIcon(generic, px);
    }

    private static BitmapSource? ToBitmapSource(IntPtr hbitmap)
    {
        if (Native.GetObject(hbitmap, Marshal.SizeOf<BITMAP>(), out var bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight == 0)
            return null;

        int width = bm.bmWidth, height = Math.Abs(bm.bmHeight);
        var info = new BITMAPINFO
        {
            biSize = 40,
            biWidth = width,
            biHeight = -height, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        var pixels = new byte[width * height * 4];
        var dc = Native.GetDC(IntPtr.Zero);
        try
        {
            if (Native.GetDIBits(dc, hbitmap, 0, (uint)height, pixels, ref info, 0) == 0)
                return null;
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, dc);
        }

        // The shell normally hands back premultiplied alpha, but some icons come without any alpha
        // at all or with straight alpha. Detect both so edges render cleanly.
        bool anyAlpha = false, straight = false;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte a = pixels[i + 3];
            if (a != 0)
                anyAlpha = true;
            if (pixels[i] > a || pixels[i + 1] > a || pixels[i + 2] > a)
                straight = true;
        }
        if (!anyAlpha)
        {
            for (int i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
        }

        var format = !anyAlpha || straight ? PixelFormats.Bgra32 : PixelFormats.Pbgra32;
        var source = BitmapSource.Create(width, height, 96, 96, format, null, pixels, width * 4);
        source.Freeze();
        return source;
    }

    public static string GetDisplayName(string path)
    {
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            try
            {
                var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                if (!string.IsNullOrEmpty(description))
                    return description;
            }
            catch
            {
            }
        }

        var item = Create(path);
        if (item != null)
        {
            try
            {
                item.GetDisplayName(SIGDN_NORMALDISPLAY, out var ptr);
                try
                {
                    var name = Marshal.PtrToStringUni(ptr);
                    if (!string.IsNullOrEmpty(name))
                        return name;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(ptr);
                }
            }
            catch
            {
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }

        var fallback = Path.GetFileNameWithoutExtension(path.TrimEnd('\\'));
        return string.IsNullOrEmpty(fallback) ? path : fallback;
    }
}

internal static class ShellLink
{
    public static void Create(string lnkPath, string target, string description, string? workingDirectory = null)
    {
        object link = new ShellLinkObject();
        try
        {
            var shellLink = (IShellLinkW)link;
            shellLink.SetPath(target);
            shellLink.SetDescription(description);
            shellLink.SetIconLocation(target, 0);
            if (workingDirectory != null)
                shellLink.SetWorkingDirectory(workingDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(lnkPath)!);
            ((IPersistFile)link).Save(lnkPath, true);
        }
        finally
        {
            Marshal.ReleaseComObject(link);
        }
    }

    public static (string Path, string Arguments, string WorkingDirectory)? Read(string lnkPath)
    {
        object? link = null;
        try
        {
            link = new ShellLinkObject();
            ((IPersistFile)link).Load(lnkPath, 0);
            var shellLink = (IShellLinkW)link;
            var path = new StringBuilder(1024);
            var args = new StringBuilder(4096);
            var dir = new StringBuilder(1024);
            shellLink.GetPath(path, path.Capacity, IntPtr.Zero, 0);
            shellLink.GetArguments(args, args.Capacity);
            shellLink.GetWorkingDirectory(dir, dir.Capacity);
            return (path.ToString(), args.ToString(), dir.ToString());
        }
        catch
        {
            return null;
        }
        finally
        {
            if (link != null)
                Marshal.ReleaseComObject(link);
        }
    }
}

/// <summary>The full Explorer context menu for a pinned item (Shift+right-click, like the real taskbar).</summary>
internal static class ShellContextMenu
{
    private const uint FirstId = 1;
    private const uint LastId = 0x6FFF;
    private const uint CMF_NORMAL = 0x0;
    private const uint CMF_EXTENDEDVERBS = 0x100;
    private const uint CMIC_MASK_UNICODE = 0x4000;
    private const uint CMIC_MASK_PTINVOKE = 0x20000000;
    private static readonly Guid BHID_SFUIObject = new("3981e225-f559-11d3-8e3a-00c04f6837d5");

    private static IContextMenu2? s_menu2;
    private static IContextMenu3? s_menu3;

    /// <summary>Shows Explorer's context menu for <paramref name="path"/> and runs the chosen command.</summary>
    public static void Show(IntPtr hwnd, string path, POINT pt)
    {
        var item = ShellItems.Create(path);
        if (item == null)
            return;

        object? handler = null;
        var menu = Native.CreatePopupMenu();
        try
        {
            var bhid = BHID_SFUIObject;
            var iid = typeof(IContextMenu).GUID;
            item.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out var ptr);
            handler = Marshal.GetObjectForIUnknown(ptr);
            Marshal.Release(ptr);
            var contextMenu = (IContextMenu)handler;

            contextMenu.QueryContextMenu(menu, 0, FirstId, LastId, CMF_NORMAL | CMF_EXTENDEDVERBS);

            s_menu2 = handler as IContextMenu2;
            s_menu3 = handler as IContextMenu3;
            Native.SetForegroundWindow(hwnd);
            int cmd = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_BOTTOMALIGN, pt.X, pt.Y, hwnd, IntPtr.Zero);
            Native.PostMessage(hwnd, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            s_menu2 = null;
            s_menu3 = null;

            if (cmd >= FirstId && cmd <= LastId)
            {
                var info = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE,
                    hwnd = hwnd,
                    lpVerb = (IntPtr)(cmd - FirstId),
                    lpVerbW = (IntPtr)(cmd - FirstId),
                    nShow = 1,
                    ptInvoke = pt,
                };
                Native.AllowSetForegroundWindow(-1);
                contextMenu.InvokeCommand(ref info);
            }
        }
        catch
        {
        }
        finally
        {
            s_menu2 = null;
            s_menu3 = null;
            Native.DestroyMenu(menu);
            if (handler != null)
                Marshal.ReleaseComObject(handler);
            Marshal.ReleaseComObject(item);
        }
    }

    /// <summary>Forwards owner-draw/submenu messages so "Send to", "Open with" etc. populate.</summary>
    public static bool TryHandleMessage(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (msg is not (Native.WM_INITMENUPOPUP or Native.WM_DRAWITEM or Native.WM_MEASUREITEM or Native.WM_MENUCHAR))
            return false;
        try
        {
            if (s_menu3 != null)
                return s_menu3.HandleMenuMsg2((uint)msg, wParam, lParam, out result) == 0;
            if (s_menu2 != null)
                return s_menu2.HandleMenuMsg((uint)msg, wParam, lParam) == 0;
        }
        catch
        {
        }
        return false;
    }
}

/// <summary>A small wrapper around a native popup menu (matches the system's menus). Items carry their own actions.</summary>
internal sealed class NativeMenu : IDisposable
{
    private readonly NativeMenu? _root;
    private readonly Dictionary<uint, Action> _actions;
    private readonly List<IntPtr> _bitmaps;
    private uint _nextId = 1;

    public NativeMenu()
    {
        _actions = new();
        _bitmaps = new();
    }

    private NativeMenu(NativeMenu root)
    {
        _root = root;
        _actions = root._actions;
        _bitmaps = root._bitmaps;
    }

    public IntPtr Handle { get; } = Native.CreatePopupMenu();

    private NativeMenu Root => _root ?? this;

    public static void ApplyTheme(IntPtr hwnd, bool light)
    {
        try
        {
            Native.SetPreferredAppMode(light ? 3 /* ForceLight */ : 2 /* ForceDark */);
            Native.AllowDarkModeForWindow(hwnd, !light);
            Native.FlushMenuThemes();
        }
        catch
        {
            // Undocumented API; menus just stay in the default theme if it's unavailable.
        }
    }

    public NativeMenu Add(string text, Action action, bool isDefault = false, bool isChecked = false, bool enabled = true, IntPtr bitmap = default)
    {
        uint id = Root._nextId++;
        _actions[id] = action;
        uint flags = Native.MF_STRING | (isChecked ? Native.MF_CHECKED : 0) | (enabled ? 0 : Native.MF_GRAYED);
        Native.AppendMenu(Handle, flags, (UIntPtr)id, text.Replace("&", "&&"));
        if (isDefault)
            Native.SetMenuDefaultItem(Handle, id, 0);
        if (bitmap != IntPtr.Zero)
        {
            _bitmaps.Add(bitmap);
            var info = new MENUITEMINFO { cbSize = Marshal.SizeOf<MENUITEMINFO>(), fMask = Native.MIIM_BITMAP, hbmpItem = bitmap };
            Native.SetMenuItemInfo(Handle, id, false, ref info);
        }
        return this;
    }

    public NativeMenu Submenu(string text)
    {
        var submenu = new NativeMenu(Root);
        Native.AppendMenu(Handle, Native.MF_POPUP, (UIntPtr)(ulong)submenu.Handle, text);
        return submenu;
    }

    public NativeMenu Separator()
    {
        Native.AppendMenu(Handle, Native.MF_SEPARATOR, UIntPtr.Zero, null);
        return this;
    }

    /// <summary>Shows the menu and returns the chosen item's action (run it after disposing the menu).</summary>
    public Action? Show(IntPtr hwnd, POINT pt)
    {
        Native.SetForegroundWindow(hwnd);
        int cmd = Native.TrackPopupMenuEx(Handle, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_BOTTOMALIGN, pt.X, pt.Y, hwnd, IntPtr.Zero);
        Native.PostMessage(hwnd, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);
        return cmd > 0 && _actions.TryGetValue((uint)cmd, out var action) ? action : null;
    }

    public void Dispose()
    {
        if (_root != null)
            return;
        // Destroying the root menu also destroys attached submenus.
        Native.DestroyMenu(Handle);
        foreach (var bitmap in _bitmaps)
            Native.DeleteObject(bitmap);
    }
}
