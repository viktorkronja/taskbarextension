using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TaskbarExtension;

/// <summary>
/// The weather widget's hover card: current conditions, a weather.com-style temperature curve for the next
/// 24 hours, and WeatherDesk's row of daily forecasts.
/// </summary>
internal static class WeatherCard
{
    private const double Width = 560;

    // A water drop, for precipitation chances (WeatherDesk used 💧, which WPF can only draw in outline).
    private static readonly Geometry Drop = Geometry.Parse("M3,0 C3,0 0,3.8 0,5.6 A3,3 0 0 0 6,5.6 C6,3.8 3,0 3,0 Z");

    public static FrameworkElement Create(WeatherReport r, WeatherLocation location, bool fahrenheit, bool stale, Theme theme)
    {
        var root = new StackPanel { Width = Width, Margin = new Thickness(20, 14, 20, 16) };
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Ideal);

        // Place and freshness.
        var top = new DockPanel { LastChildFill = true };
        var updated = Text($"Updated {r.Fetched.ToString("t", CultureInfo.CurrentCulture)}" + (stale ? " · couldn't refresh" : ""), 11.5, theme.TextSecondary);
        updated.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(updated, Dock.Right);
        top.Children.Add(updated);
        top.Children.Add(Text(location.Description, 12.5, theme.TextSecondary));
        root.Children.Add(top);

        // Now: icon, temperature, condition with today's range, and the details.
        var (condition, icon) = r.Condition;
        var now = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var details = Details(theme,
            ("Feels like", Deg(r.FeelsLike)), ("Sunrise", r.Sunrise.ToString("t", CultureInfo.CurrentCulture)),
            ("Humidity", $"{r.Humidity}%"), ("Sunset", r.Sunset.ToString("t", CultureInfo.CurrentCulture)),
            ("Wind", $"{Whole(r.Wind)} {r.WindUnit} {Compass(r.WindDirection)}"), ("Rain", $"{r.PrecipitationChance}%"));
        DockPanel.SetDock(details, Dock.Right);
        now.Children.Add(details);

        var main = new StackPanel { Orientation = Orientation.Horizontal };
        main.Children.Add(Icon(icon, 64, theme));
        var temperature = Text(Deg(r.Temperature), 50, theme.TextPrimary, 58);
        temperature.Margin = new Thickness(10, 2, 0, 0);
        temperature.VerticalAlignment = VerticalAlignment.Center;
        main.Children.Add(temperature);
        var summary = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 2, 12, 0) };
        var conditionText = Text(condition, 16.5, theme.TextPrimary, 22);
        conditionText.MaxWidth = 150;
        summary.Children.Add(conditionText);
        summary.Children.Add(Range(r.High, r.Low, 13.5, theme));
        main.Children.Add(summary);
        now.Children.Add(main);
        root.Children.Add(now);

        root.Children.Add(Section("Next 24 hours", theme));
        root.Children.Add(new HourlyChart(Hours(r), fahrenheit, theme) { Height = 150, Margin = new Thickness(0, 8, 0, 0) });

        root.Children.Add(Section("Next 6 days", theme));
        var days = new UniformGrid { Rows = 1, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var day in r.Daily.Skip(1).Take(6))
            days.Children.Add(Day(day, theme));
        root.Children.Add(days);
        return root;
    }

    /// <summary>Every other hour from now; the first one shows the current reading.</summary>
    private static List<HourlyForecast> Hours(WeatherReport r)
    {
        var hours = r.Hourly.Where((_, i) => i % 2 == 0).Take(12).ToList();
        if (hours.Count > 0)
            hours[0] = hours[0] with { Temperature = r.Temperature, Code = r.Code, IsDay = r.IsDay };
        return hours;
    }

    private static FrameworkElement Day(DailyForecast day, Theme theme)
    {
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var icon = Icon(day.Condition.Icon, 46, theme);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        panel.Children.Add(icon);
        var name = Text(CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day.Date.DayOfWeek), 14, theme.TextPrimary);
        name.HorizontalAlignment = HorizontalAlignment.Center;
        name.Margin = new Thickness(0, 4, 0, 0);
        panel.Children.Add(name);

        // "23°/13°" with the slash and low dimmed, as in WeatherDesk.
        var range = Text("", 14, theme.TextPrimary);
        range.HorizontalAlignment = HorizontalAlignment.Center;
        range.Inlines.Add(new Run(Deg(day.High)));
        range.Inlines.Add(new Run("/" + Deg(day.Low)) { Foreground = theme.TextSecondary });
        panel.Children.Add(range);

        var rain = RainChance(day.PrecipitationChance, theme);
        rain.HorizontalAlignment = HorizontalAlignment.Center;
        rain.Margin = new Thickness(0, 3, 0, 0);
        panel.Children.Add(rain);
        return panel;
    }

    private static FrameworkElement RainChance(int percent, Theme theme)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Visibility = percent >= 20 ? Visibility.Visible : Visibility.Hidden };
        panel.Children.Add(new System.Windows.Shapes.Path { Data = Drop, Fill = theme.Cool, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 1) });
        panel.Children.Add(Text($"{percent}%", 11.5, theme.Cool));
        return panel;
    }

    private static TextBlock Range(double high, double low, double size, Theme theme)
    {
        var text = Text("", size, theme.TextPrimary);
        text.Margin = new Thickness(0, 3, 0, 0);
        text.Inlines.Add(new Run("↑") { Foreground = theme.Warm, FontFamily = new FontFamily("Segoe UI") });
        text.Inlines.Add(new Run(Deg(high) + "   "));
        text.Inlines.Add(new Run("↓") { Foreground = theme.Cool, FontFamily = new FontFamily("Segoe UI") });
        text.Inlines.Add(new Run(Deg(low)));
        return text;
    }

    private static Grid Details(Theme theme, params (string Label, string Value)[] pairs)
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        for (int column = 0; column < 4; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i < pairs.Length; i++)
        {
            int row = i / 2, column = i % 2 * 2;
            if (grid.RowDefinitions.Count <= row)
                grid.RowDefinitions.Add(new RowDefinition());
            var label = Text(pairs[i].Label, 12, theme.TextSecondary, 19);
            label.Margin = new Thickness(column == 0 ? 0 : 18, 0, 8, 0);
            var value = Text(pairs[i].Value, 12, theme.TextPrimary, 19);
            Grid.SetRow(label, row);
            Grid.SetColumn(label, column);
            Grid.SetRow(value, row);
            Grid.SetColumn(value, column + 1);
            grid.Children.Add(label);
            grid.Children.Add(value);
        }
        return grid;
    }

    private static FrameworkElement Section(string title, Theme theme)
    {
        var panel = new StackPanel();
        panel.Children.Add(new Border { Height = 1, Background = theme.Divider, Margin = new Thickness(0, 14, 0, 10) });
        panel.Children.Add(Text(title, 12, theme.TextSecondary));
        return panel;
    }

    /// <summary>A skin icon filled with the text colour (the PNGs are white; they're used as a mask).</summary>
    private static Rectangle Icon(int code, double size, Theme theme)
    {
        var mask = new ImageBrush(WeatherIcons.Get(code, (int)Math.Round(size * 2))) { Stretch = Stretch.Uniform };
        mask.Freeze();
        return new Rectangle { Width = size, Height = size, Fill = theme.TextPrimary, OpacityMask = mask, VerticalAlignment = VerticalAlignment.Center };
    }

    private static TextBlock Text(string text, double size, Brush brush, double lineHeight = double.NaN) => new()
    {
        Text = text,
        FontFamily = Widget.SkinFont,
        FontSize = size,
        Foreground = brush,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        LineHeight = double.IsNaN(lineHeight) ? Math.Round(size * 1.35) : lineHeight,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    public static string Whole(double value) => ((int)Math.Round(value)).ToString(CultureInfo.CurrentCulture);

    public static string Deg(double value) => Whole(value) + "°";

    private static string Compass(int degrees) =>
        new[] { "N", "NE", "E", "SE", "S", "SW", "W", "NW" }[(int)Math.Round(((degrees % 360) + 360) % 360 / 45.0) % 8];
}

/// <summary>
/// Hour labels, condition icons and rain chances over a smooth temperature line that's coloured by
/// temperature (teal when cool through gold to orange when warm), after weather.com's "Today's Outlook".
/// </summary>
internal sealed class HourlyChart : FrameworkElement
{
    private const double IconSize = 28;
    private const double CurveTop = 98, CurveBottom = 138;

    private readonly List<HourlyForecast> _hours;
    private readonly bool _fahrenheit;
    private readonly Theme _theme;
    private readonly Typeface _font = new(Widget.SkinFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public HourlyChart(List<HourlyForecast> hours, bool fahrenheit, Theme theme)
    {
        _hours = hours;
        _fahrenheit = fahrenheit;
        _theme = theme;
    }

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 0 : available.Width, double.IsNaN(Height) ? CurveBottom + 8 : Height);

    protected override void OnRender(DrawingContext dc)
    {
        int n = _hours.Count;
        if (n == 0)
            return;
        double width = ActualWidth, column = width / n;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Don't let a flat day look dramatic: the curve spans at least 6 degrees' worth of height.
        double min = _hours.Min(h => h.Temperature), max = _hours.Max(h => h.Temperature);
        double span = Math.Max(max - min, _fahrenheit ? 11 : 6), mid = (min + max) / 2;
        double Y(double t) => CurveBottom - (t - (mid - span / 2)) / span * (CurveBottom - CurveTop);

        var points = new Point[n];
        for (int i = 0; i < n; i++)
            points[i] = new Point(column * (i + 0.5), Y(_hours[i].Temperature));

        // Line colour follows the temperature along its length.
        var stroke = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(width, 0) };
        for (int i = 0; i < n; i++)
            stroke.GradientStops.Add(new GradientStop(Shade(_hours[i].Temperature), points[i].X / width));
        stroke.Freeze();

        // Flat ends run the line out to both edges.
        var curve = Smooth([new Point(0, points[0].Y), .. points, new Point(width, points[^1].Y)]);
        var area = curve.Clone();
        area.Figures[0].Segments.Add(new LineSegment(new Point(width, CurveBottom + 12), false));
        area.Figures[0].Segments.Add(new LineSegment(new Point(0, CurveBottom + 12), false));
        area.Figures[0].IsClosed = true;
        var fade = new LinearGradientBrush(Color.FromArgb(70, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 90);
        dc.PushOpacityMask(fade);
        dc.DrawGeometry(stroke, null, area);
        dc.Pop();
        dc.DrawGeometry(null, new Pen(stroke, 2.2) { LineJoin = PenLineJoin.Round }, curve);

        for (int i = 0; i < n; i++)
        {
            var hour = _hours[i];
            double x = points[i].X;
            DrawCentered(dc, i == 0 ? "Now" : HourLabel(hour.Time), 11.5, _theme.TextSecondary, x, 0, dpi);

            var mask = new ImageBrush(WeatherIcons.Get(hour.Condition.Icon, (int)Math.Round(IconSize * dpi))) { Stretch = Stretch.Uniform };
            dc.PushOpacityMask(mask);
            dc.DrawRectangle(_theme.TextPrimary, null, new Rect(x - IconSize / 2, 20, IconSize, IconSize));
            dc.Pop();

            if (hour.PrecipitationChance >= 20)
                DrawCentered(dc, $"{hour.PrecipitationChance}%", 10.5, _theme.Cool, x, 51, dpi);

            dc.DrawEllipse(new SolidColorBrush(Shade(hour.Temperature)), null, points[i], 3, 3);
            DrawCentered(dc, WeatherCard.Deg(hour.Temperature), 14, _theme.TextPrimary, x, points[i].Y - 24, dpi);
        }
    }

    private void DrawCentered(DrawingContext dc, string text, double size, Brush brush, double x, double y, double dpi)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, _font, size, brush, dpi);
        dc.DrawText(formatted, new Point(x - formatted.Width / 2, y));
    }

    /// <summary>"Now", then "14:00" or "2 pm" depending on the user's clock format.</summary>
    private static string HourLabel(DateTime time) =>
        CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains('H')
            ? time.ToString("HH:mm", CultureInfo.CurrentCulture)
            : time.ToString("h tt", CultureInfo.CurrentCulture).ToLower(CultureInfo.CurrentCulture);

    /// <summary>Catmull-Rom spline through the points, as cubic Béziers.</summary>
    private static PathGeometry Smooth(Point[] p)
    {
        var figure = new PathFigure { StartPoint = p[0] };
        for (int i = 0; i < p.Length - 1; i++)
        {
            var before = p[Math.Max(i - 1, 0)];
            var after = p[Math.Min(i + 2, p.Length - 1)];
            var c1 = p[i] + (p[i + 1] - before) / 6;
            var c2 = p[i + 1] - (after - p[i]) / 6;
            figure.Segments.Add(new BezierSegment(c1, c2, p[i + 1], true));
        }
        return new PathGeometry([figure]);
    }

    private static readonly (double Celsius, Color Color)[] Scale =
    [
        (-10, Color.FromRgb(0x9A, 0x8C, 0xE0)),
        (0, Color.FromRgb(0x5E, 0xA8, 0xE0)),
        (8, Color.FromRgb(0x6F, 0xB8, 0xAE)),
        (15, Color.FromRgb(0xA3, 0xC0, 0x5A)),
        (21, Color.FromRgb(0xDC, 0xAA, 0x3A)),
        (28, Color.FromRgb(0xE8, 0x84, 0x3A)),
        (36, Color.FromRgb(0xDC, 0x4A, 0x3A)),
    ];

    private Color Shade(double temperature)
    {
        double c = _fahrenheit ? (temperature - 32) * 5 / 9 : temperature;
        if (c <= Scale[0].Celsius)
            return Scale[0].Color;
        for (int i = 1; i < Scale.Length; i++)
        {
            if (c > Scale[i].Celsius)
                continue;
            var (t0, a) = Scale[i - 1];
            var (t1, b) = Scale[i];
            float f = (float)((c - t0) / (t1 - t0));
            return Color.FromRgb((byte)(a.R + (b.R - a.R) * f), (byte)(a.G + (b.G - a.G) * f), (byte)(a.B + (b.B - a.B) * f));
        }
        return Scale[^1].Color;
    }
}
