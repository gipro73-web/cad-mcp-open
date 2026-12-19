namespace CadMcp.Validation.Common;

/// <summary>
/// Immutable GOST 34028-2016 Table 1 nominal linear mass reference used directly by independent validators
/// so <c>CadMcp.Validation</c> has zero assembly reference to <c>CadMcp.Engineering</c>.
/// Independently verified against pi * d^2 / 4 * 7850 kg/m^3 in <c>CadMcp.Validation.Tests</c>.
/// </summary>
public static class Gost34028Reference
{
    public const string Edition = "ГОСТ 34028-2016 (переиздание 02.2019, поправка от 23.08.2021)";
    public const double DensityKgM3 = 7850.0;

    public static readonly IReadOnlyDictionary<double, (double AreaMm2, double MassKgPerM)> Table1 =
        new Dictionary<double, (double AreaMm2, double MassKgPerM)>
        {
            [4.0] = (12.6, 0.099),
            [4.5] = (15.9, 0.125),
            [5.0] = (19.6, 0.154),
            [5.5] = (23.8, 0.187),
            [6.0] = (28.3, 0.222),
            [6.5] = (33.2, 0.261),
            [7.0] = (38.5, 0.302),
            [7.5] = (44.2, 0.347),
            [8.0] = (50.3, 0.395),
            [8.5] = (56.7, 0.445),
            [9.0] = (63.6, 0.499),
            [9.5] = (70.9, 0.556),
            [10.0] = (78.5, 0.617),
            [11.0] = (95.0, 0.746),
            [12.0] = (113.1, 0.888),
            [13.0] = (132.7, 1.042),
            [14.0] = (153.9, 1.208),
            [15.0] = (176.7, 1.387),
            [16.0] = (201.1, 1.578),
            [17.0] = (227.0, 1.782),
            [18.0] = (254.5, 1.998),
            [19.0] = (283.5, 2.226),
            [20.0] = (314.2, 2.466),
            [22.0] = (380.1, 2.984),
            [25.0] = (490.9, 3.853),
            [28.0] = (615.8, 4.834),
            [32.0] = (804.3, 6.313),
            [36.0] = (1017.9, 7.990),
            [40.0] = (1256.6, 9.865),
        };

    public static readonly IReadOnlyList<double> A500CAssortmentMm = Table1.Keys.Order().ToArray();

    public static double? LinearMassKgPerM(double dMm)
    {
        if (!double.IsFinite(dMm))
            return null;
        var key = Math.Round(dMm, 1, MidpointRounding.ToEven);
        if (Math.Abs(dMm - key) > 1e-9)
            return null;
        return Table1.TryGetValue(key, out var row) ? row.MassKgPerM : null;
    }

    public static double TheoreticalKgPerM(double dMm)
    {
        var dM = dMm / 1000.0;
        return Math.PI * dM * dM / 4.0 * DensityKgM3;
    }
}
