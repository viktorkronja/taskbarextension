using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaskbarExtension;

internal sealed record WeatherReport(
    double Temperature,
    double FeelsLike,
    int Humidity,
    double Wind,
    int WindDirection,
    string WindUnit,
    int Code,
    bool IsDay,
    int PrecipitationChance,
    IReadOnlyList<HourlyForecast> Hourly,
    IReadOnlyList<DailyForecast> Daily,
    TimeSpan UtcOffset,
    DateTime Fetched)
{
    public (string Text, int Icon) Condition => WeatherService.Describe(Code, IsDay);
    public double High => Daily[0].High;
    public double Low => Daily[0].Low;
    public DateTime Sunrise => Daily[0].Sunrise;
    public DateTime Sunset => Daily[0].Sunset;

    /// <summary>A UTC time in the location's local time, which is what all the forecast times are in.</summary>
    public DateTime ToLocal(DateTime utc) => DateTime.SpecifyKind(utc + UtcOffset, DateTimeKind.Unspecified);
}

/// <summary>One hour of the forecast; times are the location's local time.</summary>
internal sealed record HourlyForecast(DateTime Time, double Temperature, int Code, bool IsDay, int PrecipitationChance)
{
    public (string Text, int Icon) Condition => WeatherService.Describe(Code, IsDay);
}

internal sealed record DailyForecast(DateTime Date, double High, double Low, int Code, int PrecipitationChance, DateTime Sunrise, DateTime Sunset)
{
    public (string Text, int Icon) Condition => WeatherService.Describe(Code, day: true);
}

/// <summary>Open-Meteo (https://open-meteo.com): free, no API key or registration.</summary>
internal static class WeatherService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TaskbarExtension/1.0");
        return client;
    }

    private static string Num(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>Finds places by name. "Paris, Texas" style queries filter on region/country.</summary>
    public static async Task<List<WeatherLocation>> SearchAsync(string query, CancellationToken cancel = default)
    {
        var parts = query.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return new();

        var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(parts[0])}&count=20&language={language}&format=json";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, cancel));

        var results = new List<WeatherLocation>();
        if (!doc.RootElement.TryGetProperty("results", out var items))
            return results;
        foreach (var item in items.EnumerateArray())
        {
            var location = new WeatherLocation
            {
                Name = item.GetProperty("name").GetString() ?? "",
                Region = item.TryGetProperty("admin1", out var admin) ? admin.GetString() : null,
                Country = item.TryGetProperty("country", out var country) ? country.GetString() : null,
                Latitude = item.GetProperty("latitude").GetDouble(),
                Longitude = item.GetProperty("longitude").GetDouble(),
            };
            var code = item.TryGetProperty("country_code", out var cc) ? cc.GetString() : null;
            bool matches = parts.Skip(1).All(filter =>
                (location.Region?.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ?? false)
                || (location.Country?.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ?? false)
                || string.Equals(code, filter, StringComparison.OrdinalIgnoreCase));
            if (matches)
                results.Add(location);
        }
        return results.Take(8).ToList();
    }

    private static (string Key, Task<WeatherReport> Fetch, long Started)? _shared;

    /// <summary>
    /// Each monitor's weather widget refreshes on its own; one request serves those asking for the same place and
    /// units within half a minute. (Called on the UI thread only.)
    /// </summary>
    public static Task<WeatherReport> GetCurrentAsync(WeatherLocation location, bool fahrenheit, CancellationToken cancel = default)
    {
        var key = $"{Num(location.Latitude)},{Num(location.Longitude)},{fahrenheit}";
        long now = Environment.TickCount64;
        if (_shared is not { } shared || shared.Key != key || now - shared.Started > 30_000 || shared.Fetch.IsFaulted || shared.Fetch.IsCanceled)
            _shared = shared = (key, FetchCurrentAsync(location, fahrenheit, CancellationToken.None), now);
        return shared.Fetch.WaitAsync(cancel);
    }

    private static async Task<WeatherReport> FetchCurrentAsync(WeatherLocation location, bool fahrenheit, CancellationToken cancel)
    {
        var url = "https://api.open-meteo.com/v1/forecast"
            + $"?latitude={Num(location.Latitude)}&longitude={Num(location.Longitude)}"
            + "&current=temperature_2m,apparent_temperature,relative_humidity_2m,is_day,weather_code,wind_speed_10m,wind_direction_10m"
            + "&hourly=temperature_2m,weather_code,is_day,precipitation_probability"
            + "&daily=weather_code,temperature_2m_max,temperature_2m_min,sunrise,sunset,precipitation_probability_max"
            + "&forecast_days=7&timezone=auto"
            + (fahrenheit ? "&temperature_unit=fahrenheit&wind_speed_unit=mph" : "");
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, cancel));
        var current = doc.RootElement.GetProperty("current");
        var hourly = doc.RootElement.GetProperty("hourly");
        var daily = doc.RootElement.GetProperty("daily");

        // Everything is in the location's time zone (timezone=auto); keep the hours from the current one on.
        var now = Time(current.GetProperty("time"));
        var hourStart = now.Date.AddHours(now.Hour);
        var hours = new List<HourlyForecast>();
        var hourTimes = hourly.GetProperty("time");
        for (int i = 0; i < hourTimes.GetArrayLength(); i++)
        {
            var time = Time(hourTimes[i]);
            if (time < hourStart)
                continue;
            hours.Add(new HourlyForecast(
                time,
                Number(hourly.GetProperty("temperature_2m")[i]),
                (int)Number(hourly.GetProperty("weather_code")[i]),
                Number(hourly.GetProperty("is_day")[i]) == 1,
                (int)Math.Round(Number(hourly.GetProperty("precipitation_probability")[i]))));
        }

        var days = new List<DailyForecast>();
        var dayTimes = daily.GetProperty("time");
        for (int i = 0; i < dayTimes.GetArrayLength(); i++)
        {
            days.Add(new DailyForecast(
                Time(dayTimes[i]),
                Number(daily.GetProperty("temperature_2m_max")[i]),
                Number(daily.GetProperty("temperature_2m_min")[i]),
                (int)Number(daily.GetProperty("weather_code")[i]),
                (int)Math.Round(Number(daily.GetProperty("precipitation_probability_max")[i])),
                Time(daily.GetProperty("sunrise")[i]),
                Time(daily.GetProperty("sunset")[i])));
        }

        return new WeatherReport(
            current.GetProperty("temperature_2m").GetDouble(),
            current.GetProperty("apparent_temperature").GetDouble(),
            (int)Math.Round(current.GetProperty("relative_humidity_2m").GetDouble()),
            current.GetProperty("wind_speed_10m").GetDouble(),
            (int)Math.Round(Number(current.GetProperty("wind_direction_10m"))),
            fahrenheit ? "mph" : "km/h",
            current.GetProperty("weather_code").GetInt32(),
            current.GetProperty("is_day").GetInt32() == 1,
            days[0].PrecipitationChance,
            hours,
            days,
            TimeSpan.FromSeconds(doc.RootElement.GetProperty("utc_offset_seconds").GetInt32()),
            DateTime.Now);
    }

    private static DateTime Time(JsonElement value) =>
        DateTime.Parse(value.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.None);

    /// <summary>Some models leave gaps (e.g. no precipitation probability far out); treat those as 0.</summary>
    private static double Number(JsonElement value) => value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;

    /// <summary>
    /// WMO weather interpretation codes (used by Open-Meteo), mapped to a description and to the classic
    /// weather.com condition codes 0-47 that the WeatherDesk icon set is named after.
    /// </summary>
    public static (string Text, int Icon) Describe(int code, bool day) => code switch
    {
        0 => (day ? "Sunny" : "Clear", day ? 32 : 31),
        1 => (day ? "Mostly sunny" : "Mostly clear", day ? 34 : 33),
        2 => ("Partly cloudy", day ? 30 : 29),
        3 => ("Cloudy", 26),
        45 or 48 => ("Fog", 20),
        51 or 53 or 55 => ("Drizzle", 9),
        56 or 57 => ("Freezing drizzle", 8),
        61 => ("Light rain", 11),
        63 => ("Rain", 12),
        65 => ("Heavy rain", 40),
        66 or 67 => ("Freezing rain", 10),
        71 => ("Light snow", 14),
        73 => ("Snow", 16),
        75 => ("Heavy snow", 42),
        77 => ("Snow grains", 13),
        80 => ("Showers", day ? 39 : 45),
        81 => ("Rain showers", 11),
        82 => ("Heavy showers", 40),
        85 => ("Snow showers", day ? 41 : 46),
        86 => ("Heavy snow showers", 42),
        95 => ("Thunderstorm", 4),
        96 or 99 => ("Thunderstorm, hail", 3),
        _ => ("Unknown", -1),
    };
}

/// <summary>
/// The WeatherDesk Rainmeter skin's minimal line icons (Assets/WeatherIcons, named by weather.com code).
/// They're white on transparent; callers use them as an opacity mask so they can take any theme colour.
/// </summary>
internal static class WeatherIcons
{
    private static readonly Dictionary<(int Code, int Px), ImageSource> Cache = new();

    public static ImageSource Get(int code, int px)
    {
        if (Cache.TryGetValue((code, px), out var cached))
            return cached;
        var name = code is >= 0 and <= 47 ? code.ToString(CultureInfo.InvariantCulture) : "na";
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri($"pack://application:,,,/Assets/WeatherIcons/{name}.png");
        image.DecodePixelWidth = px; // decode straight to the on-screen size for a crisp downscale
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        Cache[(code, px)] = image;
        return image;
    }
}
