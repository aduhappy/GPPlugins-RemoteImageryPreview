using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RemoteImageryPreview.Services;

/// <summary>
/// Pure-C#, zero-dependency ellipsoidal inverse projection fallback for common projected CRS
/// when host geometry.transformBatch does not support a layer's projection (e.g., CGCS2000_Albers,
/// custom Albers Equal-Area Conic, Gauss-Kruger / UTM Transverse Mercator, Lambert Conformal Conic,
/// or Web Mercator).
/// </summary>
public static partial class ProjectionFallback
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Wgs84SemiMajor = 6378137.0;
    private const double Wgs84InvFlattening = 298.257223563;
    private const double Cgcs2000InvFlattening = 298.257222101;
    private static readonly ConcurrentDictionary<string, ProjectionSpec?> SpecCache = new(StringComparer.Ordinal);

    private enum ProjectionKind
    {
        WebMercator,
        AlbersEqualArea,
        TransverseMercator,
        LambertConformalConic,
    }

    private sealed record ProjectionSpec(
        ProjectionKind Kind,
        string Label,
        double SemiMajor,
        double InvFlattening,
        double CentralMeridianDeg,
        double LatitudeOfOriginDeg,
        double StandardParallel1Deg,
        double StandardParallel2Deg,
        double ScaleFactor,
        double FalseEastingMeters,
        double FalseNorthingMeters,
        double LinearUnitToMeters,
        bool HasTwoStandardParallels);

    /// <summary>
    /// Attempts to extract a top-level projected EPSG authority code (e.g., "EPSG:32650")
    /// from WKT1 PROJCS[...] without accidentally grabbing the inner GEOGCS EPSG:4326 code.
    /// </summary>
    public static bool TryExtractProjectedEpsgCode(string? crs, out string epsgCode)
    {
        epsgCode = string.Empty;
        if (string.IsNullOrWhiteSpace(crs))
        {
            return false;
        }

        string trimmed = crs.Trim();
        Match direct = DirectEpsgRegex().Match(trimmed);
        if (direct.Success)
        {
            epsgCode = "EPSG:" + direct.Groups[1].Value;
            return true;
        }

        if (!trimmed.Contains("PROJCS[", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("PROJCRS[", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Only inspect trailing top-level AUTHORITY["EPSG","xxxx"] / ID["EPSG",xxxx] at the end of PROJCS/PROJCRS.
        Match tailAuth = TrailingWkt1AuthorityRegex().Match(trimmed);
        if (tailAuth.Success)
        {
            epsgCode = "EPSG:" + tailAuth.Groups[1].Value;
            return true;
        }

        Match tailId = TrailingWkt2IdRegex().Match(trimmed);
        if (tailId.Success)
        {
            epsgCode = "EPSG:" + tailId.Groups[1].Value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Attempts to project a batch of (X, Y) coordinates from the given projected CRS string
    /// (WKT1, ESRI .prj, WKT2, or EPSG code) into WGS84/CGCS2000 geographic (Lon, Lat) degrees.
    /// </summary>
    public static bool TryTransformExtentToWgs84(
        string? sourceCrs,
        double[][] samplePoints,
        out (double MinLon, double MinLat, double MaxLon, double MaxLat) wgsExtent,
        out string methodLabel)
    {
        wgsExtent = default;
        methodLabel = string.Empty;

        if (string.IsNullOrWhiteSpace(sourceCrs) || samplePoints.Length == 0)
        {
            return false;
        }

        if (!TryParseProjectionSpec(sourceCrs, out ProjectionSpec? spec) || spec is null)
        {
            return false;
        }

        double minLon = double.PositiveInfinity;
        double minLat = double.PositiveInfinity;
        double maxLon = double.NegativeInfinity;
        double maxLat = double.NegativeInfinity;

        foreach (double[] pt in samplePoints)
        {
            if (pt.Length < 2 || !double.IsFinite(pt[0]) || !double.IsFinite(pt[1]))
            {
                return false;
            }

            if (!TryInverseProjectPoint(spec, pt[0], pt[1], out double lon, out double lat))
            {
                return false;
            }

            if (!double.IsFinite(lon) || !double.IsFinite(lat) ||
                lon < -180.0 || lon > 180.0 || lat < -90.0 || lat > 90.0)
            {
                return false;
            }

            if (lon < minLon) minLon = lon;
            if (lon > maxLon) maxLon = lon;
            if (lat < minLat) minLat = lat;
            if (lat > maxLat) maxLat = lat;
        }

        if (!double.IsFinite(minLon) || !double.IsFinite(minLat) ||
            !double.IsFinite(maxLon) || !double.IsFinite(maxLat) ||
            minLon > maxLon || minLat > maxLat)
        {
            return false;
        }

        wgsExtent = (minLon, minLat, maxLon, maxLat);
        methodLabel = spec.Label;
        return true;
    }

    /// <summary>
    /// Transforms a single projected point (X, Y) in sourceCrs to (Lon, Lat) in degrees.
    /// </summary>
    public static bool TryInverseProjectPoint(
        string? sourceCrs,
        double x,
        double y,
        out double lonDeg,
        out double latDeg)
    {
        lonDeg = 0;
        latDeg = 0;
        if (string.IsNullOrWhiteSpace(sourceCrs) || !TryGetCachedSpec(sourceCrs, out ProjectionSpec? spec) || spec is null)
        {
            return false;
        }

        return TryInverseProjectPoint(spec, x, y, out lonDeg, out latDeg);
    }

    /// <summary>
    /// Transforms a single WGS84/CGCS2000 geographic point (Lon, Lat) in degrees forward into projected (X, Y)
    /// in targetCrs (supporting Albers Equal-Area, Transverse Mercator / UTM / Gauss-Kruger, Lambert Conformal Conic,
    /// and Web Mercator). Cached spec lookup keeps per-tile rendering fast with zero per-frame regex overhead.
    /// </summary>
    public static bool TryForwardProjectPoint(
        string? targetCrs,
        double lonDeg,
        double latDeg,
        out double x,
        out double y)
    {
        x = 0;
        y = 0;
        if (string.IsNullOrWhiteSpace(targetCrs) ||
            !double.IsFinite(lonDeg) || !double.IsFinite(latDeg) ||
            !TryGetCachedSpec(targetCrs, out ProjectionSpec? spec) || spec is null)
        {
            return false;
        }

        return TryForwardProjectPoint(spec, lonDeg, latDeg, out x, out y);
    }

    public static bool CanProject(string? crs) =>
        !string.IsNullOrWhiteSpace(crs) && TryGetCachedSpec(crs, out ProjectionSpec? spec) && spec is not null;

    private static bool TryGetCachedSpec(string crs, out ProjectionSpec? spec)
    {
        spec = SpecCache.GetOrAdd(crs, static key => TryParseProjectionSpec(key, out ProjectionSpec? parsed) ? parsed : null);
        return spec is not null;
    }

    private static bool TryForwardProjectPoint(
        ProjectionSpec spec,
        double lonDeg,
        double latDeg,
        out double x,
        out double y)
    {
        bool ok = spec.Kind switch
        {
            ProjectionKind.WebMercator => ForwardWebMercator(spec, lonDeg, latDeg, out x, out y),
            ProjectionKind.AlbersEqualArea => ForwardAlbersEqualArea(spec, lonDeg, latDeg, out x, out y),
            ProjectionKind.TransverseMercator => ForwardTransverseMercator(spec, lonDeg, latDeg, out x, out y),
            ProjectionKind.LambertConformalConic => ForwardLambertConformalConic(spec, lonDeg, latDeg, out x, out y),
            _ => Fail(out x, out y),
        };

        if (!ok || !double.IsFinite(x) || !double.IsFinite(y) || spec.LinearUnitToMeters <= 0)
        {
            return Fail(out x, out y);
        }

        x /= spec.LinearUnitToMeters;
        y /= spec.LinearUnitToMeters;
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static bool TryInverseProjectPoint(
        ProjectionSpec spec,
        double x,
        double y,
        out double lonDeg,
        out double latDeg)
    {
        double xMeters = x * spec.LinearUnitToMeters;
        double yMeters = y * spec.LinearUnitToMeters;

        return spec.Kind switch
        {
            ProjectionKind.WebMercator => InverseWebMercator(xMeters, yMeters, spec.SemiMajor, out lonDeg, out latDeg),
            ProjectionKind.AlbersEqualArea => InverseAlbersEqualArea(spec, xMeters, yMeters, out lonDeg, out latDeg),
            ProjectionKind.TransverseMercator => InverseTransverseMercator(spec, xMeters, yMeters, out lonDeg, out latDeg),
            ProjectionKind.LambertConformalConic => InverseLambertConformalConic(spec, xMeters, yMeters, out lonDeg, out latDeg),
            _ => Fail(out lonDeg, out latDeg),
        };
    }

    private static bool TryParseProjectionSpec(string crs, out ProjectionSpec? spec)
    {
        spec = null;
        string trimmed = crs.Trim();

        // 1. Web Mercator fast path
        if (RoiResolver.IsWebMercator(trimmed))
        {
            spec = new ProjectionSpec(
                ProjectionKind.WebMercator,
                "EPSG:3857 数学反算",
                Wgs84SemiMajor,
                Wgs84InvFlattening,
                0, 0, 0, 0, 1.0, 0, 0, 1.0, false);
            return true;
        }

        // 2. Direct EPSG code or top-level projected EPSG (UTM / CGCS2000 3-degree GK)
        if (TryExtractProjectedEpsgCode(trimmed, out string epsg) &&
            TryBuildFromEpsgCode(epsg, out ProjectionSpec? epsgSpec))
        {
            // Prefer explicit WKT parameters when present; use EPSG spec when WKT lacks PROJECTION[].
            if (!trimmed.Contains("PROJECTION[", StringComparison.OrdinalIgnoreCase) &&
                !trimmed.Contains("METHOD[", StringComparison.OrdinalIgnoreCase))
            {
                spec = epsgSpec;
                return true;
            }
        }

        // 3. Parse WKT1 / ESRI .prj / WKT2 projection name & parameters
        string? projName = ExtractProjectionName(trimmed);
        if (string.IsNullOrWhiteSpace(projName))
        {
            if (TryExtractProjectedEpsgCode(trimmed, out string fallbackEpsg) &&
                TryBuildFromEpsgCode(fallbackEpsg, out ProjectionSpec? fallbackSpec))
            {
                spec = fallbackSpec;
                return true;
            }

            return false;
        }

        (double a, double invF) = ExtractEllipsoid(trimmed);
        double unitToMeters = ExtractLinearUnitToMeters(trimmed);
        double falseEasting = ReadParameter(trimmed, "false_easting", "easting at false origin") ?? 0.0;
        double falseNorthing = ReadParameter(trimmed, "false_northing", "northing at false origin") ?? 0.0;
        // WKT1 stores false easting/northing in linear units of the PROJCS.
        double falseEastingM = falseEasting * unitToMeters;
        double falseNorthingM = falseNorthing * unitToMeters;

        string norm = NormalizeName(projName);

        if (norm.Contains("albers", StringComparison.Ordinal))
        {
            double lon0 = ReadParameter(
                trimmed,
                "central_meridian",
                "longitude_of_center",
                "longitude_of_origin",
                "longitude of false origin") ?? 0.0;
            double lat0 = ReadParameter(
                trimmed,
                "latitude_of_origin",
                "latitude_of_center",
                "latitude of false origin") ?? 0.0;
            double? sp1 = ReadParameter(trimmed, "standard_parallel_1", "latitude of 1st standard parallel");
            double? sp2 = ReadParameter(trimmed, "standard_parallel_2", "latitude of 2nd standard parallel");
            if (!sp1.HasValue && !sp2.HasValue)
            {
                return false;
            }

            double p1 = sp1 ?? sp2!.Value;
            double p2 = sp2 ?? sp1!.Value;

            spec = new ProjectionSpec(
                ProjectionKind.AlbersEqualArea,
                "Albers 等面积圆锥纯数学反算",
                a,
                invF,
                lon0,
                lat0,
                p1,
                p2,
                1.0,
                falseEastingM,
                falseNorthingM,
                unitToMeters,
                HasTwoStandardParallels: true);
            return true;
        }

        if (norm.Contains("transversemercator", StringComparison.Ordinal) ||
            norm.Contains("gausskruger", StringComparison.Ordinal))
        {
            double lon0 = ReadParameter(
                trimmed,
                "central_meridian",
                "longitude_of_origin",
                "longitude of natural origin") ?? 0.0;
            double lat0 = ReadParameter(
                trimmed,
                "latitude_of_origin",
                "latitude of natural origin") ?? 0.0;
            double k0 = ReadParameter(trimmed, "scale_factor", "scale factor at natural origin") ?? 1.0;

            spec = new ProjectionSpec(
                ProjectionKind.TransverseMercator,
                "横轴墨卡托/高斯克吕格纯数学反算",
                a,
                invF,
                lon0,
                lat0,
                0.0,
                0.0,
                k0,
                falseEastingM,
                falseNorthingM,
                unitToMeters,
                HasTwoStandardParallels: false);
            return true;
        }

        if (norm.Contains("lambertconformalconic", StringComparison.Ordinal) ||
            norm.Contains("lambertconicconformal", StringComparison.Ordinal))
        {
            double lon0 = ReadParameter(
                trimmed,
                "central_meridian",
                "longitude_of_origin",
                "longitude of false origin",
                "longitude of natural origin") ?? 0.0;
            double lat0 = ReadParameter(
                trimmed,
                "latitude_of_origin",
                "latitude of false origin",
                "latitude of natural origin") ?? 0.0;
            double? sp1 = ReadParameter(trimmed, "standard_parallel_1", "latitude of 1st standard parallel");
            double? sp2 = ReadParameter(trimmed, "standard_parallel_2", "latitude of 2nd standard parallel");
            double k0 = ReadParameter(trimmed, "scale_factor", "scale factor at natural origin") ?? 1.0;
            bool is2Sp = sp1.HasValue && sp2.HasValue;

            spec = new ProjectionSpec(
                ProjectionKind.LambertConformalConic,
                "Lambert 等角圆锥纯数学反算",
                a,
                invF,
                lon0,
                lat0,
                sp1 ?? lat0,
                sp2 ?? sp1 ?? lat0,
                k0,
                falseEastingM,
                falseNorthingM,
                unitToMeters,
                HasTwoStandardParallels: is2Sp);
            return true;
        }

        if (norm.Contains("mercator", StringComparison.Ordinal) &&
            (norm.Contains("pseudo", StringComparison.Ordinal) || norm.Contains("auxiliary", StringComparison.Ordinal)))
        {
            spec = new ProjectionSpec(
                ProjectionKind.WebMercator,
                "Web Mercator 纯数学反算",
                a,
                invF,
                0, 0, 0, 0, 1.0, falseEastingM, falseNorthingM, unitToMeters, false);
            return true;
        }

        return false;
    }

    private static bool TryBuildFromEpsgCode(string epsgCode, out ProjectionSpec? spec)
    {
        spec = null;
        if (!epsgCode.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(epsgCode[5..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
        {
            return false;
        }

        if (code == 3857)
        {
            spec = new ProjectionSpec(
                ProjectionKind.WebMercator, "EPSG:3857 数学反算",
                Wgs84SemiMajor, Wgs84InvFlattening, 0, 0, 0, 0, 1.0, 0, 0, 1.0, false);
            return true;
        }

        // WGS 84 / UTM zone 1N..60N (32601..32660) & 1S..60S (32701..32760)
        if (code is (>= 32601 and <= 32660) or (>= 32701 and <= 32760))
        {
            bool south = code >= 32700;
            int zone = code - (south ? 32700 : 32600);
            double lon0 = zone * 6.0 - 183.0;
            spec = new ProjectionSpec(
                ProjectionKind.TransverseMercator,
                $"EPSG:{code} (UTM) 纯数学反算",
                Wgs84SemiMajor,
                Wgs84InvFlattening,
                lon0,
                0.0,
                0.0,
                0.0,
                0.9996,
                500000.0,
                south ? 10000000.0 : 0.0,
                1.0,
                false);
            return true;
        }

        // CGCS2000 / 3-degree Gauss-Kruger zone 25..45 with zone prefix (EPSG:4513..4533)
        if (code is >= 4513 and <= 4533)
        {
            int zone = 25 + (code - 4513);
            double lon0 = zone * 3.0;
            double falseEasting = zone * 1_000_000.0 + 500_000.0;
            spec = new ProjectionSpec(
                ProjectionKind.TransverseMercator,
                $"EPSG:{code} (CGCS2000 3°带) 纯数学反算",
                Wgs84SemiMajor,
                Cgcs2000InvFlattening,
                lon0,
                0.0,
                0.0,
                0.0,
                1.0,
                falseEasting,
                0.0,
                1.0,
                false);
            return true;
        }

        // CGCS2000 / 3-degree Gauss-Kruger CM 75E..135E without zone prefix (EPSG:4534..4554)
        if (code is >= 4534 and <= 4554)
        {
            double lon0 = 75.0 + (code - 4534) * 3.0;
            spec = new ProjectionSpec(
                ProjectionKind.TransverseMercator,
                $"EPSG:{code} (CGCS2000 3°带无带号) 纯数学反算",
                Wgs84SemiMajor,
                Cgcs2000InvFlattening,
                lon0,
                0.0,
                0.0,
                0.0,
                1.0,
                500_000.0,
                0.0,
                1.0,
                false);
            return true;
        }

        return false;
    }

    private static bool InverseWebMercator(double x, double y, double a, out double lonDeg, out double latDeg)
    {
        lonDeg = (x / a) * RadToDeg;
        latDeg = (2.0 * Math.Atan(Math.Exp(y / a)) - Math.PI / 2.0) * RadToDeg;
        return double.IsFinite(lonDeg) && double.IsFinite(latDeg);
    }

    private static bool ForwardWebMercator(ProjectionSpec spec, double lonDeg, double latDeg, out double x, out double y)
    {
        double clampedLat = Math.Clamp(latDeg, -85.05112878, 85.05112878);
        x = spec.FalseEastingMeters + spec.SemiMajor * lonDeg * DegToRad;
        y = spec.FalseNorthingMeters + spec.SemiMajor * Math.Log(Math.Tan(Math.PI * 0.25 + clampedLat * DegToRad * 0.5));
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static bool ForwardAlbersEqualArea(ProjectionSpec spec, double lonDeg, double latDeg, out double x, out double y)
    {
        double a = spec.SemiMajor;
        double f = spec.InvFlattening > 0 ? 1.0 / spec.InvFlattening : 0.0;
        double e2 = 2.0 * f - f * f;
        double e = Math.Sqrt(Math.Max(0.0, e2));

        double phi0 = spec.LatitudeOfOriginDeg * DegToRad;
        double lam0 = spec.CentralMeridianDeg * DegToRad;
        double phi1 = spec.StandardParallel1Deg * DegToRad;
        double phi2 = spec.StandardParallel2Deg * DegToRad;
        double phi = Math.Clamp(latDeg, -89.9999, 89.9999) * DegToRad;
        double lam = lonDeg * DegToRad;

        double m1 = AlbersM(phi1, e2);
        double m2 = AlbersM(phi2, e2);
        double q0 = AlbersQ(phi0, e, e2);
        double q1 = AlbersQ(phi1, e, e2);
        double q2 = AlbersQ(phi2, e, e2);
        double q = AlbersQ(phi, e, e2);

        double n = Math.Abs(phi1 - phi2) < 1e-10
            ? Math.Sin(phi1)
            : (m1 * m1 - m2 * m2) / (q2 - q1);
        if (!double.IsFinite(n) || Math.Abs(n) < 1e-12)
        {
            return Fail(out x, out y);
        }

        double c = m1 * m1 + n * q1;
        double rho0Sq = c - n * q0;
        double rhoSq = c - n * q;
        if (rho0Sq < 0 || rhoSq < 0)
        {
            return Fail(out x, out y);
        }

        double rho0 = a * Math.Sqrt(rho0Sq) / n;
        double rho = a * Math.Sqrt(rhoSq) / n;
        double theta = n * (lam - lam0);

        x = spec.FalseEastingMeters + rho * Math.Sin(theta);
        y = spec.FalseNorthingMeters + rho0 - rho * Math.Cos(theta);
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static bool ForwardTransverseMercator(ProjectionSpec spec, double lonDeg, double latDeg, out double x, out double y)
    {
        double a = spec.SemiMajor;
        double f = spec.InvFlattening > 0 ? 1.0 / spec.InvFlattening : 0.0;
        double e2 = 2.0 * f - f * f;
        double e4 = e2 * e2;
        double e6 = e4 * e2;
        double ep2 = e2 / (1.0 - e2);
        double k0 = spec.ScaleFactor;
        if (k0 <= 0)
        {
            return Fail(out x, out y);
        }

        double lam0 = spec.CentralMeridianDeg * DegToRad;
        double phi0 = spec.LatitudeOfOriginDeg * DegToRad;
        double phi = Math.Clamp(latDeg, -89.9999, 89.9999) * DegToRad;
        double lam = lonDeg * DegToRad;

        double m0 = MeridionalArc(a, e2, e4, e6, phi0);
        double m = MeridionalArc(a, e2, e4, e6, phi);

        double sinPhi = Math.Sin(phi);
        double cosPhi = Math.Cos(phi);
        double tanPhi = Math.Abs(cosPhi) < 1e-12 ? 0.0 : sinPhi / cosPhi;
        double nVal = a / Math.Sqrt(1.0 - e2 * sinPhi * sinPhi);
        double tVal = tanPhi * tanPhi;
        double cVal = ep2 * cosPhi * cosPhi;
        double aVal = cosPhi * (lam - lam0);
        double a2 = aVal * aVal;
        double a3 = a2 * aVal;
        double a4 = a2 * a2;
        double a5 = a4 * aVal;
        double a6 = a4 * a2;

        x = spec.FalseEastingMeters + k0 * nVal * (
            aVal
            + (1.0 - tVal + cVal) * a3 / 6.0
            + (5.0 - 18.0 * tVal + tVal * tVal + 72.0 * cVal - 58.0 * ep2) * a5 / 120.0);

        y = spec.FalseNorthingMeters + k0 * (
            m - m0 + nVal * tanPhi * (
                a2 / 2.0
                + (5.0 - tVal + 9.0 * cVal + 4.0 * cVal * cVal) * a4 / 24.0
                + (61.0 - 58.0 * tVal + tVal * tVal + 600.0 * cVal - 330.0 * ep2) * a6 / 720.0));

        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static bool ForwardLambertConformalConic(ProjectionSpec spec, double lonDeg, double latDeg, out double x, out double y)
    {
        double a = spec.SemiMajor;
        double f = spec.InvFlattening > 0 ? 1.0 / spec.InvFlattening : 0.0;
        double e2 = 2.0 * f - f * f;
        double e = Math.Sqrt(Math.Max(0.0, e2));

        double phi0 = spec.LatitudeOfOriginDeg * DegToRad;
        double lam0 = spec.CentralMeridianDeg * DegToRad;
        double phi1 = spec.StandardParallel1Deg * DegToRad;
        double phi2 = spec.StandardParallel2Deg * DegToRad;
        double phi = Math.Clamp(latDeg, -89.9999, 89.9999) * DegToRad;
        double lam = lonDeg * DegToRad;

        double m1 = AlbersM(phi1, e2);
        double t0 = LambertT(phi0, e);
        double t1 = LambertT(phi1, e);
        double t = LambertT(phi, e);

        double n;
        double fConst;
        if (spec.HasTwoStandardParallels && Math.Abs(phi1 - phi2) > 1e-10)
        {
            double m2 = AlbersM(phi2, e2);
            double t2 = LambertT(phi2, e);
            n = (Math.Log(m1) - Math.Log(m2)) / (Math.Log(t1) - Math.Log(t2));
            fConst = m1 / (n * Math.Pow(t1, n));
        }
        else
        {
            n = Math.Sin(phi1);
            fConst = (m1 * spec.ScaleFactor) / (n * Math.Pow(t1, n));
        }

        if (!double.IsFinite(n) || Math.Abs(n) < 1e-12 || !double.IsFinite(fConst))
        {
            return Fail(out x, out y);
        }

        double rho0 = a * fConst * Math.Pow(t0, n);
        double rho = a * fConst * Math.Pow(t, n);
        double theta = n * (lam - lam0);

        x = spec.FalseEastingMeters + rho * Math.Sin(theta);
        y = spec.FalseNorthingMeters + rho0 - rho * Math.Cos(theta);
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static bool InverseAlbersEqualArea(ProjectionSpec spec, double x, double y, out double lonDeg, out double latDeg)
    {
        double a = spec.SemiMajor;
        double f = spec.InvFlattening > 0 ? 1.0 / spec.InvFlattening : 0.0;
        double e2 = 2.0 * f - f * f;
        double e = Math.Sqrt(Math.Max(0.0, e2));

        double phi0 = spec.LatitudeOfOriginDeg * DegToRad;
        double lam0 = spec.CentralMeridianDeg * DegToRad;
        double phi1 = spec.StandardParallel1Deg * DegToRad;
        double phi2 = spec.StandardParallel2Deg * DegToRad;

        double m1 = AlbersM(phi1, e2);
        double m2 = AlbersM(phi2, e2);
        double q0 = AlbersQ(phi0, e, e2);
        double q1 = AlbersQ(phi1, e, e2);
        double q2 = AlbersQ(phi2, e, e2);

        double n = Math.Abs(phi1 - phi2) < 1e-10
            ? Math.Sin(phi1)
            : (m1 * m1 - m2 * m2) / (q2 - q1);
        if (!double.IsFinite(n) || Math.Abs(n) < 1e-12)
        {
            return Fail(out lonDeg, out latDeg);
        }

        double c = m1 * m1 + n * q1;
        double rho0Sq = c - n * q0;
        if (rho0Sq < 0)
        {
            return Fail(out lonDeg, out latDeg);
        }

        double rho0 = a * Math.Sqrt(rho0Sq) / n;

        double dx = x - spec.FalseEastingMeters;
        double dy = y - spec.FalseNorthingMeters;
        double rho = double.Hypot(dx, rho0 - dy);
        double theta = n >= 0.0
            ? Math.Atan2(dx, rho0 - dy)
            : Math.Atan2(-dx, dy - rho0);

        double lam = lam0 + theta / n;
        double rhoNOverA = (rho * n) / a;
        double q = (c - rhoNOverA * rhoNOverA) / n;

        double phi;
        if (e < 1e-10)
        {
            phi = Math.Asin(Math.Clamp(q * 0.5, -1.0, 1.0));
        }
        else
        {
            double qPole = AlbersQ(Math.PI * 0.5, e, e2);
            if (Math.Abs(q) >= qPole - 1e-12)
            {
                phi = q >= 0 ? Math.PI * 0.5 : -Math.PI * 0.5;
            }
            else
            {
                phi = Math.Asin(Math.Clamp(q * 0.5, -1.0, 1.0));
                for (int iter = 0; iter < 15; iter++)
                {
                    double sinPhi = Math.Sin(phi);
                    double cosPhi = Math.Cos(phi);
                    if (Math.Abs(cosPhi) < 1e-12)
                    {
                        break;
                    }

                    double oneMinusE2Sin2 = 1.0 - e2 * sinPhi * sinPhi;
                    double eSinPhi = e * sinPhi;
                    double term = (q / (1.0 - e2))
                        - (sinPhi / oneMinusE2Sin2)
                        + (1.0 / (2.0 * e)) * Math.Log((1.0 - eSinPhi) / (1.0 + eSinPhi));
                    double dPhi = (oneMinusE2Sin2 * oneMinusE2Sin2 / (2.0 * cosPhi)) * term;
                    phi += dPhi;
                    if (Math.Abs(dPhi) < 1e-13)
                    {
                        break;
                    }
                }
            }
        }

        lonDeg = NormalizeLongitude(lam * RadToDeg);
        latDeg = phi * RadToDeg;
        return double.IsFinite(lonDeg) && double.IsFinite(latDeg);
    }

    private static double AlbersM(double phi, double e2)
    {
        double sinPhi = Math.Sin(phi);
        return Math.Cos(phi) / Math.Sqrt(1.0 - e2 * sinPhi * sinPhi);
    }

    private static double AlbersQ(double phi, double e, double e2)
    {
        double sinPhi = Math.Sin(phi);
        if (e < 1e-10)
        {
            return 2.0 * sinPhi;
        }

        double eSinPhi = e * sinPhi;
        return (1.0 - e2) * (
            (sinPhi / (1.0 - e2 * sinPhi * sinPhi)) -
            (1.0 / (2.0 * e)) * Math.Log((1.0 - eSinPhi) / (1.0 + eSinPhi)));
    }

    private static bool InverseTransverseMercator(ProjectionSpec spec, double x, double y, out double lonDeg, out double latDeg)
    {
        double a = spec.SemiMajor;
        double f = spec.InvFlattening > 0 ? 1.0 / spec.InvFlattening : 0.0;
        double e2 = 2.0 * f - f * f;
        double e4 = e2 * e2;
        double e6 = e4 * e2;
        double ep2 = e2 / (1.0 - e2);

        double k0 = spec.ScaleFactor;
        if (k0 <= 0)
        {
            return Fail(out lonDeg, out latDeg);
        }

        double lam0 = spec.CentralMeridianDeg * DegToRad;
        double phi0 = spec.LatitudeOfOriginDeg * DegToRad;

        double m0 = MeridionalArc(a, e2, e4, e6, phi0);
        double m = m0 + (y - spec.FalseNorthingMeters) / k0;

        double mu = m / (a * (1.0 - e2 / 4.0 - 3.0 * e4 / 64.0 - 5.0 * e6 / 256.0));
        double sqrt1MinusE2 = Math.Sqrt(1.0 - e2);
        double e1 = (1.0 - sqrt1MinusE2) / (1.0 + sqrt1MinusE2);
        double e1_2 = e1 * e1;
        double e1_3 = e1_2 * e1;
        double e1_4 = e1_2 * e1_2;

        double phi1 = mu
            + (3.0 * e1 / 2.0 - 27.0 * e1_3 / 32.0) * Math.Sin(2.0 * mu)
            + (21.0 * e1_2 / 16.0 - 55.0 * e1_4 / 32.0) * Math.Sin(4.0 * mu)
            + (151.0 * e1_3 / 96.0) * Math.Sin(6.0 * mu)
            + (1097.0 * e1_4 / 512.0) * Math.Sin(8.0 * mu);

        double sin1 = Math.Sin(phi1);
        double cos1 = Math.Cos(phi1);
        if (Math.Abs(cos1) < 1e-12)
        {
            lonDeg = NormalizeLongitude(lam0 * RadToDeg);
            latDeg = phi1 * RadToDeg;
            return true;
        }

        double tan1 = sin1 / cos1;
        double c1 = ep2 * cos1 * cos1;
        double t1 = tan1 * tan1;
        double denom = 1.0 - e2 * sin1 * sin1;
        double n1 = a / Math.Sqrt(denom);
        double r1 = a * (1.0 - e2) / Math.Pow(denom, 1.5);
        double d = (x - spec.FalseEastingMeters) / (n1 * k0);
        double d2 = d * d;
        double d3 = d2 * d;
        double d4 = d2 * d2;
        double d5 = d4 * d;
        double d6 = d4 * d2;

        double phi = phi1 - (n1 * tan1 / r1) * (
            d2 / 2.0
            - (5.0 + 3.0 * t1 + 10.0 * c1 - 4.0 * c1 * c1 - 9.0 * ep2) * d4 / 24.0
            + (61.0 + 90.0 * t1 + 298.0 * c1 + 45.0 * t1 * t1 - 252.0 * ep2 - 3.0 * c1 * c1) * d6 / 720.0);

        double lam = lam0 + (
            d
            - (1.0 + 2.0 * t1 + c1) * d3 / 6.0
            + (5.0 - 2.0 * c1 + 28.0 * t1 - 3.0 * c1 * c1 + 8.0 * ep2 + 24.0 * t1 * t1) * d5 / 120.0) / cos1;

        lonDeg = NormalizeLongitude(lam * RadToDeg);
        latDeg = phi * RadToDeg;
        return double.IsFinite(lonDeg) && double.IsFinite(latDeg);
    }

    private static double MeridionalArc(double a, double e2, double e4, double e6, double phi) =>
        a * (
            (1.0 - e2 / 4.0 - 3.0 * e4 / 64.0 - 5.0 * e6 / 256.0) * phi
            - (3.0 * e2 / 8.0 + 3.0 * e4 / 32.0 + 45.0 * e6 / 1024.0) * Math.Sin(2.0 * phi)
            + (15.0 * e4 / 256.0 + 45.0 * e6 / 1024.0) * Math.Sin(4.0 * phi)
            - (35.0 * e6 / 3072.0) * Math.Sin(6.0 * phi));

    private static bool InverseLambertConformalConic(ProjectionSpec spec, double x, double y, out double lonDeg, out double latDeg)
    {
        double a = spec.SemiMajor;
        double f = spec.InvFlattening > 0 ? 1.0 / spec.InvFlattening : 0.0;
        double e2 = 2.0 * f - f * f;
        double e = Math.Sqrt(Math.Max(0.0, e2));

        double phi0 = spec.LatitudeOfOriginDeg * DegToRad;
        double lam0 = spec.CentralMeridianDeg * DegToRad;
        double phi1 = spec.StandardParallel1Deg * DegToRad;
        double phi2 = spec.StandardParallel2Deg * DegToRad;

        double m1 = AlbersM(phi1, e2);
        double t0 = LambertT(phi0, e);
        double t1 = LambertT(phi1, e);

        double n;
        double fConst;
        if (spec.HasTwoStandardParallels && Math.Abs(phi1 - phi2) > 1e-10)
        {
            double m2 = AlbersM(phi2, e2);
            double t2 = LambertT(phi2, e);
            n = (Math.Log(m1) - Math.Log(m2)) / (Math.Log(t1) - Math.Log(t2));
            fConst = m1 / (n * Math.Pow(t1, n));
        }
        else
        {
            n = Math.Sin(phi1);
            fConst = (m1 * spec.ScaleFactor) / (n * Math.Pow(t1, n));
        }

        if (!double.IsFinite(n) || Math.Abs(n) < 1e-12 || !double.IsFinite(fConst))
        {
            return Fail(out lonDeg, out latDeg);
        }

        double rho0 = a * fConst * Math.Pow(t0, n);
        double dx = x - spec.FalseEastingMeters;
        double dy = y - spec.FalseNorthingMeters;
        double sign = n >= 0 ? 1.0 : -1.0;
        double rho = sign * double.Hypot(dx, rho0 - dy);
        double theta = Math.Atan2(sign * dx, sign * (rho0 - dy));

        double lam = lam0 + theta / n;
        double t = Math.Pow(rho / (a * fConst), 1.0 / n);
        double phi = Math.PI * 0.5 - 2.0 * Math.Atan(t);

        for (int iter = 0; iter < 15; iter++)
        {
            double eSin = e * Math.Sin(phi);
            double next = Math.PI * 0.5 - 2.0 * Math.Atan(t * Math.Pow((1.0 - eSin) / (1.0 + eSin), e * 0.5));
            double diff = Math.Abs(next - phi);
            phi = next;
            if (diff < 1e-13)
            {
                break;
            }
        }

        lonDeg = NormalizeLongitude(lam * RadToDeg);
        latDeg = phi * RadToDeg;
        return double.IsFinite(lonDeg) && double.IsFinite(latDeg);
    }

    private static double LambertT(double phi, double e)
    {
        double eSin = e * Math.Sin(phi);
        return Math.Tan(Math.PI * 0.25 - phi * 0.5) / Math.Pow((1.0 - eSin) / (1.0 + eSin), e * 0.5);
    }

    private static string? ExtractProjectionName(string wkt)
    {
        Match m1 = Wkt1ProjectionRegex().Match(wkt);
        if (m1.Success)
        {
            return m1.Groups[1].Value;
        }

        Match m2 = Wkt2MethodRegex().Match(wkt);
        return m2.Success ? m2.Groups[1].Value : null;
    }

    private static (double SemiMajor, double InvFlattening) ExtractEllipsoid(string wkt)
    {
        Match m = EllipsoidRegex().Match(wkt);
        if (m.Success &&
            double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double a) &&
            double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double invF) &&
            double.IsFinite(a) && a > 1_000_000.0 && double.IsFinite(invF) && invF >= 0.0)
        {
            return (a, invF);
        }

        return (Wgs84SemiMajor, Wgs84InvFlattening);
    }

    private static double ExtractLinearUnitToMeters(string wkt)
    {
        // Match UNIT["Meter",1.0] or LENGTHUNIT["metre",1] — ignore angular Degree units (which appear inside GEOGCS).
        MatchCollection matches = UnitRegex().Matches(wkt);
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            string name = matches[i].Groups[1].Value;
            if (name.Contains("deg", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("rad", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("grad", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (double.TryParse(matches[i].Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double factor) &&
                double.IsFinite(factor) && factor > 0)
            {
                return factor;
            }
        }

        return 1.0;
    }

    private static double? ReadParameter(string wkt, params string[] names)
    {
        foreach (Match m in ParameterRegex().Matches(wkt))
        {
            string rawName = NormalizeName(m.Groups[1].Value);
            foreach (string candidate in names)
            {
                if (rawName.Equals(NormalizeName(candidate), StringComparison.Ordinal))
                {
                    if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
                        double.IsFinite(value))
                    {
                        return value;
                    }
                }
            }
        }

        return null;
    }

    private static string NormalizeName(string raw)
    {
        Span<char> buf = stackalloc char[raw.Length];
        int len = 0;
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buf[len++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buf[..len]);
    }

    private static double NormalizeLongitude(double lonDeg)
    {
        while (lonDeg > 180.0) lonDeg -= 360.0;
        while (lonDeg < -180.0) lonDeg += 360.0;
        return lonDeg;
    }

    private static bool Fail(out double lonDeg, out double latDeg)
    {
        lonDeg = 0;
        latDeg = 0;
        return false;
    }

    [GeneratedRegex(@"^EPSG\s*:\s*(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectEpsgRegex();

    [GeneratedRegex(@"AUTHORITY\s*\[\s*""EPSG""\s*,\s*""(\d+)""\s*\]\s*\]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingWkt1AuthorityRegex();

    [GeneratedRegex(@"ID\s*\[\s*""EPSG""\s*,\s*(\d+)\s*\]\s*\]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingWkt2IdRegex();

    [GeneratedRegex(@"PROJECTION\s*\[\s*""([^""]+)""\s*\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Wkt1ProjectionRegex();

    [GeneratedRegex(@"METHOD\s*\[\s*""([^""]+)""(?:\s*,|\s*\])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Wkt2MethodRegex();

    [GeneratedRegex(@"(?:SPHEROID|ELLIPSOID)\s*\[\s*""[^""]*""\s*,\s*([+-]?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)\s*,\s*([+-]?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EllipsoidRegex();

    [GeneratedRegex(@"PARAMETER\s*\[\s*""([^""]+)""\s*,\s*([+-]?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ParameterRegex();

    [GeneratedRegex(@"(?:LENGTHUNIT|UNIT)\s*\[\s*""([^""]+)""\s*,\s*([+-]?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitRegex();
}
