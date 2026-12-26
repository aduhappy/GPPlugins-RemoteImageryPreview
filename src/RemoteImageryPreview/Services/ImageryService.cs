using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Services;

/// <summary>
/// Unified imagery service owning the shared HttpClient (lazily initialized off the UI thread
/// so plugin Activate performs zero disk/certificate I/O) and coordinating
/// Sentinel-2 L2A, Landsat C2 L2, and Esri Wayback search, preview, dual-period compare, and export.
/// </summary>
public sealed class ImageryService : IDisposable
{
    private readonly HttpClient? _injectedHttpClient;
    private readonly Func<DateTimeOffset>? _utcNowProvider;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly object _credLock = new();
    private HttpClient? _ownedHttpClient;
    private PlanetaryComputerClient? _planetaryComputer;
    private EsriWaybackClient? _wayback;
    private CopernicusEoxClient? _eox;
    private CopernicusCdseClient? _cdse;
    private CdseCredentials _cdseCredentials = CdseCredentials.Empty;
    private long _cdseCredentialVersion;
    private X509Certificate2Collection? _extraCaRoots;
    private int _disposed;

    public ImageryService(HttpClient? httpClient = null, Func<DateTimeOffset>? utcNowProvider = null)
    {
        _injectedHttpClient = httpClient;
        _utcNowProvider = utcNowProvider;
        if (httpClient != null)
        {
            _planetaryComputer = new PlanetaryComputerClient(httpClient);
            _wayback = new EsriWaybackClient(httpClient);
            _eox = new CopernicusEoxClient(httpClient);
            _cdse = new CopernicusCdseClient(httpClient, utcNowProvider);
        }
    }

    public void SetCdseCredentials(CdseCredentials credentials)
    {
        bool changed;
        lock (_credLock)
        {
            changed = !string.Equals(_cdseCredentials.ClientId, credentials.ClientId, StringComparison.Ordinal) ||
                      !string.Equals(_cdseCredentials.ClientSecret, credentials.ClientSecret, StringComparison.Ordinal);
            _cdseCredentials = credentials;
            if (changed)
            {
                Interlocked.Increment(ref _cdseCredentialVersion);
            }
        }

        if (changed)
        {
            _cdse?.InvalidateTokenCache();
        }
    }

    public CdseCredentials GetCdseCredentials()
    {
        lock (_credLock)
        {
            return _cdseCredentials;
        }
    }

    public async Task<(bool Ok, string Message)> ValidateCdseCredentialsAsync(
        CdseCredentials credentials,
        CancellationToken cancellationToken)
    {
        var (_, _, _, cdse) = await EnsureClientsAsync(cancellationToken).ConfigureAwait(false);
        return await cdse.ValidateCredentialsAsync(credentials, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ImageryScene>> SearchScenesAsync(
        ImagerySource source,
        GeoBoundingBox bbox,
        DateOnly startDate,
        DateOnly endDate,
        double maxCloudCover,
        int limit,
        CancellationToken cancellationToken)
    {
        var (pc, wb, _, _) = await EnsureClientsAsync(cancellationToken).ConfigureAwait(false);
        return source switch
        {
            ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2 =>
                await pc.SearchAsync(source, bbox, startDate, endDate, maxCloudCover, limit, cancellationToken).ConfigureAwait(false),
            ImagerySource.EsriWayback =>
                await wb.GetReleasesAsync(startDate, endDate, cancellationToken).ConfigureAwait(false),
            ImagerySource.CopernicusCloudless =>
                CopernicusEoxClient.FilterCatalogByDateRange(startDate, endDate),
            ImagerySource.CopernicusCdse =>
                GetCdseCredentials().IsConfigured
                    ? [CopernicusCdseClient.CreateVirtualScene(startDate, endDate, maxCloudCover)]
                    : throw new CdseNotConfiguredException(),
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, null),
        };
    }

    /// <summary>
    /// Resolves a live streaming tile source for main-map rendering (Wayback, EOX, Planetary Computer mosaic, or CDSE).
    /// Returns null for single-scene static snapshots or unconfigured CDSE.
    /// </summary>
    public async Task<StreamingTileSource?> ResolveStreamingTileSourceAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var (pc, _, _, cdse) = await EnsureClientsAsync(cancellationToken).ConfigureAwait(false);

        if (scene.Source == ImagerySource.EsriWayback &&
            scene.ReleaseNumber is int rel &&
            !string.IsNullOrWhiteSpace(scene.TileUrlTemplate))
        {
            return new StreamingTileSource(
                StreamKey: $"wb:{rel}",
                MinZoom: EsriWaybackClient.MinZoomLevel,
                MaxZoom: EsriWaybackClient.MaxZoomLevel,
                UrlTemplate: scene.TileUrlTemplate);
        }

        if (scene.Source == ImagerySource.CopernicusCloudless)
        {
            int year = CopernicusEoxClient.ClampYear(scene.ReleaseNumber ?? scene.AcquiredUtc.Year);
            string template = string.IsNullOrWhiteSpace(scene.TileUrlTemplate)
                ? CopernicusEoxClient.BuildTileUrlTemplate(year)
                : scene.TileUrlTemplate;
            return new StreamingTileSource(
                StreamKey: $"eox:{year}",
                MinZoom: CopernicusEoxClient.MinZoomLevel,
                MaxZoom: CopernicusEoxClient.MaxZoomLevel,
                UrlTemplate: template);
        }

        if (scene.IsMosaic && scene.Source is ImagerySource.Sentinel2L2A or ImagerySource.LandsatC2L2)
        {
            DateOnly endDate = scene.MosaicEndDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
            DateOnly startDate = scene.MosaicStartDate ?? endDate.AddYears(-1);
            double maxCloud = scene.MosaicMaxCloud ?? 20.0;
            string searchId = await pc.RegisterMosaicSearchAsync(scene.Source, bbox, startDate, endDate, maxCloud, cancellationToken).ConfigureAwait(false);
            string xyzUrl = PlanetaryComputerClient.BuildMosaicXyzTileUrl(scene.Source, searchId, preset);
            string collection = PlanetaryComputerClient.GetCollectionId(scene.Source);
            string presetCode = ImageryLabels.GetPresetCode(preset);
            return new StreamingTileSource(
                StreamKey: $"pc:{collection}:{searchId}:{presetCode}",
                MinZoom: PlanetaryComputerClient.GetMosaicMinZoom(scene.Source),
                MaxZoom: PlanetaryComputerClient.MosaicMaxZoom,
                UrlTemplate: xyzUrl);
        }

        if (scene.Source == ImagerySource.CopernicusCdse)
        {
            CdseCredentials creds = GetCdseCredentials();
            if (!creds.IsConfigured)
            {
                return null;
            }

            DateOnly endDate = scene.MosaicEndDate ?? DateOnly.FromDateTime(scene.AcquiredUtc.UtcDateTime);
            DateOnly startDate = scene.MosaicStartDate ?? endDate.AddMonths(-5);
            double maxCloud = scene.MosaicMaxCloud ?? 20.0;
            string presetCode = ImageryLabels.GetPresetCode(preset);
            long credVer = Volatile.Read(ref _cdseCredentialVersion);
            string streamKey = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "cdse:{0:yyyyMMdd}:{1:yyyyMMdd}:{2:F1}:{3}:v{4}",
                startDate, endDate, maxCloud, presetCode, credVer);

            return new StreamingTileSource(
                StreamKey: streamKey,
                MinZoom: CopernicusCdseClient.MinZoomLevel,
                MaxZoom: CopernicusCdseClient.MaxZoomLevel,
                UrlTemplate: null,
                CustomTileFetcher: (z, x, y, ct) => cdse.FetchTileAsync(GetCdseCredentials(), z, x, y, startDate, endDate, maxCloud, preset, ct),
                CustomTileResultFetcher: (z, x, y, ct) => cdse.FetchTileDetailedAsync(GetCdseCredentials(), z, x, y, startDate, endDate, maxCloud, preset, ct));
        }

        return null;
    }

    public async Task<RenderedImagery> RenderPreviewAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        int maxEdgePx,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var (pc, wb, eox, cdse) = await EnsureClientsAsync(cancellationToken).ConfigureAwait(false);

        if (scene.Source == ImagerySource.EsriWayback)
        {
            progress?.Report("正在拼接 Esri Wayback 瓦片…");
            var (preview, _, _, _, _, _) = await wb.RenderMosaicAsync(scene, bbox, cancellationToken).ConfigureAwait(false);
            return preview;
        }

        if (scene.Source == ImagerySource.CopernicusCloudless)
        {
            return await eox.RenderPreviewAsync(scene, bbox, cancellationToken, progress).ConfigureAwait(false);
        }

        if (scene.Source == ImagerySource.CopernicusCdse)
        {
            return await cdse.RenderPreviewAsync(GetCdseCredentials(), scene, bbox, preset, maxEdgePx, cancellationToken, progress).ConfigureAwait(false);
        }

        if (scene.IsMosaic)
        {
            return await pc.RenderMosaicPreviewAsync(scene, bbox, preset, cancellationToken, progress).ConfigureAwait(false);
        }

        progress?.Report("正在渲染单景卫星影像…");
        return await pc.RenderPreviewPngAsync(scene, bbox, preset, maxEdgePx, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(RenderedImagery Before, RenderedImagery After)> RenderComparisonAsync(
        ImageryScene beforeScene,
        ImageryScene afterScene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        int maxEdgePx,
        CancellationToken cancellationToken)
    {
        _ = await EnsureClientsAsync(cancellationToken).ConfigureAwait(false);
        Task<RenderedImagery> beforeTask = RenderPreviewAsync(beforeScene, bbox, preset, maxEdgePx, cancellationToken);
        Task<RenderedImagery> afterTask = RenderPreviewAsync(afterScene, bbox, preset, maxEdgePx, cancellationToken);
        await Task.WhenAll(beforeTask, afterTask).ConfigureAwait(false);
        return (beforeTask.Result, afterTask.Result);
    }

    public async Task<ExportResult> ExportAsync(
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        int maxEdgePx,
        string outputDirectory,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var (pc, wb, eox, cdse) = await EnsureClientsAsync(cancellationToken).ConfigureAwait(false);

        if (scene.Source == ImagerySource.EsriWayback)
        {
            progress?.Report("正在导出 Esri Wayback GeoTIFF…");
            return await wb.ExportGeoTiffAsync(scene, bbox, outputDirectory, cancellationToken).ConfigureAwait(false);
        }

        if (scene.Source == ImagerySource.CopernicusCloudless)
        {
            progress?.Report("正在导出哥白尼 S2 年度无云 GeoTIFF…");
            return await eox.ExportGeoTiffAsync(scene, bbox, outputDirectory, cancellationToken, progress).ConfigureAwait(false);
        }

        if (scene.Source == ImagerySource.CopernicusCdse)
        {
            return await cdse.ExportGeoTiffAsync(GetCdseCredentials(), scene, bbox, preset, maxEdgePx, outputDirectory, cancellationToken, progress).ConfigureAwait(false);
        }

        if (scene.IsMosaic)
        {
            return await pc.ExportMosaicGeoTiffAsync(scene, bbox, preset, outputDirectory, cancellationToken, progress).ConfigureAwait(false);
        }

        progress?.Report("正在导出 GeoTIFF…");
        return await pc.ExportGeoTiffAsync(scene, bbox, preset, maxEdgePx, outputDirectory, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads raw tile bytes using the shared lazily-initialized HttpClient (preserving optional SSL_CERT_FILE CA roots).
    /// Returns null on non-success status codes (such as 404 for sparse high-zoom tiles).
    /// </summary>
    public async Task<byte[]?> TryFetchTileBytesAsync(string url, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        _ = await EnsureClientsAsync(cancellationToken).ConfigureAwait(false);
        HttpClient? client = _injectedHttpClient ?? _ownedHttpClient;
        if (client is null)
        {
            return null;
        }

        using HttpResponseMessage resp = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        return await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(PlanetaryComputerClient Pc, EsriWaybackClient Wb, CopernicusEoxClient Eox, CopernicusCdseClient Cdse)> EnsureClientsAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (_planetaryComputer != null && _wayback != null && _eox != null && _cdse != null)
        {
            return (_planetaryComputer, _wayback, _eox, _cdse);
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_planetaryComputer != null && _wayback != null && _eox != null && _cdse != null)
            {
                return (_planetaryComputer, _wayback, _eox, _cdse);
            }

            HttpClient client = _injectedHttpClient ?? await Task.Run(CreateOwnedHttpClient, cancellationToken).ConfigureAwait(false);
            _planetaryComputer = new PlanetaryComputerClient(client);
            _wayback = new EsriWaybackClient(client);
            _eox = new CopernicusEoxClient(client);
            _cdse = new CopernicusCdseClient(client, _utcNowProvider);
            return (_planetaryComputer, _wayback, _eox, _cdse);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private HttpClient CreateOwnedHttpClient()
    {
        X509Certificate2Collection? extraRoots = TryLoadConfiguredCaBundle();
        _extraCaRoots = extraRoots;

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };

        if (extraRoots is { Count: > 0 })
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                ValidateWithExtraCaRoots(certificate, chain, errors, extraRoots);
        }

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(45),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GeoPreviewer-RemoteImageryPreview/0.0.10");
        _ownedHttpClient = client;
        return client;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _wayback?.Dispose();
            _cdse?.Dispose();
            _ownedHttpClient?.Dispose();
            _initLock.Dispose();

            if (_extraCaRoots != null)
            {
                foreach (X509Certificate2 cert in _extraCaRoots)
                {
                    cert.Dispose();
                }
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private static X509Certificate2Collection? TryLoadConfiguredCaBundle()
    {
        string[] envKeys = ["SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE"];
        foreach (string key in envKeys)
        {
            string? path = Environment.GetEnvironmentVariable(key);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                var collection = new X509Certificate2Collection();
                collection.ImportFromPemFile(path);
                if (collection.Count > 0)
                {
                    return collection;
                }
            }
            catch
            {
                // Ignore malformed optional CA bundle path; fall back to default OS trust store.
            }
        }

        return null;
    }

    private static bool ValidateWithExtraCaRoots(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors,
        X509Certificate2Collection extraRoots)
    {
        if (sslPolicyErrors == SslPolicyErrors.None)
        {
            return true;
        }

        // Never bypass hostname mismatch or missing certificate errors.
        if (sslPolicyErrors != SslPolicyErrors.RemoteCertificateChainErrors || certificate is null)
        {
            return false;
        }

        using var leaf = certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var customChain = new X509Chain();
        customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        customChain.ChainPolicy.CustomTrustStore.AddRange(extraRoots);

        if (chain != null)
        {
            foreach (X509ChainElement el in chain.ChainElements)
            {
                customChain.ChainPolicy.ExtraStore.Add(el.Certificate);
            }
        }

        return customChain.Build(leaf);
    }
}
