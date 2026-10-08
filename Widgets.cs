using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace TaskbarExtension;

/// <summary>
/// The font everything's written in: any installed family the user picks, Segoe UI by default. Windows that show
/// text set it once at their root and the text inherits it, so a change applies everywhere it's set again.
/// </summary>
internal static class AppFont
{
    public const string DefaultName = "Segoe UI";

    public static FontFamily Family { get; private set; } = new(DefaultName);

    public static string Name => Family.Source;

    /// <summary>Every installed family, by name.</summary>
    public static IReadOnlyList<string> Installed => _installed ??= Fonts.SystemFontFamilies
        .Select(f => f.Source)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    private static List<string>? _installed;

    /// <summary>Uses <paramref name="name"/> if it's installed, else the default.</summary>
    public static void Set(string? name)
    {
        var match = name == null ? null : Installed.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        Family = new FontFamily(match ?? DefaultName);
    }
}

/// <summary>
/// A taskbar widget: sized to its content, same hover/press feedback as pinned buttons.
/// Styled after the WeatherDesk Rainmeter skin: text with a faint 1px shadow and minimal line icons. The text
/// takes its font from the strip (see AppFont).
/// </summary>
internal abstract class Widget : TaskbarItem
{

    // Rainmeter's StringEffect=SHADOW with FontEffectColor=0,0,0,50: a hard 1px shadow down and to the right.
    private static readonly Effect SkinShadow = CreateShadow();

    private readonly List<UIElement> _shadowed = new();

    /// <summary>Raised when the tooltip text changes while it may be showing.</summary>
    public event Action<Widget>? TooltipChanged;

    public event Action<Widget>? HideRequested;

    public abstract string Key { get; }

    /// <summary>Device pixels per DIP on the taskbar's monitor.</summary>
    protected double Scale { get; private set; } = 1;

    public abstract void Activate();

    public abstract void BuildMenu(NativeMenu menu);

    /// <summary>A rich hover card shown instead of the tooltip, or null to use the tooltip.</summary>
    public virtual FrameworkElement? CreateFlyout(Theme theme) => null;

    public virtual void Stop()
    {
    }

    public void SetScale(double scale)
    {
        if (scale == Scale)
            return;
        Scale = scale;
        OnScaleChanged();
    }

    protected virtual void OnScaleChanged()
    {
    }

    public override void SetTheme(Theme theme)
    {
        base.SetTheme(theme);
        // The shadow only reads as depth on a dark taskbar; on a light one it just looks smudged.
        foreach (var element in _shadowed)
            element.Effect = theme.Light ? null : SkinShadow;
    }

    protected T Shadowed<T>(T element) where T : UIElement
    {
        _shadowed.Add(element);
        return element;
    }

    protected void RaiseTooltipChanged() => TooltipChanged?.Invoke(this);

    protected void RequestHide() => HideRequested?.Invoke(this);

    protected static TextBlock Text(double size, double lineHeight = double.NaN) => new()
    {
        FontSize = size,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        LineHeight = double.IsNaN(lineHeight) ? Math.Round(size * 1.3) : lineHeight,
        TextTrimming = TextTrimming.CharacterEllipsis,
        IsHitTestVisible = false,
    };

    private static Effect CreateShadow()
    {
        var shadow = new DropShadowEffect { Color = Colors.Black, Opacity = 50 / 255.0, ShadowDepth = 1.4, Direction = 315, BlurRadius = 0 };
        shadow.Freeze();
        return shadow;
    }
}

internal sealed class WeatherWidget : Widget
{
    private readonly AppSettings _settings;
    // Filled with the theme's text colour and masked by the (white) skin icon, so it works on light taskbars too.
    private readonly Rectangle _icon = new() { VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly TextBlock _temperature = Text(20, 24);
    private readonly TextBlock _condition = Text(11.5, 15);
    private readonly TextBlock _place = Text(11.5, 15);
    private readonly DispatcherTimer _timer = new();
    private CancellationTokenSource? _cancel;
    private WeatherReport? _report;
    private int _iconCode = -1;
    private bool _failed;
    private bool _loading;

    public WeatherWidget(AppSettings settings)
    {
        _settings = settings;
        _temperature.VerticalAlignment = VerticalAlignment.Center;
        _temperature.Margin = new Thickness(7, 1, 0, 0);
        _condition.MaxWidth = _place.MaxWidth = 130;

        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 1, 0, 0) };
        lines.Children.Add(_condition);
        lines.Children.Add(_place);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(9, 0, 11, 0), IsHitTestVisible = false };
        content.Children.Add(_icon);
        content.Children.Add(Shadowed(_temperature));
        content.Children.Add(Shadowed(lines));
        Children.Add(content);

        _timer.Tick += (_, _) => Refresh();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        Render();
        Refresh();
    }

    public event Action? LocationRequested;

    public override string Key => "weather";

    public override string? TooltipText
    {
        get
        {
            var location = _settings.WeatherLocation;
            if (location == null)
                return "Click to set your city";
            if (_report is not { } r)
                return _loading ? $"{location.Description}\nLoading…" : $"{location.Description}\nWeather unavailable. Click to open the forecast.";

            var text = $"{location.Description}\n"
                + $"{r.Condition.Text}, {Round(r.Temperature)}{Unit} (feels like {Round(r.FeelsLike)}°)\n"
                + $"High {Round(r.High)}° · Low {Round(r.Low)}°\n"
                + $"Humidity {r.Humidity}% · Wind {Round(r.Wind)} {r.WindUnit}\n"
                + $"Updated {r.Fetched.ToString("t", CultureInfo.CurrentCulture)}";
            return _failed ? text + " (couldn't refresh)" : text;
        }
    }

    public override FrameworkElement? CreateFlyout(Theme theme) =>
        _settings.WeatherLocation is { } location && _report is { } report
            ? WeatherCard.Create(report, location, _settings.UseFahrenheit, _failed, theme)
            : null;

    private string Unit => _settings.UseFahrenheit ? "°F" : "°C";

    private static string Round(double value) => ((int)Math.Round(value)).ToString(CultureInfo.CurrentCulture);

    public override void SetTheme(Theme theme)
    {
        base.SetTheme(theme);
        _icon.Fill = theme.TextPrimary;
        _temperature.Foreground = theme.TextPrimary;
        _condition.Foreground = theme.TextPrimary;
        _place.Foreground = theme.TextSecondary;
    }

    protected override void OnScaleChanged() => UpdateIcon();

    /// <summary>Call after the icon size setting changes.</summary>
    public void ApplyIconSize() => UpdateIcon();

    private void UpdateIcon()
    {
        double size = _settings.WeatherIconSize;
        _icon.Width = _icon.Height = size;
        var mask = new ImageBrush(WeatherIcons.Get(_iconCode, (int)Math.Round(size * Scale))) { Stretch = Stretch.Uniform };
        mask.Freeze();
        _icon.OpacityMask = mask;
    }

    public async void Refresh()
    {
        _timer.Stop();
        _cancel?.Cancel();
        var location = _settings.WeatherLocation;
        if (location == null)
        {
            _report = null;
            Render();
            return;
        }

        var cancel = _cancel = new CancellationTokenSource();
        _loading = true;
        Render();
        try
        {
            _report = await WeatherService.GetCurrentAsync(location, _settings.UseFahrenheit, cancel.Token);
            _failed = false;
            _timer.Interval = TimeSpan.FromMinutes(15);
        }
        catch when (cancel.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            _failed = true;
            _timer.Interval = TimeSpan.FromMinutes(2);
        }
        _loading = false;
        Render();
        _timer.Start();
    }

    /// <summary>Drops the current reading (e.g. after the location or unit changed) and fetches a new one.</summary>
    public void Reset()
    {
        _report = null;
        _failed = false;
        Refresh();
    }

    private void Render()
    {
        var location = _settings.WeatherLocation;
        if (location == null)
        {
            _iconCode = -1;
            _temperature.Text = "--°";
            _condition.Text = "Weather";
            _place.Text = "Set your city";
        }
        else if (_report is { } r)
        {
            var (text, icon) = r.Condition;
            _iconCode = icon;
            _temperature.Text = Round(r.Temperature) + "°";
            _condition.Text = text;
            _place.Text = location.Name;
        }
        else
        {
            _iconCode = -1;
            _temperature.Text = "--°";
            _condition.Text = _loading ? "Loading" : "Unavailable";
            _place.Text = location.Name;
        }
        UpdateIcon();
        RaiseTooltipChanged();
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
            Dispatcher.BeginInvoke(() =>
            {
                if (_failed || _report == null)
                    Refresh();
            });
    }

    public override void Activate()
    {
        if (_settings.WeatherLocation is { } location)
            Launcher.OpenUrl(ForecastUrl(location));
        else
            LocationRequested?.Invoke();
    }

    private static string ForecastUrl(WeatherLocation location) =>
        string.Create(CultureInfo.InvariantCulture, $"https://weather.com/weather/today/l/{location.Latitude:0.####},{location.Longitude:0.####}");

    public override void BuildMenu(NativeMenu menu)
    {
        if (_settings.WeatherLocation is { } location)
        {
            menu.Add("Open forecast", () => Launcher.OpenUrl(ForecastUrl(location)), isDefault: true);
            menu.Add("Refresh", Refresh);
        }
        menu.Add(_settings.WeatherLocation == null ? "Set location…" : "Change location…", () => LocationRequested?.Invoke(),
            isDefault: _settings.WeatherLocation == null);
        menu.Add("Hide weather", RequestHide);
    }

    public override void Stop()
    {
        _timer.Stop();
        _cancel?.Cancel();
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
    }
}

internal sealed class NetworkWidget : Widget
{
    private readonly TextBlock _upload = Text(11.5, 15);
    private readonly TextBlock _download = Text(11.5, 15);
    private readonly TextBlock _upArrow = Arrow("↑");
    private readonly TextBlock _downArrow = Arrow("↓");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private NetworkInterface[] _interfaces = [];
    private long _lastReceived, _lastSent, _lastTicks, _totalReceived, _totalSent;
    private double _downRate, _upRate;
    private bool _rescan = true;

    public NetworkWidget()
    {
        foreach (var value in new[] { _upload, _download })
        {
            // Fixed width so the widget (and everything docked beside it) doesn't jitter as numbers change.
            value.MinWidth = 60;
            value.TextAlignment = TextAlignment.Right;
            value.TextTrimming = TextTrimming.None;
        }
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 1, 10, 0), IsHitTestVisible = false };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition());
        Place(grid, _upArrow, 0, 0);
        Place(grid, _upload, 0, 1);
        Place(grid, _downArrow, 1, 0);
        Place(grid, _download, 1, 1);
        Children.Add(Shadowed(grid));

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _timer.Tick += (_, _) => Sample();
        Sample();
        _timer.Start();
    }

    public override string Key => "network";

    public override string? TooltipText
    {
        get
        {
            var names = _interfaces.Length == 0 ? "No active connection" : string.Join(", ", _interfaces.Select(i => i.Name));
            return $"{names}\n"
                + $"Download {FormatRate(_downRate)} · Upload {FormatRate(_upRate)}\n"
                + $"Received {FormatSize(_totalReceived)} · Sent {FormatSize(_totalSent)}";
        }
    }

    private static TextBlock Arrow(string glyph)
    {
        var arrow = Text(11.5, 15);
        arrow.Text = glyph;
        arrow.Margin = new Thickness(0, 0, 4, 0);
        arrow.TextTrimming = TextTrimming.None;
        return arrow;
    }

    private static void Place(Grid grid, UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    public override void SetTheme(Theme theme)
    {
        base.SetTheme(theme);
        _upload.Foreground = _download.Foreground = theme.TextPrimary;
        _upArrow.Foreground = _downArrow.Foreground = theme.TextSecondary;
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => _rescan = true;

    /// <summary>
    /// Counts only adapters that carry internet traffic (up, with a default gateway). That skips loopback,
    /// Hyper-V switches and most VPN overlays, which would otherwise double-count the same bytes.
    /// </summary>
    private static NetworkInterface[] FindInterfaces()
    {
        var up = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .ToArray();
        var withGateway = up.Where(n =>
        {
            try
            {
                return n.GetIPProperties().GatewayAddresses.Any(g =>
                    !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any) && !g.Address.Equals(IPAddress.IPv6None));
            }
            catch
            {
                return false;
            }
        }).ToArray();
        return withGateway.Length > 0 ? withGateway : up;
    }

    private void Sample()
    {
        long received = 0, sent = 0;
        bool rescanned = false;
        if (_rescan)
        {
            _interfaces = FindInterfaces();
            _rescan = false;
            rescanned = true;
        }
        foreach (var adapter in _interfaces)
        {
            try
            {
                var stats = adapter.GetIPStatistics();
                received += stats.BytesReceived;
                sent += stats.BytesSent;
            }
            catch
            {
                _rescan = true;
            }
        }

        long now = Environment.TickCount64;
        double seconds = (now - _lastTicks) / 1000.0;
        if (rescanned || _lastTicks == 0 || seconds <= 0 || received < _lastReceived || sent < _lastSent)
        {
            _downRate = _upRate = 0;
        }
        else
        {
            _downRate = (received - _lastReceived) / seconds;
            _upRate = (sent - _lastSent) / seconds;
        }
        _lastReceived = received;
        _lastSent = sent;
        _lastTicks = now;
        _totalReceived = received;
        _totalSent = sent;

        _upload.Text = FormatRate(_upRate);
        _download.Text = FormatRate(_downRate);
        RaiseTooltipChanged();
    }

    private static string FormatRate(double bytesPerSecond) => FormatSize(bytesPerSecond) + "/s";

    private static string FormatSize(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int unit = 0;
        while (bytes >= 1000 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }
        var format = unit == 0 || bytes >= 100 ? "0" : "0.0";
        return bytes.ToString(format, CultureInfo.CurrentCulture) + " " + units[unit];
    }

    public override void Activate() => Launcher.OpenUrl("taskmgr.exe");

    public override void BuildMenu(NativeMenu menu)
    {
        menu.Add("Open Task Manager", Activate, isDefault: true);
        menu.Add("Hide network traffic", RequestHide);
    }

    public override void Stop()
    {
        _timer.Stop();
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
    }
}
