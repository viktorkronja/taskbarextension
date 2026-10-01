namespace TaskbarExtension;

/// <summary>
/// Where the moon is, how much of it is lit, and when it rises and sets: a port of the moon formulas from
/// SunCalc (Vladimir Agafonkin, BSD 2-clause). Accurate to a few minutes, plenty for "when is it up".
/// All times are UTC.
/// </summary>
internal static class Moon
{
    private const double Rad = Math.PI / 180;
    private const double Obliquity = Rad * 23.4397;
    // The horizon a rising moon has to clear: its apparent radius and parallax, roughly.
    private const double HorizonCorrection = 0.133 * Rad;
    private static readonly DateTime J2000 = new(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Phase 0 = new, 0.25 = first quarter, 0.5 = full, 0.75 = last quarter; Fraction is the part lit.</summary>
    public static (double Phase, double Fraction) Illumination(DateTime utc)
    {
        double d = Days(utc);
        var (sunRa, sunDec) = SunCoords(d);
        var (ra, dec, dist) = MoonCoords(d);
        const double sunDistance = 149598000; // km
        double phi = Math.Acos(Math.Sin(sunDec) * Math.Sin(dec) + Math.Cos(sunDec) * Math.Cos(dec) * Math.Cos(sunRa - ra));
        double inc = Math.Atan2(sunDistance * Math.Sin(phi), dist - sunDistance * Math.Cos(phi));
        double angle = Math.Atan2(Math.Cos(sunDec) * Math.Sin(sunRa - ra),
            Math.Sin(sunDec) * Math.Cos(dec) - Math.Cos(sunDec) * Math.Sin(dec) * Math.Cos(sunRa - ra));
        return (0.5 + 0.5 * inc * (angle < 0 ? -1 : 1) / Math.PI, (1 + Math.Cos(inc)) / 2);
    }

    public static string PhaseName(double phase) => phase switch
    {
        < 0.03 or > 0.97 => "New moon",
        < 0.22 => "Waxing crescent",
        < 0.28 => "First quarter",
        < 0.47 => "Waxing gibbous",
        < 0.53 => "Full moon",
        < 0.72 => "Waning gibbous",
        < 0.78 => "Last quarter",
        _ => "Waning crescent",
    };

    public static bool IsUp(DateTime utc, double latitude, double longitude) => Altitude(utc, latitude, longitude) - HorizonCorrection > 0;

    /// <summary>The first moonrise and first moonset after <paramref name="utc"/>, looking up to two days ahead.</summary>
    public static (DateTime? Rise, DateTime? Set) NextRiseAndSet(DateTime utc, double latitude, double longitude)
    {
        // Fit a parabola through the altitude every hour and find where it crosses the horizon.
        DateTime? rise = null, set = null;
        double h0 = Altitude(utc, latitude, longitude) - HorizonCorrection;
        for (int i = 1; i <= 48 && (rise == null || set == null); i += 2)
        {
            double h1 = Altitude(utc.AddHours(i), latitude, longitude) - HorizonCorrection;
            double h2 = Altitude(utc.AddHours(i + 1), latitude, longitude) - HorizonCorrection;
            double a = (h0 + h2) / 2 - h1, b = (h2 - h0) / 2;
            double xe = -b / (2 * a), ye = (a * xe + b) * xe + h1, discriminant = b * b - 4 * a * h1;
            int roots = 0;
            double x1 = 0, x2 = 0;
            if (discriminant >= 0)
            {
                double dx = Math.Sqrt(discriminant) / (Math.Abs(a) * 2);
                x1 = xe - dx;
                x2 = xe + dx;
                if (Math.Abs(x1) <= 1)
                    roots++;
                if (Math.Abs(x2) <= 1)
                    roots++;
                if (x1 < -1)
                    x1 = x2;
            }
            if (roots == 1)
            {
                if (h0 < 0)
                    rise ??= utc.AddHours(i + x1);
                else
                    set ??= utc.AddHours(i + x1);
            }
            else if (roots == 2)
            {
                rise ??= utc.AddHours(i + (ye < 0 ? x2 : x1));
                set ??= utc.AddHours(i + (ye < 0 ? x1 : x2));
            }
            h0 = h2;
        }
        return (rise, set);
    }

    /// <summary>Where the moon is: compass bearing (0 = north, 90 = east) and height above the horizon, in degrees.</summary>
    public static (double Bearing, double Altitude) Position(DateTime utc, double latitude, double longitude)
    {
        double d = Days(utc), phi = Rad * latitude;
        var (ra, dec, _) = MoonCoords(d);
        double hourAngle = Rad * (280.16 + 360.9856235 * d) + Rad * longitude - ra;
        // SunCalc's azimuth counts from south towards west; turn it into a bearing from north.
        double azimuth = Math.Atan2(Math.Sin(hourAngle), Math.Cos(hourAngle) * Math.Sin(phi) - Math.Tan(dec) * Math.Cos(phi));
        return ((azimuth / Rad + 180) % 360, Altitude(utc, latitude, longitude) / Rad);
    }

    /// <summary>Altitude above the horizon, in radians, corrected for refraction.</summary>
    private static double Altitude(DateTime utc, double latitude, double longitude)
    {
        double d = Days(utc), phi = Rad * latitude;
        var (ra, dec, _) = MoonCoords(d);
        double hourAngle = Rad * (280.16 + 360.9856235 * d) + Rad * longitude - ra;
        double h = Math.Asin(Math.Sin(phi) * Math.Sin(dec) + Math.Cos(phi) * Math.Cos(dec) * Math.Cos(hourAngle));
        double clamped = Math.Max(h, 0);
        return h + 0.0002967 / Math.Tan(clamped + 0.00312536 / (clamped + 0.08901179));
    }

    private static double Days(DateTime utc) => (utc - J2000).TotalDays;

    private static (double Ra, double Dec, double Distance) MoonCoords(double d)
    {
        double l0 = Rad * (218.316 + 13.176396 * d); // mean ecliptic longitude
        double m = Rad * (134.963 + 13.064993 * d);  // mean anomaly
        double f = Rad * (93.272 + 13.229350 * d);   // mean distance
        double l = l0 + Rad * 6.289 * Math.Sin(m), b = Rad * 5.128 * Math.Sin(f);
        return (RightAscension(l, b), Declination(l, b), 385001 - 20905 * Math.Cos(m));
    }

    private static (double Ra, double Dec) SunCoords(double d)
    {
        double m = Rad * (357.5291 + 0.98560028 * d);
        double center = Rad * (1.9148 * Math.Sin(m) + 0.02 * Math.Sin(2 * m) + 0.0003 * Math.Sin(3 * m));
        double l = m + center + Rad * 102.9372 + Math.PI;
        return (RightAscension(l, 0), Declination(l, 0));
    }

    private static double RightAscension(double l, double b) =>
        Math.Atan2(Math.Sin(l) * Math.Cos(Obliquity) - Math.Tan(b) * Math.Sin(Obliquity), Math.Cos(l));

    private static double Declination(double l, double b) =>
        Math.Asin(Math.Sin(b) * Math.Cos(Obliquity) + Math.Cos(b) * Math.Sin(Obliquity) * Math.Sin(l));
}
