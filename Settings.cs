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
}

/// <summary>Where the weather widget sits: with the pins (left of them), or on its own.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WeatherPlacement>))]
internal enum WeatherPlacement
{
    WithPins,
    TaskbarLeft,
    BesideTray,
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

    /// <summary>Pinned icons stay tucked away until the pointer is on the button they're docked to.</summary>
    public bool PinsOnHover { get; set; }

    /// <summary>
    /// Where each widget sits among the items docked at its anchor, counted from the anchor (0 = right next to
    /// it). Set by dragging; widgets without an entry go beyond the pins.
    /// </summary>
    public Dictionary<string, int> WidgetSlots { get; set; } = new();

    /// <summary>Null means "follow the region's measurement system".</summary>
    public bool? Fahrenheit { get; set; }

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
