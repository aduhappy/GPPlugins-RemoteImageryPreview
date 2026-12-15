using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Services;

/// <summary>
/// Anonymous client for Microsoft Planetary Computer STAC + TiTiler (Sentinel-2 L2A and Landsat C2 L2),
/// supporting both single-scene bbox rendering and seamless multi-scene PgSTAC mosaic tile stitching.
/// Zero authentication, zero API keys, zero third-party packages.
/// </summary>
public sealed class PlanetaryComputerClient
{
    public const string StacSearchEndpoint = "https://planetarycomputer.microsoft.com/api/stac/v1/search";
    public const string TiTilerItemBboxBase = "https://planetarycomputer.microsoft.com/api/data/v1/item/bbox";
    public const string MosaicRegisterEndpoint = "https://planetarycomputer.microsoft.com/api/data/v1/mosaic/register";
    public const string MosaicBaseUrl = "https://planetarycomputer.microsoft.com/api/data/v1/mosaic";

    public const int MosaicTilePixelSize = 256;
    public const int MosaicMaxTotalTiles = 64;
    public const int MosaicMaxAxisTiles = 16;
    public const int MosaicMaxZoom = 14;
    private const double HalfWorldMeters = Math.PI * 6378137.0;

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, string> _mosaicSearchCache = new(StringComparer.Ordinal);

    public PlanetaryComputerClient(HttpClient httpClient)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public static int GetMosaicMinZoom(ImagerySource source) => source switch
    {
        ImagerySource.Sentinel2L2A => 9,
        ImagerySource.LandsatC2L2 => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Not a Planetary Computer source."),
    };

    public static string GetCollectionId(ImagerySource source) => source switch
    {
        ImagerySource.Sentinel2L2A => "sentinel-2-l2a",
        ImagerySource.LandsatC2L2 => "landsat-c2-l2",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Not a Planetary Computer source."),
    };

    public static ImageryScene CreateMosaicScene(
        ImagerySource source,
        DateOnly startDate,
        DateOnly endDate,
        double maxCloudCover,
        DateTimeOffset? representativeUtc = null)
    {
        string collection = GetCollectionId(source);
        DateTimeOffset acquired = representativeUtc ?? new DateTimeOffset(endDate.Year, endDate.Month, endDate.Day, 0, 0, 0, TimeSpan.Zero);
        return new ImageryScene(
            Id: $"mosaic-{collection}-{startDate:yyyyMMdd}-{endDate:yyyyMMdd}",
            Source: source,
            AcquiredUtc: acquired,
            CloudCover: maxCloudCover,
            Platform: collection,
            Title: $"多景无缝镶嵌 ({startDate:yyyy-MM-dd}~{endDate:yyyy-MM-dd})",
            IsMosaic: true,
            MosaicStartDate: startDate,
            MosaicEndDate: endDate,
            MosaicMaxCloud: Math.Clamp(maxCloudCover, 0.0, 100.0));
    }

    public static string BuildMosaicXyzTileUrl(ImagerySource source, string searchId, RenderPreset preset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(searchId);
        string collection = GetCollectionId(source);
        string presetQuery = BuildPresetQuery(source, preset);
        return $"{MosaicBaseUrl}/{searchId}/tiles/WebMercatorQuad/{{z}}/{{x}}/{{y}}.png?collection={collection}&{presetQuery}";
    }

    public async Task<IReadOnlyList<ImageryScene>> SearchAsync(
        ImagerySource source,
        GeoBoundingBox bbox,
        DateOnly startDate,
        DateOnly endDate,
        double maxCloudCover,
        int limit,
        CancellationToken cancellationToken)
    {
        if (!bbox.IsValid)
        {
            throw new ArgumentException("Invalid WGS84 bounding box.", nameof(bbox));
        }

        if (endDate < startDate)
        {
            (startDate, endDate) = (endDate, startDate);
        }

        string collection = GetCollectionId(source);
        int safeLimit = Math.Clamp(limit, 1, 50);
        double safeCloud = Math.Clamp(maxCloudCover, 0.0, 100.0);

        string datetimeRange =
            $"{startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T00:00:00Z/" +
            $"{endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T23:59:59Z";

        var payload = new
        {
            collections = new[] { collection },
            bbox = new[] { bbox.MinLon, bbox.MinLat, bbox.MaxLon, bbox.MaxLat },
            datetime = datetimeRange,
            limit = safeLimit,
            query = new Dictionary<string, object>
            {
                ["eo:cloud_cover"] = new Dictionary<string, double> { ["lte"] = safeCloud },
            },
            sortby = new[]
            {
                new { field = "properties.datetime", direction = "desc" },
            },
        };

        string json = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, StacSearchEndpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/geo+json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = body.Length > 240 ? body[..240] : body;
            throw new HttpRequestException($"STAC 检索失败 (HTTP {(int)response.StatusCode}): {snippet}");
        }

        using var doc = JsonDocument.Parse(body);
        var scenes = new List<ImageryScene>();
        if (!doc.RootElement.TryGetProperty("features", out JsonElement features) ||
            features.ValueKind != JsonValueKind.Array)
        {
            return scenes;
        }

        foreach (JsonElement feat in features.EnumerateArray())
        {
            if (!feat.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string id = idEl.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            DateTimeOffset acquired = DateTimeOffset.MinValue;
            double? cloud = null;
            string platform = collection;

            if (feat.TryGetProperty("properties", out JsonElement props) && props.ValueKind == JsonValueKind.Object)
            {
                if (props.TryGetProperty("datetime", out JsonElement dtEl) &&
                    dtEl.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsedDt))
                {
                    acquired = parsedDt;
                }

                if (props.TryGetProperty("eo:cloud_cover", out JsonElement ccEl) &&
                    ccEl.ValueKind == JsonValueKind.Number &&
                    ccEl.TryGetDouble(out double cc) &&
                    double.IsFinite(cc))
                {
                    cloud = cc;
                }

                if (props.TryGetProperty("platform", out JsonElement platEl) && platEl.ValueKind == JsonValueKind.String)
                {
                    platform = platEl.GetString() ?? platform;
                }
            }

            GeoBoundingBox? footprint = null;
            if (feat.TryGetProperty("bbox", out JsonElement bboxEl) &&
                bboxEl.ValueKind == JsonValueKind.Array &&
                bboxEl.GetArrayLength() >= 4)
            {
                double bMinLon = bboxEl[0].GetDouble();
                double bMinLat = bboxEl[1].GetDouble();
                double bMaxLon = bboxEl[2].GetDouble();
                double bMaxLat = bboxEl[3].GetDouble();
                var candidate = new GeoBoundingBox(
                    Math.Clamp(bMinLon, -180.0, 180.0),
                    Math.Clamp(bMinLat, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude),
                    Math.Clamp(bMaxLon, -180.0, 180.0),
                    Math.Clamp(bMaxLat, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude));
                if (candidate.IsValid)
                {
                    footprint = candidate;
                }
            }

            scenes.Add(new ImageryScene(
                Id: id,
                Source: source,
                AcquiredUtc: acquired,
                CloudCover: cloud,
                Platform: platform,
                Title: id,
                FootprintBbox: footprint));
        }

        scenes.Sort((a, b) => b.AcquiredUtc.CompareTo(a.AcquiredUtc));
        if (scenes.Count > 0)
        {
            scenes.Insert(0, CreateMosaicScene(source, startDate, endDate, safeCloud, scenes[0].AcquiredUtc));
        }

        return scenes;
    }

    public static WaybackTileGrid? TryComputeMosaicTileGrid(
        GeoBoundingBox bbox,
        ImagerySource source,
        int maxTotalTiles = MosaicMaxTotalTiles,
        int maxAxisTiles = MosaicMaxAxisTiles)
    {
        if (!bbox.IsValid)
        {
            throw new ArgumentException("Invalid WGS84 bounding box.", nameof(bbox));
        }

        int minZoom = GetMosaicMinZoom(source);
        (double minX, double minY) = RoiResolver.LonLatToWebMercator(bbox.MinLon, bbox.MinLat);
        (double maxX, double maxY) = RoiResolver.LonLatToWebMercator(bbox.MaxLon, bbox.MaxLat);
        if (minX > maxX) (minX, maxX) = (maxX, minX);
        if (minY > maxY) (minY, maxY) = (maxY, minY);

        for (int z = MosaicMaxZoom; z >= minZoom; z--)
        {
            long n = 1L << z;
            double tileMeters = (2.0 * HalfWorldMeters) / n;

            int minCol = (int)Math.Clamp((long)Math.Floor((minX + HalfWorldMeters) / tileMeters), 0, n - 1);
            int maxCol = (int)Math.Clamp((long)Math.Floor((maxX + HalfWorldMeters) / tileMeters), 0, n - 1);
            int minRow = (int)Math.Clamp((long)Math.Floor((HalfWorldMeters - maxY) / tileMeters), 0, n - 1);
            int maxRow = (int)Math.Clamp((long)Math.Floor((HalfWorldMeters - minY) / tileMeters), 0, n - 1);

            int cols = maxCol - minCol + 1;
            int rows = maxRow - minRow + 1;
            if (cols <= maxAxisTiles && rows <= maxAxisTiles && cols * rows <= maxTotalTiles)
            {
                double mosaicMinX = -HalfWorldMeters + minCol * tileMeters;
                double mosaicMaxX = -HalfWorldMeters + (maxCol + 1) * tileMeters;
                double mosaicMaxY = HalfWorldMeters - minRow * tileMeters;
                double mosaicMinY = HalfWorldMeters - (maxRow + 1) * tileMeters;
                double resolution = tileMeters / MosaicTilePixelSize;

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

        return null;
    }

    public async Task<string> RegisterMosaicSearchAsync(
        ImagerySource source,
        GeoBoundingBox bbox,
        DateOnly startDate,
        DateOnly endDate,
        double maxCloudCover,
        CancellationToken cancellationToken)
    {
        if (endDate < startDate)
        {
            (startDate, endDate) = (endDate, startDate);
        }

        string collection = GetCollectionId(source);
        double safeCloud = Math.Clamp(maxCloudCover, 0.0, 100.0);
        string cacheKey = string.Format(
            CultureInfo.InvariantCulture,
            "{0}|{1:F3},{2:F3},{3:F3},{4:F3}|{5:yyyyMMdd}|{6:yyyyMMdd}|{7:F1}",
            collection, bbox.MinLon, bbox.MinLat, bbox.MaxLon, bbox.MaxLat, startDate, endDate, safeCloud);

        if (_mosaicSearchCache.TryGetValue(cacheKey, out string? cachedId))
        {
            return cachedId;
        }

        string datetimeRange =
            $"{startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T00:00:00Z/" +
            $"{endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T23:59:59Z";

        var payload = new
        {
            collections = new[] { collection },
            bbox = new[] { bbox.MinLon, bbox.MinLat, bbox.MaxLon, bbox.MaxLat },
            datetime = datetimeRange,
            query = new Dictionary<string, object>
            {
                ["eo:cloud_cover"] = new Dictionary<string, double> { ["lte"] = safeCloud },
            },
            sortby = new[]
            {
                new { field = "properties.eo:cloud_cover", direction = "asc" },
            },
        };

        string json = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, MosaicRegisterEndpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = body.Length > 240 ? body[..240] : body;
            throw new HttpRequestException($"多景镶嵌注册失败 (HTTP {(int)response.StatusCode}): {snippet}");
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("searchid", out JsonElement sidEl) ||
            sidEl.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(sidEl.GetString()))
        {
            throw new InvalidDataException("多景镶嵌注册未返回有效的 searchid。");
        }

        string searchId = sidEl.GetString()!;
        _mosaicSearchCache[cacheKey] = searchId;
        return searchId;
    }

    public async Task<RenderedImagery> RenderMosaicPreviewAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        var (preview, _, _, _, _, _, _) = await RenderMosaicCoreAsync(scene, bbox, preset, cancellationToken, progress).ConfigureAwait(false);
        return preview;
    }

    public async Task<ExportResult> ExportMosaicGeoTiffAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        string outputDirectory,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        }

        var (preview, rgb24, outMinX, _, _, outMaxY, pixelSize) =
            await RenderMosaicCoreAsync(scene, bbox, preset, cancellationToken, progress).ConfigureAwait(false);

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
        string prefix = scene.Source == ImagerySource.Sentinel2L2A ? "S2_Mosaic" : "Landsat_Mosaic";
        string datePart = (scene.MosaicEndDate ?? DateOnly.FromDateTime(scene.AcquiredUtc.UtcDateTime))
            .ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string presetCode = ImageryLabels.GetPresetCode(preset);
        string tifPath = Path.Combine(outputDirectory, $"{prefix}_{datePart}_{presetCode}.tif");

        await File.WriteAllBytesAsync(tifPath, tiffBytes, cancellationToken).ConfigureAwait(false);

        return new ExportResult(
            PrimaryFilePath: tifPath,
            SidecarFiles: [],
            Width: preview.Width,
            Height: preview.Height,
            Crs: "EPSG:3857",
            Bbox: preview.Bbox,
            PrimaryFileBytes: tiffBytes.LongLength,
            FormatNote: "多景无缝镶嵌 GeoTIFF (内嵌 EPSG:3857，可直接拖入 GeoPreviewer 主画布与矢量叠加)");
    }

    private async Task<(RenderedImagery Preview, byte[] Rgb24, double OutMinX, double OutMinY, double OutMaxX, double OutMaxY, double PixelSize)> RenderMosaicCoreAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(scene);

        ImagerySource effectiveSource = scene.Source;
        bool autoDegradedToLandsat = false;
        WaybackTileGrid? maybeGrid = TryComputeMosaicTileGrid(bbox, effectiveSource);
        if (!maybeGrid.HasValue && effectiveSource == ImagerySource.Sentinel2L2A)
        {
            // Wide ROI exceeded Sentinel-2 minzoom=9 tile cap; transparently degrade to Landsat 30m (minzoom=8, ~4x wider coverage).
            WaybackTileGrid? landsatGrid = TryComputeMosaicTileGrid(bbox, ImagerySource.LandsatC2L2);
            if (landsatGrid.HasValue)
            {
                effectiveSource = ImagerySource.LandsatC2L2;
                maybeGrid = landsatGrid;
                autoDegradedToLandsat = true;
            }
        }

        if (!maybeGrid.HasValue)
        {
            int minZ = GetMosaicMinZoom(effectiveSource);
            throw new InvalidOperationException(
                $"当前 ROI 在最小缩放级 Z{minZ} 下仍超过 {MosaicMaxTotalTiles} 张拼接瓦片；超大洲际范围请切换「Esri Wayback」，或适当缩小 ROI。");
        }

        WaybackTileGrid grid = maybeGrid.Value;
        DateOnly endDate = scene.MosaicEndDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly startDate = scene.MosaicStartDate ?? endDate.AddYears(-1);
        double maxCloud = scene.MosaicMaxCloud ?? 20.0;

        progress?.Report(autoDegradedToLandsat
            ? $"范围较广，已自动切换 Landsat 30m 全域镶嵌（Z{grid.Zoom}, {grid.TileCount} 瓦片）…"
            : $"正在注册多景镶嵌（Z{grid.Zoom}, {grid.TileCount} 瓦片）…");

        string searchId = await RegisterMosaicSearchAsync(effectiveSource, bbox, startDate, endDate, maxCloud, cancellationToken).ConfigureAwait(false);
        string collection = GetCollectionId(effectiveSource);
        string presetQuery = BuildPresetQuery(effectiveSource, preset);
        string xyzTemplate = BuildMosaicXyzTileUrl(effectiveSource, searchId, preset);

        int mosaicW = grid.Columns * MosaicTilePixelSize;
        int mosaicH = grid.Rows * MosaicTilePixelSize;
        byte[] stitched = new byte[mosaicW * mosaicH * 3];
        int successCount = 0;
        int doneCount = 0;

        using var throttle = new SemaphoreSlim(8, 8);
        var tasks = new List<Task>(grid.TileCount);

        for (int r = 0; r < grid.Rows; r++)
        {
            for (int c = 0; c < grid.Columns; c++)
            {
                int rowOffset = r;
                int colOffset = c;
                int tileX = grid.MinCol + c;
                int tileY = grid.MinRow + r;
                string tileUrl = $"{MosaicBaseUrl}/{searchId}/tiles/WebMercatorQuad/{grid.Zoom}/{tileX}/{tileY}.png?collection={collection}&{presetQuery}";

                tasks.Add(Task.Run(async () =>
                {
                    await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        byte[]? raw = await TryFetchTileWithRetryAsync(tileUrl, cancellationToken).ConfigureAwait(false);
                        if (raw is { Length: >= 8 })
                        {
                            try
                            {
                                DecodedRgbImage decoded = WicImageDecoder.DecodeToRgb24(raw);
                                if (decoded.Width == MosaicTilePixelSize && decoded.Height == MosaicTilePixelSize)
                                {
                                    int dstX = colOffset * MosaicTilePixelSize;
                                    int dstY = rowOffset * MosaicTilePixelSize;
                                    int rowBytes = MosaicTilePixelSize * 3;
                                    for (int y = 0; y < MosaicTilePixelSize; y++)
                                    {
                                        int srcIdx = y * rowBytes;
                                        int dstIdx = ((dstY + y) * mosaicW + dstX) * 3;
                                        Buffer.BlockCopy(decoded.Rgb24Pixels, srcIdx, stitched, dstIdx, rowBytes);
                                    }

                                    Interlocked.Increment(ref successCount);
                                }
                            }
                            catch (InvalidDataException)
                            {
                                // Skip malformed single tile without aborting entire mosaic.
                            }
                        }
                    }
                    finally
                    {
                        int finished = Interlocked.Increment(ref doneCount);
                        if (finished == grid.TileCount || finished % 4 == 0)
                        {
                            progress?.Report($"正在拼接多景镶嵌：{finished}/{grid.TileCount} 瓦片…");
                        }

                        throttle.Release();
                    }
                }, cancellationToken));
            }
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (successCount == 0)
        {
            throw new HttpRequestException($"多景镶嵌渲染未获取到有效瓦片（Z{grid.Zoom}, {grid.Columns}×{grid.Rows}），请放宽日期区间或云量上限。");
        }

        // Crop stitched mosaic tightly to the requested ROI
        (double roiMinX, double roiMinY) = RoiResolver.LonLatToWebMercator(bbox.MinLon, bbox.MinLat);
        (double roiMaxX, double roiMaxY) = RoiResolver.LonLatToWebMercator(bbox.MaxLon, bbox.MaxLat);
        if (roiMinX > roiMaxX) (roiMinX, roiMaxX) = (roiMaxX, roiMinX);
        if (roiMinY > roiMaxY) (roiMinY, roiMaxY) = (roiMaxY, roiMinY);

        double res = grid.ResolutionMetersPerPixel;
        int cropLeft = Math.Clamp((int)Math.Floor((roiMinX - grid.MosaicMinX) / res), 0, mosaicW - 1);
        int cropRight = Math.Clamp((int)Math.Ceiling((roiMaxX - grid.MosaicMinX) / res), cropLeft + 1, mosaicW);
        int cropTop = Math.Clamp((int)Math.Floor((grid.MosaicMaxY - roiMaxY) / res), 0, mosaicH - 1);
        int cropBottom = Math.Clamp((int)Math.Ceiling((grid.MosaicMaxY - roiMinY) / res), cropTop + 1, mosaicH);

        int outW = cropRight - cropLeft;
        int outH = cropBottom - cropTop;
        byte[] finalRgb = (cropLeft == 0 && cropTop == 0 && outW == mosaicW && outH == mosaicH)
            ? stitched
            : PurePngEncoder.CropRgb24(stitched, mosaicW, mosaicH, cropLeft, cropTop, outW, outH);

        byte[] pngBytes = PurePngEncoder.EncodeRgb24(finalRgb, outW, outH);

        double outMinX = grid.MosaicMinX + cropLeft * res;
        double outMaxX = grid.MosaicMinX + cropRight * res;
        double outMaxY = grid.MosaicMaxY - cropTop * res;
        double outMinY = grid.MosaicMaxY - cropBottom * res;

        (double actualMinLon, double actualMinLat) = RoiResolver.WebMercatorToLonLat(outMinX, outMinY);
        (double actualMaxLon, double actualMaxLat) = RoiResolver.WebMercatorToLonLat(outMaxX, outMaxY);
        var actualWgs = new GeoBoundingBox(actualMinLon, actualMinLat, actualMaxLon, actualMaxLat);

        string degradeNote = autoDegradedToLandsat ? "（超大范围自动切换 Landsat 30m）" : string.Empty;
        string note = string.Format(
            CultureInfo.InvariantCulture,
            "{0} 多景无缝镶嵌{1} · {2} · Z{3} ({4}×{5}={6}/{7} 瓦片) · {8}×{9}px (~{10:F0} m/px)",
            ImageryLabels.GetSourceName(effectiveSource),
            degradeNote,
            ImageryLabels.GetPresetCode(preset),
            grid.Zoom,
            grid.Columns,
            grid.Rows,
            successCount,
            grid.TileCount,
            outW,
            outH,
            res);

        var rendered = new RenderedImagery(pngBytes, outW, outH, scene, preset, actualWgs, "EPSG:3857", note, xyzTemplate);
        return (rendered, finalRgb, outMinX, outMinY, outMaxX, outMaxY, res);
    }

    private async Task<byte[]?> TryFetchTileWithRetryAsync(string tileUrl, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var tileCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            tileCts.CancelAfter(TimeSpan.FromSeconds(22));
            try
            {
                using HttpResponseMessage resp = await _http.GetAsync(
                    tileUrl,
                    HttpCompletionOption.ResponseHeadersRead,
                    tileCts.Token).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound)
                {
                    return null;
                }

                if (resp.IsSuccessStatusCode)
                {
                    return await resp.Content.ReadAsByteArrayAsync(tileCts.Token).ConfigureAwait(false);
                }

                // Retry once on transient 429 / 5xx server pressure
                if ((int)resp.StatusCode is 429 or >= 500 && attempt == 0)
                {
                    await Task.Delay(350, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == 0)
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return null;
            }
            catch (HttpRequestException)
            {
                if (attempt == 0)
                {
                    await Task.Delay(350, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return null;
            }
        }

        return null;
    }

    public static string BuildTiTilerUrl(
        ImagerySource source,
        string itemId,
        GeoBoundingBox bbox,
        RenderPreset preset,
        int width,
        int height,
        string formatExtension)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            throw new ArgumentException("Item ID is required.", nameof(itemId));
        }

        if (!bbox.IsValid)
        {
            throw new ArgumentException("Invalid WGS84 bounding box.", nameof(bbox));
        }

        string ext = formatExtension.Trim().TrimStart('.').ToLowerInvariant();
        if (ext is not ("png" or "tif"))
        {
            throw new ArgumentException("Format must be png or tif.", nameof(formatExtension));
        }

        int hardCap = ext == "tif" ? PluginSettings.ExportHardCapPx : PluginSettings.PreviewHardCapPx;
        int safeW = Math.Clamp(width, 64, hardCap);
        int safeH = Math.Clamp(height, 64, hardCap);

        string collection = GetCollectionId(source);
        string encodedItem = Uri.EscapeDataString(itemId);
        string presetParams = BuildPresetQuery(source, preset);

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}/{1}.{2}?collection={3}&item={4}&{5}&width={6}&height={7}",
            TiTilerItemBboxBase,
            bbox.FormatUrlSegment(),
            ext,
            collection,
            encodedItem,
            presetParams,
            safeW,
            safeH);
    }

    public static string BuildPresetQuery(ImagerySource source, RenderPreset preset)
    {
        if (source == ImagerySource.Sentinel2L2A)
        {
            return preset switch
            {
                RenderPreset.TrueColor => "assets=visual",
                RenderPreset.FalseColor => "assets=B08&assets=B04&assets=B03&rescale=0,3500",
                RenderPreset.Swir => "assets=B12&assets=B08&assets=B04&rescale=0,3500",
                RenderPreset.Ndvi =>
                    "expression=" + Uri.EscapeDataString("(B08-B04)/(B08+B04)") +
                    "&asset_as_band=true&rescale=-0.2,0.8&colormap_name=rdylgn",
                RenderPreset.Ndwi =>
                    "expression=" + Uri.EscapeDataString("(B03-B08)/(B03+B08)") +
                    "&asset_as_band=true&rescale=-0.5,0.5&colormap_name=blues",
                RenderPreset.Nbr =>
                    "expression=" + Uri.EscapeDataString("(B08-B12)/(B08+B12)") +
                    "&asset_as_band=true&rescale=-0.5,0.8&colormap_name=rdylgn",
                _ => "assets=visual",
            };
        }

        if (source == ImagerySource.LandsatC2L2)
        {
            // Landsat Collection 2 Level-2 surface reflectance scaling: SR = DN * 0.0000275 - 0.2
            return preset switch
            {
                RenderPreset.TrueColor => "assets=red&assets=green&assets=blue&rescale=7273,18182",
                RenderPreset.FalseColor => "assets=nir08&assets=red&assets=green&rescale=7273,25455",
                RenderPreset.Swir => "assets=swir22&assets=nir08&assets=red&rescale=7273,25455",
                RenderPreset.Ndvi =>
                    "expression=" + Uri.EscapeDataString("((nir08*0.0000275-0.2)-(red*0.0000275-0.2))/((nir08*0.0000275-0.2)+(red*0.0000275-0.2))") +
                    "&asset_as_band=true&rescale=-0.2,0.8&colormap_name=rdylgn",
                RenderPreset.Ndwi =>
                    "expression=" + Uri.EscapeDataString("((green*0.0000275-0.2)-(nir08*0.0000275-0.2))/((green*0.0000275-0.2)+(nir08*0.0000275-0.2))") +
                    "&asset_as_band=true&rescale=-0.5,0.5&colormap_name=blues",
                RenderPreset.Nbr =>
                    "expression=" + Uri.EscapeDataString("((nir08*0.0000275-0.2)-(swir22*0.0000275-0.2))/((nir08*0.0000275-0.2)+(swir22*0.0000275-0.2))") +
                    "&asset_as_band=true&rescale=-0.5,0.8&colormap_name=rdylgn",
                _ => "assets=red&assets=green&assets=blue&rescale=7273,18182",
            };
        }

        throw new ArgumentOutOfRangeException(nameof(source), source, "Unsupported Planetary Computer source.");
    }

    public static GeoBoundingBox ClipBboxToSceneFootprint(GeoBoundingBox requested, ImageryScene scene)
    {
        if (scene.FootprintBbox is not { IsValid: true } footprint)
        {
            return requested;
        }

        // Clip oversized ROI (e.g., national or province-scale layer) to the intersection with the
        // scene's actual ~100km footprint so TiTiler renders full-frame quickly without HTTP 504 or blank borders.
        GeoBoundingBox? clipped = requested.Intersect(footprint);
        return clipped is { IsValid: true } ? clipped.Value : footprint;
    }

    public static string BuildItemXyzTileUrl(ImagerySource source, string itemId, RenderPreset preset)
    {
        string collection = GetCollectionId(source);
        string encodedItem = Uri.EscapeDataString(itemId);
        string presetParams = BuildPresetQuery(source, preset);
        return $"https://planetarycomputer.microsoft.com/api/data/v1/item/tiles/WebMercatorQuad/{{z}}/{{x}}/{{y}}.png?collection={collection}&item={encodedItem}&{presetParams}";
    }

    public async Task<RenderedImagery> RenderPreviewPngAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        int maxEdgePx,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        GeoBoundingBox renderBbox = ClipBboxToSceneFootprint(bbox, scene);
        bool wasClipped = renderBbox != bbox;
        (int width, int height) = renderBbox.ComputePixelSize(maxEdgePx, PluginSettings.PreviewHardCapPx);
        string url = BuildTiTilerUrl(scene.Source, scene.Id, renderBbox, preset, width, height, "png");

        using HttpResponseMessage response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 240));
            throw new HttpRequestException($"TiTiler 渲染失败 (HTTP {(int)response.StatusCode}): {snippet}");
        }

        if (!PurePngEncoder.HasPngSignature(bytes))
        {
            throw new InvalidDataException("TiTiler 返回内容不是有效的 PNG 影像。");
        }

        string clipNote = wasClipped
            ? $" · 已按单景足迹裁剪 ({renderBbox.ApproximateWidthKm:F1}×{renderBbox.ApproximateHeightKm:F1} km)"
            : string.Empty;
        string note = $"{ImageryLabels.GetSourceName(scene.Source)} · {ImageryLabels.GetPresetCode(preset)} · {width}×{height}px{clipNote}";
        string xyzUrl = BuildItemXyzTileUrl(scene.Source, scene.Id, preset);
        return new RenderedImagery(bytes, width, height, scene, preset, renderBbox, "EPSG:4326", note, xyzUrl);
    }

    public async Task<ExportResult> ExportGeoTiffAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        int maxEdgePx,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        }

        GeoBoundingBox renderBbox = ClipBboxToSceneFootprint(bbox, scene);
        (int width, int height) = renderBbox.ComputePixelSize(maxEdgePx, PluginSettings.ExportHardCapPx);
        string url = BuildTiTilerUrl(scene.Source, scene.Id, renderBbox, preset, width, height, "tif");

        using HttpResponseMessage response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 240));
            throw new HttpRequestException($"TiTiler GeoTIFF 导出失败 (HTTP {(int)response.StatusCode}): {snippet}");
        }

        if (!PurePngEncoder.HasTiffSignature(bytes))
        {
            throw new InvalidDataException("TiTiler 返回内容不是有效的 GeoTIFF 文件。");
        }

        await Task.Run(() => Directory.CreateDirectory(outputDirectory), cancellationToken).ConfigureAwait(false);
        string prefix = scene.Source == ImagerySource.Sentinel2L2A ? "S2" : "Landsat";
        string datePart = scene.AcquiredUtc.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string presetCode = ImageryLabels.GetPresetCode(preset);
        string safeId = SanitizeFileToken(scene.Id, 24);
        string fileName = $"{prefix}_{datePart}_{presetCode}_{safeId}.tif";
        string fullPath = Path.Combine(outputDirectory, fileName);

        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken).ConfigureAwait(false);

        return new ExportResult(
            PrimaryFilePath: fullPath,
            SidecarFiles: [],
            Width: width,
            Height: height,
            Crs: "EPSG:4326",
            Bbox: renderBbox,
            PrimaryFileBytes: bytes.LongLength,
            FormatNote: "GeoTIFF (内嵌 EPSG:4326 空间参考，可直接拖入 GeoPreviewer 主画布)");
    }

    internal static string SanitizeFileToken(string raw, int maxLen)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (char ch in raw)
        {
            if (sb.Length >= maxLen)
            {
                break;
            }

            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                sb.Append(ch);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "scene";
    }
}
