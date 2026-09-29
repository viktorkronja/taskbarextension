using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace TaskbarExtension;

/// <summary>
/// Per-user installer. The setup program is this same executable (published as a self-contained single file
/// and named TaskbarExtension-Setup.exe): it copies itself into place and unpacks the Explorer handler DLL and
/// the package manifest it carries as embedded resources. No administrator rights are needed.
/// </summary>
internal static class Installer
{
    public const string DisplayName = "Taskbar Extension";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskbarExtension";
    private const string RunOnceKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string ShellDll = "TaskbarExtensionShell.dll";
    private const string PayloadPrefix = "Payload/";

    public static string InstallDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "TaskbarExtension");

    public static string InstalledExe => Path.Combine(InstallDir, "TaskbarExtension.exe");

    private static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), DisplayName + ".lnk");

    public static string Version { get; } = typeof(Installer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public static string? InstalledVersion
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return key?.GetValue("DisplayVersion") as string;
        }
    }

    public static bool DeveloperModeEnabled
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock");
            return key?.GetValue("AllowDevelopmentWithoutDevLicense") is int value && value != 0;
        }
    }

    /// <summary>Returns a note for the user if the Start menu / Windows 11 menu entry couldn't be registered.</summary>
    public static string? Install(bool autoStart, bool startMenuShortcut, Action<string> status)
    {
        status("Closing Taskbar Extension…");
        StopOtherInstances();

        status("Copying files…");
        Directory.CreateDirectory(InstallDir);
        RemoveLeftovers();
        MoveAsideIfLocked(Path.Combine(InstallDir, ShellDll));
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
            Retry(() => File.Copy(self, InstalledExe, overwrite: true));
        ExtractPayload();

        status("Registering with Windows…");
        string? note = RegisterPackage();
        WriteUninstallEntry();
        if (startMenuShortcut)
            ShellLink.Create(ShortcutPath, InstalledExe, "Pinned apps and widgets next to the Start button", InstallDir);
        else
            TryDelete(ShortcutPath);
        // Existing data folder = not a first run, so the app won't override the autostart choice made here.
        Directory.CreateDirectory(PinStore.DataDir);
        ShellIntegration.SetAutoStart(autoStart, InstalledExe);

        status("Starting Taskbar Extension…");
        // Its first start registers the Explorer menu handler (HKCU) for the installed location.
        Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = false, WorkingDirectory = InstallDir })?.Dispose();
        return note;
    }

    /// <summary>Returns true if some files are still in use and will be removed at the next sign-in.</summary>
    public static bool Uninstall(bool removeUserData, Action<string> status)
    {
        status("Closing Taskbar Extension…");
        StopOtherInstances();

        status("Removing Windows integration…");
        RunPowerShell("Get-AppxPackage -Name TaskbarExtension | Remove-AppxPackage");
        ShellIntegration.Unregister();
        TryDelete(ShortcutPath);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);

        status("Removing files…");
        if (removeUserData)
        {
            try
            {
                Directory.Delete(PinStore.DataDir, recursive: true);
            }
            catch
            {
            }
        }
        return ScheduleInstallDirRemoval();
    }

    private static void StopOtherInstances()
    {
        var others = Process.GetProcessesByName("TaskbarExtension").Where(p => p.Id != Environment.ProcessId).ToList();
        if (others.Count == 0)
            return;
        Ipc.Send("exit", 2000);
        foreach (var process in others)
        {
            try
            {
                if (!process.WaitForExit(5000))
                {
                    process.Kill();
                    process.WaitForExit(2000);
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    // Explorer keeps the menu handler DLL loaded. A loaded DLL can't be overwritten or deleted, but it can be
    // renamed, so updates move it aside and a later run cleans it up.
    private static void MoveAsideIfLocked(string path)
    {
        if (!File.Exists(path))
            return;
        try
        {
            File.Delete(path);
        }
        catch
        {
            File.Move(path, $"{path}.{DateTime.Now.Ticks}.old");
        }
    }

    private static void RemoveLeftovers()
    {
        foreach (var file in Directory.EnumerateFiles(InstallDir, "*.old"))
            TryDelete(file);
        // Files from framework-dependent builds (install.ps1); the installed exe is self-contained now.
        foreach (var name in new[] { "TaskbarExtension.dll", "TaskbarExtension.deps.json", "TaskbarExtension.runtimeconfig.json", "TaskbarExtension.pdb" })
            TryDelete(Path.Combine(InstallDir, name));
    }

    private static void ExtractPayload()
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(PayloadPrefix, StringComparison.Ordinal)))
        {
            var relative = name[PayloadPrefix.Length..].Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            var target = Path.Combine(InstallDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = assembly.GetManifestResourceStream(name)!;
            Retry(() =>
            {
                using var destination = File.Create(target);
                source.Position = 0;
                source.CopyTo(destination);
            });
        }
    }

    /// <summary>
    /// Registers the sparse package that puts the menu entry into StartAllBack's Start menu and the Windows 11
    /// menu. Unsigned registration needs Developer Mode; everything else works without it.
    /// </summary>
    private static string? RegisterPackage()
    {
        if (!DeveloperModeEnabled)
        {
            return "The \"Pin to taskbar extension\" entry wasn't added to the Start menu's right-click menu, because that needs "
                + "Developer Mode (Settings › System › For developers). Turn it on and run setup again to add it. "
                + "Explorer's right-click menu has the entry either way.";
        }
        var manifest = Path.Combine(InstallDir, "Package", "AppxManifest.xml");
        var error = RunPowerShell(
            "$ErrorActionPreference = 'Stop'; "
            + "Get-AppxPackage -Name TaskbarExtension | Remove-AppxPackage; "
            + $"Add-AppxPackage -Register '{Quote(manifest)}' -ExternalLocation '{Quote(InstallDir)}'");
        return error == null ? null : "Couldn't add the entry to the Start menu's right-click menu: " + error;
    }

    private static string Quote(string value) => value.Replace("'", "''");

    /// <summary>Runs a Windows PowerShell command hidden. Returns null on success, or the error text.</summary>
    private static string? RunPowerShell(string command)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        try
        {
            using var process = Process.Start(psi)!;
            var stderr = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(120_000))
            {
                process.Kill();
                return "timed out";
            }
            if (process.ExitCode == 0)
                return null;
            var text = stderr.Result.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            return string.IsNullOrEmpty(text) ? $"PowerShell exited with code {process.ExitCode}" : text;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static void WriteUninstallEntry()
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", DisplayName);
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", DisplayName);
        key.SetValue("DisplayIcon", $"\"{InstalledExe}\",0");
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        key.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
        key.SetValue("QuietUninstallString", $"\"{InstalledExe}\" --uninstall --quiet");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        long bytes = Directory.EnumerateFiles(InstallDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        key.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
    }

    /// <summary>
    /// Deletes what it can now; the running uninstaller (this exe) is removed right after it exits, and anything
    /// Explorer still has loaded is removed at the next sign-in.
    /// </summary>
    private static bool ScheduleInstallDirRemoval()
    {
        if (!Directory.Exists(InstallDir))
            return false;
        var self = Environment.ProcessPath ?? "";
        bool locked = false;
        foreach (var file in Directory.EnumerateFiles(InstallDir, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(file, self, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!TryDelete(file))
                locked = true;
        }

        // This exe can only be deleted once it has exited (the window may stay open for a while), so a hidden
        // helper waits for this process to end and then removes the folder.
        var dir = InstallDir.TrimEnd('\\');
        var cleanup = $"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 500; "
            + $"Remove-Item -LiteralPath '{Quote(dir)}' -Recurse -Force -ErrorAction SilentlyContinue";
        Process.Start(new ProcessStartInfo("powershell.exe",
            $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(cleanup))}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        })?.Dispose();

        if (locked)
        {
            using var runOnce = Registry.CurrentUser.CreateSubKey(RunOnceKey);
            runOnce.SetValue("TaskbarExtensionCleanup", $"cmd.exe /c rmdir /s /q \"{dir}\"");
        }
        return locked;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // A just-exited process can hold its image file for a moment.
    private static void Retry(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(250);
            }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                Thread.Sleep(250);
            }
        }
    }
}

/// <summary>The setup / uninstall window (Windows 11 Fluent styling, follows light/dark mode).</summary>
internal sealed class SetupWindow : Window
{
    private readonly bool _uninstall;
    private readonly ContentControl _body = new();
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private bool _busy;

    public SetupWindow(bool uninstall)
    {
#pragma warning disable WPF0001 // Fluent theme is still marked experimental.
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        _uninstall = uninstall;
        Title = uninstall ? "Uninstall Taskbar Extension" : "Taskbar Extension Setup";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var icon = new Image { Width = 48, Height = 48, Margin = new Thickness(0, 0, 14, 0), Source = ShellItems.GetIcon(Environment.ProcessPath ?? "", 96) };
        header.Children.Add(icon);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = Installer.DisplayName, FontSize = 22, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(new TextBlock { Text = $"Version {Installer.Version}", Opacity = 0.7 });
        header.Children.Add(titles);

        var root = new StackPanel { Margin = new Thickness(28, 22, 28, 22) };
        root.Children.Add(header);
        root.Children.Add(_body);
        _buttons.Margin = new Thickness(0, 24, 0, 0);
        root.Children.Add(_buttons);
        Content = root;

        if (uninstall)
            ShowUninstallConfirm();
        else
            ShowWelcome();

        Closing += (_, e) => e.Cancel = _busy;
    }

    private void ShowWelcome()
    {
        var panel = new StackPanel();
        panel.Children.Add(Paragraph("Adds your own pinned apps, files and folders to the left of the Start button on a centered taskbar, "
            + "plus optional weather and network widgets."));
        panel.Children.Add(Paragraph("Once installed, right-click anything in Explorer or the Start menu and choose "
            + "\"Pin to taskbar extension\". Right-click the extension for options."));

        var installed = Installer.InstalledVersion;
        if (installed != null)
            panel.Children.Add(Paragraph($"Version {installed} is installed and will be updated. Your pins and settings are kept.", 0.75));

        var autoStart = new CheckBox { Content = "Start with Windows", IsChecked = installed == null || ShellIntegration.AutoStart, Margin = new Thickness(0, 10, 0, 0) };
        var shortcut = new CheckBox { Content = "Add to the Start menu", IsChecked = true, Margin = new Thickness(0, 4, 0, 0) };
        panel.Children.Add(autoStart);
        panel.Children.Add(shortcut);
        panel.Children.Add(Paragraph($"Installs for your account only (no administrator rights needed) to:\n{Installer.InstallDir}", 0.65, top: 14));
        _body.Content = panel;

        SetButtons(
            (installed == null ? "Install" : "Update", true, () => RunInstall(autoStart.IsChecked == true, shortcut.IsChecked == true)),
            ("Cancel", false, Close));
    }

    private void ShowUninstallConfirm()
    {
        var panel = new StackPanel();
        panel.Children.Add(Paragraph("Remove Taskbar Extension, its right-click menu entries and its autostart from this PC?"));
        var removeData = new CheckBox { Content = "Also delete my pins, widget settings and weather location", Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(removeData);
        _body.Content = panel;
        SetButtons(("Uninstall", true, () => RunUninstall(removeData.IsChecked == true)), ("Cancel", false, Close));
    }

    private async void RunInstall(bool autoStart, bool shortcut)
    {
        var status = ShowProgress("Installing…");
        try
        {
            var note = await RunOnStaThread(() => Installer.Install(autoStart, shortcut, s => Dispatcher.Invoke(() => status.Text = s)));
            var panel = new StackPanel();
            panel.Children.Add(Paragraph("Taskbar Extension is installed and running."));
            panel.Children.Add(Paragraph("• Right-click any file, folder or Start menu item → \"Pin to taskbar extension\".\n"
                + "• Drag pinned icons to reorder them; right-click one to unpin it.\n"
                + "• Right-click the extension → Options to turn on the weather and network widgets.", top: 4));
            if (note != null)
                panel.Children.Add(Warning(note));
            _body.Content = panel;
            SetButtons(("Close", true, Close));
        }
        catch (Exception ex)
        {
            ShowError("Setup couldn't finish", ex);
        }
    }

    private async void RunUninstall(bool removeData)
    {
        var status = ShowProgress("Uninstalling…");
        try
        {
            bool pending = await RunOnStaThread(() => Installer.Uninstall(removeData, s => Dispatcher.Invoke(() => status.Text = s)));
            var panel = new StackPanel();
            panel.Children.Add(Paragraph("Taskbar Extension was removed."));
            if (pending)
                panel.Children.Add(Paragraph("A few files are still in use by Explorer and will be deleted the next time you sign in.", 0.75, top: 4));
            _body.Content = panel;
            SetButtons(("Close", true, Close));
        }
        catch (Exception ex)
        {
            ShowError("Uninstall couldn't finish", ex);
        }
    }

    private TextBlock ShowProgress(string title)
    {
        _busy = true;
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 14, 0, 10) });
        var status = new TextBlock { Opacity = 0.75 };
        panel.Children.Add(status);
        _body.Content = panel;
        _buttons.Children.Clear();
        return status;
    }

    private void ShowError(string title, Exception ex)
    {
        _busy = false;
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(Paragraph(ex is Win32Exception or IOException or UnauthorizedAccessException ? ex.Message : ex.ToString(), 0.8, top: 8));
        _body.Content = panel;
        SetButtons(("Close", true, Close));
    }

    private void SetButtons(params (string Text, bool Primary, Action Click)[] buttons)
    {
        _busy = false;
        _buttons.Children.Clear();
        foreach (var (text, primary, click) in buttons)
        {
            var button = new Button { Content = text, MinWidth = 110, Margin = new Thickness(8, 0, 0, 0), IsDefault = primary };
            if (primary)
                button.SetResourceReference(StyleProperty, "AccentButtonStyle");
            else
                button.IsCancel = true;
            button.Click += (_, _) => click();
            _buttons.Children.Add(button);
        }
    }

    private static TextBlock Paragraph(string text, double opacity = 1, double top = 0) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Opacity = opacity,
        Margin = new Thickness(0, top, 0, 8),
        LineHeight = 20,
    };

    private static Border Warning(string text) => new()
    {
        BorderThickness = new Thickness(1),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 0xE0, 0xA0, 0x30)),
        Background = new SolidColorBrush(Color.FromArgb(0x22, 0xE0, 0xA0, 0x30)),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(12, 10, 12, 10),
        Margin = new Thickness(0, 12, 0, 0),
        Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20 },
    };

    /// <summary>Installer work touches COM (shortcuts), so it runs on its own STA thread to keep the UI live.</summary>
    private static Task<T> RunOnStaThread<T>(Func<T> work)
    {
        var result = new TaskCompletionSource<T>();
        var thread = new Thread(() =>
        {
            try
            {
                result.SetResult(work());
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }
}
