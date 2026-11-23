using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaskbarExtension;

internal sealed class WeatherLocation
{
    public string Name { get; set; } = "";
    public string? Region { get; set; }
    public string? Country { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }

    [JsonIgnore]
    public string Description => string.Join(", ", new[] { Name, Region, Country }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
}

/// <summary>Where pinned icons sit on the taskbar.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PinPlacement>))]
internal enum PinPlacement
{
    BesideStart,
    BesideTray,
    TaskbarLeft,
}

/// <summary>A key that, held on its own, grows a bar of pins out.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ModifierKey>))]
internal enum ModifierKey
{
    Ctrl,
    LeftCtrl,
    RightCtrl,
    Alt,
    LeftAlt,
    RightAlt,
    Shift,
    LeftShift,
    RightShift,
    Win,
}

/// <summary>Where the pointer has to be for a held key to count.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<KeyScope>))]
internal enum KeyScope
{
    Anywhere,
    HoverAnchor,
    HoverTaskbar,
}

internal sealed class KeyTrigger
{
    public ModifierKey Key { get; set; } = ModifierKey.LeftCtrl;
    public KeyScope Scope { get; set; } = KeyScope.Anywhere;
}

/// <summary>An extra bar of pins that takes the main bar's place while its key is held.</summary>
internal sealed class PinGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public KeyTrigger Trigger { get; set; } = new();
}

/// <summary>Where the weather widget sits: with the pins (left of them), or on its own.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WeatherPlacement>))]
internal enum WeatherPlacement
{
    WithPins,
    TaskbarLeft,
    BesideTray,
}

/// <summary>What one monitor's taskbar shows, and where; a null position follows the general setting.</summary>
internal sealed class MonitorSettings
{
    public bool Pins { get; set; } = true;
    public bool Widgets { get; set; } = true;
    public PinPlacement? PinPlacement { get; set; }
    public WeatherPlacement? WeatherPlacement { get; set; }

    [JsonIgnore]
    public bool Shown => Pins || Widgets;
}

/// <summary>
/// What the taskbars on the other monitors show: the single setting from before each monitor got its own
/// (<see cref="AppSettings.Monitors"/>). Still what a monitor without settings of its own starts from.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<OtherTaskbars>))]
internal enum OtherTaskbars
{
    PinsAndWidgets,
    Pins,
    Off,
}

/// <summary>The single "show pinned icons" setting of earlier versions; only read, to carry it over.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PinReveal>))]
internal enum PinReveal
{
    Always,
    HoverAnchor,
    AnchorThenArea,
}

internal sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string FilePath => Path.Combine(PinStore.DataDir, "settings.json");

    public bool WeatherEnabled { get; set; }
    public bool NetworkEnabled { get; set; }
    public WeatherLocation? WeatherLocation { get; set; }
    public WeatherPlacement WeatherPlacement { get; set; }
    public PinPlacement PinPlacement { get; set; }

    /// <summary>What monitors without settings of their own show (the main one always starts with everything).</summary>
    public OtherTaskbars OtherTaskbars { get; set; }

    /// <summary>Each monitor's own settings, by device name (\\.\DISPLAY2); added once they're changed in the options.</summary>
    public Dictionary<string, MonitorSettings> Monitors { get; set; } = new();

    /// <summary>A monitor's settings, to read: its own, or what it starts from.</summary>
    public MonitorSettings MonitorConfig(string monitor, bool primary) => Monitors.TryGetValue(monitor, out var own)
        ? own
        : new MonitorSettings { Pins = primary || OtherTaskbars != OtherTaskbars.Off, Widgets = primary || OtherTaskbars == OtherTaskbars.PinsAndWidgets };

    /// <summary>A monitor's settings, to change: kept from here on.</summary>
    public MonitorSettings EditMonitor(string monitor, bool primary) => Monitors[monitor] = MonitorConfig(monitor, primary);

    // The main bar of pins is always shown unless it grows out on hover, on a held key, or either.
    public bool RevealOnHover { get; set; }

    /// <summary>Hovering the anchor only arms it; the pins grow out once the pointer moves on to where they go.</summary>
    public bool RevealOnlyFromAnchor { get; set; }

    public bool RevealOnKey { get; set; }
    public KeyTrigger RevealKey { get; set; } = new();

    /// <summary>Extra bars, each shown while its own key is held.</summary>
    public List<PinGroup> PinGroups { get; set; } = new();

    // Earlier versions' settings: read into the ones above, never written back.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PinReveal PinReveal
    {
        get => PinReveal.Always;
        set
        {
            RevealOnHover |= value != PinReveal.Always;
            RevealOnlyFromAnchor |= value == PinReveal.AnchorThenArea;
        }
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PinsOnHover
    {
        get => false;
        set => RevealOnHover |= value;
    }

    /// <summary>
    /// Where each widget sits among the items docked at its anchor, counted from the anchor (0 = right next to
    /// it). Set by dragging; widgets without an entry go beyond the pins.
    /// </summary>
    public Dictionary<string, int> WidgetSlots { get; set; } = new();

    /// <summary>Null means "follow the region's measurement system".</summary>
    public bool? Fahrenheit { get; set; }

    /// <summary>An installed font family for all the text (widgets, weather card, options); null for Segoe UI.</summary>
    public string? FontFamily { get; set; }

    public const int MinPinIconSize = 16, MaxPinIconSize = 36, MinWeatherIconSize = 18, MaxWeatherIconSize = 40;

    /// <summary>Pinned icons' size, in DIPs (the taskbar's own are 24).</summary>
    public int PinIconSize { get; set; } = 24;

    /// <summary>The weather widget's condition icon, in DIPs.</summary>
    public int WeatherIconSize { get; set; } = 26;

    /// <summary>Where the options card was last left (screen pixels, top-left); null until it's been opened.</summary>
    public int? OptionsLeft { get; set; }
    public int? OptionsTop { get; set; }

    [JsonIgnore]
    public bool UseFahrenheit => Fahrenheit ?? !RegionInfo.CurrentRegion.IsMetric;

    public static AppSettings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch
        {
            return new();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(PinStore.DataDir);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
        }
    }
}
