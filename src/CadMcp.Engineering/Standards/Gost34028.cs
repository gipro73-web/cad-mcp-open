namespace CadMcp.Engineering.Standards;

/// <summary>
/// GOST 34028-2016 nominal rebar assortment values (Table 1).
/// Exact port of <c>core/cadmcp/standards/gost34028.py</c>: nominal diameter d_n (mm),
/// nominal cross-section F_n (mm^2), and nominal mass of 1 m (kg) without intermediate rounding.
/// </summary>
public static class Gost34028
{
    public const string Edition = "ГОСТ 34028-2016 (переиздание 02.2019, поправка от 23.08.2021)";
    public const double DensityKgM3 = 7850.0;

    /// <summary>
    /// Nominal diameter (mm) -> (nominal cross-section F_n mm^2, nominal mass of 1 m kg),
    /// exactly as printed in GOST 34028-2016 Table 1 (29 diameters: 4.0 .. 40.0 mm).
    /// </summary>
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

    /// <summary>Full Table 1 nominal diameter assortment in ascending order (29 values, 4.0 .. 40.0 mm).</summary>
    public static readonly IReadOnlyList<double> A500CAssortmentMm = Table1.Keys.Order().ToArray();

    /// <summary>Usual hot-rolled main series (14 values, 6 .. 40 mm).</summary>
    public static readonly IReadOnlyList<double> A500CMainSeriesMm =
        new double[] { 6, 8, 10, 12, 14, 16, 18, 20, 22, 25, 28, 32, 36, 40 };

    /// <summary>
    /// Nominal mass of 1 m (kg/m) for an exact nominal diameter of Table 1 (within 1e-9 mm IEEE-754 fuzz),
    /// or <c>null</c> when the diameter is not in the table. Never silently rounds non-series fractional
    /// diameters (e.g. 12.04 mm) to a valid Table 1 entry (DM-05.1 DEBT-DM02-01).
    /// </summary>
    public static double? LinearMassKgPerM(double dMm)
    {
        if (!double.IsFinite(dMm))
            return null;
        var key = Math.Round(dMm, 1, MidpointRounding.ToEven);
        if (Math.Abs(dMm - key) > 1e-9)
            return null;
        return Table1.TryGetValue(key, out var row) ? row.MassKgPerM : null;
    }

    /// <summary>
    /// Theoretical unrounded linear mass pi * d^2 / 4 * 7850 kg/m^3 (Note 4 of Table 1).
    /// </summary>
    public static double TheoreticalKgPerM(double dMm)
    {
        var dM = dMm / 1000.0;
        return Math.PI * dM * dM / 4.0 * DensityKgM3;
    }
}
