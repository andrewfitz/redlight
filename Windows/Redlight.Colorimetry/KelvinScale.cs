namespace Redlight.Colorimetry;

public readonly record struct Chromaticity(double X, double Y);

public sealed record DisplayChromaticities(Chromaticity Red, Chromaticity Green, Chromaticity Blue, Chromaticity White);

public sealed class KelvinScale
{
    public const double Floor = 500;
    private const double KrystekFloor = 1000;
    public const double Ceiling = 15000;
    public const double MaximumDistance = 0.02;
    public const string Icc = "icc";
    public const string Dxgi = "dxgi";

    public IReadOnlyList<double?> Kelvins { get; }
    public string Source { get; }
    public double Minimum { get; }
    public double Maximum { get; }

    private KelvinScale(double?[] kelvins, string source)
    {
        Kelvins = Array.AsReadOnly(kelvins);
        Source = source;
        var known = kelvins.OfType<double>();
        Minimum = known.Min();
        Maximum = known.Max();
    }

    /// <summary>Reads RGB matrix/curve display profiles with recoverable native colorimetry.</summary>
    public static KelvinScale? FromIcc(ReadOnlySpan<byte> profile) => IccDisplayProfile.Read(profile);

    /// <summary>Estimates SDR colorimetry from the supplied chromaticities with an sRGB transfer curve.</summary>
    public static KelvinScale? FromChromaticities(DisplayChromaticities primaries)
    {
        if (!Valid(primaries.Red) || !Valid(primaries.Green) || !Valid(primaries.Blue) || !Valid(primaries.White))
            return null;

        var matrix = new Matrix3(ToXyz(primaries.Red), ToXyz(primaries.Green), ToXyz(primaries.Blue));
        if (!matrix.TryInverse(out var inverse))
            return null;

        var gains = inverse.Apply(ToXyz(primaries.White));
        if (gains is not { X: > 0, Y: > 0, Z: > 0 })
            return null;

        var scaled = new Matrix3(gains.X * matrix.Red, gains.Y * matrix.Green, gains.Z * matrix.Blue);
        return Build(Dxgi, (r, g, b) => scaled.Apply(new(Srgb(r), Srgb(g), Srgb(b))));
    }

    internal static KelvinScale? Build(string source, Func<double, double, double, Tristimulus> convert)
    {
        var kelvins = new double?[101];
        for (var percent = 0; percent < kelvins.Length; percent++)
        {
            var t = percent / 100d;
            var xyz = convert(1, t, Math.Max(0, 2 * t - 1));
            kelvins[percent] = CorrelatedTemperature(xyz.X, xyz.Y, xyz.Z);
        }

        return kelvins.Any(value => value.HasValue) ? new(kelvins, source) : null;
    }

    public static double? CorrelatedTemperature(double x, double y, double z)
    {
        var denominator = x + 15 * y + 3 * z;
        if (!(denominator > 0) || !double.IsFinite(denominator))
            return null;

        var u = 4 * x / denominator;
        var v = 6 * y / denominator;
        double Distance(double temperature)
        {
            var point = PlanckianUv(temperature);
            var deltaU = u - point.U;
            var deltaV = v - point.V;
            return Math.Sqrt(deltaU * deltaU + deltaV * deltaV);
        }

        // Use the same CIE 1960 uv search and acceptance criteria as the Mac Kelvin scale.
        var best = Floor;
        var bestDistance = Distance(best);
        for (var temperature = Floor + 50; temperature <= Ceiling; temperature += 50)
        {
            var distance = Distance(temperature);
            if (distance < bestDistance)
            {
                best = temperature;
                bestDistance = distance;
            }
        }

        var low = Math.Max(Floor, best - 50);
        var high = Math.Min(Ceiling, best + 50);
        for (var iteration = 0; iteration < 40; iteration++)
        {
            var a = low + (high - low) / 3;
            var b = high - (high - low) / 3;
            if (Distance(a) < Distance(b))
                high = b;
            else
                low = a;
        }

        best = (low + high) / 2;
        return best > Floor + 1 && Distance(best) <= MaximumDistance ? best : null;
    }

    private static (double U, double V) PlanckianUv(double temperature) =>
        temperature < KrystekFloor ? SummedPlanckianUv(temperature) : KrystekUv(temperature);

    private static (double U, double V) KrystekUv(double t) =>
        ((0.860117757 + 1.54118254e-4 * t + 1.28641212e-7 * t * t)
            / (1 + 8.42420235e-4 * t + 7.08145163e-7 * t * t),
         (0.317398726 + 4.22806245e-5 * t + 4.20481691e-8 * t * t)
            / (1 - 2.89741816e-5 * t + 1.61456053e-7 * t * t));

    private static (double U, double V) SummedPlanckianUv(double temperature)
    {
        var xyz = default(Tristimulus);
        for (var index = 0; index < ColorMatching.Length; index++)
        {
            var metres = (380 + 10 * index) * 1e-9;
            // Constant factors in Planck's law cancel when computing chromaticity.
            var radiance = 1 / (Math.Pow(metres, 5) * (Math.Exp(1.438_776_9e-2 / (metres * temperature)) - 1));
            xyz += radiance * ColorMatching[index];
        }
        var denominator = xyz.X + 15 * xyz.Y + 3 * xyz.Z;
        return (4 * xyz.X / denominator, 6 * xyz.Y / denominator);
    }

    // CIE 1931 2° color-matching functions, sampled every 10 nm from 380 to 780 nm.
    private static readonly Tristimulus[] ColorMatching =
    [
        new(0.001368, 0.000039, 0.006450), new(0.004243, 0.000120, 0.020050), new(0.014310, 0.000396, 0.067850),
        new(0.043510, 0.001210, 0.207400), new(0.134380, 0.004000, 0.645600), new(0.283900, 0.011600, 1.385600),
        new(0.348280, 0.023000, 1.747060), new(0.336200, 0.038000, 1.772110), new(0.290800, 0.060000, 1.669200),
        new(0.195360, 0.090980, 1.287640), new(0.095640, 0.139020, 0.812950), new(0.032010, 0.208020, 0.465180),
        new(0.004900, 0.323000, 0.272000), new(0.009300, 0.503000, 0.158200), new(0.063270, 0.710000, 0.078250),
        new(0.165500, 0.862000, 0.042160), new(0.290400, 0.954000, 0.020300), new(0.433450, 0.994950, 0.008750),
        new(0.594500, 0.995000, 0.003900), new(0.762100, 0.952000, 0.002100), new(0.916300, 0.870000, 0.001650),
        new(1.026300, 0.757000, 0.001100), new(1.062200, 0.631000, 0.000800), new(1.002600, 0.503000, 0.000340),
        new(0.854450, 0.381000, 0.000190), new(0.642400, 0.265000, 0.000050), new(0.447900, 0.175000, 0.000020),
        new(0.283500, 0.107000, 0), new(0.164900, 0.061000, 0), new(0.087400, 0.032000, 0), new(0.046770, 0.017000, 0),
        new(0.022700, 0.008210, 0), new(0.011359, 0.004102, 0), new(0.005790, 0.002091, 0), new(0.002899, 0.001047, 0),
        new(0.001440, 0.000520, 0), new(0.000690, 0.000249, 0), new(0.000332, 0.000120, 0), new(0.000166, 0.000060, 0),
        new(0.000083, 0.000030, 0), new(0.000042, 0.000015, 0),
    ];

    private static bool Valid(Chromaticity xy) => xy.X > 0 && xy.Y > 0 && xy.X + xy.Y <= 1;
    private static Tristimulus ToXyz(Chromaticity xy) => new(xy.X / xy.Y, 1, (1 - xy.X - xy.Y) / xy.Y);
    private static double Srgb(double value) => value <= 0.04045
        ? value / 12.92
        : Math.Pow((value + 0.055) / 1.055, 2.4);
}

internal readonly record struct Tristimulus(double X, double Y, double Z)
{
    public static Tristimulus operator +(Tristimulus a, Tristimulus b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Tristimulus operator *(double gain, Tristimulus xyz) => new(gain * xyz.X, gain * xyz.Y, gain * xyz.Z);

    public double Dot(Tristimulus other) => X * other.X + Y * other.Y + Z * other.Z;
    public Tristimulus Cross(Tristimulus other) =>
        new(Y * other.Z - Z * other.Y, Z * other.X - X * other.Z, X * other.Y - Y * other.X);
}

internal readonly record struct Matrix3(Tristimulus Red, Tristimulus Green, Tristimulus Blue)
{
    public Tristimulus Apply(Tristimulus rgb) => rgb.X * Red + rgb.Y * Green + rgb.Z * Blue;

    public bool TryInverse(out Matrix3 inverse)
    {
        var first = Green.Cross(Blue);
        var second = Blue.Cross(Red);
        var third = Red.Cross(Green);
        var determinant = Red.Dot(first);
        inverse = default;
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-8)
            return false;

        var scale = 1 / determinant;
        inverse = new(scale * new Tristimulus(first.X, second.X, third.X),
            scale * new Tristimulus(first.Y, second.Y, third.Y),
            scale * new Tristimulus(first.Z, second.Z, third.Z));
        return true;
    }
}
