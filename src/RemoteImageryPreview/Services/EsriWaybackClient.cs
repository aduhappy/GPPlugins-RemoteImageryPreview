using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Services;

public readonly record struct WaybackTileGrid(
    int Zoom,
    int MinCol,
    int MaxCol,
    int MinRow,
    int MaxRow,
    double MosaicMinX,
    double MosaicMinY,
    double MosaicMaxX,
    double MosaicMaxY,
    double ResolutionMetersPerPixel)
{
    public int Columns => MaxCol - MinCol + 1;
    public int Rows => MaxRow - MinRow + 1;
    public int TileCount => Columns * Rows;
    public int MosaicWidthPx => Columns * EsriWaybackClient.TilePixelSize;
    public int MosaicHeightPx => Rows * EsriWaybackClient.TilePixelSize;
}

/// <summary>
/// Anonymous client for Esri World Imagery Wayback (waybackconfig.json + WMTS tiles),
/// enforcing <= 4x4 (16) tiles per request and exporting georeferenced PNG + .pgw + .prj (EPSG:3857).
/// </summary>
public sealed partial class EsriWaybackClient : IDisposable
{
    public const string ConfigEndpoint = "https://s3-us-west-2.amazonaws.com/config.maptiles.arcgis.com/waybackconfig.json";
    public const int TilePixelSize = 256;
    public const int MaxTilesPerAxis = 8;
    public const int MaxTotalTiles = 36;
    public const int MaxZoomLevel = 18;
    public const int MinZoomLevel = 1;

    private const double HalfWorldMeters = Math.PI * 6378137.0;

    public const string Epsg3857Wkt =
        "PROJCS[\"WGS 84 / Pseudo-Mercator\"," +
        "GEOGCS[\"WGS 84\"," +
        "DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563,AUTHORITY[\"EPSG\",\"7030\"]],AUTHORITY[\"EPSG\",\"6326\"]]," +
        "PRIMEM[\"Greenwich\",0,AUTHORITY[\"EPSG\",\"8901\"]]," +
        "UNIT[\"degree\",0.0174532925199433,AUTHORITY[\"EPSG\",\"9122\"]]," +
        "AUTHORITY[\"EPSG\",\"4326\"]]," +
        "PROJECTION[\"Mercator_1SP\"]," +
        "PARAMETER[\"central_meridian\",0]," +
        "PARAMETER[\"scale_factor\",1]," +
        "PARAMETER[\"false_easting\",0]," +
        "PARAMETER[\"false_northing\",0]," +
        "UNIT[\"metre\",1,AUTHORITY[\"EPSG\",\"9001\"]]," +
        "AXIS[\"Easting\",EAST],AXIS[\"Northing\",NORTH]," +
        "EXTENSION[\"PROJ4\",\"+proj=merc +a=6378137 +b=6378137 +lat_ts=0 +lon_0=0 +x_0=0 +y_0=0 +k=1 +units=m +nadgrids=@null +wktext +no_defs\"]," +
        "AUTHORITY[\"EPSG\",\"3857\"]]";

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _catalogLock = new(1, 1);
    private IReadOnlyList<ImageryScene>? _cachedCatalog;
    private int _disposed;

    public EsriWaybackClient(HttpClient httpClient)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<IReadOnlyList<ImageryScene>> GetReleasesAsync(
        DateOnly? startDate,
        DateOnly? endDate,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ImageryScene> all = await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
        if (!startDate.HasValue && !endDate.HasValue)
        {
            return all;
        }

        DateOnly start = startDate ?? DateOnly.MinValue;
        DateOnly end = endDate ?? DateOnly.MaxValue;
        if (end < start)
        {
            (start, end) = (end, start);
        }

        return all
            .Where(s =>
            {
                DateOnly d = DateOnly.FromDateTime(s.AcquiredUtc.UtcDateTime);
                return d >= start && d <= end;
            })
            .ToList();
    }

    public static WaybackTileGrid ComputeTileGrid(GeoBoundingBox bbox, int maxZoom = MaxZoomLevel)
    {
        if (!bbox.IsValid)
        {
            throw new ArgumentException("Invalid WGS84 bounding box.", nameof(bbox));
        }

        (double minX, double minY) = RoiResolver.LonLatToWebMercator(bbox.MinLon, bbox.MinLat);
        (double maxX, double maxY) = RoiResolver.LonLatToWebMercator(bbox.MaxLon, bbox.MaxLat);
        if (minX > maxX) (minX, maxX) = (maxX, minX);
        if (minY > maxY) (minY, maxY) = (maxY, minY);

        int upperZoom = Math.Clamp(maxZoom, MinZoomLevel, MaxZoomLevel);
        for (int z = upperZoom; z >= MinZoomLevel; z--)
        {
            long n = 1L << z;
            double tileMeters = (2.0 * HalfWorldMeters) / n;

            int minCol = (int)Math.Clamp((long)Math.Floor((minX + HalfWorldMeters) / tileMeters), 0, n - 1);
            int maxCol = (int)Math.Clamp((long)Math.Floor((maxX + HalfWorldMeters) / tileMeters), 0, n - 1);
            int minRow = (int)Math.Clamp((long)Math.Floor((HalfWorldMeters - maxY) / tileMeters), 0, n - 1);
            int maxRow = (int)Math.Clamp((long)Math.Floor((HalfWorldMeters - minY) / tileMeters), 0, n - 1);

            int cols = maxCol - minCol + 1;
            int rows = maxRow - minRow + 1;
            if (cols <= MaxTilesPerAxis && rows <= MaxTilesPerAxis && cols * rows <= MaxTotalTiles)
            {
                double mosaicMinX = -HalfWorldMeters + minCol * tileMeters;
                double mosaicMaxX = -HalfWorldMeters + (maxCol + 1) * tileMeters;
                double mosaicMaxY = HalfWorldMeters - minRow * tileMeters;
                double mosaicMinY = HalfWorldMeters - (maxRow + 1) * tileMeters;
                double resolution = tileMeters / TilePixelSize;

                return new WaybackTileGrid(
                    Zoom: z,
                    MinCol: minCol,
                    MaxCol: maxCol,
                    MinRow: minRow,
                    MaxRow: maxRow,
                    MosaicMinX: mosaicMinX,
                    MosaicMinY: mosaicMinY,
                    MosaicMaxX: mosaicMaxX,
                    MosaicMaxY: mosaicMaxY,
                    ResolutionMetersPerPixel: resolution);
            }
        }

        // Zoom 1 fallback (2x2 = 4 tiles max)
        const double z1TileMeters = HalfWorldMeters;
        return new WaybackTileGrid(
            Zoom: 1,
            MinCol: 0,
            MaxCol: 1,
            MinRow: 0,
            MaxRow: 1,
            MosaicMinX: -HalfWorldMeters,
            MosaicMinY: -HalfWorldMeters,
            MosaicMaxX: HalfWorldMeters,
            MosaicMaxY: HalfWorldMeters,
            ResolutionMetersPerPixel: z1TileMeters / TilePixelSize);
    }

    public static string FormatWorldFile(
        double minX,
        double maxY,
        double pixelSizeX,
        double pixelSizeY)
    {
        double centerUpperLeftX = minX + pixelSizeX * 0.5;
        double centerUpperLeftY = maxY - pixelSizeY * 0.5;
        return string.Join(
            Environment.NewLine,
            pixelSizeX.ToString("G17", CultureInfo.InvariantCulture),
            "0.0",
            "0.0",
            (-pixelSizeY).ToString("G17", CultureInfo.InvariantCulture),
            centerUpperLeftX.ToString("G17", CultureInfo.InvariantCulture),
            centerUpperLeftY.ToString("G17", CultureInfo.InvariantCulture)) + Environment.NewLine;
    }

    public async Task<(RenderedImagery Preview, double OutMinX, double OutMinY, double OutMaxX, double OutMaxY, double PixelSize)> RenderMosaicAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        CancellationToken cancellationToken)
    {
        var (preview, _, outMinX, outMinY, outMaxX, outMaxY, pixelSize) =
            await RenderMosaicCoreAsync(scene, bbox, cancellationToken).ConfigureAwait(false);
        return (preview, outMinX, outMinY, outMaxX, outMaxY, pixelSize);
    }

    private async Task<(RenderedImagery Preview, byte[] Rgb24, double OutMinX, double OutMinY, double OutMaxX, double OutMaxY, double PixelSize)> RenderMosaicCoreAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (string.IsNullOrWhiteSpace(scene.TileUrlTemplate))
        {
            throw new ArgumentException("Wayback scene is missing TileUrlTemplate.", nameof(scene));
        }

        WaybackTileGrid grid = ComputeTileGrid(bbox);
        byte[]? stitchedRgb = null;
        WaybackTileGrid activeGrid = grid;

        // If high zoom level returns 404 for a remote area, step down up to 3 zoom levels.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            activeGrid = attempt == 0 ? grid : ComputeTileGrid(bbox, Math.Max(MinZoomLevel, grid.Zoom - attempt));
            (bool allOk, byte[] rgb) = await TryFetchAndStitchGridAsync(scene.TileUrlTemplate, activeGrid, cancellationToken).ConfigureAwait(false);
            if (allOk)
            {
                stitchedRgb = rgb;
                break;
            }

            if (activeGrid.Zoom <= MinZoomLevel)
            {
                break;
            }
        }

        if (stitchedRgb is null)
        {
            throw new HttpRequestException($"Esri Wayback 瓦片获取失败（release={scene.ReleaseNumber}, zoom={activeGrid.Zoom}）。");
        }

        // Crop mosaic tightly to the requested ROI (with >= 64px minimum safety window).
        (double roiMinX, double roiMinY) = RoiResolver.LonLatToWebMercator(bbox.MinLon, bbox.MinLat);
        (double roiMaxX, double roiMaxY) = RoiResolver.LonLatToWebMercator(bbox.MaxLon, bbox.MaxLat);
        if (roiMinX > roiMaxX) (roiMinX, roiMaxX) = (roiMaxX, roiMinX);
        if (roiMinY > roiMaxY) (roiMinY, roiMaxY) = (roiMaxY, roiMinY);

        int mosaicW = activeGrid.MosaicWidthPx;
        int mosaicH = activeGrid.MosaicHeightPx;
        double res = activeGrid.ResolutionMetersPerPixel;

        int cropLeft = Math.Clamp((int)Math.Floor((roiMinX - activeGrid.MosaicMinX) / res), 0, mosaicW - 1);
        int cropRight = Math.Clamp((int)Math.Ceiling((roiMaxX - activeGrid.MosaicMinX) / res), cropLeft + 1, mosaicW);
        int cropTop = Math.Clamp((int)Math.Floor((activeGrid.MosaicMaxY - roiMaxY) / res), 0, mosaicH - 1);
        int cropBottom = Math.Clamp((int)Math.Ceiling((activeGrid.MosaicMaxY - roiMinY) / res), cropTop + 1, mosaicH);

        (cropLeft, cropRight) = EnsureMinimumCropSpan(cropLeft, cropRight, mosaicW, 64);
        (cropTop, cropBottom) = EnsureMinimumCropSpan(cropTop, cropBottom, mosaicH, 64);

        int outW = cropRight - cropLeft;
        int outH = cropBottom - cropTop;
        byte[] finalRgb = (cropLeft == 0 && cropTop == 0 && outW == mosaicW && outH == mosaicH)
            ? stitchedRgb
            : PurePngEncoder.CropRgb24(stitchedRgb, mosaicW, mosaicH, cropLeft, cropTop, outW, outH);

        byte[] pngBytes = PurePngEncoder.EncodeRgb24(finalRgb, outW, outH);

        double outMinX = activeGrid.MosaicMinX + cropLeft * res;
        double outMaxX = activeGrid.MosaicMinX + cropRight * res;
        double outMaxY = activeGrid.MosaicMaxY - cropTop * res;
        double outMinY = activeGrid.MosaicMaxY - cropBottom * res;

        (double actualMinLon, double actualMinLat) = RoiResolver.WebMercatorToLonLat(outMinX, outMinY);
        (double actualMaxLon, double actualMaxLat) = RoiResolver.WebMercatorToLonLat(outMaxX, outMaxY);
        var actualWgs = new GeoBoundingBox(actualMinLon, actualMinLat, actualMaxLon, actualMaxLat);

        string note = string.Format(
            CultureInfo.InvariantCulture,
            "Esri Wayback #{0} · Z{1} ({2}×{3}={4} 瓦片) · {5}×{6}px (~{7:F2} m/px)",
            scene.ReleaseNumber,
            activeGrid.Zoom,
            activeGrid.Columns,
            activeGrid.Rows,
            activeGrid.TileCount,
            outW,
            outH,
            res);

        string xyzTemplate = scene.TileUrlTemplate
            .Replace("{level}", "{z}", StringComparison.OrdinalIgnoreCase)
            .Replace("{row}", "{y}", StringComparison.OrdinalIgnoreCase)
            .Replace("{col}", "{x}", StringComparison.OrdinalIgnoreCase);

        var rendered = new RenderedImagery(pngBytes, outW, outH, scene, RenderPreset.TrueColor, actualWgs, "EPSG:3857", note, xyzTemplate);
        return (rendered, finalRgb, outMinX, outMinY, outMaxX, outMaxY, res);
    }

    public async Task<ExportResult> ExportGeoTiffAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        }

        var (preview, rgb24, outMinX, _, _, outMaxY, pixelSize) =
            await RenderMosaicCoreAsync(scene, bbox, cancellationToken).ConfigureAwait(false);

        byte[] tiffBytes = PureGeoTiffEncoder.EncodeRgb24Projected(
            rgb24,
            preview.Width,
            preview.Height,
            outMinX,
            outMaxY,
            pixelSize,
            pixelSize,
            projectedEpsgCode: 3857);

        await Task.Run(() => Directory.CreateDirectory(outputDirectory), cancellationToken).ConfigureAwait(false);
        string datePart = scene.AcquiredUtc.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string releasePart = scene.ReleaseNumber?.ToString(CultureInfo.InvariantCulture) ?? "wb";
        string tifPath = Path.Combine(outputDirectory, $"Wayback_{datePart}_r{releasePart}.tif");

        await File.WriteAllBytesAsync(tifPath, tiffBytes, cancellationToken).ConfigureAwait(false);

        return new ExportResult(
            PrimaryFilePath: tifPath,
            SidecarFiles: [],
            Width: preview.Width,
            Height: preview.Height,
            Crs: "EPSG:3857",
            Bbox: preview.Bbox,
            PrimaryFileBytes: tiffBytes.LongLength,
            FormatNote: "GeoTIFF (内嵌 EPSG:3857 空间参考，可直接拖入 GeoPreviewer 主画布与矢量叠加)");
    }

    public async Task<ExportResult> ExportGeoreferencedPngAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        }

        var (preview, outMinX, _, _, outMaxY, pixelSize) = await RenderMosaicAsync(scene, bbox, cancellationToken).ConfigureAwait(false);

        await Task.Run(() => Directory.CreateDirectory(outputDirectory), cancellationToken).ConfigureAwait(false);
        string datePart = scene.AcquiredUtc.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string releasePart = scene.ReleaseNumber?.ToString(CultureInfo.InvariantCulture) ?? "wb";
        string stem = $"Wayback_{datePart}_r{releasePart}";
        string pngPath = Path.Combine(outputDirectory, stem + ".png");
        string pgwPath = Path.Combine(outputDirectory, stem + ".pgw");
        string prjPath = Path.Combine(outputDirectory, stem + ".prj");
        string auxXmlPath = pngPath + ".aux.xml";

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.WriteAllBytesAsync(pngPath, preview.PngBytes, cancellationToken).ConfigureAwait(false);
        string pgwContent = FormatWorldFile(outMinX, outMaxY, pixelSize, pixelSize);
        await File.WriteAllTextAsync(pgwPath, pgwContent, utf8NoBom, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(prjPath, Epsg3857Wkt + Environment.NewLine, utf8NoBom, cancellationToken).ConfigureAwait(false);

        string escapedWkt = System.Security.SecurityElement.Escape(Epsg3857Wkt) ?? Epsg3857Wkt;
        string auxXmlContent =
            "<PAMDataset>" + Environment.NewLine +
            "  <SRS dataAxisToSRSAxisMapping=\"1,2\">" + escapedWkt + "</SRS>" + Environment.NewLine +
            "</PAMDataset>" + Environment.NewLine;
        await File.WriteAllTextAsync(auxXmlPath, auxXmlContent, utf8NoBom, cancellationToken).ConfigureAwait(false);

        return new ExportResult(
            PrimaryFilePath: pngPath,
            SidecarFiles: [pgwPath, prjPath, auxXmlPath],
            Width: preview.Width,
            Height: preview.Height,
            Crs: "EPSG:3857",
            Bbox: preview.Bbox,
            PrimaryFileBytes: preview.PngBytes.LongLength,
            FormatNote: "配准 PNG + .pgw + .prj + .png.aux.xml (EPSG:3857，兼容 ArcGIS / QGIS / GDAL-rasterio)");
    }

    private async Task<IReadOnlyList<ImageryScene>> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        if (_cachedCatalog != null)
        {
            return _cachedCatalog;
        }

        await _catalogLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedCatalog != null)
            {
                return _cachedCatalog;
            }

            using HttpResponseMessage response = await _http.GetAsync(ConfigEndpoint, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Esri Wayback 目录加载失败 (HTTP {(int)response.StatusCode})。");
            }

            using var doc = JsonDocument.Parse(body);
            var list = new List<ImageryScene>();
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int relNum))
                {
                    continue;
                }

                JsonElement obj = prop.Value;
                if (obj.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string title = obj.TryGetProperty("itemTitle", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString() ?? $"Wayback {relNum}"
                    : $"Wayback {relNum}";
                string? itemUrl = obj.TryGetProperty("itemURL", out JsonElement uEl) && uEl.ValueKind == JsonValueKind.String
                    ? uEl.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(itemUrl))
                {
                    continue;
                }

                DateTimeOffset acquired = ParseWaybackDate(title);
                list.Add(new ImageryScene(
                    Id: $"wayback-{relNum}",
                    Source: ImagerySource.EsriWayback,
                    AcquiredUtc: acquired,
                    CloudCover: null,
                    Platform: "Esri World Imagery",
                    Title: title,
                    TileUrlTemplate: itemUrl,
                    ReleaseNumber: relNum));
            }

            list.Sort((a, b) =>
            {
                int cmp = b.AcquiredUtc.CompareTo(a.AcquiredUtc);
                return cmp != 0 ? cmp : (b.ReleaseNumber ?? 0).CompareTo(a.ReleaseNumber ?? 0);
            });

            _cachedCatalog = list;
            return _cachedCatalog;
        }
        finally
        {
            _catalogLock.Release();
        }
    }

    private async Task<(bool AllOk, byte[] MosaicRgb)> TryFetchAndStitchGridAsync(
        string tileUrlTemplate,
        WaybackTileGrid grid,
        CancellationToken cancellationToken)
    {
        if (grid.TileCount > MaxTotalTiles)
        {
            throw new InvalidOperationException($"Wayback tile budget exceeded: {grid.TileCount} > {MaxTotalTiles}.");
        }

        int mosaicW = grid.MosaicWidthPx;
        int mosaicH = grid.MosaicHeightPx;
        int mosaicStride = mosaicW * 3;
        byte[] mosaic = new byte[mosaicStride * mosaicH];

        using var throttle = new SemaphoreSlim(4, 4);
        var tasks = new List<Task<bool>>(grid.TileCount);
        bool anyNotFound = false;

        for (int row = grid.MinRow; row <= grid.MaxRow; row++)
        {
            for (int col = grid.MinCol; col <= grid.MaxCol; col++)
            {
                int r = row;
                int c = col;
                tasks.Add(Task.Run(async () =>
                {
                    await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        string tileUrl = tileUrlTemplate
                            .Replace("{level}", grid.Zoom.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                            .Replace("{row}", r.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                            .Replace("{col}", c.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

                        using HttpResponseMessage resp = await _http.GetAsync(tileUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        if (resp.StatusCode == HttpStatusCode.NotFound)
                        {
                            Volatile.Write(ref anyNotFound, true);
                            return false;
                        }

                        if (!resp.IsSuccessStatusCode)
                        {
                            throw new HttpRequestException($"Wayback 瓦片请求失败 (HTTP {(int)resp.StatusCode})");
                        }

                        byte[] tileBytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                        DecodedRgbImage decoded = WicImageDecoder.DecodeToRgb24(tileBytes);

                        int dstOriginX = (c - grid.MinCol) * TilePixelSize;
                        int dstOriginY = (r - grid.MinRow) * TilePixelSize;
                        int copyW = Math.Min(TilePixelSize, decoded.Width);
                        int copyH = Math.Min(TilePixelSize, decoded.Height);
                        int srcStride = decoded.Width * 3;
                        int copyBytes = copyW * 3;

                        for (int y = 0; y < copyH; y++)
                        {
                            int srcOffset = y * srcStride;
                            int dstOffset = (dstOriginY + y) * mosaicStride + dstOriginX * 3;
                            Buffer.BlockCopy(decoded.Rgb24Pixels, srcOffset, mosaic, dstOffset, copyBytes);
                        }

                        return true;
                    }
                    finally
                    {
                        throttle.Release();
                    }
                }, cancellationToken));
            }
        }

        bool[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        if (anyNotFound || results.Any(ok => !ok))
        {
            return (false, []);
        }

        return (true, mosaic);
    }

    private static (int Start, int End) EnsureMinimumCropSpan(int start, int end, int limit, int minSpan)
    {
        int effectiveMin = Math.Min(minSpan, limit);
        int span = end - start;
        if (span >= effectiveMin)
        {
            return (start, end);
        }

        int pad = (effectiveMin - span + 1) / 2;
        int newStart = Math.Max(0, start - pad);
        int newEnd = Math.Min(limit, newStart + effectiveMin);
        if (newEnd - newStart < effectiveMin)
        {
            newStart = Math.Max(0, newEnd - effectiveMin);
        }

        return (newStart, newEnd);
    }

    private static DateTimeOffset ParseWaybackDate(string title)
    {
        Match match = IsoDateRegex().Match(title);
        if (match.Success &&
            DateOnly.TryParseExact(match.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d))
        {
            return new DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, TimeSpan.Zero);
        }

        return DateTimeOffset.MinValue;
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDateRegex();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _catalogLock.Dispose();
        }
    }
}
