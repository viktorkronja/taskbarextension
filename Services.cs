using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using Microsoft.Win32;

namespace TaskbarExtension;

internal sealed class PinItem
{
    /// <summary>What gets launched. Shortcuts are copied into our own folder, like the taskbar does.</summary>
    public string Path { get; set; } = "";

    /// <summary>What the user originally pinned, used to detect duplicates.</summary>
    public string Source { get; set; } = "";

    /// <summary>The key bar it belongs to (<see cref="PinGroup.Id"/>), or null for the main bar.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; set; }
}

internal static class PinStore
{
    private static readonly string[] CopiedExtensions = [".lnk", ".url", ".appref-ms"];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DataDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TaskbarExtension");
    private static string PinsFile => Path.Combine(DataDir, "pins.json");
    private static string PinnedDir => Path.Combine(DataDir, "Pinned");

    public static List<PinItem> Load()
    {
        try
        {
            return JsonSerializer.Deserialize<List<PinItem>>(File.ReadAllText(PinsFile)) ?? new();
        }
        catch
        {
            return new();
        }
    }

    public static void Save(IEnumerable<PinItem> items)
    {
        var list = items.ToList();
        try
        {
            Directory.CreateDirectory(DataDir);
            var temp = PinsFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(list, JsonOptions));
            File.Move(temp, PinsFile, overwrite: true);

            // Plain list for the Explorer menu handler, so it can offer "Unpin" for pinned items.
            var paths = list.SelectMany(i => new[] { i.Source, i.Path }).Distinct(StringComparer.OrdinalIgnoreCase);
            File.WriteAllLines(PinnedListFile + ".tmp", paths, new UTF8Encoding(false));
            File.Move(PinnedListFile + ".tmp", PinnedListFile, overwrite: true);
        }
        catch
        {
        }
    }

    private static string PinnedListFile => Path.Combine(DataDir, "pinned.txt");

    public static PinItem? Create(string source)
    {
        if (!File.Exists(source) && !Directory.Exists(source))
            return null;

        var ext = Path.GetExtension(source);
        if (File.Exists(source) && CopiedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                Directory.CreateDirectory(PinnedDir);
                var name = Path.GetFileNameWithoutExtension(source);
                var dest = Path.Combine(PinnedDir, name + ext);
                for (int i = 2; File.Exists(dest); i++)
                    dest = Path.Combine(PinnedDir, $"{name} ({i}){ext}");
                File.Copy(source, dest);
                return new PinItem { Path = dest, Source = source };
            }
            catch
            {
                // Fall back to pinning the original shortcut in place.
            }
        }
        return new PinItem { Path = source, Source = source };
    }

    public static void Release(PinItem item)
    {
        try
        {
            if (Path.GetDirectoryName(item.Path) is { } dir && dir.Equals(PinnedDir, StringComparison.OrdinalIgnoreCase))
                File.Delete(item.Path);
        }
        catch
        {
        }
    }
}

internal static class Launcher
{
    private static readonly string[] AppExtensions = [".exe", ".lnk", ".url", ".appref-ms", ".bat", ".cmd", ".com", ".msc"];
    private static readonly string[] ElevatableExtensions = [".exe", ".lnk", ".bat", ".cmd", ".com", ".msc"];

    public static bool IsAppFile(string path) => AppExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool CanElevate(string path) => ElevatableExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static AppTarget? ResolveApp(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return new AppTarget(path, "", Path.GetDirectoryName(path));
        if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) && ShellLink.Read(path) is { } link
            && link.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return new AppTarget(link.Path, link.Arguments, string.IsNullOrEmpty(link.WorkingDirectory) ? Path.GetDirectoryName(link.Path) : link.WorkingDirectory);
        return null;
    }

    public static void Open(string path, bool elevated = false) => Run(() =>
    {
        var psi = new ProcessStartInfo(path) { UseShellExecute = true, ErrorDialog = true };
        if (elevated)
            psi.Verb = "runas";
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            psi.WorkingDirectory = Path.GetDirectoryName(path) ?? "";
        return psi;
    });

    public static void OpenWith(AppTarget app, IEnumerable<string> files) => Run(() =>
    {
        var args = string.Join(" ", files.Select(f => $"\"{f}\""));
        return new ProcessStartInfo(app.Exe)
        {
            UseShellExecute = true,
            ErrorDialog = true,
            Arguments = string.IsNullOrWhiteSpace(app.Arguments) ? args : $"{app.Arguments} {args}",
            WorkingDirectory = app.WorkingDirectory ?? "",
        };
    });

    public static void OpenUrl(string url) => Run(() => new ProcessStartInfo(url) { UseShellExecute = true });

    public static void ShowInFolder(string path)
    {
        var target = path;
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && ShellLink.Read(path) is { } link
            && (File.Exists(link.Path) || Directory.Exists(link.Path)))
            target = link.Path;
        Run(() => new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
    }

    private static void Run(Func<ProcessStartInfo> create)
    {
        // We received the click, so we may hand foreground rights to whatever we launch.
        Native.AllowSetForegroundWindow(-1);
        var thread = new Thread(() =>
        {
            try
            {
                Process.Start(create())?.Dispose();
            }
            catch (Win32Exception)
            {
                // ShellExecute already showed its own error dialog (or the user cancelled UAC).
            }
            catch
            {
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }
}

internal static class ShellIntegration
{
    public const string VerbText = "Pin to taskbar extension";
    private const string VerbKey = "TaskbarExtension.Pin";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "TaskbarExtension";
    private const string HandlerDll = "TaskbarExtensionShell.dll";

    // Must match ShellExt.cpp. The context-menu key is named after the CLSID itself, which sorts right after
    // Windows' "Taskband Pin" handler {90AA3A4E-...}; that puts our item directly below "Pin to taskbar".
    private const string HandlerClsid = "{9E1F6C2A-4B7D-4E38-A5C1-7D2B8F3E6A94}";
    private static readonly string[] ShellClasses = ["*", "Directory"];

    private const int SHCNE_ASSOCCHANGED = 0x08000000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path");

    public static void Register()
    {
        bool firstRun = !Directory.Exists(PinStore.DataDir);
        var dll = Path.Combine(Path.GetDirectoryName(ExePath)!, HandlerDll);

        if (File.Exists(dll))
        {
            // Proper shell extension: shows in StartAllBack's Start menu and sits below "Pin to taskbar".
            using (var server = Registry.CurrentUser.CreateSubKey($@"Software\Classes\CLSID\{HandlerClsid}"))
            {
                server.SetValue("", "Taskbar Extension pin handler");
                using var inproc = server.CreateSubKey("InprocServer32");
                inproc.SetValue("", dll);
                inproc.SetValue("ThreadingModel", "Apartment");
            }
            foreach (var shellClass in ShellClasses)
            {
                using var handler = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{shellClass}\shellex\ContextMenuHandlers\{HandlerClsid}");
                handler.SetValue("", "Taskbar Extension");
                Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{shellClass}\shell\{VerbKey}", throwOnMissingSubKey: false);
            }
        }
        else
        {
            // Fallback when the native handler wasn't built: a plain verb (Explorer only).
            foreach (var shellClass in ShellClasses)
            {
                using var verb = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{shellClass}\shell\{VerbKey}");
                verb.SetValue("MUIVerb", VerbText);
                verb.SetValue("Icon", $"\"{ExePath}\",0");
                using var command = verb.CreateSubKey("command");
                command.SetValue("", $"\"{ExePath}\" pin \"%1\"");
            }
        }
        SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);

        Directory.CreateDirectory(PinStore.DataDir);
        if (firstRun)
            AutoStart = true;
        else if (AutoStart)
            AutoStart = true; // keep the Run entry pointing at the current exe
    }

    public static void Unregister()
    {
        foreach (var shellClass in ShellClasses)
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{shellClass}\shell\{VerbKey}", throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{shellClass}\shellex\ContextMenuHandlers\{HandlerClsid}", throwOnMissingSubKey: false);
        }
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\CLSID\{HandlerClsid}", throwOnMissingSubKey: false);
        SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
        AutoStart = false;
    }

    public static bool AutoStart
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) != null;
        }
        set => SetAutoStart(value, ExePath);
    }

    public static void SetAutoStart(bool enabled, string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(RunValue, $"\"{exePath}\"");
        else
            key.DeleteValue(RunValue, throwOnMissingValue: false);
    }
}

/// <summary>Single-instance plumbing: secondary launches ("pin X" from Explorer) forward their command.</summary>
internal static class Ipc
{
    private static readonly string Id = $"TaskbarExtension.{Environment.UserName}.{Process.GetCurrentProcess().SessionId}";

    public static string MutexName => $@"Local\{Id}";

    public static bool Send(string message, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", Id, PipeDirection.Out);
                client.Connect((int)Math.Max(1, deadline - Environment.TickCount64));
                var bytes = Encoding.UTF8.GetBytes(message);
                client.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
            catch (IOException)
            {
                if (Environment.TickCount64 >= deadline)
                    return false;
                Thread.Sleep(50);
            }
        }
    }

    public static void StartServer(Action<string> onMessage)
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(Id, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances);
                    server.WaitForConnection();
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var message = reader.ReadToEnd();
                    if (message.Length > 0)
                        onMessage(message);
                }
                catch
                {
                    Thread.Sleep(100);
                }
            }
        })
        { IsBackground = true, Name = "IPC" };
        thread.Start();
    }
}

internal sealed class Theme
{
    private Theme(bool light)
    {
        Light = light;
        // Measured against the StartAllBack taskbar: a flat, full-height fill.
        HoverFill = Brush(light ? 0x16000000u : 0x30FFFFFFu);
        PressedFill = Brush(light ? 0x0D000000u : 0x21FFFFFFu);
        TipBackground = Brush(light ? 0xFFF9F9F9u : 0xFF2B2B2Bu);
        TipBorder = Brush(light ? 0xFFE0E0E0u : 0xFF3F3F3Fu);
        TipText = Brush(light ? 0xFF1B1B1Bu : 0xFFFFFFFFu);
        TextPrimary = Brush(light ? 0xFF1B1B1Bu : 0xFFFFFFFFu);
        TextSecondary = Brush(light ? 0xFF5F5F5Fu : 0xFFC5C5C5u);
        Divider = Brush(light ? 0x1A000000u : 0x24FFFFFFu);
        // WeatherDesk's high/low arrow colours (low doubles as rain), deepened on light backgrounds.
        Warm = Brush(light ? 0xFFD2400Cu : 0xFFFF6A3Du);
        Cool = Brush(light ? 0xFF0A7FC2u : 0xFF33CCFFu);
        Accent = Brush(LoadAccent(light));
    }

    /// <summary>
    /// The accent colour for switches and selections, the way Windows 11 picks it: not the raw accent but a shade
    /// from its palette, lighter on dark backgrounds and darker on light ones, so it stands out either way.
    /// </summary>
    private static uint LoadAccent(bool light)
    {
        // Eight RGBA colours: three lighter shades, the accent, three darker shades, unused.
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
        if (key?.GetValue("AccentPalette") is byte[] { Length: >= 32 } palette)
        {
            int i = (light ? 4 : 1) * 4;
            return 0xFF000000u | (uint)palette[i] << 16 | (uint)palette[i + 1] << 8 | palette[i + 2];
        }
        return light ? 0xFF005FB8u : 0xFF60CDFFu; // Windows' own default blue, light/dark
    }

    public Brush TextPrimary { get; }
    public Brush TextSecondary { get; }
    public Brush Divider { get; }
    public Brush Warm { get; }
    public Brush Cool { get; }
    public Brush Accent { get; }

    public bool Light { get; }
    public Brush HoverFill { get; }
    public Brush PressedFill { get; }
    public Brush TipBackground { get; }
    public Brush TipBorder { get; }
    public Brush TipText { get; }

    public static Theme Load()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return new Theme(key?.GetValue("SystemUsesLightTheme") is int value && value != 0);
    }

    private static Brush Brush(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }
}
