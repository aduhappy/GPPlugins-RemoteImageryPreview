using System.Globalization;
using System.Text.Json;

namespace RemoteImageryPreview.Models;

public enum ImagerySource
{
    Sentinel2L2A,
    LandsatC2L2,
    EsriWayback,
    CopernicusCloudless,
    CopernicusCdse,
}

public enum StreamingTileFailureCategory
{
    None = 0,
    AuthFailed,
    RateLimited,
    ServerError,
    TimeoutOrNetwork,
    InvalidResponse,
    Other,
}

public readonly record struct StreamingTileFetchResult(
    byte[]? Bytes,
    StreamingTileFailureCategory FailureCategory = StreamingTileFailureCategory.None,
    string? DiagnosticMessage = null)
{
    public bool IsSuccess =>
        Bytes is { Length: >= 8 } && FailureCategory == StreamingTileFailureCategory.None;

    public static StreamingTileFetchResult Success(byte[] bytes) =>
        new(bytes, StreamingTileFailureCategory.None, null);

    public static StreamingTileFetchResult Failure(
        StreamingTileFailureCategory category,
        string? diagnosticMessage = null) =>
        new(null, category, diagnosticMessage);
}

public enum StreamingDiagnosticKind
{
    Failure = 0,
    Recovered,
    Cleared,
}

public sealed record StreamingDiagnosticNotification(
    string StreamKey,
    StreamingDiagnosticKind Kind,
    StreamingTileFailureCategory FailureCategory,
    string? Message,
    int ConsecutiveFailures,
    long StreamGeneration = 0,
    long Sequence = 0)
{
    public bool IsRecovered => Kind != StreamingDiagnosticKind.Failure;
}

public sealed record StreamingTileSource(
    string StreamKey,
    int MinZoom,
    int MaxZoom,
    string? UrlTemplate = null,
    Func<int, int, int, CancellationToken, Task<byte[]?>>? CustomTileFetcher = null,
    Func<int, int, int, CancellationToken, Task<StreamingTileFetchResult>>? CustomTileResultFetcher = null)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(StreamKey) &&
        MinZoom >= 1 &&
        MaxZoom >= MinZoom &&
        (!string.IsNullOrWhiteSpace(UrlTemplate) ||
         CustomTileFetcher is not null ||
         CustomTileResultFetcher is not null);
}

public static class ImageryDatePolicy
{
    /// <summary>
    /// Computes a snow-free growing-season date range for a matched layer year:
    /// {Y}-05-01 .. min({Y}-10-15, today); if the target year is the current year and today is before May 1,
    /// falls back to {Y}-01-01 .. today.
    /// </summary>
    public static (DateOnly Start, DateOnly End) ComputeGrowingSeasonForYear(int year, DateOnly today)
    {
        int clampedYear = Math.Clamp(year, 1984, Math.Max(1984, today.Year));
        var may1 = new DateOnly(clampedYear, 5, 1);
        var oct15 = new DateOnly(clampedYear, 10, 15);

        if (clampedYear == today.Year && today < may1)
        {
            return (new DateOnly(clampedYear, 1, 1), today);
        }

        DateOnly end = oct15 <= today ? oct15 : today;
        if (end < may1)
        {
            return (new DateOnly(clampedYear, 1, 1), end);
        }

        return (may1, end);
    }

    /// <summary>
    /// Computes a centered ±halfWindowDays range around an exact attribute date D:
    /// (D - halfWindowDays) .. min(D + halfWindowDays, today).
    /// </summary>
    public static (DateOnly Start, DateOnly End) ComputeWindowAroundDate(DateOnly targetDate, DateOnly today, int halfWindowDays = 45)
    {
        int safeHalf = Math.Clamp(halfWindowDays, 1, 180);
        DateOnly endCandidate = targetDate.AddDays(safeHalf);
        DateOnly end = endCandidate <= today ? endCandidate : today;
        DateOnly start = targetDate.AddDays(-safeHalf);
        if (start > end)
        {
            start = end.AddDays(-safeHalf * 2);
        }

        return (start, end);
    }
}

public enum RenderPreset
{
    TrueColor,
    FalseColor,
    Swir,
    Ndvi,
    Ndwi,
    Nbr,
}

public enum RoiMode
{
    CurrentViewport,
    SelectedFeatures,
    CurrentLayer,
    ManualBox,
}

public readonly record struct GeoBoundingBox(double MinLon, double MinLat, double MaxLon, double MaxLat)
{
    public const double MaxMercatorLatitude = 85.05112878;

    public double WidthDegrees => MaxLon - MinLon;
    public double HeightDegrees => MaxLat - MinLat;
    public double CenterLon => (MinLon + MaxLon) * 0.5;
    public double CenterLat => (MinLat + MaxLat) * 0.5;

    public bool IsValid =>
        double.IsFinite(MinLon) && double.IsFinite(MinLat) &&
        double.IsFinite(MaxLon) && double.IsFinite(MaxLat) &&
        MinLon >= -180.0 && MaxLon <= 180.0 &&
        MinLat >= -90.0 && MaxLat <= 90.0 &&
        MaxLon > MinLon && MaxLat > MinLat;

    public double ApproximateWidthKm =>
        WidthDegrees * 111.320 * Math.Cos(CenterLat * Math.PI / 180.0);

    public double ApproximateHeightKm => HeightDegrees * 110.574;

    public GeoBoundingBox ExpandByPercent(double bufferPercent, double minSpanDegrees = 0.002)
    {
        double clampedPct = Math.Clamp(bufferPercent, 0.0, 100.0);
        double spanX = Math.Max(WidthDegrees, minSpanDegrees);
        double spanY = Math.Max(HeightDegrees, minSpanDegrees);
        double halfX = spanX * 0.5 * (1.0 + clampedPct / 100.0);
        double halfY = spanY * 0.5 * (1.0 + clampedPct / 100.0);

        double minLon = Math.Clamp(CenterLon - halfX, -180.0, 180.0);
        double maxLon = Math.Clamp(CenterLon + halfX, -180.0, 180.0);
        double minLat = Math.Clamp(CenterLat - halfY, -MaxMercatorLatitude, MaxMercatorLatitude);
        double maxLat = Math.Clamp(CenterLat + halfY, -MaxMercatorLatitude, MaxMercatorLatitude);

        if (maxLon <= minLon)
        {
            minLon = Math.Clamp(CenterLon - 0.001, -180.0, 179.998);
            maxLon = minLon + 0.002;
        }

        if (maxLat <= minLat)
        {
            minLat = Math.Clamp(CenterLat - 0.001, -MaxMercatorLatitude, MaxMercatorLatitude - 0.002);
            maxLat = minLat + 0.002;
        }

        return new GeoBoundingBox(minLon, minLat, maxLon, maxLat);
    }

    public GeoBoundingBox ScaleAroundCenter(double scaleFactor, double minSpanDegrees = 0.002)
    {
        double clampedScale = Math.Clamp(scaleFactor, 0.2, 5.0);
        double halfX = Math.Max(WidthDegrees, minSpanDegrees) * 0.5 * clampedScale;
        double halfY = Math.Max(HeightDegrees, minSpanDegrees) * 0.5 * clampedScale;

        double minLon = Math.Clamp(CenterLon - halfX, -180.0, 180.0);
        double maxLon = Math.Clamp(CenterLon + halfX, -180.0, 180.0);
        double minLat = Math.Clamp(CenterLat - halfY, -MaxMercatorLatitude, MaxMercatorLatitude);
        double maxLat = Math.Clamp(CenterLat + halfY, -MaxMercatorLatitude, MaxMercatorLatitude);

        if (maxLon <= minLon)
        {
            minLon = Math.Clamp(CenterLon - 0.001, -180.0, 179.998);
            maxLon = minLon + 0.002;
        }

        if (maxLat <= minLat)
        {
            minLat = Math.Clamp(CenterLat - 0.001, -MaxMercatorLatitude, MaxMercatorLatitude - 0.002);
            maxLat = minLat + 0.002;
        }

        return new GeoBoundingBox(minLon, minLat, maxLon, maxLat);
    }

    public GeoBoundingBox? Intersect(GeoBoundingBox other)
    {
        double minLon = Math.Max(MinLon, other.MinLon);
        double minLat = Math.Max(MinLat, other.MinLat);
        double maxLon = Math.Min(MaxLon, other.MaxLon);
        double maxLat = Math.Min(MaxLat, other.MaxLat);
        if (maxLon <= minLon + 1e-6 || maxLat <= minLat + 1e-6)
        {
            return null;
        }

        return new GeoBoundingBox(minLon, minLat, maxLon, maxLat);
    }

    public (int Width, int Height) ComputePixelSize(int maxEdgePx, int hardCapPx)
    {
        int cap = Math.Clamp(maxEdgePx, 128, hardCapPx);
        double cosLat = Math.Max(0.1, Math.Cos(CenterLat * Math.PI / 180.0));
        double geoW = Math.Max(1e-6, WidthDegrees * cosLat);
        double geoH = Math.Max(1e-6, HeightDegrees);
        double ratio = geoW / geoH;

        int width;
        int height;
        if (ratio >= 1.0)
        {
            width = cap;
            height = Math.Clamp((int)Math.Round(cap / ratio), 64, cap);
        }
        else
        {
            height = cap;
            width = Math.Clamp((int)Math.Round(cap * ratio), 64, cap);
        }

        return (width, height);
    }

    public string FormatCompact() =>
        string.Format(
            CultureInfo.InvariantCulture,
            "{0:F5}, {1:F5}, {2:F5}, {3:F5}",
            MinLon,
            MinLat,
            MaxLon,
            MaxLat);

    public string FormatUrlSegment() =>
        string.Format(
            CultureInfo.InvariantCulture,
            "{0:F6},{1:F6},{2:F6},{3:F6}",
            MinLon,
            MinLat,
            MaxLon,
            MaxLat);
}

public sealed record ImageryScene(
    string Id,
    ImagerySource Source,
    DateTimeOffset AcquiredUtc,
    double? CloudCover,
    string Platform,
    string Title,
    string? TileUrlTemplate = null,
    int? ReleaseNumber = null,
    bool IsMosaic = false,
    DateOnly? MosaicStartDate = null,
    DateOnly? MosaicEndDate = null,
    double? MosaicMaxCloud = null,
    GeoBoundingBox? FootprintBbox = null)
{
    public string DisplayLabel
    {
        get
        {
            if (Source == ImagerySource.CopernicusCloudless)
            {
                int year = ReleaseNumber ?? AcquiredUtc.Year;
                return $"{year} 年度无云 | 哥白尼 S2 (EOX)";
            }

            if (IsMosaic)
            {
                string s = MosaicStartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
                string e = MosaicEndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
                string cloudPart = MosaicMaxCloud.HasValue
                    ? string.Format(CultureInfo.InvariantCulture, "云量≤{0:F0}%", MosaicMaxCloud.Value)
                    : "低云优先";
                if (Source == ImagerySource.CopernicusCdse)
                {
                    return $"★ 哥白尼 CDSE 官方无云合成（流式底图） | {s}~{e} | {cloudPart}";
                }

                return $"★ 多景无缝镶嵌（流式底图） | {s}~{e} | {cloudPart}";
            }

            string date = AcquiredUtc.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (Source == ImagerySource.EsriWayback)
            {
                return $"{date} | Wayback #{ReleaseNumber} | {Title}";
            }

            string cloud = CloudCover.HasValue
                ? string.Format(CultureInfo.InvariantCulture, "云量 {0:F1}%", CloudCover.Value)
                : "云量未知";
            string shortId = Id.Length > 28 ? Id[..28] + "…" : Id;
            return $"{date} | {cloud} | {Platform} | {shortId}";
        }
    }
}

public sealed record RenderedImagery(
    byte[] PngBytes,
    int Width,
    int Height,
    ImageryScene Scene,
    RenderPreset Preset,
    GeoBoundingBox Bbox,
    string Crs,
    string DetailNote,
    string? XyzTileUrlTemplate = null);

public sealed record ExportResult(
    string PrimaryFilePath,
    IReadOnlyList<string> SidecarFiles,
    int Width,
    int Height,
    string Crs,
    GeoBoundingBox Bbox,
    long PrimaryFileBytes,
    string FormatNote);

public sealed record RoiResolutionResult(
    bool Success,
    GeoBoundingBox Bbox,
    string SourceDescription,
    string? ErrorMessage = null);

public sealed record PluginSettings(
    ImagerySource DefaultSource,
    RenderPreset DefaultPreset,
    double DefaultMaxCloud,
    int PreviewMaxPx,
    int ExportMaxPx,
    double RoiBufferPercent,
    string ExportDirectory,
    string CdseClientId = "",
    string CdseClientSecret = "")
{
    public const int PreviewHardCapPx = 1024;
    public const int ExportHardCapPx = 2048;

    public static PluginSettings Defaults => new(
        ImagerySource.Sentinel2L2A,
        RenderPreset.TrueColor,
        20.0,
        768,
        1536,
        15.0,
        string.Empty,
        string.Empty,
        string.Empty);

    public static PluginSettings FromSnapshot(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object)
        {
            return Defaults;
        }

        ImagerySource source = ParseSourceLabel(ReadString(snapshot, "setting.default_source"));
        RenderPreset preset = ParsePresetLabel(ReadString(snapshot, "setting.default_preset"));
        double maxCloud = Math.Clamp(ReadDouble(snapshot, "setting.max_cloud", 20.0), 0.0, 100.0);
        int previewMaxPx = Math.Clamp((int)Math.Round(ReadDouble(snapshot, "setting.preview_max_px", 768.0)), 256, PreviewHardCapPx);
        int exportMaxPx = Math.Clamp((int)Math.Round(ReadDouble(snapshot, "setting.export_max_px", 1536.0)), 256, ExportHardCapPx);
        double bufferPct = Math.Clamp(ReadDouble(snapshot, "setting.roi_buffer_pct", 15.0), 0.0, 100.0);
        string exportDir = (ReadString(snapshot, "setting.export_dir") ?? string.Empty).Trim();
        string cdseClientId = (ReadString(snapshot, "setting.cdse_client_id") ?? string.Empty).Trim();
        string cdseClientSecret = (ReadString(snapshot, "setting.cdse_client_secret") ?? string.Empty).Trim();

        return new PluginSettings(source, preset, maxCloud, previewMaxPx, exportMaxPx, bufferPct, exportDir, cdseClientId, cdseClientSecret);
    }

    public static ImagerySource ParseSourceLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ImagerySource.Sentinel2L2A;
        }

        if (value.Contains("CDSE", StringComparison.OrdinalIgnoreCase))
        {
            return ImagerySource.CopernicusCdse;
        }

        if (value.Contains("EOX", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Cloudless", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("无云", StringComparison.Ordinal))
        {
            return ImagerySource.CopernicusCloudless;
        }

        if (value.Contains("Landsat", StringComparison.OrdinalIgnoreCase))
        {
            return ImagerySource.LandsatC2L2;
        }

        if (value.Contains("Wayback", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Esri", StringComparison.OrdinalIgnoreCase))
        {
            return ImagerySource.EsriWayback;
        }

        return ImagerySource.Sentinel2L2A;
    }

    public static RenderPreset ParsePresetLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return RenderPreset.TrueColor;
        }

        if (value.Contains("False", StringComparison.OrdinalIgnoreCase) || value.Contains("假彩", StringComparison.Ordinal))
        {
            return RenderPreset.FalseColor;
        }

        if (value.Contains("SWIR", StringComparison.OrdinalIgnoreCase) || value.Contains("裸土", StringComparison.Ordinal))
        {
            return RenderPreset.Swir;
        }

        if (value.Contains("NDVI", StringComparison.OrdinalIgnoreCase))
        {
            return RenderPreset.Ndvi;
        }

        if (value.Contains("NDWI", StringComparison.OrdinalIgnoreCase))
        {
            return RenderPreset.Ndwi;
        }

        if (value.Contains("NBR", StringComparison.OrdinalIgnoreCase))
        {
            return RenderPreset.Nbr;
        }

        return RenderPreset.TrueColor;
    }

    private static string? ReadString(JsonElement obj, string property)
    {
        if (obj.TryGetProperty(property, out JsonElement val) && val.ValueKind == JsonValueKind.String)
        {
            return val.GetString();
        }

        return null;
    }

    private static double ReadDouble(JsonElement obj, string property, double fallback)
    {
        if (!obj.TryGetProperty(property, out JsonElement val))
        {
            return fallback;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double num) && double.IsFinite(num))
        {
            return num;
        }

        if (val.ValueKind == JsonValueKind.String &&
            double.TryParse(val.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return parsed;
        }

        return fallback;
    }
}

public static class ImageryLabels
{
    public static readonly IReadOnlyList<(ImagerySource Source, string Label)> Sources =
    [
        (ImagerySource.Sentinel2L2A, "Sentinel-2 L2A (10m)"),
        (ImagerySource.LandsatC2L2, "Landsat C2 L2 (30m)"),
        (ImagerySource.EsriWayback, "Esri Wayback (高分历史)"),
        (ImagerySource.CopernicusCloudless, "哥白尼 S2 年度无云 (EOX)"),
        (ImagerySource.CopernicusCdse, "哥白尼 CDSE (官方 S2 · 密钥)"),
    ];

    public static readonly IReadOnlyList<(RenderPreset Preset, string Label, string Code)> Presets =
    [
        (RenderPreset.TrueColor, "真彩色 (True Color)", "TrueColor"),
        (RenderPreset.FalseColor, "标准假彩色 (False Color)", "FalseColor"),
        (RenderPreset.Swir, "SWIR 裸土/地质 (SWIR)", "SWIR"),
        (RenderPreset.Ndvi, "植被指数 (NDVI)", "NDVI"),
        (RenderPreset.Ndwi, "水体指数 (NDWI)", "NDWI"),
        (RenderPreset.Nbr, "火烧/扰动指数 (NBR)", "NBR"),
    ];

    public static readonly IReadOnlyList<(RoiMode Mode, string Label)> RoiModes =
    [
        (RoiMode.CurrentViewport, "主图当前视口"),
        (RoiMode.SelectedFeatures, "选中要素范围"),
        (RoiMode.CurrentLayer, "当前图层范围 (.shp 兜底)"),
        (RoiMode.ManualBox, "手动经纬度框 (WGS84)"),
    ];

    public static string GetSourceName(ImagerySource source) =>
        Sources.First(s => s.Source == source).Label;

    public static string GetPresetName(RenderPreset preset) =>
        Presets.First(p => p.Preset == preset).Label;

    public static string GetPresetCode(RenderPreset preset) =>
        Presets.First(p => p.Preset == preset).Code;
}
