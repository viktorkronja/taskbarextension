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

internal sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string FilePath => Path.Combine(PinStore.DataDir, "settings.json");

    public bool WeatherEnabled { get; set; }
    public bool NetworkEnabled { get; set; }
    public WeatherLocation? WeatherLocation { get; set; }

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
