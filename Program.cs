using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;

namespace TaskbarExtension;

internal static class Program
{
    private const string Usage = """
        TaskbarExtension                 Start (registers the "Pin to taskbar extension" menu entry)
        TaskbarExtension pin <path>      Pin a file, folder or shortcut
        TaskbarExtension unpin <path>    Unpin it again
        TaskbarExtension options         Open the options
        TaskbarExtension exit            Close the running instance
        TaskbarExtension --setup         Install for the current user (also when named *Setup*.exe)
        TaskbarExtension --uninstall     Uninstall (add --quiet for no UI)
        TaskbarExtension --unregister    Remove the menu entry and autostart, then exit
        """;

    [STAThread]
    private static int Main(string[] args)
    {
        bool quiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
            return RunSetup(uninstall: true, quiet);
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
        if (args.Any(a => a.Equals("--setup", StringComparison.OrdinalIgnoreCase))
            || name.Contains("setup", StringComparison.OrdinalIgnoreCase))
            return RunSetup(uninstall: false, quiet);

        string? message = null;
        if (args.Length > 0)
        {
            switch (args[0].ToLowerInvariant())
            {
                case "pin" or "unpin" when args.Length > 1:
                    message = string.Join("\n", args.Skip(1).Select(path => $"{args[0].ToLowerInvariant()}\t{path}"));
                    break;
                case "exit" or "options":
                    message = args[0].ToLowerInvariant();
                    break;
                case "--unregister":
                    ShellIntegration.Unregister();
                    Ipc.Send("exit", 1000);
                    return 0;
                default:
                    ShowUsage();
                    return 1;
            }
        }

        using var mutex = new Mutex(true, Ipc.MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // Explorer's "Pin to taskbar extension" lands here: hand the request to the running instance.
            if (message != null)
            {
                // Lets the running instance bring its options window to the front.
                Native.AllowSetForegroundWindow(-1);
                Ipc.Send(message, 10_000);
            }
            return 0;
        }
        if (message == "exit")
            return 0;

        RunApp(message);
        GC.KeepAlive(mutex);
        return 0;
    }

    // WPF lives in separate methods so the quick forwarding path above doesn't have to load it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunApp(string? message)
    {
        try
        {
            ShellIntegration.Register();
        }
        catch
        {
            // Pinning via drag & drop still works without the menu entry.
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new ExtensionWindow();
        Ipc.StartServer(m => app.Dispatcher.BeginInvoke(() => window.HandleMessage(m)));
        app.Startup += (_, _) =>
        {
            window.Start();
            if (message != null)
                window.HandleMessage(message);
        };
        app.Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSetup(bool uninstall, bool quiet)
    {
        if (quiet)
        {
            if (uninstall)
                Installer.Uninstall(removeUserData: false, _ => { });
            else
                Installer.Install(autoStart: true, startMenuShortcut: true, _ => { });
            return 0;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        return app.Run(new SetupWindow(uninstall));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ShowUsage() => MessageBox.Show(Usage, "Taskbar Extension");
}
