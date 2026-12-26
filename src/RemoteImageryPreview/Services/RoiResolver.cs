using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeoPreviewer.PluginContracts;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Services;

public readonly record struct ShapefileHeaderReadResult(
    bool Success,
    (double MinX, double MinY, double MaxX, double MaxY) Extent,
    string? PrjWkt,
    string? Error,
    int ExecutionThreadId);

/// <summary>
/// Resolves WGS84 bounding boxes from host selection, active layer schema (+ .shp header fallback),
/// or manual coordinate input, using host geometry.transformBatch for projected CRS.
/// </summary>
public static partial class RoiResolver
{
    private const double EarthRadiusMeters = 6378137.0;
    private const int ShapefileMagicCode = 9994;
    private const int ShapefileVersion = 1000;
    private const int ShapefileHeaderBytes = 100;
    private const int MaxSelectionGeometryIds = 1000;
    internal const int MaxProbeTableId = 256;

    private static readonly ConcurrentDictionary<string, int> TableIdCache = new(StringComparer.OrdinalIgnoreCase);

    public readonly record struct TargetDateMatch(
        bool Found,
        DateOnly Date,
        bool IsYearOnly,
        int? Year,
        string MatchedSource);

    public static RoiResolutionResult ParseManualBbox(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new RoiResolutionResult(false, default, "手动范围", "请输入经纬度范围：minLon, minLat, maxLon, maxLat");
        }

        string cleaned = input.Trim().Trim('[', ']', '(', ')');
        string[] tokens = cleaned.Split(
            [',', '，', ';', '；', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length != 4)
        {
            return new RoiResolutionResult(
                false,
                default,
                "手动范围",
                "经纬度框格式应为 4 个数字：minLon, minLat, maxLon, maxLat（例如 116.32, 39.88, 116.42, 39.96）。");
        }

        double[] values = new double[4];
        for (int i = 0; i < 4; i++)
        {
            if (!double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                !double.IsFinite(values[i]))
            {
                return new RoiResolutionResult(false, default, "手动范围", $"坐标第 {i + 1} 项不是有效数值：{tokens[i]}");
            }
        }

        return ValidateWgs84Coordinates(values[0], values[1], values[2], values[3], "手动经纬度框 (WGS84)");
    }

    public static RoiResolutionResult ValidateWgs84Coordinates(
        double minLon,
        double minLat,
        double maxLon,
        double maxLat,
        string sourceDescription)
    {
        if (!double.IsFinite(minLon) || !double.IsFinite(minLat) ||
            !double.IsFinite(maxLon) || !double.IsFinite(maxLat))
        {
            return new RoiResolutionResult(false, default, sourceDescription, "范围包含非有限数值（NaN/Infinity）。");
        }

        if (minLon < -180.0 || maxLon > 180.0 || minLat < -90.0 || maxLat > 90.0)
        {
            return new RoiResolutionResult(
                false,
                default,
                sourceDescription,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "经纬度超出合法区间 [-180,180]×[-90,90]：[{0:F4}, {1:F4}, {2:F4}, {3:F4}]",
                    minLon, minLat, maxLon, maxLat));
        }

        if (minLon > maxLon || minLat > maxLat)
        {
            return new RoiResolutionResult(
                false,
                default,
                sourceDescription,
                "范围最小坐标大于最大坐标（请确认顺序为 minLon, minLat, maxLon, maxLat）。");
        }

        if (Math.Abs(maxLon - minLon) < 1e-9 || Math.Abs(maxLat - minLat) < 1e-9)
        {
            var pointBox = new GeoBoundingBox(
                Math.Clamp(minLon - 0.005, -180.0, 179.99),
                Math.Clamp(minLat - 0.005, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude - 0.01),
                Math.Clamp(maxLon + 0.005, -179.99, 180.0),
                Math.Clamp(maxLat + 0.005, -GeoBoundingBox.MaxMercatorLatitude + 0.01, GeoBoundingBox.MaxMercatorLatitude));
            return new RoiResolutionResult(true, pointBox, $"{sourceDescription}（单点/零宽范围已自动扩展）");
        }

        var box = new GeoBoundingBox(minLon, minLat, maxLon, maxLat);
        if (!box.IsValid)
        {
            return new RoiResolutionResult(false, default, sourceDescription, "无法构造有效的 WGS84 范围。");
        }

        return new RoiResolutionResult(true, box, sourceDescription);
    }

    /// <summary>
    /// Reads the 32-byte bounding box from an ESRI Shapefile (.shp) header (bytes 36..68, little-endian doubles)
    /// and optionally loads the companion .prj spatial reference text without blocking the calling (UI) thread.
    /// </summary>
    public static Task<ShapefileHeaderReadResult> TryReadShapefileHeaderBboxAsync(
        string shpPath,
        CancellationToken cancellationToken) =>
        TryReadShapefileHeaderBboxAsync(shpPath, File.Exists, cancellationToken);

    internal static Task<ShapefileHeaderReadResult> TryReadShapefileHeaderBboxAsync(
        string shpPath,
        Func<string, bool> fileExistsProbe,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileExistsProbe);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(shpPath) ||
            !shpPath.EndsWith(".shp", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new ShapefileHeaderReadResult(
                false,
                default,
                null,
                "未找到有效的 .shp 文件路径。",
                Environment.CurrentManagedThreadId));
        }

        // Offload File.Exists, CreateFileW open, and reads onto the ThreadPool so slow/network shares
        // never block a UI thread even if upstream calls completed synchronously.
        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            int workerThreadId = Environment.CurrentManagedThreadId;

            bool shpExists = fileExistsProbe(shpPath);
            cancellationToken.ThrowIfCancellationRequested();
            if (!shpExists)
            {
                return new ShapefileHeaderReadResult(false, default, null, "未找到有效的 .shp 文件路径。", workerThreadId);
            }

            try
            {
                byte[] header = new byte[ShapefileHeaderBytes];
                await using (var fs = new FileStream(
                    shpPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: 4096,
                    options: FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    int totalRead = 0;
                    while (totalRead < ShapefileHeaderBytes)
                    {
                        int n = await fs.ReadAsync(
                            header.AsMemory(totalRead, ShapefileHeaderBytes - totalRead),
                            cancellationToken).ConfigureAwait(false);
                        if (n == 0)
                        {
                            break;
                        }

                        totalRead += n;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (totalRead < 68)
                    {
                        return new ShapefileHeaderReadResult(false, default, null, "Shapefile 文件头不足 68 字节。", workerThreadId);
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!TryParseShapefileHeaderBytes(header, out var extent, out string? parseErr))
                {
                    return new ShapefileHeaderReadResult(false, default, null, parseErr, workerThreadId);
                }

                string? prjWkt = null;
                string prjPath = Path.ChangeExtension(shpPath, ".prj");
                cancellationToken.ThrowIfCancellationRequested();
                bool prjExists = fileExistsProbe(prjPath);
                cancellationToken.ThrowIfCancellationRequested();
                if (prjExists)
                {
                    string wkt = (await File.ReadAllTextAsync(prjPath, cancellationToken).ConfigureAwait(false)).Trim();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(wkt))
                    {
                        prjWkt = wkt;
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                return new ShapefileHeaderReadResult(true, extent, prjWkt, null, workerThreadId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new ShapefileHeaderReadResult(false, default, null, $"读取 .shp 文件头失败：{ex.Message}", workerThreadId);
            }
        }, cancellationToken);
    }

    private static bool TryParseShapefileHeaderBytes(
        ReadOnlySpan<byte> header,
        out (double MinX, double MinY, double MaxX, double MaxY) extent,
        out string? error)
    {
        extent = default;
        error = null;

        if (header.Length < 68)
        {
            error = "Shapefile 文件头不足 68 字节。";
            return false;
        }

        int fileCode = BinaryPrimitives.ReadInt32BigEndian(header[..4]);
        int version = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(28, 4));
        if (fileCode != ShapefileMagicCode || version != ShapefileVersion)
        {
            error = $"不是有效的 ESRI Shapefile 头（fileCode={fileCode}, version={version}）。";
            return false;
        }

        double minX = BinaryPrimitives.ReadDoubleLittleEndian(header.Slice(36, 8));
        double minY = BinaryPrimitives.ReadDoubleLittleEndian(header.Slice(44, 8));
        double maxX = BinaryPrimitives.ReadDoubleLittleEndian(header.Slice(52, 8));
        double maxY = BinaryPrimitives.ReadDoubleLittleEndian(header.Slice(60, 8));

        if (!double.IsFinite(minX) || !double.IsFinite(minY) ||
            !double.IsFinite(maxX) || !double.IsFinite(maxY) ||
            minX > maxX || minY > maxY)
        {
            error = "Shapefile 头部 bbox 坐标无效或为空。";
            return false;
        }

        extent = (minX, minY, maxX, maxY);
        return true;
    }

    /// <summary>
    /// Synchronous helper retained for direct offline inspection; host/UI paths exclusively use TryReadShapefileHeaderBboxAsync.
    /// </summary>
    public static bool TryReadShapefileHeaderBbox(
        string shpPath,
        out (double MinX, double MinY, double MaxX, double MaxY) extent,
        out string? prjWkt,
        out string? error)
    {
        extent = default;
        prjWkt = null;
        error = null;

        if (string.IsNullOrWhiteSpace(shpPath) ||
            !shpPath.EndsWith(".shp", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(shpPath))
        {
            error = "未找到有效的 .shp 文件路径。";
            return false;
        }

        try
        {
            byte[] header = new byte[ShapefileHeaderBytes];
            using (var fs = new FileStream(shpPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int totalRead = 0;
                while (totalRead < ShapefileHeaderBytes)
                {
                    int n = fs.Read(header, totalRead, ShapefileHeaderBytes - totalRead);
                    if (n == 0)
                    {
                        break;
                    }

                    totalRead += n;
                }

                if (totalRead < 68)
                {
                    error = "Shapefile 文件头不足 68 字节。";
                    return false;
                }
            }

            if (!TryParseShapefileHeaderBytes(header, out extent, out error))
            {
                return false;
            }

            string prjPath = Path.ChangeExtension(shpPath, ".prj");
            if (File.Exists(prjPath))
            {
                string wkt = File.ReadAllText(prjPath).Trim();
                if (!string.IsNullOrWhiteSpace(wkt))
                {
                    prjWkt = wkt;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"读取 .shp 文件头失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Automatically resolves the best available host ROI in priority order:
    /// 1) Host viewport extent (if exposed by future host SDK versions via viewport.extent / map.extent),
    /// 2) Selected features extent (when selection.ids is non-empty),
    /// 3) Active layer extent (.shp header + pure-C# projection fallback).
    /// </summary>
    public static async Task<RoiResolutionResult> ResolveBestAvailableAsync(
        IPluginContext context,
        double bufferPercent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        JsonElement snapshot = context.Snapshot;

        // Forward-compatible: read host viewport extent immediately if GeoPreviewer exposes it in Snapshot.
        if (TryExtractViewportExtent(snapshot, out var vpExtent, out string? vpCrs))
        {
            return await NormalizeExtentToWgs84Async(
                context, vpExtent, vpCrs, "当前视图范围", bufferPercent: 0.0, cancellationToken).ConfigureAwait(false);
        }

        if (ExtractSelectionIds(snapshot).Count > 0)
        {
            RoiResolutionResult sel = await ResolveSelectedFeaturesAsync(context, snapshot, bufferPercent, cancellationToken).ConfigureAwait(false);
            if (sel.Success)
            {
                return sel;
            }
        }

        return await ResolveCurrentLayerAsync(context, snapshot, bufferPercent, TryReadShapefileHeaderBboxAsync, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the active main-map viewport extent to WGS84 using Snapshot keys (viewport.extent / viewport.crs)
    /// or by invoking the GeoPreviewer 5.0.0 (API 1.1) host command <c>viewport.get</c>.
    /// </summary>
    public static async Task<RoiResolutionResult> ResolveViewportAsync(
        IPluginContext context,
        double bufferPercent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        JsonElement snapshot = context.Snapshot;

        if (TryExtractViewportExtent(snapshot, out var snapExtent, out string? snapCrs))
        {
            return await NormalizeExtentToWgs84Async(
                context, snapExtent, snapCrs, "主图当前视口", bufferPercent, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            JsonElement vp = await context.InvokeAsync(
                "viewport.get",
                JsonSerializer.SerializeToElement(new { }),
                cancellationToken).ConfigureAwait(false);

            if (vp.ValueKind == JsonValueKind.Object &&
                vp.TryGetProperty("extent", out JsonElement extEl) &&
                TryParseRawExtentJson(extEl, out var rpcExtent))
            {
                string? rpcCrs = ReadOptionalString(vp, "crs") ?? ReadOptionalString(vp, "spatial_reference");
                return await NormalizeExtentToWgs84Async(
                    context, rpcExtent, rpcCrs, "主图当前视口", bufferPercent, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to error result when viewport.get is unavailable on older hosts or idle canvas.
        }

        return new RoiResolutionResult(false, default, "主图当前视口", "当前无法读取主图视口范围（请确认已打开地图图层）。");
    }

    /// <summary>
    /// Attempts to switch the host main-map basemap via <c>basemap.list</c> + <c>basemap.set</c>
    /// when a configured basemap preset's name or id contains the requested 4-digit year (e.g. "Wayback 2017").
    /// </summary>
    public static async Task<(bool Switched, string? MatchedName)> TrySwitchHostBasemapByYearAsync(
        IPluginContext context,
        int year,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (year < 1984 || year > 2099)
        {
            return (false, null);
        }

        string yearToken = year.ToString(CultureInfo.InvariantCulture);
        try
        {
            JsonElement listResp = await context.InvokeAsync(
                "basemap.list",
                JsonSerializer.SerializeToElement(new { }),
                cancellationToken).ConfigureAwait(false);

            if (listResp.ValueKind != JsonValueKind.Object ||
                !listResp.TryGetProperty("layers", out JsonElement layersEl) ||
                layersEl.ValueKind != JsonValueKind.Array)
            {
                return (false, null);
            }

            string? bestId = null;
            string? bestName = null;
            int bestScore = -1;

            foreach (JsonElement layer in layersEl.EnumerateArray())
            {
                if (layer.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? id = ReadOptionalString(layer, "id");
                string? name = ReadOptionalString(layer, "name");
                string? kind = ReadOptionalString(layer, "kind");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                // Skip pure annotation/label layers when looking for a year imagery basemap
                if (string.Equals(kind, "annotation", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool nameHit = !string.IsNullOrWhiteSpace(name) && ContainsStandaloneYear(name, yearToken);
                bool idHit = ContainsStandaloneYear(id, yearToken);
                if (!nameHit && !idHit)
                {
                    continue;
                }

                int score = (nameHit ? 4 : 2) +
                            (string.Equals(kind, "imagery", StringComparison.OrdinalIgnoreCase) ? 3 : 0) +
                            (name?.Contains("wayback", StringComparison.OrdinalIgnoreCase) == true ? 2 : 0);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestId = id;
                    bestName = string.IsNullOrWhiteSpace(name) ? id : name;
                }
            }

            if (string.IsNullOrWhiteSpace(bestId))
            {
                return (false, null);
            }

            await context.InvokeAsync(
                "basemap.set",
                JsonSerializer.SerializeToElement(new { id = bestId }),
                cancellationToken).ConfigureAwait(false);

            return (true, bestName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (false, null);
        }
    }

    private static bool ContainsStandaloneYear(string text, string yearToken)
    {
        int idx = text.IndexOf(yearToken, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !char.IsDigit(text[idx - 1]);
            int end = idx + yearToken.Length;
            bool rightOk = end >= text.Length || !char.IsDigit(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            idx = text.IndexOf(yearToken, idx + 1, StringComparison.Ordinal);
        }

        return false;
    }

    private static bool TryExtractViewportExtent(
        JsonElement snapshot,
        out (double MinX, double MinY, double MaxX, double MaxY) extent,
        out string? crs)
    {
        extent = default;
        crs = null;
        if (snapshot.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string[] extentKeys = ["viewport.extent", "map.extent", "view.extent", "viewport.bounds"];
        foreach (string key in extentKeys)
        {
            if (snapshot.TryGetProperty(key, out JsonElement el) && TryParseRawExtentJson(el, out extent))
            {
                crs = ReadOptionalString(snapshot, "viewport.crs")
                      ?? ReadOptionalString(snapshot, "map.crs")
                      ?? ReadOptionalString(snapshot, "viewport.spatial_reference");
                return true;
            }
        }

        return false;
    }

    private static bool TryParseRawExtentJson(JsonElement el, out (double MinX, double MinY, double MaxX, double MaxY) extent)
    {
        extent = default;
        if (el.ValueKind == JsonValueKind.Array)
        {
            int len = el.GetArrayLength();
            if (len == 6)
            {
                if (TryGetFiniteDouble(el[0], out double a) && TryGetFiniteDouble(el[1], out double b) &&
                    TryGetFiniteDouble(el[3], out double c) && TryGetFiniteDouble(el[4], out double d) &&
                    c > a && d > b)
                {
                    extent = (a, b, c, d);
                    return true;
                }
            }
            else if (len == 4)
            {
                if (TryGetFiniteDouble(el[0], out double a) && TryGetFiniteDouble(el[1], out double b) &&
                    TryGetFiniteDouble(el[2], out double c) && TryGetFiniteDouble(el[3], out double d) &&
                    c > a && d > b)
                {
                    extent = (a, b, c, d);
                    return true;
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            if (TryReadExtentElement(el, out var objExtent) &&
                objExtent.MaxX > objExtent.MinX && objExtent.MaxY > objExtent.MinY)
            {
                extent = objExtent;
                return true;
            }
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            string? text = el.GetString();
            var parsed = ParseManualBbox(text);
            if (parsed.Success)
            {
                extent = (parsed.Bbox.MinLon, parsed.Bbox.MinLat, parsed.Bbox.MaxLon, parsed.Bbox.MaxLat);
                return true;
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                string trimmed = text.Trim();
                if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(trimmed);
                        if (TryReadExtentElement(doc.RootElement, out var jsonExtent) &&
                            jsonExtent.MaxX > jsonExtent.MinX && jsonExtent.MaxY > jsonExtent.MinY)
                        {
                            extent = jsonExtent;
                            return true;
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed JSON string.
                    }
                }
            }
        }

        return false;
    }

    public static string GetSelectionSignature(JsonElement snapshot)
    {
        string layerName = ReadOptionalString(snapshot, "layer.name") ?? string.Empty;
        string layerPath = ReadOptionalString(snapshot, "layer.path") ?? string.Empty;
        List<long> ids = ExtractSelectionIds(snapshot);
        if (ids.Count == 0)
        {
            return $"{layerName}|{layerPath}|";
        }

        string idList = string.Join(',', ids.Take(32));
        return $"{layerName}|{layerPath}|{ids.Count}:{idList}";
    }

    public static bool TryExtractSelectionDate(
        JsonElement snapshot,
        string? preferredField,
        out DateOnly date,
        out string matchedSource)
    {
        date = default;
        matchedSource = string.Empty;
        if (snapshot.ValueKind != JsonValueKind.Object ||
            !snapshot.TryGetProperty("selection.features", out JsonElement featEl))
        {
            return false;
        }

        JsonDocument? parsedDoc = null;
        try
        {
            JsonElement arr = featEl;
            if (featEl.ValueKind == JsonValueKind.String)
            {
                string? raw = featEl.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return false;
                }

                parsedDoc = JsonDocument.Parse(raw);
                arr = parsedDoc.RootElement;
            }

            if (arr.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            string[] defaultFields = ["wayback_release_date", "src_date2_iso", "wayback_date", "imagery_date", "acq_date", "date", "Description", "description"];
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(preferredField))
            {
                candidates.Add(preferredField.Trim());
            }

            foreach (string f in defaultFields)
            {
                if (!candidates.Contains(f, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(f);
                }
            }

            foreach (JsonElement feat in arr.EnumerateArray())
            {
                if (feat.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                JsonElement propBag = feat.TryGetProperty("values", out JsonElement v) && v.ValueKind == JsonValueKind.Object
                    ? v
                    : feat.TryGetProperty("attributes", out JsonElement a) && a.ValueKind == JsonValueKind.Object
                        ? a
                        : feat;

                foreach (string fieldName in candidates)
                {
                    foreach (JsonProperty prop in propBag.EnumerateObject())
                    {
                        if (!prop.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string text = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? string.Empty
                            : prop.Value.GetRawText();

                        if (TryParseIsoDateInText(text, out date))
                        {
                            matchedSource = prop.Name;
                            return true;
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            parsedDoc?.Dispose();
        }

        return false;
    }

    public static bool TryParseIsoDateInText(string? text, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        Match m = IsoDateRegex().Match(text);
        if (!m.Success)
        {
            return false;
        }

        return DateOnly.TryParseExact(m.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    /// <summary>
    /// Extracts a 4-digit imagery year (1984..2099) from layer or feature names such as "2021年_主干...",
    /// "spots_2017_wgs84", or "2025-Q3", while deliberately ignoring CRS identifiers like CGCS2000 or EPSG:2000.
    /// </summary>
    public static bool TryParseYearInText(string? text, out int year)
    {
        year = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // Strip common CRS / datum tokens containing "2000" so CGCS2000 / D_China_2000 never false-triggers.
        string cleaned = CrsYearNoiseRegex().Replace(text, " ");
        Match m = StandaloneYearRegex().Match(cleaned);
        if (!m.Success)
        {
            return false;
        }

        if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
            parsed is >= 1984 and <= 2099)
        {
            year = parsed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves a target date or year for the current selection or active layer.
    /// Priority: (1) full YYYY-MM-DD in selection attributes, (2) same-stem sibling feature via table.query,
    /// (3) full YYYY-MM-DD in active layer name, (4) 4-digit year in selected feature Name or active layer name.
    /// </summary>
    public static async Task<TargetDateMatch> TryResolveTargetDateAsync(
        IPluginContext context,
        string? preferredField,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        JsonElement snapshot = context.Snapshot;

        if (TryExtractSelectionDate(snapshot, preferredField, out DateOnly directDate, out string directSource))
        {
            return new TargetDateMatch(true, directDate, IsYearOnly: false, Year: directDate.Year, MatchedSource: directSource);
        }

        string? selectedName = TryExtractSelectionName(snapshot);
        if (string.IsNullOrWhiteSpace(selectedName))
        {
            List<long> ids = ExtractSelectionIds(snapshot);
            if (ids.Count > 0)
            {
                selectedName = await TryFetchFeatureNameByOidAsync(context, ids[0], cancellationToken).ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrWhiteSpace(selectedName))
        {
            string stem = ExtractGenericNameStem(selectedName);
            if (!string.IsNullOrWhiteSpace(stem) && stem.Length >= 2)
            {
                string safeStem = stem.Replace("'", "''", StringComparison.Ordinal);
                JsonElement? queryResp = await TryInvokeTableQueryAsync(
                    context,
                    where: $"Name LIKE '{safeStem}%'",
                    limit: 20,
                    cancellationToken).ConfigureAwait(false);

                if (queryResp is not null)
                {
                    List<string> candidates = BuildDateFieldCandidates(preferredField);
                    if (TryExtractDateFromTableRows(queryResp.Value, stem, candidates, out DateOnly siblingDate, out string siblingSource))
                    {
                        return new TargetDateMatch(true, siblingDate, IsYearOnly: false, Year: siblingDate.Year, MatchedSource: siblingSource);
                    }
                }
            }
        }

        string? layerName = ReadOptionalString(snapshot, "layer.name");
        if (TryParseIsoDateInText(layerName, out DateOnly layerDate))
        {
            return new TargetDateMatch(true, layerDate, IsYearOnly: false, Year: layerDate.Year, MatchedSource: "layer.name");
        }

        // Year-only fallback (e.g., "2017年_..." / "2021年_..." / "2025年_...") -> target Aug 1 (peak summer/autumn clarity)
        if (TryParseYearInText(selectedName, out int selYear))
        {
            return new TargetDateMatch(true, new DateOnly(selYear, 8, 1), IsYearOnly: true, Year: selYear, MatchedSource: "Name(年份)");
        }

        if (TryParseYearInText(layerName, out int layerYear))
        {
            return new TargetDateMatch(true, new DateOnly(layerYear, 8, 1), IsYearOnly: true, Year: layerYear, MatchedSource: "图层名(年份)");
        }

        return new TargetDateMatch(false, default, IsYearOnly: false, Year: null, MatchedSource: string.Empty);
    }

    /// <summary>
    /// Backward-compatible wrapper returning the resolved target date tuple.
    /// </summary>
    public static async Task<(bool Found, DateOnly Date, string MatchedSource)> TryResolveSelectionDateAsync(
        IPluginContext context,
        string? preferredField,
        CancellationToken cancellationToken)
    {
        TargetDateMatch match = await TryResolveTargetDateAsync(context, preferredField, cancellationToken).ConfigureAwait(false);
        return (match.Found, match.Date, match.MatchedSource);
    }

    internal static string ExtractGenericNameStem(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        string s = rawName.Trim();
        string[] suffixes =
        [
            "_440m_box", "_50m_target", "_100m_box", "_200m_box", "_500m_box",
            "_target", "_center", "_box", "_point", "_poly", "_polygon", "_buffer", "_ring", "_aoi", "_roi"
        ];
        foreach (string suffix in suffixes)
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length)
            {
                return s[..^suffix.Length];
            }
        }

        return s;
    }

    private static List<string> BuildDateFieldCandidates(string? preferredField)
    {
        string[] defaultFields = ["wayback_release_date", "src_date2_iso", "wayback_date", "imagery_date", "acq_date", "date", "Description", "description"];
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(preferredField))
        {
            candidates.Add(preferredField.Trim());
        }

        foreach (string f in defaultFields)
        {
            if (!candidates.Contains(f, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(f);
            }
        }

        return candidates;
    }

    private static string? TryExtractSelectionName(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object ||
            !snapshot.TryGetProperty("selection.features", out JsonElement featEl))
        {
            return null;
        }

        JsonDocument? parsedDoc = null;
        try
        {
            JsonElement arr = featEl;
            if (featEl.ValueKind == JsonValueKind.String)
            {
                string? raw = featEl.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return null;
                }

                parsedDoc = JsonDocument.Parse(raw);
                arr = parsedDoc.RootElement;
            }

            if (arr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement feat in arr.EnumerateArray())
            {
                if (feat.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                JsonElement propBag = feat.TryGetProperty("values", out JsonElement v) && v.ValueKind == JsonValueKind.Object
                    ? v
                    : feat.TryGetProperty("attributes", out JsonElement a) && a.ValueKind == JsonValueKind.Object
                        ? a
                        : feat;

                foreach (JsonProperty prop in propBag.EnumerateObject())
                {
                    if (prop.Name.Equals("Name", StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string? name = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            return name.Trim();
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            parsedDoc?.Dispose();
        }

        return null;
    }

    private static async Task<string?> TryFetchFeatureNameByOidAsync(
        IPluginContext context,
        long oid,
        CancellationToken cancellationToken)
    {
        JsonElement? resp = await TryInvokeTableQueryAsync(context, $"OBJECTID = {oid}", limit: 1, cancellationToken).ConfigureAwait(false);
        if (resp is null)
        {
            return null;
        }

        foreach (var row in EnumerateTableRowDictionaries(resp.Value))
        {
            if (row.TryGetValue("Name", out string? name) && !string.IsNullOrWhiteSpace(name))
            {
                return name.Trim();
            }
        }

        return null;
    }

    private static async Task<JsonElement?> TryInvokeTableQueryAsync(
        IPluginContext context,
        string where,
        int limit,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["where"] = where,
            ["offset"] = 0,
            ["limit"] = limit,
        };

        try
        {
            return await context.InvokeAsync(
                "table.query",
                JsonSerializer.SerializeToElement(payload),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            Dictionary<string, object?>? layerRef = await ResolveExplicitLayerRefAsync(context, cancellationToken).ConfigureAwait(false);
            if (layerRef is null)
            {
                return null;
            }

            try
            {
                payload["layer"] = layerRef;
                return await context.InvokeAsync(
                    "table.query",
                    JsonSerializer.SerializeToElement(payload),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }
    }

    private static bool TryExtractDateFromTableRows(
        JsonElement queryResp,
        string stem,
        List<string> candidates,
        out DateOnly date,
        out string matchedSource)
    {
        date = default;
        matchedSource = string.Empty;

        var rows = EnumerateTableRowDictionaries(queryResp)
            .Where(r => r.TryGetValue("Name", out string? n) &&
                        !string.IsNullOrWhiteSpace(n) &&
                        n.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r =>
            {
                string n = r.TryGetValue("Name", out string? v) ? v : string.Empty;
                if (n.EndsWith("_center", StringComparison.OrdinalIgnoreCase)) return 3;
                if (n.EndsWith("_point", StringComparison.OrdinalIgnoreCase)) return 2;
                return 1;
            })
            .ToList();

        foreach (var row in rows)
        {
            string rowName = row.TryGetValue("Name", out string? n) ? n : stem;
            foreach (string fieldName in candidates)
            {
                foreach (var kv in row)
                {
                    if (!kv.Key.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (TryParseIsoDateInText(kv.Value, out date))
                    {
                        matchedSource = $"{rowName}.{kv.Key}";
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static List<Dictionary<string, string>> EnumerateTableRowDictionaries(JsonElement resp)
    {
        var result = new List<Dictionary<string, string>>();
        if (resp.ValueKind != JsonValueKind.Object || !resp.TryGetProperty("rows", out JsonElement rowsEl))
        {
            return result;
        }

        JsonDocument? parsedDoc = null;
        try
        {
            JsonElement arr = rowsEl;
            if (rowsEl.ValueKind == JsonValueKind.String)
            {
                string? raw = rowsEl.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return result;
                }

                parsedDoc = JsonDocument.Parse(raw);
                arr = parsedDoc.RootElement;
            }

            if (arr.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (JsonElement row in arr.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                JsonElement bag = row.TryGetProperty("values", out JsonElement v) && v.ValueKind == JsonValueKind.Object
                    ? v
                    : row.TryGetProperty("attributes", out JsonElement a) && a.ValueKind == JsonValueKind.Object
                        ? a
                        : row;

                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty p in bag.EnumerateObject())
                {
                    dict[p.Name] = p.Value.ValueKind == JsonValueKind.String
                        ? p.Value.GetString() ?? string.Empty
                        : p.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                            ? string.Empty
                            : p.Value.GetRawText();
                }

                result.Add(dict);
            }
        }
        catch (JsonException)
        {
            return result;
        }
        finally
        {
            parsedDoc?.Dispose();
        }

        return result;
    }

    /// <summary>
    /// Resolves selected features' WGS84 ROI plus projected WGS84 vector rings for direct overlay on previews.
    /// Ensures single-point selections expand to at least minSpanMeters (e.g. 440m context window).
    /// </summary>
    public static async Task<(RoiResolutionResult Roi, IReadOnlyList<VectorOverlayRenderer.OverlayRing> OverlayRings)> ResolveSelectionWithOverlayAsync(
        IPluginContext context,
        double bufferPercent,
        double minSpanMeters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        JsonElement snapshot = context.Snapshot;
        List<long> ids = ExtractSelectionIds(snapshot);
        if (ids.Count == 0)
        {
            return (new RoiResolutionResult(false, default, "选中要素", "当前无选中要素。"), []);
        }

        if (ids.Count > MaxSelectionGeometryIds)
        {
            ids = ids.Take(MaxSelectionGeometryIds).ToList();
        }

        JsonElement geomResp;
        try
        {
            geomResp = await InvokeWithArrayOrStringFallbackAsync(
                context,
                "geometry.source",
                new Dictionary<string, object?> { ["ids"] = ids },
                new Dictionary<string, object?> { ["ids"] = JsonSerializer.Serialize(ids) },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (new RoiResolutionResult(false, default, "选中要素", $"读取选中要素几何失败：{ex.Message}"), []);
        }

        string? crs = ReadOptionalString(geomResp, "crs") ?? ReadOptionalString(geomResp, "spatial_reference");
        var rawRings = ExtractRawFeatureRings(geomResp, maxTotalVertices: 4000);
        if (rawRings.Count == 0)
        {
            return (new RoiResolutionResult(false, default, "选中要素", "选中要素未返回可解析几何。"), []);
        }

        // Compute the full bounding box across ALL vertices before decimation so large MultiGeometry features
        // (e.g. 500-polygon groups with >4,000 vertices) never get a truncated ROI envelope.
        bool hasFullEnv = TryExtractFeaturesEnvelope(geomResp, out var fullRawEnv, out int fullVertexCount);

        // Transform rings to WGS84 (geographic fast path, host transformBatch, or pure-C# ProjectionFallback)
        List<VectorOverlayRenderer.OverlayRing> wgsRings = await ProjectRingsToWgs84Async(context, rawRings, crs, cancellationToken).ConfigureAwait(false);
        string layerName = ReadOptionalString(snapshot, "layer.name") ?? "当前图层";

        if (hasFullEnv)
        {
            RoiResolutionResult fullRoi = await NormalizeExtentToWgs84Async(
                context,
                fullRawEnv,
                crs,
                $"选中要素 ({ids.Count} 个，{fullVertexCount} 顶点，{layerName})",
                bufferPercent,
                cancellationToken).ConfigureAwait(false);

            if (fullRoi.Success)
            {
                if (minSpanMeters > 0)
                {
                    fullRoi = fullRoi with { Bbox = EnsureMinimumMetricSpan(fullRoi.Bbox, minSpanMeters) };
                }

                return (fullRoi, wgsRings);
            }
        }

        if (wgsRings.Count == 0)
        {
            return (new RoiResolutionResult(false, default, "选中要素", "无法转换选中要素坐标。"), []);
        }

        double minLon = double.PositiveInfinity, minLat = double.PositiveInfinity;
        double maxLon = double.NegativeInfinity, maxLat = double.NegativeInfinity;
        int ptCount = 0;
        foreach (var ring in wgsRings)
        {
            foreach (var (lon, lat) in ring.Points)
            {
                if (lon < minLon) minLon = lon;
                if (lon > maxLon) maxLon = lon;
                if (lat < minLat) minLat = lat;
                if (lat > maxLat) maxLat = lat;
                ptCount++;
            }
        }

        var roi = ValidateWgs84Coordinates(minLon, minLat, maxLon, maxLat, $"选中要素 ({ids.Count} 个，{ptCount} 顶点，{layerName})");
        if (roi.Success)
        {
            GeoBoundingBox box = bufferPercent > 0 ? roi.Bbox.ExpandByPercent(bufferPercent) : roi.Bbox;
            if (minSpanMeters > 0)
            {
                box = EnsureMinimumMetricSpan(box, minSpanMeters);
            }

            roi = roi with { Bbox = box };
        }

        return (roi, wgsRings);
    }

    public static GeoBoundingBox EnsureMinimumMetricSpan(GeoBoundingBox box, double minSpanMeters)
    {
        if (!box.IsValid || minSpanMeters <= 0)
        {
            return box;
        }

        double cosLat = Math.Max(0.1, Math.Cos(box.CenterLat * Math.PI / 180.0));
        double minLatDeg = minSpanMeters / 111320.0;
        double minLonDeg = minSpanMeters / (111320.0 * cosLat);

        double halfLon = Math.Max(box.WidthDegrees, minLonDeg) * 0.5;
        double halfLat = Math.Max(box.HeightDegrees, minLatDeg) * 0.5;

        return new GeoBoundingBox(
            Math.Clamp(box.CenterLon - halfLon, -180.0, 180.0),
            Math.Clamp(box.CenterLat - halfLat, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude),
            Math.Clamp(box.CenterLon + halfLon, -180.0, 180.0),
            Math.Clamp(box.CenterLat + halfLat, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude));
    }

    internal static List<(List<(double X, double Y)> Points, bool IsClosed)> ExtractRawFeatureRings(JsonElement geomResp, int maxTotalVertices)
    {
        var rings = new List<(List<(double X, double Y)>, bool)>();
        if (geomResp.ValueKind != JsonValueKind.Object || !geomResp.TryGetProperty("features", out JsonElement featEl))
        {
            return rings;
        }

        JsonDocument? parsedDoc = null;
        try
        {
            JsonElement arr = featEl;
            if (featEl.ValueKind == JsonValueKind.String)
            {
                string? raw = featEl.GetString();
                if (string.IsNullOrWhiteSpace(raw)) return rings;
                parsedDoc = JsonDocument.Parse(raw);
                arr = parsedDoc.RootElement;
            }

            if (arr.ValueKind != JsonValueKind.Array) return rings;

            int totalVertices = 0;
            var featureRings = new List<(List<(double X, double Y)> Points, bool IsClosed)>();
            foreach (JsonElement feat in arr.EnumerateArray())
            {
                if (totalVertices >= maxTotalVertices)
                {
                    break;
                }

                featureRings.Clear();
                ExtractFeatureCoordinateRings(feat, featureRings);

                foreach (var (candidatePts, isClosed) in featureRings)
                {
                    if (candidatePts.Count == 0)
                    {
                        continue;
                    }

                    // Decimate very dense rings cleanly so overlay rendering stays fast and well under transformBatch limits.
                    int remaining = Math.Max(0, maxTotalVertices - totalVertices);
                    if (remaining == 0)
                    {
                        break;
                    }

                    List<(double X, double Y)> rawPts = candidatePts;
                    if (rawPts.Count > remaining && rawPts.Count > 16)
                    {
                        int stride = Math.Max(2, (int)Math.Ceiling(rawPts.Count / (double)Math.Min(remaining, 256)));
                        var sampled = new List<(double X, double Y)>();
                        for (int i = 0; i < rawPts.Count; i += stride)
                        {
                            sampled.Add(rawPts[i]);
                        }

                        if (sampled[^1] != rawPts[^1])
                        {
                            sampled.Add(rawPts[^1]);
                        }

                        rawPts = sampled;
                    }

                    totalVertices += rawPts.Count;
                    rings.Add((rawPts, isClosed));
                }
            }
        }
        catch (JsonException)
        {
            return rings;
        }
        finally
        {
            parsedDoc?.Dispose();
        }

        return rings;
    }

    private static string ResolveFeatureGeometryType(JsonElement feat)
    {
        if (feat.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        string? geomType = ReadOptionalString(feat, "type")
                           ?? ReadOptionalString(feat, "geometry_type")
                           ?? ReadOptionalString(feat, "geometryType");

        if ((string.IsNullOrWhiteSpace(geomType) ||
             string.Equals(geomType, "Feature", StringComparison.OrdinalIgnoreCase)) &&
            feat.TryGetProperty("geometry", out JsonElement geomObj) &&
            geomObj.ValueKind == JsonValueKind.Object)
        {
            geomType = ReadOptionalString(geomObj, "type")
                       ?? ReadOptionalString(geomObj, "geometry_type")
                       ?? ReadOptionalString(geomObj, "geometryType")
                       ?? geomType;
        }

        return geomType ?? string.Empty;
    }

    private static bool IsPolygonGeometryType(string geomType) =>
        geomType.Contains("Polygon", StringComparison.OrdinalIgnoreCase);

    private static bool IsMultiPointGeometryType(string geomType) =>
        geomType.Contains("MultiPoint", StringComparison.OrdinalIgnoreCase);

    private static void ExtractFeatureCoordinateRings(
        JsonElement feat,
        List<(List<(double X, double Y)> Points, bool IsClosed)> output,
        bool inheritedPoly = false,
        bool inheritedMultiPoint = false,
        int depth = 0)
    {
        if (depth > 8 || feat.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string geomType = ResolveFeatureGeometryType(feat);
        bool isPoly = inheritedPoly || IsPolygonGeometryType(geomType);
        bool isMultiPoint = inheritedMultiPoint || IsMultiPointGeometryType(geomType);

        // 1. GeoPreviewer parts wrapper on feature/geometry
        if (feat.TryGetProperty("parts", out JsonElement parts) && parts.ValueKind == JsonValueKind.Array)
        {
            int countBefore = output.Count;
            ExtractFromPartsArray(parts, isPoly, isMultiPoint, output);
            if (output.Count > countBefore)
            {
                return;
            }
        }

        // 2. Direct coordinates on feature or geometry (5.0.3 / standard GeoJSON)
        if (feat.TryGetProperty("coordinates", out JsonElement directCoords))
        {
            ExtractFromCoordinatesElement(directCoords, isPoly, isMultiPoint && !isPoly, output);
            return;
        }

        // 3. Nested GeoJSON geometry object (geometry.parts / geometry.coordinates / geometry.geometries)
        if (feat.TryGetProperty("geometry", out JsonElement geomObj) && geomObj.ValueKind == JsonValueKind.Object)
        {
            ExtractFeatureCoordinateRings(geomObj, output, isPoly, isMultiPoint, depth + 1);
            return;
        }

        // 4. GeoJSON GeometryCollection (geometries array)
        if (feat.TryGetProperty("geometries", out JsonElement geoms) && geoms.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement subGeom in geoms.EnumerateArray())
            {
                ExtractFeatureCoordinateRings(subGeom, output, isPoly, isMultiPoint, depth + 1);
            }
        }
    }

    private static void ExtractFromPartsArray(
        JsonElement parts,
        bool isPoly,
        bool isMultiPoint,
        List<(List<(double X, double Y)> Points, bool IsClosed)> output)
    {
        foreach (JsonElement part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("coordinates", out JsonElement coords))
            {
                continue;
            }

            bool isClosed = isPoly || (part.TryGetProperty("isClosed", out JsonElement cl) && cl.ValueKind == JsonValueKind.True);
            ExtractFromCoordinatesElement(coords, isClosed, isMultiPoint && !isClosed, output);
        }
    }

    private static void ExtractFromCoordinatesElement(
        JsonElement coords,
        bool isClosed,
        bool splitPointsAsSingletons,
        List<(List<(double X, double Y)> Points, bool IsClosed)> output)
    {
        var sequences = new List<List<(double X, double Y)>>();
        CollectCoordinateSequences(coords, sequences);
        foreach (var seq in sequences)
        {
            if (seq.Count == 0)
            {
                continue;
            }

            if (splitPointsAsSingletons && seq.Count > 1)
            {
                foreach (var pt in seq)
                {
                    output.Add(([pt], false));
                }
            }
            else
            {
                output.Add((seq, isClosed));
            }
        }
    }

    private static void CollectCoordinateSequences(
        JsonElement coords,
        List<List<(double X, double Y)>> sequences,
        int depth = 0)
    {
        if (depth > 8)
        {
            return;
        }

        // Single point: [x, y(, z, m)] or { x, y(, z, m) }
        if (TryReadPointXY(coords, out double px, out double py))
        {
            sequences.Add([(px, py)]);
            return;
        }

        if (coords.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        List<(double X, double Y)>? currentSeq = null;
        foreach (JsonElement item in coords.EnumerateArray())
        {
            if (TryReadPointXY(item, out double x, out double y))
            {
                currentSeq ??= new List<(double X, double Y)>();
                currentSeq.Add((x, y));
            }
            else if (item.ValueKind == JsonValueKind.Array &&
                     item.GetArrayLength() > 0 &&
                     item[0].ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            {
                if (currentSeq is { Count: > 0 })
                {
                    sequences.Add(currentSeq);
                    currentSeq = null;
                }

                CollectCoordinateSequences(item, sequences, depth + 1);
            }
        }

        if (currentSeq is { Count: > 0 })
        {
            sequences.Add(currentSeq);
        }
    }

    private static async Task<List<VectorOverlayRenderer.OverlayRing>> ProjectRingsToWgs84Async(
        IPluginContext context,
        List<(List<(double X, double Y)> Points, bool IsClosed)> rawRings,
        string? sourceCrs,
        CancellationToken cancellationToken)
    {
        bool allLookDegrees = rawRings.All(r => r.Points.All(p => p.X >= -180.0 && p.X <= 180.0 && p.Y >= -90.0 && p.Y <= 90.0));
        if ((IsGeographicWgs84Like(sourceCrs) || string.IsNullOrWhiteSpace(sourceCrs)) && allLookDegrees)
        {
            return rawRings
                .Select(r => new VectorOverlayRenderer.OverlayRing(r.Points.Select(p => (p.X, p.Y)).ToList(), r.IsClosed))
                .ToList();
        }

        if (string.IsNullOrWhiteSpace(sourceCrs))
        {
            return [];
        }

        // Flatten points for single batch projection
        var flat = new List<double[]>();
        foreach (var r in rawRings)
        {
            foreach (var p in r.Points)
            {
                flat.Add([p.X, p.Y]);
            }
        }

        if (flat.Count == 0)
        {
            return [];
        }

        // 1. Try pure-C# ProjectionFallback first when known, or try host transformBatch first and fall back
        (double Lon, double Lat)[]? projected = null;

        try
        {
            JsonElement transformed = await InvokeWithArrayOrStringFallbackAsync(
                context,
                "geometry.transformBatch",
                new Dictionary<string, object?> { ["source"] = sourceCrs, ["target"] = "EPSG:4326", ["points"] = flat.ToArray() },
                new Dictionary<string, object?> { ["source"] = sourceCrs, ["target"] = "EPSG:4326", ["points"] = JsonSerializer.Serialize(flat) },
                cancellationToken).ConfigureAwait(false);

            projected = TryExtractOrderedTransformedPoints(transformed, flat.Count);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            projected = null;
        }

        if (projected is null)
        {
            var mathOut = new (double Lon, double Lat)[flat.Count];
            bool allOk = true;
            for (int i = 0; i < flat.Count; i++)
            {
                if (!ProjectionFallback.TryInverseProjectPoint(sourceCrs, flat[i][0], flat[i][1], out double lon, out double lat) ||
                    lon < -180.0 || lon > 180.0 || lat < -90.0 || lat > 90.0)
                {
                    allOk = false;
                    break;
                }

                mathOut[i] = (lon, lat);
            }

            if (allOk)
            {
                projected = mathOut;
            }
        }

        if (projected is null)
        {
            return [];
        }

        var result = new List<VectorOverlayRenderer.OverlayRing>(rawRings.Count);
        int cursor = 0;
        foreach (var r in rawRings)
        {
            var pts = new List<(double Lon, double Lat)>(r.Points.Count);
            for (int i = 0; i < r.Points.Count; i++)
            {
                pts.Add(projected[cursor++]);
            }

            result.Add(new VectorOverlayRenderer.OverlayRing(pts, r.IsClosed));
        }

        return result;
    }

    internal static (double Lon, double Lat)[]? TryExtractOrderedTransformedPoints(JsonElement response, int expectedCount)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("records", out JsonElement recEl))
        {
            return null;
        }

        JsonDocument? parsedDoc = null;
        try
        {
            JsonElement arr = recEl;
            if (recEl.ValueKind == JsonValueKind.String)
            {
                string? raw = recEl.GetString();
                if (string.IsNullOrWhiteSpace(raw)) return null;
                parsedDoc = JsonDocument.Parse(raw);
                arr = parsedDoc.RootElement;
            }

            if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() != expectedCount)
            {
                return null;
            }

            var outPts = new (double Lon, double Lat)[expectedCount];
            int idx = 0;
            foreach (JsonElement el in arr.EnumerateArray())
            {
                if (!TryReadPointXY(el, out double x, out double y) || x < -180.0 || x > 180.0 || y < -90.0 || y > 90.0)
                {
                    return null;
                }

                outPts[idx++] = (x, y);
            }

            return outPts;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            parsedDoc?.Dispose();
        }
    }

    [GeneratedRegex(@"\b(19|20)\d{2}-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"(?:CGCS|EPSG|CHINA|D_CHINA|NAD|WGS|ITRF|GDA|JGD|EGM)[\s_:\-]*\d{2,5}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CrsYearNoiseRegex();

    [GeneratedRegex(@"(?<!\d)(19[89]\d|20\d{2})(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneYearRegex();

    internal static bool IsValidLayerSchemaResponse(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || HasSchemaErrorIndicator(schema))
        {
            return false;
        }

        string[] nameKeys = ["table_name", "display_name", "name", "layer_name"];
        foreach (string key in nameKeys)
        {
            if (!string.IsNullOrWhiteSpace(ReadOptionalString(schema, key)))
            {
                return true;
            }
        }

        if (TryReadNonNegativeLong(schema, "row_count", out _))
        {
            return true;
        }

        if (schema.TryGetProperty("fields", out JsonElement fieldsEl))
        {
            if (fieldsEl.ValueKind == JsonValueKind.Array)
            {
                return true;
            }

            if (fieldsEl.ValueKind == JsonValueKind.String)
            {
                string? rawFields = fieldsEl.GetString();
                if (!string.IsNullOrWhiteSpace(rawFields))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(rawFields);
                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            return true;
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed fields string.
                    }
                }
            }
        }

        if (TryExtractExtent(schema, out _))
        {
            return true;
        }

        string[] metadataKeys = ["spatial_reference", "crs", "geometry_type", "geometryType", "source_path"];
        foreach (string key in metadataKeys)
        {
            if (!string.IsNullOrWhiteSpace(ReadOptionalString(schema, key)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSchemaErrorIndicator(JsonElement schema)
    {
        if (schema.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.False)
        {
            return true;
        }

        if (schema.TryGetProperty("success", out JsonElement succEl) && succEl.ValueKind == JsonValueKind.False)
        {
            return true;
        }

        string[] errorKeys = ["error", "error_message", "errorMessage"];
        foreach (string key in errorKeys)
        {
            if (!schema.TryGetProperty(key, out JsonElement errEl))
            {
                continue;
            }

            if (errEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False)
            {
                continue;
            }

            if (errEl.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(errEl.GetString()))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    internal static bool MatchesSchemaLayerName(JsonElement schema, string layerName)
    {
        if (string.IsNullOrWhiteSpace(layerName) || schema.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string target = layerName.Trim();
        string[] candidateKeys = ["table_name", "display_name", "name", "layer_name"];
        foreach (string key in candidateKeys)
        {
            string? val = ReadOptionalString(schema, key);
            if (!string.IsNullOrWhiteSpace(val) &&
                string.Equals(val.Trim(), target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static async Task<Dictionary<string, object?>?> ResolveExplicitLayerRefAsync(
        IPluginContext context,
        CancellationToken cancellationToken)
    {
        JsonElement snapshot = context.Snapshot;
        string? layerPath = ReadOptionalString(snapshot, "layer.path");
        if (string.IsNullOrWhiteSpace(layerPath))
        {
            return null;
        }

        int? explicitTid = ReadOptionalInt(snapshot, "layer.tableId") ?? ReadOptionalInt(snapshot, "layer.table_id");
        if (explicitTid.HasValue)
        {
            return new Dictionary<string, object?> { ["path"] = layerPath, ["tableId"] = explicitTid.Value };
        }

        string layerName = ReadOptionalString(snapshot, "layer.name") ?? string.Empty;
        long expectedCount = ReadOptionalLong(snapshot, "layer.count");
        string cacheKey = $"{layerPath}|{layerName}|{expectedCount}";
        if (TableIdCache.TryGetValue(cacheKey, out int cachedTid))
        {
            return new Dictionary<string, object?> { ["path"] = layerPath, ["tableId"] = cachedTid };
        }

        // Always probe 0..MaxProbeTableId (inclusive) via layer.schema without early exit on misses,
        // because FileGDB user tables can have arbitrary gaps from deleted feature classes.
        bool seenAnyValid = false;
        int validTableCount = 0;
        int? firstValidTid = null;
        int? exactNameMatch = null;
        int? countOnlyMatch = null;

        for (int tid = 0; tid <= MaxProbeTableId; tid++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                JsonElement schema = await context.InvokeAsync(
                    "layer.schema",
                    JsonSerializer.SerializeToElement(new { layer = new { path = layerPath, tableId = tid } }),
                    cancellationToken).ConfigureAwait(false);

                if (!IsValidLayerSchemaResponse(schema))
                {
                    continue;
                }

                seenAnyValid = true;
                validTableCount++;
                firstValidTid ??= tid;

                if (MatchesSchemaLayerName(schema, layerName))
                {
                    exactNameMatch = tid;
                    break;
                }

                long rowCount = ReadOptionalLong(schema, "row_count");
                if (expectedCount > 0 && rowCount == expectedCount && !countOnlyMatch.HasValue)
                {
                    countOnlyMatch = tid;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Never break early on misses; continue scanning 0..MaxProbeTableId unless exact layer name matched.
            }
        }

        int matchedTid;
        if (exactNameMatch.HasValue)
        {
            matchedTid = exactNameMatch.Value;
        }
        else if (countOnlyMatch.HasValue)
        {
            matchedTid = countOnlyMatch.Value;
        }
        else if (validTableCount == 1 && firstValidTid.HasValue)
        {
            matchedTid = firstValidTid.Value;
        }
        else if (firstValidTid.HasValue)
        {
            matchedTid = firstValidTid.Value;
        }
        else
        {
            matchedTid = 0;
        }

        if (seenAnyValid)
        {
            TableIdCache[cacheKey] = matchedTid;
        }

        return new Dictionary<string, object?> { ["path"] = layerPath, ["tableId"] = matchedTid };
    }

    internal static void ClearTableIdCache() => TableIdCache.Clear();

    public static Task<RoiResolutionResult> ResolveFromHostAsync(
        IPluginContext context,
        RoiMode mode,
        string? manualInput,
        double bufferPercent,
        CancellationToken cancellationToken) =>
        ResolveFromHostAsync(context, mode, manualInput, bufferPercent, TryReadShapefileHeaderBboxAsync, cancellationToken);

    internal static async Task<RoiResolutionResult> ResolveFromHostAsync(
        IPluginContext context,
        RoiMode mode,
        string? manualInput,
        double bufferPercent,
        Func<string, CancellationToken, Task<ShapefileHeaderReadResult>> shapefileReaderAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(shapefileReaderAsync);

        if (mode == RoiMode.ManualBox)
        {
            var manual = ParseManualBbox(manualInput);
            if (!manual.Success)
            {
                return manual;
            }

            return manual with { Bbox = bufferPercent > 0 ? manual.Bbox.ExpandByPercent(bufferPercent) : manual.Bbox };
        }

        JsonElement snapshot = context.Snapshot;

        if (mode == RoiMode.CurrentViewport)
        {
            return await ResolveViewportAsync(context, bufferPercent, cancellationToken).ConfigureAwait(false);
        }

        if (mode == RoiMode.SelectedFeatures)
        {
            return await ResolveSelectedFeaturesAsync(context, snapshot, bufferPercent, cancellationToken).ConfigureAwait(false);
        }

        return await ResolveCurrentLayerAsync(context, snapshot, bufferPercent, shapefileReaderAsync, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RoiResolutionResult> ResolveSelectedFeaturesAsync(
        IPluginContext context,
        JsonElement snapshot,
        double bufferPercent,
        CancellationToken cancellationToken)
    {
        List<long> ids = ExtractSelectionIds(snapshot);
        if (ids.Count == 0)
        {
            return new RoiResolutionResult(
                false,
                default,
                "选中要素",
                "当前无选中要素；请先在地图中选择要素，或切换为「当前图层范围」/「手动经纬度框」。");
        }

        if (ids.Count > MaxSelectionGeometryIds)
        {
            ids = ids.Take(MaxSelectionGeometryIds).ToList();
        }

        JsonElement geomResp;
        try
        {
            geomResp = await InvokeWithArrayOrStringFallbackAsync(
                context,
                "geometry.source",
                new Dictionary<string, object?> { ["ids"] = ids },
                new Dictionary<string, object?> { ["ids"] = JsonSerializer.Serialize(ids) },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new RoiResolutionResult(false, default, "选中要素", $"读取选中要素源几何失败：{ex.Message}");
        }

        string? crs = ReadOptionalString(geomResp, "crs") ?? ReadOptionalString(geomResp, "spatial_reference");
        if (!TryExtractFeaturesEnvelope(geomResp, out var rawExtent, out int vertexCount))
        {
            return new RoiResolutionResult(false, default, "选中要素", "选中要素未返回可解析的几何坐标。");
        }

        string layerName = ReadOptionalString(snapshot, "layer.name") ?? "当前图层";
        string label = $"选中要素 ({ids.Count} 个，{vertexCount} 顶点，{layerName})";
        return await NormalizeExtentToWgs84Async(context, rawExtent, crs, label, bufferPercent, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RoiResolutionResult> ResolveCurrentLayerAsync(
        IPluginContext context,
        JsonElement snapshot,
        double bufferPercent,
        Func<string, CancellationToken, Task<ShapefileHeaderReadResult>> shapefileReaderAsync,
        CancellationToken cancellationToken)
    {
        string? layerName = ReadOptionalString(snapshot, "layer.name");
        string? layerPath = ReadOptionalString(snapshot, "layer.path");

        (double MinX, double MinY, double MaxX, double MaxY)? rawExtent = null;
        string? crs = null;
        string sourceDesc = string.IsNullOrWhiteSpace(layerName) ? "当前图层" : $"当前图层 ({layerName})";

        try
        {
            JsonElement schema;
            try
            {
                schema = await context.InvokeAsync(
                    "layer.schema",
                    JsonSerializer.SerializeToElement(new { }),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch when (!string.IsNullOrWhiteSpace(layerPath))
            {
                Dictionary<string, object?>? layerRef = await ResolveExplicitLayerRefAsync(context, cancellationToken).ConfigureAwait(false);
                if (layerRef is null)
                {
                    throw new InvalidOperationException("无法解析显式图层引用。");
                }

                schema = await context.InvokeAsync(
                    "layer.schema",
                    JsonSerializer.SerializeToElement(new { layer = layerRef }),
                    cancellationToken).ConfigureAwait(false);
            }

            crs = ReadOptionalString(schema, "spatial_reference") ?? ReadOptionalString(schema, "crs");
            layerPath ??= ReadOptionalString(schema, "source_path");
            if (TryExtractExtent(schema, out var parsedExtent))
            {
                rawExtent = parsedExtent;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Fall through to async .shp header fallback when layer.schema is unavailable.
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (rawExtent is null && !string.IsNullOrWhiteSpace(layerPath))
        {
            ShapefileHeaderReadResult shpResult = await shapefileReaderAsync(layerPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (shpResult.Success)
            {
                rawExtent = shpResult.Extent;
                if (string.IsNullOrWhiteSpace(crs))
                {
                    crs = shpResult.PrjWkt;
                }

                sourceDesc += " [.shp 头直读]";
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (rawExtent is null)
        {
            return new RoiResolutionResult(
                false,
                default,
                sourceDesc,
                "未能获取当前图层空间范围；请先加载并勾选显示矢量图层，或切换为「手动经纬度框」。");
        }

        RoiResolutionResult normalized = await NormalizeExtentToWgs84Async(context, rawExtent.Value, crs, sourceDesc, bufferPercent, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return normalized;
    }

    public static async Task<RoiResolutionResult> NormalizeExtentToWgs84Async(
        IPluginContext? context,
        (double MinX, double MinY, double MaxX, double MaxY) rawExtent,
        string? sourceCrs,
        string sourceDescription,
        double bufferPercent,
        CancellationToken cancellationToken)
    {
        (double minX, double minY, double maxX, double maxY) = rawExtent;

        bool looksLikeDegrees =
            minX >= -180.0 && maxX <= 180.0 &&
            minY >= -90.0 && maxY <= 90.0;

        if (IsGeographicWgs84Like(sourceCrs) && looksLikeDegrees)
        {
            var geoRes = ValidateWgs84Coordinates(minX, minY, maxX, maxY, sourceDescription);
            return geoRes.Success
                ? geoRes with { Bbox = geoRes.Bbox.ExpandByPercent(bufferPercent) }
                : geoRes;
        }

        if (string.IsNullOrWhiteSpace(sourceCrs))
        {
            if (looksLikeDegrees)
            {
                var inferred = ValidateWgs84Coordinates(minX, minY, maxX, maxY, $"{sourceDescription}（未声明 CRS，按 WGS84 推断）");
                return inferred.Success
                    ? inferred with { Bbox = inferred.Bbox.ExpandByPercent(bufferPercent) }
                    : inferred;
            }

            return new RoiResolutionResult(
                false,
                default,
                sourceDescription,
                "当前图层缺少空间参考（CRS）且坐标超出经纬度范围，请先指定投影或改用手动经纬度框。");
        }

        // Expand degenerate projected point/line slightly before reprojection so transformBatch produces a box.
        if (Math.Abs(maxX - minX) < 1e-6)
        {
            minX -= 250.0;
            maxX += 250.0;
        }

        if (Math.Abs(maxY - minY) < 1e-6)
        {
            minY -= 250.0;
            maxY += 250.0;
        }

        double midX = (minX + maxX) * 0.5;
        double midY = (minY + maxY) * 0.5;
        double[][] samplePoints =
        [
            [minX, minY],
            [minX, maxY],
            [maxX, maxY],
            [maxX, minY],
            [midX, minY],
            [midX, maxY],
            [minX, midY],
            [maxX, midY],
        ];

        string? hostError = null;
        if (context != null)
        {
            string[] candidateSources =
                ProjectionFallback.TryExtractProjectedEpsgCode(sourceCrs, out string epsgCode) &&
                !epsgCode.Equals(sourceCrs.Trim(), StringComparison.OrdinalIgnoreCase)
                    ? [sourceCrs, epsgCode]
                    : [sourceCrs];

            foreach (string candidateSource in candidateSources)
            {
                try
                {
                    JsonElement transformed = await InvokeWithArrayOrStringFallbackAsync(
                        context,
                        "geometry.transformBatch",
                        new Dictionary<string, object?>
                        {
                            ["source"] = candidateSource,
                            ["target"] = "EPSG:4326",
                            ["points"] = samplePoints,
                        },
                        new Dictionary<string, object?>
                        {
                            ["source"] = candidateSource,
                            ["target"] = "EPSG:4326",
                            ["points"] = JsonSerializer.Serialize(samplePoints),
                        },
                        cancellationToken).ConfigureAwait(false);

                    if (TryExtractTransformedEnvelope(transformed, out var wgsExtent))
                    {
                        var res = ValidateWgs84Coordinates(
                            wgsExtent.MinX,
                            wgsExtent.MinY,
                            wgsExtent.MaxX,
                            wgsExtent.MaxY,
                            $"{sourceDescription}（已投影转 WGS84）");
                        return res.Success
                            ? res with { Bbox = res.Bbox.ExpandByPercent(bufferPercent) }
                            : res;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    hostError = ex.Message;
                }
            }
        }

        if (ProjectionFallback.TryTransformExtentToWgs84(
                sourceCrs,
                samplePoints,
                out var fallbackExtent,
                out string methodLabel))
        {
            var fallbackRes = ValidateWgs84Coordinates(
                fallbackExtent.MinLon,
                fallbackExtent.MinLat,
                fallbackExtent.MaxLon,
                fallbackExtent.MaxLat,
                $"{sourceDescription}（{methodLabel}）");
            return fallbackRes.Success
                ? fallbackRes with { Bbox = fallbackRes.Bbox.ExpandByPercent(bufferPercent) }
                : fallbackRes;
        }

        if (IsWebMercator(sourceCrs))
        {
            return ConvertWebMercatorExtent(minX, minY, maxX, maxY, $"{sourceDescription}（EPSG:3857 数学转换）", bufferPercent);
        }

        return new RoiResolutionResult(
            false,
            default,
            sourceDescription,
            !string.IsNullOrWhiteSpace(hostError)
                ? $"宿主坐标系转换失败（{hostError}），且内置数学兜底暂不支持该投影；请改用手动 WGS84 范围。"
                : "投影坐标转换需要宿主 geometry.transformBatch 或内置投影反算支持。");
    }

    public static (double X, double Y) LonLatToWebMercator(double lon, double lat)
    {
        double clampedLon = Math.Clamp(lon, -180.0, 180.0);
        double clampedLat = Math.Clamp(lat, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude);
        double x = clampedLon * Math.PI / 180.0 * EarthRadiusMeters;
        double latRad = clampedLat * Math.PI / 180.0;
        double y = Math.Log(Math.Tan(Math.PI / 4.0 + latRad / 2.0)) * EarthRadiusMeters;
        return (x, y);
    }

    public static (double Lon, double Lat) WebMercatorToLonLat(double x, double y)
    {
        double lon = (x / EarthRadiusMeters) * (180.0 / Math.PI);
        double lat = (2.0 * Math.Atan(Math.Exp(y / EarthRadiusMeters)) - Math.PI / 2.0) * (180.0 / Math.PI);
        return (lon, lat);
    }

    public static bool IsGeographicWgs84Like(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return false;
        }

        string s = crs.Trim();
        if (s.Equals("EPSG:4326", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("EPSG:4490", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("CRS:84", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (s.Contains("PROJCS[", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("PROJCRS[", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return s.Contains("GEOGCS[", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("GEOGCRS[", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWebMercator(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return false;
        }

        return crs.Contains("3857", StringComparison.OrdinalIgnoreCase) ||
               crs.Contains("Pseudo-Mercator", StringComparison.OrdinalIgnoreCase) ||
               crs.Contains("Auxiliary_Sphere", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryExtractExtent(JsonElement response, out (double MinX, double MinY, double MaxX, double MaxY) extent)
    {
        extent = default;
        if (response.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!response.TryGetProperty("extent", out JsonElement extElem) &&
            !response.TryGetProperty("bbox", out extElem))
        {
            return false;
        }

        if (extElem.ValueKind == JsonValueKind.String)
        {
            string? text = extElem.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                return TryReadExtentElement(doc.RootElement, out extent);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return TryReadExtentElement(extElem, out extent);
    }

    public static bool TryExtractFeaturesEnvelope(
        JsonElement response,
        out (double MinX, double MinY, double MaxX, double MaxY) extent,
        out int vertexCount)
    {
        extent = default;
        vertexCount = 0;
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("features", out JsonElement featElem))
        {
            return false;
        }

        JsonElement arrayElem = featElem;
        JsonDocument? parsedDoc = null;
        try
        {
            if (featElem.ValueKind == JsonValueKind.String)
            {
                string? raw = featElem.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return false;
                }

                parsedDoc = JsonDocument.Parse(raw);
                arrayElem = parsedDoc.RootElement;
            }

            if (arrayElem.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            double minX = double.PositiveInfinity;
            double minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity;
            double maxY = double.NegativeInfinity;

            var featureRings = new List<(List<(double X, double Y)> Points, bool IsClosed)>();
            foreach (JsonElement feat in arrayElem.EnumerateArray())
            {
                featureRings.Clear();
                ExtractFeatureCoordinateRings(feat, featureRings);

                foreach (var (pts, _) in featureRings)
                {
                    foreach (var (x, y) in pts)
                    {
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                        vertexCount++;
                    }
                }
            }

            if (vertexCount == 0 || !double.IsFinite(minX))
            {
                return false;
            }

            extent = (minX, minY, maxX, maxY);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            parsedDoc?.Dispose();
        }
    }

    public static bool TryExtractTransformedEnvelope(
        JsonElement response,
        out (double MinX, double MinY, double MaxX, double MaxY) extent)
    {
        extent = default;
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("records", out JsonElement recElem))
        {
            return false;
        }

        JsonElement arrayElem = recElem;
        JsonDocument? parsedDoc = null;
        try
        {
            if (recElem.ValueKind == JsonValueKind.String)
            {
                string? raw = recElem.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return false;
                }

                parsedDoc = JsonDocument.Parse(raw);
                arrayElem = parsedDoc.RootElement;
            }

            if (arrayElem.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            double minX = double.PositiveInfinity;
            double minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity;
            double maxY = double.NegativeInfinity;
            int count = 0;

            foreach (JsonElement item in arrayElem.EnumerateArray())
            {
                if (TryReadPointXY(item, out double x, out double y))
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                    count++;
                }
            }

            if (count == 0 || !double.IsFinite(minX))
            {
                return false;
            }

            extent = (minX, minY, maxX, maxY);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            parsedDoc?.Dispose();
        }
    }

    private static RoiResolutionResult ConvertWebMercatorExtent(
        double minX,
        double minY,
        double maxX,
        double maxY,
        string description,
        double bufferPercent)
    {
        (double minLon, double minLat) = WebMercatorToLonLat(minX, minY);
        (double maxLon, double maxLat) = WebMercatorToLonLat(maxX, maxY);
        var res = ValidateWgs84Coordinates(minLon, minLat, maxLon, maxLat, description);
        return res.Success
            ? res with { Bbox = res.Bbox.ExpandByPercent(bufferPercent) }
            : res;
    }

    private static async Task<JsonElement> InvokeWithArrayOrStringFallbackAsync(
        IPluginContext context,
        string command,
        Dictionary<string, object?> arrayPayload,
        Dictionary<string, object?> stringPayload,
        CancellationToken cancellationToken)
    {
        try
        {
            return await context.InvokeAsync(
                command,
                JsonSerializer.SerializeToElement(arrayPayload),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            bool isGeometrySource = command.StartsWith("geometry.source", StringComparison.Ordinal);
            Dictionary<string, object?>? layerRef = null;

            if (isGeometrySource)
            {
                layerRef = await ResolveExplicitLayerRefAsync(context, cancellationToken).ConfigureAwait(false);
                if (layerRef is not null)
                {
                    try
                    {
                        var withLayer = new Dictionary<string, object?>(arrayPayload, StringComparer.Ordinal)
                        {
                            ["layer"] = layerRef,
                        };
                        return await context.InvokeAsync(
                            command,
                            JsonSerializer.SerializeToElement(withLayer),
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Fall through to stringified payload fallback.
                    }
                }
            }

            try
            {
                return await context.InvokeAsync(
                    command,
                    JsonSerializer.SerializeToElement(stringPayload),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch when (isGeometrySource && layerRef is not null)
            {
                var stringWithLayer = new Dictionary<string, object?>(stringPayload, StringComparer.Ordinal)
                {
                    ["layer"] = layerRef,
                };
                return await context.InvokeAsync(
                    command,
                    JsonSerializer.SerializeToElement(stringWithLayer),
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static List<long> ExtractSelectionIds(JsonElement snapshot)
    {
        var result = new List<long>();
        if (snapshot.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        if (snapshot.TryGetProperty("selection.ids", out JsonElement idsElem) && idsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement el in idsElem.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long id))
                {
                    result.Add(id);
                }
                else if (el.ValueKind == JsonValueKind.String &&
                         long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                {
                    result.Add(parsed);
                }
            }
        }

        if (result.Count == 0 &&
            snapshot.TryGetProperty("selection.features", out JsonElement feats) &&
            feats.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement f in feats.EnumerateArray())
            {
                if (f.ValueKind == JsonValueKind.Object &&
                    f.TryGetProperty("id", out JsonElement idEl) &&
                    idEl.ValueKind == JsonValueKind.Number &&
                    idEl.TryGetInt64(out long fid))
                {
                    result.Add(fid);
                }
            }
        }

        return result;
    }

    internal static bool TryReadExtentElement(JsonElement el, out (double MinX, double MinY, double MaxX, double MaxY) extent)
    {
        extent = default;
        if (el.ValueKind == JsonValueKind.Array)
        {
            int len = el.GetArrayLength();
            if (len == 6)
            {
                // RFC-7946 3D bbox: [minX, minY, minZ, maxX, maxY, maxZ]
                if (TryGetFiniteDouble(el[0], out double x0) &&
                    TryGetFiniteDouble(el[1], out double y0) &&
                    TryGetFiniteDouble(el[3], out double x1) &&
                    TryGetFiniteDouble(el[4], out double y1))
                {
                    extent = (Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1));
                    return true;
                }
            }
            else if (len == 4)
            {
                if (TryGetFiniteDouble(el[0], out double x0) &&
                    TryGetFiniteDouble(el[1], out double y0) &&
                    TryGetFiniteDouble(el[2], out double x1) &&
                    TryGetFiniteDouble(el[3], out double y1))
                {
                    extent = (Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1));
                    return true;
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            if (TryReadPropDouble(el, ["minX", "MinX", "xmin", "XMin", "min_x"], out double x0) &&
                TryReadPropDouble(el, ["minY", "MinY", "ymin", "YMin", "min_y"], out double y0) &&
                TryReadPropDouble(el, ["maxX", "MaxX", "xmax", "XMax", "max_x"], out double x1) &&
                TryReadPropDouble(el, ["maxY", "MaxY", "ymax", "YMax", "max_y"], out double y1))
            {
                extent = (Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1));
                return true;
            }
        }

        return false;
    }

    internal static bool TryReadPointXY(JsonElement pt, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (pt.ValueKind == JsonValueKind.Object)
        {
            return TryReadPropDouble(pt, ["x", "X", "lon", "Lon", "LON", "longitude", "Longitude"], out x) &&
                   TryReadPropDouble(pt, ["y", "Y", "lat", "Lat", "LAT", "latitude", "Latitude"], out y);
        }

        if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
        {
            return TryGetFiniteDouble(pt[0], out x) && TryGetFiniteDouble(pt[1], out y);
        }

        return false;
    }

    private static bool TryReadPropDouble(JsonElement obj, ReadOnlySpan<string> names, out double value)
    {
        foreach (string name in names)
        {
            if (obj.TryGetProperty(name, out JsonElement prop) && TryGetFiniteDouble(prop, out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryGetFiniteDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value) && double.IsFinite(value))
        {
            return true;
        }

        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static string? ReadOptionalString(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(prop, out JsonElement val) &&
            val.ValueKind == JsonValueKind.String)
        {
            string? s = val.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        return null;
    }

    private static int? ReadOptionalInt(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out JsonElement val))
        {
            return null;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int n))
        {
            return n;
        }

        if (val.ValueKind == JsonValueKind.String &&
            int.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool TryReadNonNegativeLong(JsonElement obj, string prop, out long value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out JsonElement val))
        {
            return false;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out long n) && n >= 0)
        {
            value = n;
            return true;
        }

        if (val.ValueKind == JsonValueKind.String &&
            long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) &&
            parsed >= 0)
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static long ReadOptionalLong(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out JsonElement val))
        {
            return 0;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out long n))
        {
            return n;
        }

        if (val.ValueKind == JsonValueKind.String &&
            long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            return parsed;
        }

        return 0;
    }
}
