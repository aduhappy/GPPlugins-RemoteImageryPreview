using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using GeoPreviewer.Contracts.Rendering;
using GeoPreviewer.PluginContracts;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Services;

/// <summary>
/// Live custom basemap renderer using GeoPreviewer 5.0.0 (API 1.1) <see cref="IMapExtensions.RegisterBasemap"/>.
/// Draws streaming Web Mercator tiles (Esri Wayback, Copernicus EOX, Planetary Computer multi-scene mosaics,
/// or authenticated Copernicus CDSE POST tiles) and static single-scene snapshots directly underneath vector layers:
/// - EPSG:4326 and EPSG:3857 frames draw axis-aligned tiles/snapshots directly;
/// - Custom projected frames (Albers / Lambert Conformal Conic / UTM / Gauss-Kruger) synthesize a seamless
///   inverse-projected resampled bitmap on a background thread via <see cref="ProjectedBasemapResampler"/>
///   (zero wedge cracks, zero UI blocking, smooth pan/zoom without white flash).
/// </summary>
public sealed class MainMapBasemapOverlay : IDisposable
{
    private const double HalfWorldMeters = Math.PI * 6378137.0;
    private const int TilePx = ProjectedBasemapResampler.TilePx;
    private const int MaxLiveTilesPerFrame = 42;
    private const int MaxCachedTiles = 160;
    private const int MaxFailedTiles = 256;
    private const int MaxConcurrentFetches = 6;
    private const int MaxWarpEdgePx = 1280;
    private static readonly TimeSpan DefaultFailedTileCooldown = TimeSpan.FromSeconds(7);
    internal const int DefaultConsecutiveFailureThreshold = 3;
    internal static readonly TimeSpan DefaultDiagnosticThrottleWindow = TimeSpan.FromSeconds(10);

    private readonly record struct TileKey(string StreamKey, int Z, int X, int Y);
    private readonly record struct InFlightKey(TileKey Tile, long StreamGeneration);

    private sealed class CachedTile
    {
        public DecodedRgbImage? Rgb { get; init; }
        public Bitmap? Bitmap;
        public long LastUsedTicks;
    }

    private readonly record struct WarpRequestKey(
        string Crs,
        double MinX,
        double MinY,
        double MaxX,
        double MaxY,
        int OutWidth,
        int OutHeight,
        string ContentKey,
        long SourceVersion)
    {
        public bool SameViewportAndContent(WarpRequestKey other) =>
            OutWidth == other.OutWidth &&
            OutHeight == other.OutHeight &&
            string.Equals(Crs, other.Crs, StringComparison.Ordinal) &&
            string.Equals(ContentKey, other.ContentKey, StringComparison.Ordinal) &&
            Math.Abs(MinX - other.MinX) <= 1e-6 &&
            Math.Abs(MinY - other.MinY) <= 1e-6 &&
            Math.Abs(MaxX - other.MaxX) <= 1e-6 &&
            Math.Abs(MaxY - other.MaxY) <= 1e-6;
    }

    private sealed record WarpedOverlayState(
        SpatialEnvelope Extent,
        string Crs,
        string ContentKey,
        long SourceVersion,
        int OutWidth,
        int OutHeight,
        int CoveredPixels);

    private readonly record struct PlanCacheKey(
        string Crs,
        double MinX,
        double MinY,
        double MaxX,
        double MaxY,
        int WidthRounded,
        int HeightRounded,
        int MinZoom,
        int MaxZoom);

    private readonly IMapExtensions? _mapExt;
    private readonly ImageryService _service;
    private readonly Action<Action>? _uiDispatcherOverride;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _failedTileCooldown;
    private readonly int _consecutiveFailureThreshold;
    private readonly TimeSpan _diagnosticThrottleWindow;
    private readonly CancellationTokenSource _lifetimeCts;
    private readonly CancellationSlot _warpSlot;
    private readonly SemaphoreSlim _fetchGate = new(MaxConcurrentFetches, MaxConcurrentFetches);
    private readonly ConcurrentDictionary<TileKey, CachedTile> _tileCache = new();
    private readonly ConcurrentDictionary<TileKey, long> _failedTiles = new();
    private readonly ConcurrentDictionary<InFlightKey, byte> _inFlight = new();
    private readonly object _stateLock = new();
    private readonly object _bitmapLock = new();
    private readonly object _warpSync = new();

    private IDisposable? _registration;
    private bool _enabled;
    private double _opacity = 1.0;

    private StreamingTileSource? _streamingSource;
    private long _streamGeneration;
    private long _diagnosticSequence;
    private string? _knownCrsWkt;
    private string? _diagStreamKey;
    private int _consecutiveFailures;
    private bool _activeDiagShown;
    private bool _diagEmittedInCurrentGen;
    private StreamingDiagnosticNotification? _activeDiagnostic;
    private StreamingTileFailureCategory _lastDiagCategory;
    private long _lastDiagSentUtcTicks;

    public event Action<StreamingDiagnosticNotification>? StreamingDiagnosticChanged;

    private long _tileCacheVersion;
    private long _snapshotRevision;
    private Bitmap? _snapshotBitmap;
    private DecodedRgbImage? _snapshotRgb;
    private GeoBoundingBox? _snapshotWgsBbox;
    private string? _snapshotCrs;
    private SpatialEnvelope? _snapshotProjectedExtent;
    private string? _snapshotProjectedCrs;

    private WriteableBitmap? _warpedBitmap;
    private WarpedOverlayState? _warpedState;
    private WarpRequestKey? _lastCompletedWarpKey;
    private WarpRequestKey? _inFlightWarpKey;
    private bool _warpInFlight;
    private bool _pendingWarpRefresh;
    private long _latestWarpJobId;

    private PlanCacheKey? _lastPlanKey;
    private ProjectedTilePlan? _lastPlan;

    private int _disposed;

    public bool IsSupportedByHost => _mapExt is not null;

    internal bool IsEnabled
    {
        get
        {
            lock (_stateLock)
            {
                return _enabled;
            }
        }
    }

    internal bool IsRegistered
    {
        get
        {
            lock (_stateLock)
            {
                return _registration is not null;
            }
        }
    }

    internal bool HasRenderableContent
    {
        get
        {
            lock (_stateLock)
            {
                return HasRenderableContentLocked();
            }
        }
    }

    internal string? CurrentWarpedContentKey
    {
        get
        {
            lock (_bitmapLock)
            {
                return _warpedState?.ContentKey;
            }
        }
    }

    internal string? CurrentStreamKey
    {
        get
        {
            lock (_stateLock)
            {
                return _streamingSource?.StreamKey;
            }
        }
    }

    internal int ConsecutiveStreamFailureCount
    {
        get
        {
            lock (_stateLock)
            {
                return _consecutiveFailures;
            }
        }
    }

    internal bool HasActiveStreamDiagnostic
    {
        get
        {
            lock (_stateLock)
            {
                return _activeDiagShown;
            }
        }
    }

    internal long CurrentStreamGeneration => Volatile.Read(ref _streamGeneration);

    public bool IsDiagnosticStillCurrent(StreamingDiagnosticNotification diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (diagnostic.Kind == StreamingDiagnosticKind.Failure)
            {
                return _enabled &&
                       _activeDiagShown &&
                       _activeDiagnostic is not null &&
                       _streamingSource is not null &&
                       string.Equals(_streamingSource.StreamKey, diagnostic.StreamKey, StringComparison.Ordinal) &&
                       _streamGeneration == diagnostic.StreamGeneration &&
                       _activeDiagnostic.Sequence == diagnostic.Sequence;
            }

            if (diagnostic.Kind == StreamingDiagnosticKind.Recovered)
            {
                return !_activeDiagShown &&
                       _streamingSource is not null &&
                       string.Equals(_streamingSource.StreamKey, diagnostic.StreamKey, StringComparison.Ordinal) &&
                       _streamGeneration == diagnostic.StreamGeneration &&
                       _diagnosticSequence == diagnostic.Sequence;
            }

            return !_activeDiagShown && _diagnosticSequence >= diagnostic.Sequence;
        }
    }

    public StreamingDiagnosticNotification? TryGetActiveStreamingDiagnostic()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                !_enabled ||
                !_activeDiagShown ||
                _activeDiagnostic is null ||
                _streamingSource is null ||
                !string.Equals(_streamingSource.StreamKey, _activeDiagnostic.StreamKey, StringComparison.Ordinal) ||
                _streamGeneration != _activeDiagnostic.StreamGeneration)
            {
                return null;
            }

            return _activeDiagnostic;
        }
    }

    internal long CurrentSnapshotRevision => Volatile.Read(ref _snapshotRevision);

    public static string FormatTileUrl(string template, int z, int x, int y)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        string zStr = z.ToString(CultureInfo.InvariantCulture);
        string xStr = x.ToString(CultureInfo.InvariantCulture);
        string yStr = y.ToString(CultureInfo.InvariantCulture);
        return template
            .Replace("{level}", zStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{z}", zStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{row}", yStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{y}", yStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{col}", xStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{x}", xStr, StringComparison.OrdinalIgnoreCase);
    }

    internal bool CanReuseWarpedStateFor(string effectiveCrs, string requiredContentKey)
    {
        lock (_bitmapLock)
        {
            return _warpedState is { } st &&
                   IsWarpedStateCompatible(st.Crs, st.ContentKey, effectiveCrs, requiredContentKey);
        }
    }

    internal void SeedWarpedStateForTest(SpatialEnvelope extent, string crs, string contentKey, long sourceVersion = 1)
    {
        lock (_bitmapLock)
        {
            _warpedState = new WarpedOverlayState(extent, crs, contentKey, sourceVersion, 800, 600, 800 * 600);
        }
    }

    internal static bool IsWarpedStateCompatible(
        string? stateCrs,
        string? stateContentKey,
        string effectiveCrs,
        string requiredContentKey) =>
        !string.IsNullOrWhiteSpace(stateCrs) &&
        !string.IsNullOrWhiteSpace(stateContentKey) &&
        string.Equals(stateCrs, effectiveCrs, StringComparison.Ordinal) &&
        string.Equals(stateContentKey, requiredContentKey, StringComparison.Ordinal);

    internal int CachedTileCount => _tileCache.Count;
    internal int FailedTileCooldownCount => _failedTiles.Count;

    internal bool HasCachedTilePixels(string streamKey, int z, int x, int y) =>
        _tileCache.TryGetValue(new TileKey(streamKey, z, x, y), out CachedTile? entry) && entry.Rgb.HasValue;

    internal void ScheduleTileFetchForTest(string streamKey, int z, int x, int y, StreamingTileSource stream) =>
        ScheduleTileFetch(new TileKey(streamKey, z, x, y), stream);

    public MainMapBasemapOverlay(IPluginContext context, ImageryService service)
        : this(context, service, uiDispatcherOverride: null, utcNowProvider: null, failedTileCooldown: null)
    {
    }

    internal MainMapBasemapOverlay(
        IPluginContext context,
        ImageryService service,
        Action<Action>? uiDispatcherOverride,
        Func<DateTimeOffset>? utcNowProvider = null,
        TimeSpan? failedTileCooldown = null,
        int? consecutiveFailureThreshold = null,
        TimeSpan? diagnosticThrottleWindow = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _uiDispatcherOverride = uiDispatcherOverride;
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _failedTileCooldown = failedTileCooldown is { Ticks: > 0 } cd ? cd : DefaultFailedTileCooldown;
        _consecutiveFailureThreshold = Math.Max(1, consecutiveFailureThreshold ?? DefaultConsecutiveFailureThreshold);
        _diagnosticThrottleWindow = diagnosticThrottleWindow is { Ticks: >= 0 } tw ? tw : DefaultDiagnosticThrottleWindow;
        _mapExt = context as IMapExtensions;
        _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(context.Stopping);
        _warpSlot = new CancellationSlot(_lifetimeCts.Token);
    }

    public void ClearFailedTiles()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        bool hadAny;
        StreamingDiagnosticNotification? clearedDiag;
        bool isEnabled;
        lock (_stateLock)
        {
            hadAny = !_failedTiles.IsEmpty;
            Interlocked.Increment(ref _streamGeneration);
            _failedTiles.Clear();
            clearedDiag = ResetStreamDiagnosticLocked(emitClearedNotification: true);
            isEnabled = _enabled;
        }

        if (clearedDiag is not null)
        {
            EmitStreamingDiagnostic(clearedDiag, expectedGeneration: null);
        }

        if (hadAny && isEnabled)
        {
            RequestMapInvalidate();
        }
    }

    public void SetKnownViewportCrs(string? crsWkt)
    {
        if (string.IsNullOrWhiteSpace(crsWkt) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_stateLock)
        {
            _knownCrsWkt = crsWkt.Trim();
        }
    }

    public void SetEnabled(bool enabled)
    {
        if (Volatile.Read(ref _disposed) != 0 || _mapExt is null)
        {
            return;
        }

        IDisposable? toDisposeReg = null;
        bool shouldClearWarped = false;
        StreamingDiagnosticNotification? clearedDiag = null;

        lock (_stateLock)
        {
            if (_enabled == enabled)
            {
                return;
            }

            _enabled = enabled;
            if (enabled)
            {
                _registration ??= _mapExt.RegisterBasemap(RenderOnMap);
            }
            else
            {
                toDisposeReg = _registration;
                _registration = null;
                shouldClearWarped = true;
                Interlocked.Increment(ref _streamGeneration);
                _failedTiles.Clear();
                clearedDiag = ResetStreamDiagnosticLocked(emitClearedNotification: true);
            }
        }

        if (clearedDiag is not null)
        {
            EmitStreamingDiagnostic(clearedDiag, expectedGeneration: null);
        }

        if (shouldClearWarped)
        {
            CancelAndResetWarpState();
        }

        toDisposeReg?.Dispose();
        RequestMapInvalidate();
    }

    private void CancelAndResetWarpState()
    {
        _warpSlot.CancelCurrent();
        Interlocked.Increment(ref _latestWarpJobId);
        lock (_warpSync)
        {
            _warpInFlight = false;
            _inFlightWarpKey = null;
            _lastCompletedWarpKey = null;
            _pendingWarpRefresh = false;
        }

        ClearWarpedBitmap();
    }

    public void SetOpacity(double opacity)
    {
        double clamped = Math.Clamp(opacity, 0.1, 1.0);
        lock (_stateLock)
        {
            if (Math.Abs(_opacity - clamped) < 1e-3)
            {
                return;
            }

            _opacity = clamped;
        }

        RequestMapInvalidate();
    }

    public void SetStreamingTileSource(StreamingTileSource? source)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        StreamingTileSource? normalized = source is { IsValid: true } ? source : null;

        bool contentChanged;
        bool isEnabled;
        bool clearSnapshot = false;
        StreamingDiagnosticNotification? clearedDiag = null;
        lock (_stateLock)
        {
            contentChanged = !AreSameStreamingSource(_streamingSource, normalized);
            _streamingSource = normalized;
            if (contentChanged)
            {
                Interlocked.Increment(ref _streamGeneration);
                _failedTiles.Clear();
                clearedDiag = ResetStreamDiagnosticLocked(emitClearedNotification: true);
                if (normalized is not null)
                {
                    _snapshotRgb = null;
                    _snapshotWgsBbox = null;
                    _snapshotCrs = null;
                    _snapshotProjectedExtent = null;
                    _snapshotProjectedCrs = null;
                    clearSnapshot = true;
                }
            }

            isEnabled = _enabled;
        }

        if (clearedDiag is not null)
        {
            EmitStreamingDiagnostic(clearedDiag, expectedGeneration: null);
        }

        if (clearSnapshot)
        {
            Bitmap? staleSnapBmp;
            lock (_bitmapLock)
            {
                staleSnapBmp = _snapshotBitmap;
                _snapshotBitmap = null;
            }

            if (staleSnapBmp is not null)
            {
                RunOnUiOrDirect(staleSnapBmp.Dispose);
            }
        }

        if (contentChanged)
        {
            CancelAndResetWarpState();
            if (isEnabled)
            {
                RequestMapInvalidate();
            }
        }
    }

    /// <summary>
    /// Synchronously clears any active streaming tile source, rendered static snapshot,
    /// and warped projected frame so subsequent map paints emit zero tile requests and
    /// fall back cleanly to the host basemap.
    /// </summary>
    public void Clear()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _snapshotRevision);

        bool hadContent;
        bool isEnabled;
        StreamingDiagnosticNotification? clearedDiag;
        lock (_stateLock)
        {
            hadContent = _streamingSource is not null ||
                         _snapshotRgb.HasValue ||
                         _snapshotWgsBbox.HasValue ||
                         _snapshotProjectedExtent.HasValue;
            _streamingSource = null;
            Interlocked.Increment(ref _streamGeneration);
            _failedTiles.Clear();
            _snapshotRgb = null;
            _snapshotWgsBbox = null;
            _snapshotCrs = null;
            _snapshotProjectedExtent = null;
            _snapshotProjectedCrs = null;
            clearedDiag = ResetStreamDiagnosticLocked(emitClearedNotification: true);
            isEnabled = _enabled;
        }

        if (clearedDiag is not null)
        {
            EmitStreamingDiagnostic(clearedDiag, expectedGeneration: null);
        }

        Bitmap? staleSnapBmp;
        lock (_bitmapLock)
        {
            staleSnapBmp = _snapshotBitmap;
            _snapshotBitmap = null;
        }

        if (staleSnapBmp is not null)
        {
            RunOnUiOrDirect(staleSnapBmp.Dispose);
        }

        CancelAndResetWarpState();
        if ((hadContent || staleSnapBmp is not null) && isEnabled)
        {
            RequestMapInvalidate();
        }
    }

    private static bool AreSameStreamingSource(StreamingTileSource? a, StreamingTileSource? b)
    {
        if (a is null && b is null)
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        return string.Equals(a.StreamKey, b.StreamKey, StringComparison.Ordinal) &&
               a.MinZoom == b.MinZoom &&
               a.MaxZoom == b.MaxZoom &&
               string.Equals(a.UrlTemplate, b.UrlTemplate, StringComparison.Ordinal) &&
               (a.CustomTileFetcher is not null) == (b.CustomTileFetcher is not null) &&
               (a.CustomTileResultFetcher is not null) == (b.CustomTileResultFetcher is not null);
    }

    public void SetActiveScene(ImageryScene? scene)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (scene is { Source: ImagerySource.EsriWayback, ReleaseNumber: int rel } &&
            !string.IsNullOrWhiteSpace(scene.TileUrlTemplate))
        {
            SetStreamingTileSource(new StreamingTileSource(
                StreamKey: $"wb:{rel}",
                MinZoom: EsriWaybackClient.MinZoomLevel,
                MaxZoom: EsriWaybackClient.MaxZoomLevel,
                UrlTemplate: scene.TileUrlTemplate));
            return;
        }

        if (scene is { Source: ImagerySource.CopernicusCloudless } &&
            !string.IsNullOrWhiteSpace(scene.TileUrlTemplate))
        {
            int year = CopernicusEoxClient.ClampYear(scene.ReleaseNumber ?? scene.AcquiredUtc.Year);
            SetStreamingTileSource(new StreamingTileSource(
                StreamKey: $"eox:{year}",
                MinZoom: CopernicusEoxClient.MinZoomLevel,
                MaxZoom: CopernicusEoxClient.MaxZoomLevel,
                UrlTemplate: scene.TileUrlTemplate));
            return;
        }

        if (scene is { IsMosaic: true } &&
            scene.Source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2 &&
            !string.IsNullOrWhiteSpace(scene.TileUrlTemplate))
        {
            int minZ = PlanetaryComputerClient.GetMosaicMinZoom(scene.Source);
            SetStreamingTileSource(new StreamingTileSource(
                StreamKey: $"pc:{scene.Id}:{scene.TileUrlTemplate}",
                MinZoom: minZ,
                MaxZoom: PlanetaryComputerClient.MosaicMaxZoom,
                UrlTemplate: scene.TileUrlTemplate));
            return;
        }

        SetStreamingTileSource(null);
    }

    public void SetRenderedSnapshot(RenderedImagery rendered, SpatialEnvelope? projectedExtent = null, string? projectedCrs = null)
    {
        ArgumentNullException.ThrowIfNull(rendered);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        long rev = Interlocked.Increment(ref _snapshotRevision);
        byte[] pngCopy = rendered.PngBytes;
        GeoBoundingBox bbox = rendered.Bbox;
        string crs = rendered.Crs;

        bool isEnabledOnCall;
        StreamingDiagnosticNotification? clearedDiag;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_streamingSource is not null)
            {
                Interlocked.Increment(ref _streamGeneration);
                _failedTiles.Clear();
            }

            _streamingSource = null;
            _snapshotWgsBbox = bbox;
            _snapshotCrs = crs;
            _snapshotProjectedExtent = projectedExtent;
            _snapshotProjectedCrs = projectedCrs;
            _snapshotRgb = null;
            clearedDiag = ResetStreamDiagnosticLocked(emitClearedNotification: true);
            isEnabledOnCall = _enabled;
        }

        if (clearedDiag is not null)
        {
            EmitStreamingDiagnostic(clearedDiag, expectedGeneration: null);
        }

        // Immediately clear any prior snapshot/warped frame so a new period never flashes the previous period.
        Bitmap? staleSnapBmp;
        lock (_bitmapLock)
        {
            staleSnapBmp = _snapshotBitmap;
            _snapshotBitmap = null;
        }

        if (staleSnapBmp is not null)
        {
            RunOnUiOrDirect(staleSnapBmp.Dispose);
        }

        CancelAndResetWarpState();
        if (isEnabledOnCall)
        {
            RequestMapInvalidate();
        }

        // Decode RGB24 off the UI thread so Sentinel-2 / Landsat previews never stall Avalonia rendering.
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _snapshotRevision) != rev)
            {
                return;
            }

            DecodedRgbImage decoded;
            try
            {
                decoded = WicImageDecoder.DecodeToRgb24(pngCopy);
            }
            catch
            {
                return;
            }

            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _snapshotRevision) != rev)
            {
                return;
            }

            bool isEnabled;
            lock (_stateLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _snapshotRevision) != rev)
                {
                    return;
                }

                _snapshotRgb = decoded;
                isEnabled = _enabled;
            }

            // Build/replace Avalonia Bitmap on UI thread (safe for 4326/3857 direct drawing).
            RunOnUiOrDirect(() =>
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _snapshotRevision) != rev)
                {
                    return;
                }

                Bitmap? nextBmp = TryCreateBitmapFromRgb24(decoded);
                Bitmap? oldBmp;
                lock (_bitmapLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _snapshotRevision) != rev)
                    {
                        nextBmp?.Dispose();
                        return;
                    }

                    oldBmp = _snapshotBitmap;
                    _snapshotBitmap = nextBmp;
                }

                oldBmp?.Dispose();
                if (isEnabled)
                {
                    RequestMapInvalidate();
                }
            });
        });
    }

    private bool HasRenderableContentLocked() =>
        _streamingSource is { IsValid: true } ||
        (_snapshotWgsBbox.HasValue && (_snapshotRgb.HasValue || _snapshotBitmap is not null));

    private void RenderOnMap(DrawingContext drawing, MapFrame frame)
    {
        if (Volatile.Read(ref _disposed) != 0 || !frame.Extent.IsValid || frame.Width < 4 || frame.Height < 4)
        {
            return;
        }

        bool enabled;
        StreamingTileSource? stream;
        double opacity;
        string? knownCrs;
        DecodedRgbImage? snapRgb;
        GeoBoundingBox? snapWgs;
        string? snapCrs;
        long snapRev;
        SpatialEnvelope? snapProj;
        string? snapProjCrs;

        lock (_stateLock)
        {
            enabled = _enabled;
            stream = _streamingSource;
            opacity = _opacity;
            knownCrs = _knownCrsWkt;
            snapRgb = _snapshotRgb;
            snapWgs = _snapshotWgsBbox;
            snapCrs = _snapshotCrs;
            snapRev = Volatile.Read(ref _snapshotRevision);
            snapProj = _snapshotProjectedExtent;
            snapProjCrs = _snapshotProjectedCrs;
        }

        if (!enabled)
        {
            return;
        }

        bool hasStream = stream is { IsValid: true };
        bool hasSnapshot;
        lock (_bitmapLock)
        {
            hasSnapshot = snapWgs.HasValue && (snapRgb.HasValue || _snapshotBitmap is not null);
        }

        // Before any imagery has been loaded, emit zero draw calls so the host basemap stays untouched.
        if (!hasStream && !hasSnapshot)
        {
            return;
        }

        DrawingContext.PushedState? opacityState = opacity < 0.999 ? drawing.PushOpacity(opacity) : null;
        try
        {
            string? effectiveCrs = ResolveEffectiveCrs(frame.Crs, knownCrs);
            bool frameIsWgs84 = IsGeographicFrame(effectiveCrs, frame.Extent);
            bool frameIsMercator = !frameIsWgs84 && IsMercatorFrame(effectiveCrs);
            bool frameIsCustomProjected = !frameIsWgs84 && !frameIsMercator && ProjectionFallback.CanProject(effectiveCrs);

            if (hasStream)
            {
                if (frameIsWgs84 || frameIsMercator)
                {
                    DrawAxisAlignedStreamingTiles(drawing, frame, stream!, frameIsWgs84);
                    return;
                }

                if (frameIsCustomProjected && !string.IsNullOrWhiteSpace(effectiveCrs))
                {
                    RenderProjectedStreamingTiles(drawing, frame, stream!, effectiveCrs);
                    return;
                }
            }

            if (hasSnapshot && snapWgs.HasValue)
            {
                if (frameIsWgs84 || frameIsMercator)
                {
                    DrawAxisAlignedSnapshotBitmap(drawing, frame, snapWgs.Value, frameIsWgs84);
                    return;
                }

                if (frameIsCustomProjected && !string.IsNullOrWhiteSpace(effectiveCrs))
                {
                    RenderProjectedSnapshot(drawing, frame, snapRgb, snapWgs.Value, snapCrs, snapRev, effectiveCrs);
                    return;
                }

                if (snapProj is { IsValid: true } pe &&
                    !string.IsNullOrWhiteSpace(snapProjCrs) &&
                    string.Equals(snapProjCrs.Trim(), (frame.Crs ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    DrawProjectedExtentSnapshotFallback(drawing, frame, pe);
                }
            }
        }
        finally
        {
            opacityState?.Dispose();
        }
    }

    private void RenderProjectedStreamingTiles(
        DrawingContext drawing,
        MapFrame frame,
        StreamingTileSource stream,
        string effectiveCrs)
    {
        string contentKey = stream.StreamKey;

        // 1. Immediately draw the latest warped bitmap ONLY when CRS and full ContentKey match exactly,
        //    so same-stream panning/zooming stays smooth without flashing white while source/period/preset switches never leak prior frames.
        DrawExistingWarpedBitmap(drawing, frame, effectiveCrs, requiredContentKey: contentKey);

        // 2. Resolve cached/exact projected tile plan and trigger background tile fetches.
        ProjectedTilePlan? maybePlan = GetOrComputeTilePlan(frame, effectiveCrs, stream.MinZoom, stream.MaxZoom);
        if (!maybePlan.HasValue)
        {
            return;
        }

        ProjectedTilePlan plan = maybePlan.Value;
        long nowTicks = Environment.TickCount64;
        int availableTiles = 0;

        for (int row = plan.MinRow; row <= plan.MaxRow; row++)
        {
            for (int col = plan.MinCol; col <= plan.MaxCol; col++)
            {
                var key = new TileKey(stream.StreamKey, plan.Zoom, col, row);
                if (_tileCache.TryGetValue(key, out CachedTile? entry) && entry.Rgb.HasValue)
                {
                    Volatile.Write(ref entry.LastUsedTicks, nowTicks);
                    availableTiles++;
                }
                else
                {
                    ScheduleTileFetch(key, stream);
                }
            }
        }

        if (availableTiles == 0)
        {
            return;
        }

        // 3. Schedule background inverse-projection resampling if viewport/content/tile set changed.
        (int outW, int outH) = ComputeWarpOutputSize(frame.Width, frame.Height);
        long sourceVer = Volatile.Read(ref _tileCacheVersion);
        var reqKey = new WarpRequestKey(
            effectiveCrs,
            frame.Extent.MinX,
            frame.Extent.MinY,
            frame.Extent.MaxX,
            frame.Extent.MaxY,
            outW,
            outH,
            contentKey,
            sourceVer);

        string capturedStreamKey = stream.StreamKey;
        ScheduleWarpIfNeeded(
            reqKey,
            frame.Extent,
            clearBitmapWhenEmpty: false,
            ct => ProjectedBasemapResampler.ResampleWebMercatorTilesToProjected(
                frame.Extent,
                effectiveCrs,
                outW,
                outH,
                plan,
                (c, r) =>
                {
                    if (_tileCache.TryGetValue(new TileKey(capturedStreamKey, plan.Zoom, c, r), out CachedTile? cached) &&
                        cached.Rgb.HasValue)
                    {
                        Volatile.Write(ref cached.LastUsedTicks, Environment.TickCount64);
                        return cached.Rgb.Value;
                    }

                    return null;
                },
                ProjectedBasemapResampler.DefaultGridStepPx,
                ct));
    }

    private void RenderProjectedSnapshot(
        DrawingContext drawing,
        MapFrame frame,
        DecodedRgbImage? snapRgb,
        GeoBoundingBox snapWgs,
        string? snapCrs,
        long snapRev,
        string effectiveCrs)
    {
        string contentKey = $"snap:{snapRev}";
        DrawExistingWarpedBitmap(drawing, frame, effectiveCrs, requiredContentKey: contentKey);

        if (!snapRgb.HasValue)
        {
            return;
        }

        (int outW, int outH) = ComputeWarpOutputSize(frame.Width, frame.Height);
        var reqKey = new WarpRequestKey(
            effectiveCrs,
            frame.Extent.MinX,
            frame.Extent.MinY,
            frame.Extent.MaxX,
            frame.Extent.MaxY,
            outW,
            outH,
            contentKey,
            snapRev);

        bool sourceIsMercator = IsMercatorFrame(snapCrs);
        DecodedRgbImage capturedRgb = snapRgb.Value;

        ScheduleWarpIfNeeded(
            reqKey,
            frame.Extent,
            clearBitmapWhenEmpty: true,
            ct => ProjectedBasemapResampler.ResampleStaticSnapshotToProjected(
                frame.Extent,
                effectiveCrs,
                outW,
                outH,
                capturedRgb,
                snapWgs,
                sourceIsMercator,
                ProjectedBasemapResampler.DefaultGridStepPx,
                ct));
    }

    private void DrawExistingWarpedBitmap(
        DrawingContext drawing,
        MapFrame frame,
        string effectiveCrs,
        string requiredContentKey)
    {
        lock (_bitmapLock)
        {
            if (_warpedBitmap is not { } wb || _warpedState is not { } st)
            {
                return;
            }

            if (!IsWarpedStateCompatible(st.Crs, st.ContentKey, effectiveCrs, requiredContentKey))
            {
                return;
            }

            Point tl = frame.Project(new GeometryCoordinate(st.Extent.MinX, st.Extent.MaxY));
            Point br = frame.Project(new GeometryCoordinate(st.Extent.MaxX, st.Extent.MinY));
            var dest = new Rect(
                Math.Min(tl.X, br.X),
                Math.Min(tl.Y, br.Y),
                Math.Abs(br.X - tl.X),
                Math.Abs(br.Y - tl.Y));
            if (dest.Width > 0.5 && dest.Height > 0.5)
            {
                drawing.DrawImage(wb, dest);
            }
        }
    }

    private void ScheduleWarpIfNeeded(
        WarpRequestKey reqKey,
        SpatialEnvelope extent,
        bool clearBitmapWhenEmpty,
        Func<CancellationToken, ResampledBgraImage> resampleWork)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_warpSync)
        {
            if (_lastCompletedWarpKey.HasValue && _lastCompletedWarpKey.Value == reqKey)
            {
                return;
            }

            if (_warpInFlight && _inFlightWarpKey.HasValue)
            {
                if (_inFlightWarpKey.Value == reqKey)
                {
                    return;
                }

                // If only the tile cache version advanced for the same viewport & content, let the active
                // warp finish without starvation and trigger one follow-up pass upon completion.
                if (_inFlightWarpKey.Value.SameViewportAndContent(reqKey))
                {
                    _pendingWarpRefresh = true;
                    return;
                }
            }

            _warpInFlight = true;
            _inFlightWarpKey = reqKey;
            _pendingWarpRefresh = false;
        }

        CancellationTokenSource? warpCts = _warpSlot.Replace();
        if (warpCts is null)
        {
            lock (_warpSync)
            {
                _warpInFlight = false;
                _inFlightWarpKey = null;
            }

            return;
        }

        long jobId = Interlocked.Increment(ref _latestWarpJobId);

        _ = Task.Run(() =>
        {
            try
            {
                if (warpCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                ResampledBgraImage resampled = resampleWork(warpCts.Token);
                if (warpCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                RunOnUiOrDirect(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0 ||
                        jobId != Volatile.Read(ref _latestWarpJobId) ||
                        !IsEnabled)
                    {
                        return;
                    }

                    if (resampled.CoveredPixels > 0)
                    {
                        WriteableBitmap? nextWb = TryCreateWriteableBitmapFromBgra32(
                            resampled.Bgra32Pixels, resampled.Width, resampled.Height);
                        if (nextWb is not null)
                        {
                            WriteableBitmap? oldWb;
                            lock (_bitmapLock)
                            {
                                if (Volatile.Read(ref _disposed) != 0 ||
                                    jobId != Volatile.Read(ref _latestWarpJobId) ||
                                    !IsEnabled)
                                {
                                    nextWb.Dispose();
                                    return;
                                }

                                oldWb = _warpedBitmap;
                                _warpedBitmap = nextWb;
                                _warpedState = new WarpedOverlayState(
                                    extent,
                                    reqKey.Crs,
                                    reqKey.ContentKey,
                                    reqKey.SourceVersion,
                                    resampled.Width,
                                    resampled.Height,
                                    resampled.CoveredPixels);
                            }

                            oldWb?.Dispose();
                        }
                    }
                    else if (clearBitmapWhenEmpty)
                    {
                        ClearWarpedBitmap();
                    }

                    lock (_warpSync)
                    {
                        _lastCompletedWarpKey = reqKey;
                    }

                    if (resampled.CoveredPixels > 0 || clearBitmapWhenEmpty)
                    {
                        _mapExt?.InvalidateMap();
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                bool wasCurrent = _warpSlot.CompleteAndDispose(warpCts);
                bool needFollowUp = false;
                lock (_warpSync)
                {
                    if (wasCurrent && _inFlightWarpKey == reqKey)
                    {
                        _warpInFlight = false;
                        _inFlightWarpKey = null;
                        needFollowUp = _pendingWarpRefresh;
                        _pendingWarpRefresh = false;
                    }
                }

                if (needFollowUp && Volatile.Read(ref _disposed) == 0 && IsEnabled)
                {
                    RequestMapInvalidate();
                }
            }
        });
    }

    private ProjectedTilePlan? GetOrComputeTilePlan(MapFrame frame, string effectiveCrs, int minZoom, int maxZoom)
    {
        var key = new PlanCacheKey(
            effectiveCrs,
            frame.Extent.MinX,
            frame.Extent.MinY,
            frame.Extent.MaxX,
            frame.Extent.MaxY,
            (int)Math.Round(frame.Width),
            (int)Math.Round(frame.Height),
            minZoom,
            maxZoom);

        lock (_warpSync)
        {
            if (_lastPlanKey.HasValue && _lastPlanKey.Value == key)
            {
                return _lastPlan;
            }
        }

        ProjectedTilePlan? computed = ProjectedBasemapResampler.ComputeProjectedTilePlan(
            frame.Extent,
            effectiveCrs,
            frame.Width,
            frame.Height,
            MaxLiveTilesPerFrame,
            maxZoom,
            minZoom);

        lock (_warpSync)
        {
            _lastPlanKey = key;
            _lastPlan = computed;
        }

        return computed;
    }

    private void DrawAxisAlignedStreamingTiles(
        DrawingContext drawing,
        MapFrame frame,
        StreamingTileSource stream,
        bool frameIsWgs84)
    {
        if (!TryComputeAxisAlignedMercatorBounds(frame.Extent, frameIsWgs84, out double minMx, out double minMy, out double maxMx, out double maxMy))
        {
            return;
        }

        int clampedMinZ = Math.Clamp(stream.MinZoom, 1, 20);
        int clampedMaxZ = Math.Clamp(stream.MaxZoom, clampedMinZ, 20);

        double spanMx = Math.Max(1.0, maxMx - minMx);
        double spanMy = Math.Max(1.0, maxMy - minMy);
        double targetRes = Math.Min(spanMx / Math.Max(1.0, frame.Width), spanMy / Math.Max(1.0, frame.Height));
        int idealZoom = (int)Math.Round(Math.Log2((2.0 * HalfWorldMeters) / (TilePx * Math.Max(0.1, targetRes))));
        idealZoom = Math.Clamp(idealZoom, clampedMinZ, clampedMaxZ);

        int z = idealZoom;
        int minCol = 0, maxCol = 0, minRow = 0, maxRow = 0;
        for (; z >= clampedMinZ; z--)
        {
            long n = 1L << z;
            double tileMeters = (2.0 * HalfWorldMeters) / n;
            minCol = (int)Math.Clamp((long)Math.Floor((minMx + HalfWorldMeters) / tileMeters), 0, n - 1);
            maxCol = (int)Math.Clamp((long)Math.Floor((maxMx + HalfWorldMeters) / tileMeters), 0, n - 1);
            minRow = (int)Math.Clamp((long)Math.Floor((HalfWorldMeters - maxMy) / tileMeters), 0, n - 1);
            maxRow = (int)Math.Clamp((long)Math.Floor((HalfWorldMeters - minMy) / tileMeters), 0, n - 1);

            long count = (long)(maxCol - minCol + 1) * (maxRow - minRow + 1);
            if (count <= MaxLiveTilesPerFrame)
            {
                break;
            }

            if (z == clampedMinZ)
            {
                if (clampedMinZ > 1)
                {
                    return;
                }

                break;
            }
        }

        long nTiles = 1L << z;
        double tileSizeMeters = (2.0 * HalfWorldMeters) / nTiles;
        long nowTicks = Environment.TickCount64;

        for (int row = minRow; row <= maxRow; row++)
        {
            double tMaxY = HalfWorldMeters - row * tileSizeMeters;
            double tMinY = HalfWorldMeters - (row + 1) * tileSizeMeters;

            for (int col = minCol; col <= maxCol; col++)
            {
                double tMinX = -HalfWorldMeters + col * tileSizeMeters;
                double tMaxX = -HalfWorldMeters + (col + 1) * tileSizeMeters;

                var key = new TileKey(stream.StreamKey, z, col, row);
                if (_tileCache.TryGetValue(key, out CachedTile? entry) && entry.Rgb.HasValue)
                {
                    Volatile.Write(ref entry.LastUsedTicks, nowTicks);
                    Rect dest = ProjectAxisAlignedTileRect(frame, tMinX, tMinY, tMaxX, tMaxY, frameIsWgs84);
                    if (dest.Width > 0.5 && dest.Height > 0.5)
                    {
                        // Materialize WriteableBitmap outside _bitmapLock to avoid lock contention on UI draw path.
                        DecodedRgbImage? pendingRgb = null;
                        lock (_bitmapLock)
                        {
                            if (entry.Bitmap is null)
                            {
                                pendingRgb = entry.Rgb;
                            }
                        }

                        if (pendingRgb.HasValue)
                        {
                            Bitmap? created = TryCreateBitmapFromRgb24(pendingRgb.Value);
                            if (created is not null)
                            {
                                bool discard = false;
                                lock (_bitmapLock)
                                {
                                    if (Volatile.Read(ref _disposed) != 0 || !_tileCache.ContainsKey(key) || entry.Bitmap is not null)
                                    {
                                        discard = true;
                                    }
                                    else
                                    {
                                        entry.Bitmap = created;
                                    }
                                }

                                if (discard)
                                {
                                    created.Dispose();
                                }
                            }
                        }

                        lock (_bitmapLock)
                        {
                            if (Volatile.Read(ref _disposed) == 0 && entry.Bitmap is { } bmp)
                            {
                                // Snap axis-aligned tile edges to device pixels for crisp Web Mercator / WGS84 rendering.
                                double x0 = Math.Floor(dest.X);
                                double y0 = Math.Floor(dest.Y);
                                double x1 = Math.Ceiling(dest.Right);
                                double y1 = Math.Ceiling(dest.Bottom);
                                drawing.DrawImage(bmp, new Rect(x0, y0, Math.Max(1.0, x1 - x0), Math.Max(1.0, y1 - y0)));
                            }
                        }
                    }
                }
                else
                {
                    ScheduleTileFetch(key, stream);
                }
            }
        }
    }

    private void DrawAxisAlignedSnapshotBitmap(
        DrawingContext drawing,
        MapFrame frame,
        GeoBoundingBox wgsBbox,
        bool frameIsWgs84)
    {
        lock (_bitmapLock)
        {
            if (_snapshotBitmap is not { } snapBmp)
            {
                return;
            }

            Rect rect;
            if (frameIsWgs84)
            {
                Point tl = frame.Project(new GeometryCoordinate(wgsBbox.MinLon, wgsBbox.MaxLat));
                Point br = frame.Project(new GeometryCoordinate(wgsBbox.MaxLon, wgsBbox.MinLat));
                rect = new Rect(Math.Min(tl.X, br.X), Math.Min(tl.Y, br.Y), Math.Abs(br.X - tl.X), Math.Abs(br.Y - tl.Y));
            }
            else
            {
                (double minMx, double maxMy) = RoiResolver.LonLatToWebMercator(wgsBbox.MinLon, wgsBbox.MaxLat);
                (double maxMx, double minMy) = RoiResolver.LonLatToWebMercator(wgsBbox.MaxLon, wgsBbox.MinLat);
                Point tl = frame.Project(new GeometryCoordinate(minMx, maxMy));
                Point br = frame.Project(new GeometryCoordinate(maxMx, minMy));
                rect = new Rect(Math.Min(tl.X, br.X), Math.Min(tl.Y, br.Y), Math.Abs(br.X - tl.X), Math.Abs(br.Y - tl.Y));
            }

            if (rect.Width > 1 && rect.Height > 1)
            {
                drawing.DrawImage(snapBmp, rect);
            }
        }
    }

    private void DrawProjectedExtentSnapshotFallback(DrawingContext drawing, MapFrame frame, SpatialEnvelope pe)
    {
        lock (_bitmapLock)
        {
            if (_snapshotBitmap is not { } snapBmp)
            {
                return;
            }

            Point tl = frame.Project(new GeometryCoordinate(pe.MinX, pe.MaxY));
            Point br = frame.Project(new GeometryCoordinate(pe.MaxX, pe.MinY));
            var rect = new Rect(Math.Min(tl.X, br.X), Math.Min(tl.Y, br.Y), Math.Abs(br.X - tl.X), Math.Abs(br.Y - tl.Y));
            if (rect.Width > 1 && rect.Height > 1)
            {
                drawing.DrawImage(snapBmp, rect);
            }
        }
    }

    private static bool TryComputeAxisAlignedMercatorBounds(
        SpatialEnvelope extent,
        bool frameIsWgs84,
        out double minMx,
        out double minMy,
        out double maxMx,
        out double maxMy)
    {
        if (frameIsWgs84)
        {
            double minLon = Math.Clamp(extent.MinX, -180.0, 180.0);
            double maxLon = Math.Clamp(extent.MaxX, -180.0, 180.0);
            double minLat = Math.Clamp(extent.MinY, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude);
            double maxLat = Math.Clamp(extent.MaxY, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude);
            (minMx, minMy) = RoiResolver.LonLatToWebMercator(minLon, minLat);
            (maxMx, maxMy) = RoiResolver.LonLatToWebMercator(maxLon, maxLat);
        }
        else
        {
            minMx = Math.Clamp(extent.MinX, -HalfWorldMeters, HalfWorldMeters);
            maxMx = Math.Clamp(extent.MaxX, -HalfWorldMeters, HalfWorldMeters);
            minMy = Math.Clamp(extent.MinY, -HalfWorldMeters, HalfWorldMeters);
            maxMy = Math.Clamp(extent.MaxY, -HalfWorldMeters, HalfWorldMeters);
        }

        if (minMx > maxMx) (minMx, maxMx) = (maxMx, minMx);
        if (minMy > maxMy) (minMy, maxMy) = (maxMy, minMy);
        return double.IsFinite(minMx) && double.IsFinite(minMy) && double.IsFinite(maxMx) && double.IsFinite(maxMy);
    }

    private static Rect ProjectAxisAlignedTileRect(
        MapFrame frame,
        double tMinX,
        double tMinY,
        double tMaxX,
        double tMaxY,
        bool frameIsWgs84)
    {
        Point tl;
        Point br;
        if (frameIsWgs84)
        {
            (double minLon, double maxLat) = RoiResolver.WebMercatorToLonLat(tMinX, tMaxY);
            (double maxLon, double minLat) = RoiResolver.WebMercatorToLonLat(tMaxX, tMinY);
            tl = frame.Project(new GeometryCoordinate(minLon, maxLat));
            br = frame.Project(new GeometryCoordinate(maxLon, minLat));
        }
        else
        {
            tl = frame.Project(new GeometryCoordinate(tMinX, tMaxY));
            br = frame.Project(new GeometryCoordinate(tMaxX, tMinY));
        }

        return new Rect(
            Math.Min(tl.X, br.X),
            Math.Min(tl.Y, br.Y),
            Math.Abs(br.X - tl.X),
            Math.Abs(br.Y - tl.Y));
    }

    private void ScheduleTileFetch(TileKey key, StreamingTileSource stream)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        long capturedGeneration;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                _streamingSource is null ||
                !string.Equals(_streamingSource.StreamKey, key.StreamKey, StringComparison.Ordinal))
            {
                return;
            }

            capturedGeneration = _streamGeneration;
        }

        var inFlightKey = new InFlightKey(key, capturedGeneration);
        if (IsTileInFailureCooldown(key) || !_inFlight.TryAdd(inFlightKey, 0))
        {
            return;
        }

        Func<int, int, int, CancellationToken, Task<StreamingTileFetchResult>>? customResultFetcher = stream.CustomTileResultFetcher;
        Func<int, int, int, CancellationToken, Task<byte[]?>>? customFetcher = customResultFetcher is null ? stream.CustomTileFetcher : null;
        string? url = customResultFetcher is null && customFetcher is null && !string.IsNullOrWhiteSpace(stream.UrlTemplate)
            ? FormatTileUrl(stream.UrlTemplate, key.Z, key.X, key.Y)
            : null;

        _ = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await _fetchGate.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
                acquired = true;
                if (!IsStreamGenerationCurrent(key.StreamKey, capturedGeneration))
                {
                    return;
                }

                if (customResultFetcher is not null)
                {
                    StreamingTileFetchResult fetchResult = await customResultFetcher(key.Z, key.X, key.Y, _lifetimeCts.Token).ConfigureAwait(false);
                    if (!IsStreamGenerationCurrent(key.StreamKey, capturedGeneration))
                    {
                        return;
                    }

                    if (fetchResult.IsSuccess)
                    {
                        DecodedRgbImage? decoded = null;
                        if (fetchResult.Bytes is { Length: >= 8 })
                        {
                            try
                            {
                                decoded = WicImageDecoder.DecodeToRgb24(fetchResult.Bytes);
                            }
                            catch
                            {
                                decoded = null;
                            }
                        }

                        if (decoded.HasValue)
                        {
                            _ = TryCommitDecodedTile(key, capturedGeneration, decoded.Value, recordStreamDiagnostic: true);
                        }
                        else
                        {
                            RecordTileFailureWithDiagnostic(
                                key,
                                capturedGeneration,
                                StreamingTileFailureCategory.InvalidResponse,
                                "返回瓦片解码失败");
                        }
                    }
                    else
                    {
                        string? message = fetchResult.FailureCategory != StreamingTileFailureCategory.None
                            ? (string.IsNullOrWhiteSpace(fetchResult.DiagnosticMessage)
                                ? GetDefaultFailureMessage(fetchResult.FailureCategory)
                                : fetchResult.DiagnosticMessage)
                            : null;
                        RecordTileFailureWithDiagnostic(key, capturedGeneration, fetchResult.FailureCategory, message);
                    }

                    return;
                }

                byte[]? bytes = customFetcher is not null
                    ? await customFetcher(key.Z, key.X, key.Y, _lifetimeCts.Token).ConfigureAwait(false)
                    : !string.IsNullOrWhiteSpace(url)
                        ? await _service.TryFetchTileBytesAsync(url, _lifetimeCts.Token).ConfigureAwait(false)
                        : null;
                if (!IsStreamGenerationCurrent(key.StreamKey, capturedGeneration))
                {
                    return;
                }

                DecodedRgbImage? legacyDecoded = null;
                if (bytes is { Length: >= 8 })
                {
                    try
                    {
                        legacyDecoded = WicImageDecoder.DecodeToRgb24(bytes);
                    }
                    catch
                    {
                        legacyDecoded = null;
                    }
                }

                if (legacyDecoded.HasValue)
                {
                    _ = TryCommitDecodedTile(key, capturedGeneration, legacyDecoded.Value, recordStreamDiagnostic: false);
                }
                else
                {
                    // Never cache null-pixel entries into _tileCache; record bounded short cooldown for automatic retry.
                    TryRecordTileFailureIfCurrent(key, capturedGeneration);
                }
            }
            catch (OperationCanceledException)
            {
                if (IsLifetimeCanceled() || !IsStreamGenerationCurrent(key.StreamKey, capturedGeneration))
                {
                    return;
                }

                if (customResultFetcher is not null)
                {
                    RecordTileFailureWithDiagnostic(
                        key,
                        capturedGeneration,
                        StreamingTileFailureCategory.TimeoutOrNetwork,
                        "连接超时或网络异常，将自动冷却后重试");
                }
            }
            catch
            {
                if (IsStreamGenerationCurrent(key.StreamKey, capturedGeneration))
                {
                    if (customResultFetcher is not null)
                    {
                        RecordTileFailureWithDiagnostic(
                            key,
                            capturedGeneration,
                            StreamingTileFailureCategory.Other,
                            "瓦片加载发生异常，将自动冷却后重试");
                    }
                    else
                    {
                        TryRecordTileFailureIfCurrent(key, capturedGeneration);
                    }
                }
            }
            finally
            {
                _inFlight.TryRemove(inFlightKey, out _);
                if (acquired)
                {
                    try
                    {
                        _fetchGate.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        });
    }

    private bool IsStreamGenerationCurrent(string streamKey, long expectedGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(streamKey))
        {
            return false;
        }

        lock (_stateLock)
        {
            return Volatile.Read(ref _disposed) == 0 &&
                   _streamGeneration == expectedGeneration &&
                   _streamingSource is not null &&
                   string.Equals(_streamingSource.StreamKey, streamKey, StringComparison.Ordinal);
        }
    }

    private bool IsLifetimeCanceled()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return true;
        }

        try
        {
            return _lifetimeCts.IsCancellationRequested;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static string GetDefaultFailureMessage(StreamingTileFailureCategory category) =>
        category switch
        {
            StreamingTileFailureCategory.AuthFailed => "CDSE 凭据认证失败或权限不足，请检查并重新验证凭据",
            StreamingTileFailureCategory.RateLimited => "CDSE 请求过于频繁（429），将自动冷却后重试",
            StreamingTileFailureCategory.ServerError => "CDSE 服务端暂不可用，将自动冷却后重试",
            StreamingTileFailureCategory.TimeoutOrNetwork => "连接超时或网络异常，将自动冷却后重试",
            StreamingTileFailureCategory.InvalidResponse => "返回瓦片内容无效或解码失败",
            _ => "瓦片加载受阻，将自动冷却后重试",
        };

    private bool TryRecordTileFailureIfCurrent(TileKey key, long expectedGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(key.StreamKey))
        {
            return false;
        }

        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                _streamGeneration != expectedGeneration ||
                _streamingSource is null ||
                !string.Equals(_streamingSource.StreamKey, key.StreamKey, StringComparison.Ordinal))
            {
                return false;
            }

            RecordTileFailureLocked(key);
            return true;
        }
    }

    private void RecordTileFailureWithDiagnostic(
        TileKey key,
        long expectedGeneration,
        StreamingTileFailureCategory category,
        string? message)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(key.StreamKey))
        {
            return;
        }

        StreamingDiagnosticNotification? notification = null;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                _streamGeneration != expectedGeneration ||
                _streamingSource is null ||
                !string.Equals(_streamingSource.StreamKey, key.StreamKey, StringComparison.Ordinal))
            {
                return;
            }

            RecordTileFailureLocked(key);

            if (!_enabled || category == StreamingTileFailureCategory.None)
            {
                return;
            }

            if (!string.Equals(_diagStreamKey, key.StreamKey, StringComparison.Ordinal))
            {
                _diagStreamKey = key.StreamKey;
                _consecutiveFailures = 0;
                _activeDiagShown = false;
                _diagEmittedInCurrentGen = false;
                _activeDiagnostic = null;
                _lastDiagCategory = StreamingTileFailureCategory.None;
                _lastDiagSentUtcTicks = 0;
            }

            _consecutiveFailures++;
            long nowUtcTicks = _utcNow().UtcTicks;
            if (_consecutiveFailures >= _consecutiveFailureThreshold &&
                (!_activeDiagShown ||
                 category != _lastDiagCategory ||
                 (nowUtcTicks - _lastDiagSentUtcTicks) >= _diagnosticThrottleWindow.Ticks))
            {
                long seq = Interlocked.Increment(ref _diagnosticSequence);
                _activeDiagShown = true;
                _diagEmittedInCurrentGen = true;
                _lastDiagCategory = category;
                _lastDiagSentUtcTicks = nowUtcTicks;
                notification = new StreamingDiagnosticNotification(
                    key.StreamKey,
                    StreamingDiagnosticKind.Failure,
                    category,
                    message,
                    _consecutiveFailures,
                    expectedGeneration,
                    seq);
                _activeDiagnostic = notification;
            }
        }

        if (notification is not null)
        {
            EmitStreamingDiagnostic(notification, expectedGeneration);
        }
    }

    private StreamingDiagnosticNotification? ResetStreamDiagnosticLocked(bool emitClearedNotification)
    {
        string? prevKey = _diagStreamKey;
        bool hadEmittedDiagnostic = _activeDiagShown || _diagEmittedInCurrentGen;
        long seq = Interlocked.Increment(ref _diagnosticSequence);
        long currentGen = Volatile.Read(ref _streamGeneration);
        _diagStreamKey = null;
        _consecutiveFailures = 0;
        _activeDiagShown = false;
        _diagEmittedInCurrentGen = false;
        _activeDiagnostic = null;
        _lastDiagCategory = StreamingTileFailureCategory.None;
        _lastDiagSentUtcTicks = 0;

        if (emitClearedNotification && hadEmittedDiagnostic && !string.IsNullOrWhiteSpace(prevKey))
        {
            return new StreamingDiagnosticNotification(
                prevKey,
                StreamingDiagnosticKind.Cleared,
                StreamingTileFailureCategory.None,
                null,
                0,
                currentGen,
                seq);
        }

        return null;
    }

    private void EmitStreamingDiagnostic(StreamingDiagnosticNotification notification, long? expectedGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (expectedGeneration.HasValue && Volatile.Read(ref _streamGeneration) != expectedGeneration.Value)
        {
            return;
        }

        Action<StreamingDiagnosticNotification>? handler = StreamingDiagnosticChanged;
        if (handler is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            handler(notification);
        }
        catch
        {
            // Never let subscriber exceptions disrupt background tile fetching or state transitions.
        }
    }

    private bool IsTileInFailureCooldown(TileKey key)
    {
        if (!_failedTiles.TryGetValue(key, out long retryAfterTicks))
        {
            return false;
        }

        if (_utcNow().UtcTicks < retryAfterTicks)
        {
            return true;
        }

        _failedTiles.TryRemove(new KeyValuePair<TileKey, long>(key, retryAfterTicks));
        return false;
    }

    private void RecordTileFailureLocked(TileKey key)
    {
        long nowTicks = _utcNow().UtcTicks;
        long retryAfterTicks = nowTicks + _failedTileCooldown.Ticks;
        _failedTiles[key] = retryAfterTicks;
        PruneFailedTilesIfNeeded(nowTicks);
    }

    private void PruneFailedTilesIfNeeded(long nowUtcTicks)
    {
        if (_failedTiles.Count <= MaxFailedTiles)
        {
            return;
        }

        foreach (KeyValuePair<TileKey, long> kv in _failedTiles)
        {
            if (kv.Value <= nowUtcTicks)
            {
                _failedTiles.TryRemove(kv);
            }
        }

        int excess = _failedTiles.Count - MaxFailedTiles;
        if (excess > 0)
        {
            foreach (TileKey victim in _failedTiles
                         .OrderBy(kv => kv.Value)
                         .Take(excess + 16)
                         .Select(kv => kv.Key)
                         .ToList())
            {
                _failedTiles.TryRemove(victim, out _);
            }
        }
    }

    private bool TryCommitDecodedTile(
        TileKey key,
        long expectedGeneration,
        DecodedRgbImage decoded,
        bool recordStreamDiagnostic)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(key.StreamKey))
        {
            return false;
        }

        var nextEntry = new CachedTile
        {
            Rgb = decoded,
            LastUsedTicks = Environment.TickCount64,
        };

        List<Bitmap>? replacedBitmaps = null;
        StreamingDiagnosticNotification? notification = null;
        bool shouldInvalidate;

        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                _streamGeneration != expectedGeneration ||
                _streamingSource is null ||
                !string.Equals(_streamingSource.StreamKey, key.StreamKey, StringComparison.Ordinal))
            {
                return false;
            }

            _tileCache.AddOrUpdate(
                key,
                nextEntry,
                (_, existing) =>
                {
                    lock (_bitmapLock)
                    {
                        if (existing.Bitmap is { } oldBmp)
                        {
                            (replacedBitmaps ??= []).Add(oldBmp);
                            existing.Bitmap = null;
                        }
                    }

                    return nextEntry;
                });

            _failedTiles.TryRemove(key, out _);
            Interlocked.Increment(ref _tileCacheVersion);
            shouldInvalidate = _enabled;

            if (recordStreamDiagnostic)
            {
                _consecutiveFailures = 0;
                if (_activeDiagShown && string.Equals(_diagStreamKey, key.StreamKey, StringComparison.Ordinal))
                {
                    long seq = Interlocked.Increment(ref _diagnosticSequence);
                    _activeDiagShown = false;
                    _activeDiagnostic = null;
                    _lastDiagCategory = StreamingTileFailureCategory.None;
                    _lastDiagSentUtcTicks = 0;
                    notification = new StreamingDiagnosticNotification(
                        key.StreamKey,
                        StreamingDiagnosticKind.Recovered,
                        StreamingTileFailureCategory.None,
                        null,
                        0,
                        expectedGeneration,
                        seq);
                }
            }
        }

        if (replacedBitmaps is { Count: > 0 })
        {
            List<Bitmap> toDispose = replacedBitmaps;
            RunOnUiOrDirect(() =>
            {
                foreach (Bitmap bmp in toDispose)
                {
                    bmp.Dispose();
                }
            });
        }

        EvictIfNeeded();

        if (notification is not null)
        {
            EmitStreamingDiagnostic(notification, expectedGeneration);
        }

        if (shouldInvalidate)
        {
            RequestMapInvalidate();
        }

        return true;
    }

    private void EvictIfNeeded()
    {
        int excess = _tileCache.Count - MaxCachedTiles;
        if (excess <= 0)
        {
            return;
        }

        var victims = _tileCache
            .OrderBy(kv => Volatile.Read(ref kv.Value.LastUsedTicks))
            .Take(excess + 16)
            .Select(kv => kv.Key)
            .ToList();

        var bitmapsToDispose = new List<Bitmap>();
        foreach (TileKey k in victims)
        {
            if (_tileCache.TryRemove(k, out CachedTile? removed))
            {
                lock (_bitmapLock)
                {
                    if (removed.Bitmap is not null)
                    {
                        bitmapsToDispose.Add(removed.Bitmap);
                        removed.Bitmap = null;
                    }
                }
            }
        }

        if (bitmapsToDispose.Count > 0)
        {
            RunOnUiOrDirect(() =>
            {
                foreach (Bitmap bmp in bitmapsToDispose)
                {
                    bmp.Dispose();
                }
            });
        }
    }

    private void ClearWarpedBitmap()
    {
        WriteableBitmap? oldWb;
        lock (_bitmapLock)
        {
            oldWb = _warpedBitmap;
            _warpedBitmap = null;
            _warpedState = null;
        }

        if (oldWb is not null)
        {
            RunOnUiOrDirect(oldWb.Dispose);
        }
    }

    private static (int Width, int Height) ComputeWarpOutputSize(double frameWidth, double frameHeight)
    {
        double w = Math.Max(4.0, frameWidth);
        double h = Math.Max(4.0, frameHeight);
        double maxEdge = Math.Max(w, h);
        if (maxEdge <= MaxWarpEdgePx)
        {
            return (Math.Max(4, (int)Math.Round(w)), Math.Max(4, (int)Math.Round(h)));
        }

        double scale = MaxWarpEdgePx / maxEdge;
        return (Math.Max(4, (int)Math.Round(w * scale)), Math.Max(4, (int)Math.Round(h * scale)));
    }

    private static WriteableBitmap? TryCreateWriteableBitmapFromBgra32(byte[] bgra32, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra32.Length < width * height * 4)
        {
            return null;
        }

        WriteableBitmap? wb = null;
        try
        {
            wb = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormats.Bgra8888,
                AlphaFormat.Premul);
            using ILockedFramebuffer fb = wb.Lock();
            int srcStride = width * 4;
            if (fb.RowBytes == srcStride)
            {
                Marshal.Copy(bgra32, 0, fb.Address, srcStride * height);
            }
            else
            {
                int copyBytes = Math.Min(srcStride, fb.RowBytes);
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(bgra32, y * srcStride, IntPtr.Add(fb.Address, y * fb.RowBytes), copyBytes);
                }
            }

            return wb;
        }
        catch
        {
            wb?.Dispose();
            return null;
        }
    }

    private static WriteableBitmap? TryCreateBitmapFromRgb24(DecodedRgbImage rgb)
    {
        int w = rgb.Width;
        int h = rgb.Height;
        if (w <= 0 || h <= 0 || rgb.Rgb24Pixels.Length < w * h * 3)
        {
            return null;
        }

        byte[] bgra = new byte[checked(w * h * 4)];
        byte[] src = rgb.Rgb24Pixels;
        int count = w * h;
        for (int i = 0; i < count; i++)
        {
            int si = i * 3;
            int di = i * 4;
            bgra[di] = src[si + 2];
            bgra[di + 1] = src[si + 1];
            bgra[di + 2] = src[si];
            bgra[di + 3] = 255;
        }

        return TryCreateWriteableBitmapFromBgra32(bgra, w, h);
    }

    private static string? ResolveEffectiveCrs(string? frameCrs, string? knownCrs)
    {
        if (!string.IsNullOrWhiteSpace(frameCrs))
        {
            if (IsGeographicString(frameCrs) || IsMercatorFrame(frameCrs) || ProjectionFallback.CanProject(frameCrs))
            {
                return frameCrs;
            }
        }

        if (!string.IsNullOrWhiteSpace(knownCrs) &&
            (IsGeographicString(knownCrs) || IsMercatorFrame(knownCrs) || ProjectionFallback.CanProject(knownCrs)))
        {
            return knownCrs;
        }

        return frameCrs;
    }

    private void RequestMapInvalidate()
    {
        if (Volatile.Read(ref _disposed) != 0 || _mapExt is null)
        {
            return;
        }

        RunOnUiOrDirect(() =>
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _mapExt.InvalidateMap();
            }
        });
    }

    private void RunOnUiOrDirect(Action action)
    {
        if (_uiDispatcherOverride is not null)
        {
            _uiDispatcherOverride(action);
            return;
        }

        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
            }
            else
            {
                Dispatcher.UIThread.Post(action);
            }
        }
        catch
        {
            // Headless console unit test environment without an active Avalonia UI dispatcher.
            action();
        }
    }

    internal static bool IsGeographicString(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return false;
        }

        string u = crs.Trim().ToUpperInvariant();
        return u.Contains("4326", StringComparison.Ordinal) ||
               u.Contains("4490", StringComparison.Ordinal) ||
               (u.Contains("GEOGCS", StringComparison.Ordinal) && !u.Contains("PROJCS", StringComparison.Ordinal));
    }

    internal static bool IsGeographicFrame(string? crs, SpatialEnvelope extent)
    {
        if (!string.IsNullOrWhiteSpace(crs))
        {
            if (IsGeographicString(crs))
            {
                return true;
            }

            string u = crs.Trim().ToUpperInvariant();
            if (u.Contains("3857", StringComparison.Ordinal) ||
                u.Contains("PROJCS", StringComparison.Ordinal) ||
                u.Contains("MERCATOR", StringComparison.Ordinal) ||
                u.Contains("ALBERS", StringComparison.Ordinal) ||
                u.Contains("UTM", StringComparison.Ordinal) ||
                u.Contains("KRUGER", StringComparison.Ordinal) ||
                u.Contains("LAMBERT", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return extent.MinX >= -180.1 && extent.MaxX <= 180.1 &&
               extent.MinY >= -90.1 && extent.MaxY <= 90.1;
    }

    internal static bool IsMercatorFrame(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return false;
        }

        string u = crs.Trim().ToUpperInvariant();
        return u.Contains("3857", StringComparison.Ordinal) ||
               u.Contains("900913", StringComparison.Ordinal) ||
               u.Contains("PSEUDO-MERCATOR", StringComparison.Ordinal) ||
               u.Contains("WEB MERCATOR", StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StreamingDiagnosticChanged = null;
        _lifetimeCts.Cancel();
        _warpSlot.Dispose();
        _failedTiles.Clear();

        IDisposable? reg;
        lock (_stateLock)
        {
            _enabled = false;
            reg = _registration;
            _registration = null;
            _snapshotRgb = null;
            _snapshotWgsBbox = null;
            _snapshotCrs = null;
            _streamingSource = null;
            Interlocked.Increment(ref _streamGeneration);
            _failedTiles.Clear();
            _ = ResetStreamDiagnosticLocked(emitClearedNotification: false);
        }

        reg?.Dispose();

        WriteableBitmap? warped;
        Bitmap? snap;
        var tileBitmaps = new List<Bitmap>();
        lock (_bitmapLock)
        {
            warped = _warpedBitmap;
            _warpedBitmap = null;
            _warpedState = null;

            snap = _snapshotBitmap;
            _snapshotBitmap = null;

            foreach (var kv in _tileCache)
            {
                if (_tileCache.TryRemove(kv.Key, out CachedTile? removed) && removed.Bitmap is not null)
                {
                    tileBitmaps.Add(removed.Bitmap);
                    removed.Bitmap = null;
                }
            }
        }

        warped?.Dispose();
        snap?.Dispose();
        foreach (Bitmap bmp in tileBitmaps)
        {
            bmp.Dispose();
        }

        _lifetimeCts.Dispose();
        _fetchGate.Dispose();
    }
}
