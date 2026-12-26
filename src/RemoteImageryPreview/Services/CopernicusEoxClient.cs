using System.Globalization;
using System.Net;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Services;

/// <summary>
/// Zero-login client for Copernicus Sentinel-2 Cloudless annual mosaics (EOX, 2017-2025)
/// via public WMTS GoogleMapsCompatible Web Mercator tiles ({z}/{y}/{x}.jpg).
/// Supports streaming main-map overlay, left-panel preview stitching, EPSG:3857 GeoTIFF export,
/// XYZ URL copy, and automatic layer-year clamping to [2017, 2025].
/// </summary>
public sealed class CopernicusEoxClient
{
    public const int MinYear = 2017;
    public const int MaxYear = 2025;
    public const int TilePixelSize = 256;
    public const int MinZoomLevel = 1;
    public const int MaxZoomLevel = 14;
    public const int MaxTilesPerAxis = 8;
    public const int MaxTotalTiles = 36;

    private readonly HttpClient _http;

    public CopernicusEoxClient(HttpClient httpClient)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public static int ClampYear(int year) => Math.Clamp(year, MinYear, MaxYear);

    public static string BuildTileUrlTemplate(int year)
    {
        int clamped = ClampYear(year);
        return $"https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless-{clamped}_3857/default/GoogleMapsCompatible/{{z}}/{{y}}/{{x}}.jpg";
    }

    public static IReadOnlyList<ImageryScene> GetAnnualCatalog()
    {
        var list = new List<ImageryScene>(MaxYear - MinYear + 1);
        for (int year = MaxYear; year >= MinYear; year--)
        {
            list.Add(new ImageryScene(
                Id: $"eox-s2cloudless-{year}",
                Source: ImagerySource.CopernicusCloudless,
                AcquiredUtc: new DateTimeOffset(year, 7, 1, 0, 0, 0, TimeSpan.Zero),
                CloudCover: null,
                Platform: "Copernicus Sentinel-2 (EOX)",
                Title: $"Sentinel-2 Cloudless {year} (EOX)",
                TileUrlTemplate: BuildTileUrlTemplate(year),
                ReleaseNumber: year));
        }

        return list;
    }

    public static IReadOnlyList<ImageryScene> FilterCatalogByDateRange(DateOnly startDate, DateOnly endDate)
    {
        if (endDate < startDate)
        {
            (startDate, endDate) = (endDate, startDate);
        }

        IReadOnlyList<ImageryScene> catalog = GetAnnualCatalog();
        var filtered = catalog
            .Where(scene =>
            {
                int year = scene.ReleaseNumber ?? scene.AcquiredUtc.Year;
                return year >= startDate.Year && year <= endDate.Year;
            })
            .ToList();

        if (filtered.Count > 0)
        {
            return filtered;
        }

        int fallbackYear = endDate.Year < MinYear ? MinYear : MaxYear;
        int idx = FindMatchingYearIndex(catalog, fallbackYear);
        return idx >= 0 ? [catalog[idx]] : catalog;
    }

    public static int FindMatchingYearIndex(IReadOnlyList<ImageryScene> scenes, int targetYear)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        if (scenes.Count == 0)
        {
            return -1;
        }

        int clamped = ClampYear(targetYear);
        for (int i = 0; i < scenes.Count; i++)
        {
            int sceneYear = scenes[i].ReleaseNumber ?? scenes[i].AcquiredUtc.Year;
            if (sceneYear == clamped)
            {
                return i;
            }
        }

        int bestIdx = 0;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < scenes.Count; i++)
        {
            int sceneYear = scenes[i].ReleaseNumber ?? scenes[i].AcquiredUtc.Year;
            int diff = Math.Abs(sceneYear - clamped);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    public static WaybackTileGrid ComputeTileGrid(GeoBoundingBox bbox, int maxZoom = MaxZoomLevel)
    {
        int cappedZoom = Math.Clamp(maxZoom, MinZoomLevel, MaxZoomLevel);
        return EsriWaybackClient.ComputeTileGrid(bbox, cappedZoom);
    }

    public async Task<RenderedImagery> RenderPreviewAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        var (preview, _, _, _, _, _, _) = await RenderMosaicCoreAsync(scene, bbox, cancellationToken, progress).ConfigureAwait(false);
        return preview;
    }

    public async Task<ExportResult> ExportGeoTiffAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        string outputDirectory,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        }

        var (preview, rgb24, outMinX, _, _, outMaxY, pixelSize) =
            await RenderMosaicCoreAsync(scene, bbox, cancellationToken, progress).ConfigureAwait(false);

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
        int year = ClampYear(scene.ReleaseNumber ?? scene.AcquiredUtc.Year);
        string tifPath = Path.Combine(outputDirectory, $"EOX_S2Cloudless_{year}.tif");

        await File.WriteAllBytesAsync(tifPath, tiffBytes, cancellationToken).ConfigureAwait(false);

        return new ExportResult(
            PrimaryFilePath: tifPath,
            SidecarFiles: [],
            Width: preview.Width,
            Height: preview.Height,
            Crs: "EPSG:3857",
            Bbox: preview.Bbox,
            PrimaryFileBytes: tiffBytes.LongLength,
            FormatNote: "哥白尼 S2 年度无云 GeoTIFF (内嵌 EPSG:3857 空间参考，可直接拖入 GeoPreviewer 主画布)");
    }

    private async Task<(RenderedImagery Preview, byte[] Rgb24, double OutMinX, double OutMinY, double OutMaxX, double OutMaxY, double PixelSize)> RenderMosaicCoreAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        ArgumentNullException.ThrowIfNull(scene);
        int year = ClampYear(scene.ReleaseNumber ?? scene.AcquiredUtc.Year);
        string template = string.IsNullOrWhiteSpace(scene.TileUrlTemplate)
            ? BuildTileUrlTemplate(year)
            : scene.TileUrlTemplate;

        WaybackTileGrid grid = ComputeTileGrid(bbox);
        byte[]? stitchedRgb = null;
        WaybackTileGrid activeGrid = grid;

        progress?.Report($"正在拼接哥白尼 S2 年度无云 ({year}) 瓦片…");

        for (int attempt = 0; attempt < 4; attempt++)
        {
            activeGrid = attempt == 0 ? grid : ComputeTileGrid(bbox, Math.Max(MinZoomLevel, grid.Zoom - attempt));
            (bool allOk, byte[] rgb) = await TryFetchAndStitchGridAsync(template, activeGrid, cancellationToken).ConfigureAwait(false);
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
            throw new HttpRequestException($"哥白尼 EOX 年度无云瓦片获取失败（year={year}, zoom={activeGrid.Zoom}）。");
        }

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
            "哥白尼 S2 年度无云 {0} (EOX) · Z{1} ({2}×{3}={4} 瓦片) · {5}×{6}px (~{7:F1} m/px)",
            year,
            activeGrid.Zoom,
            activeGrid.Columns,
            activeGrid.Rows,
            activeGrid.TileCount,
            outW,
            outH,
            res);

        var rendered = new RenderedImagery(pngBytes, outW, outH, scene, RenderPreset.TrueColor, actualWgs, "EPSG:3857", note, template);
        return (rendered, finalRgb, outMinX, outMinY, outMaxX, outMaxY, res);
    }

    private async Task<(bool AllOk, byte[] MosaicRgb)> TryFetchAndStitchGridAsync(
        string tileUrlTemplate,
        WaybackTileGrid grid,
        CancellationToken cancellationToken)
    {
        if (grid.TileCount > MaxTotalTiles)
        {
            throw new InvalidOperationException($"EOX tile budget exceeded: {grid.TileCount} > {MaxTotalTiles}.");
        }

        int mosaicW = grid.MosaicWidthPx;
        int mosaicH = grid.MosaicHeightPx;
        int mosaicStride = mosaicW * 3;
        byte[] mosaic = new byte[mosaicStride * mosaicH];

        using var throttle = new SemaphoreSlim(6, 6);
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
                        string tileUrl = MainMapBasemapOverlay.FormatTileUrl(tileUrlTemplate, grid.Zoom, c, r);
                        using HttpResponseMessage resp = await _http.GetAsync(tileUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
                        {
                            Volatile.Write(ref anyNotFound, true);
                            return false;
                        }

                        if (!resp.IsSuccessStatusCode)
                        {
                            throw new HttpRequestException($"EOX 瓦片请求失败 (HTTP {(int)resp.StatusCode})");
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
}
