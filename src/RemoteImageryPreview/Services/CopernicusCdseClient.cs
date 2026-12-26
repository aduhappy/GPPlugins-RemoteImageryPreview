using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Services;

public readonly record struct CdseCredentials(string ClientId, string ClientSecret)
{
    public static CdseCredentials Empty => new(string.Empty, string.Empty);

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public override string ToString() =>
        IsConfigured ? $"CdseCredentials(ClientId={MaskClientId(ClientId)}, Secret=***)" : "CdseCredentials(Empty)";

    public static string MaskClientId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "(empty)";
        }

        string trimmed = id.Trim();
        return trimmed.Length <= 6 ? "***" : $"{trimmed[..3]}***{trimmed[^3..]}";
    }
}

public readonly record struct CdseCredentialResolution(
    CdseCredentials Credentials,
    string SourceLabel);

public sealed class CdseNotConfiguredException : InvalidOperationException
{
    public const string DefaultGuidanceMessage =
        "未配置哥白尼 CDSE 密钥：请在上方凭据框填写 Client ID 与 Client Secret 并点击「保存并验证」（仅存本地私有文件 cdse_credentials.json），或配置环境变量 CDSE_CLIENT_ID / CDSE_CLIENT_SECRET；也可直接切换免登录的「哥白尼 S2 年度无云 (EOX)」或「Sentinel-2 L2A」。";

    public CdseNotConfiguredException(string? message = null)
        : base(string.IsNullOrWhiteSpace(message) ? DefaultGuidanceMessage : message)
    {
    }
}

/// <summary>
/// Manages optional Copernicus CDSE OAuth2 credentials in a private file inside the plugin data directory.
/// Resolution priority: private file (cdse_credentials.json) &gt; legacy plugin.json settings (backward-compatible) &gt; environment variables (CDSE_CLIENT_ID / CDSE_CLIENT_SECRET).
/// </summary>
public static class CdseCredentialStore
{
    public const string PrivateFileName = "cdse_credentials.json";
    public const string EnvClientIdKey = "CDSE_CLIENT_ID";
    public const string EnvClientSecretKey = "CDSE_CLIENT_SECRET";
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public static string GetPrivateFilePath(string? pluginDataDir)
    {
        string baseDir = !string.IsNullOrWhiteSpace(pluginDataDir)
            ? pluginDataDir
            : Path.Combine(Path.GetTempPath(), "GeoPreviewer-RemoteImagery");
        return Path.Combine(baseDir, PrivateFileName);
    }

    public static CdseCredentialResolution Resolve(
        string? privateFilePath,
        PluginSettings settings,
        Func<string, string?>? envReader = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // 1. Private file in plugin data directory (highest priority)
        if (!string.IsNullOrWhiteSpace(privateFilePath) && TryLoadPrivateFile(privateFilePath, out CdseCredentials fileCreds))
        {
            return new CdseCredentialResolution(fileCreds, "私有文件");
        }

        // 2. plugin.json host settings
        var settingCreds = new CdseCredentials(
            (settings.CdseClientId ?? string.Empty).Trim(),
            (settings.CdseClientSecret ?? string.Empty).Trim());
        if (settingCreds.IsConfigured)
        {
            return new CdseCredentialResolution(settingCreds, "插件设置");
        }

        // 3. Process environment variables
        Func<string, string?> readEnv = envReader ?? Environment.GetEnvironmentVariable;
        string envId = (readEnv(EnvClientIdKey) ?? string.Empty).Trim();
        string envSecret = (readEnv(EnvClientSecretKey) ?? string.Empty).Trim();
        var envCreds = new CdseCredentials(envId, envSecret);
        if (envCreds.IsConfigured)
        {
            return new CdseCredentialResolution(envCreds, "环境变量");
        }

        return new CdseCredentialResolution(CdseCredentials.Empty, "未配置");
    }

    public static bool TryLoadPrivateFile(string privateFilePath, out CdseCredentials credentials)
    {
        credentials = CdseCredentials.Empty;
        if (string.IsNullOrWhiteSpace(privateFilePath) || !File.Exists(privateFilePath))
        {
            return false;
        }

        try
        {
            string raw = File.ReadAllText(privateFilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string id = doc.RootElement.TryGetProperty("client_id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                ? (idEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string secret = doc.RootElement.TryGetProperty("client_secret", out JsonElement secEl) && secEl.ValueKind == JsonValueKind.String
                ? (secEl.GetString() ?? string.Empty).Trim()
                : string.Empty;

            var candidate = new CdseCredentials(id, secret);
            if (candidate.IsConfigured)
            {
                credentials = candidate;
                return true;
            }
        }
        catch
        {
            // Ignore corrupted/unreadable credential file; treat as unconfigured.
        }

        return false;
    }

    public static void SavePrivateFile(string privateFilePath, CdseCredentials credentials)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateFilePath);
        if (!credentials.IsConfigured)
        {
            throw new ArgumentException("Client ID 与 Client Secret 均不能为空。", nameof(credentials));
        }

        string? dir = Path.GetDirectoryName(privateFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var payload = new Dictionary<string, string>
        {
            ["client_id"] = credentials.ClientId.Trim(),
            ["client_secret"] = credentials.ClientSecret.Trim(),
        };
        string json = JsonSerializer.Serialize(payload, IndentedJson);
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(privateFilePath, json, utf8NoBom);
    }

    public static void ClearPrivateFile(string privateFilePath)
    {
        if (string.IsNullOrWhiteSpace(privateFilePath))
        {
            return;
        }

        try
        {
            if (File.Exists(privateFilePath))
            {
                File.Delete(privateFilePath);
            }
        }
        catch
        {
            // Ignore race if file was already deleted.
        }
    }
}

/// <summary>
/// Pure-BCL client for the official Copernicus Data Space Ecosystem (CDSE) OAuth2 token exchange
/// and Sentinel Hub Process API (sentinel-2-l2a, leastCC mosaicking, 6 built-in Evalscripts).
/// Strictly redacts client_secret and access_token from all exception messages and diagnostics.
/// </summary>
public sealed partial class CopernicusCdseClient : IDisposable
{
    public const string TokenEndpoint = "https://identity.dataspace.copernicus.eu/auth/realms/CDSE/protocol/openid-connect/token";
    public const string ProcessEndpoint = "https://sh.dataspace.copernicus.eu/api/v1/process";
    public const string DashboardSettingsUrl = "https://shapps.dataspace.copernicus.eu/dashboard/#/account/settings";
    public const string CollectionId = "sentinel-2-l2a";
    public const string Epsg3857CrsUri = "http://www.opengis.net/def/crs/EPSG/0/3857";
    public const string Epsg4326CrsUri = "http://www.opengis.net/def/crs/EPSG/0/4326";
    public const int MinZoomLevel = 9;
    public const int MaxZoomLevel = 14;
    public const int TilePixelSize = 256;

    private const double HalfWorldMeters = Math.PI * 6378137.0;
    private static readonly TimeSpan RefreshLeadTime = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _cachedToken;
    private DateTimeOffset _cachedTokenExpiresUtc;
    private string? _cachedCredFingerprint;
    private int _disposed;

    public CopernicusCdseClient(HttpClient httpClient, Func<DateTimeOffset>? utcNowProvider = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    public static ImageryScene CreateVirtualScene(DateOnly startDate, DateOnly endDate, double maxCloudCover)
    {
        if (endDate < startDate)
        {
            (startDate, endDate) = (endDate, startDate);
        }

        double safeCloud = Math.Clamp(maxCloudCover, 0.0, 100.0);
        return new ImageryScene(
            Id: $"cdse-s2-{startDate:yyyyMMdd}-{endDate:yyyyMMdd}",
            Source: ImagerySource.CopernicusCdse,
            AcquiredUtc: new DateTimeOffset(endDate.Year, endDate.Month, endDate.Day, 0, 0, 0, TimeSpan.Zero),
            CloudCover: safeCloud,
            Platform: "Copernicus CDSE Sentinel-2 L2A",
            Title: $"CDSE Sentinel-2 L2A ({startDate:yyyy-MM-dd}~{endDate:yyyy-MM-dd})",
            IsMosaic: true,
            MosaicStartDate: startDate,
            MosaicEndDate: endDate,
            MosaicMaxCloud: safeCloud);
    }

    public void InvalidateTokenCache()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _tokenLock.Wait();
        try
        {
            _cachedToken = null;
            _cachedTokenExpiresUtc = DateTimeOffset.MinValue;
            _cachedCredFingerprint = null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<(bool Ok, string Message)> ValidateCredentialsAsync(
        CdseCredentials credentials,
        CancellationToken cancellationToken)
    {
        if (!credentials.IsConfigured)
        {
            return (false, CdseNotConfiguredException.DefaultGuidanceMessage);
        }

        try
        {
            _ = await GetAccessTokenAsync(credentials, forceRefresh: true, cancellationToken).ConfigureAwait(false);
            return (true, $"哥白尼 CDSE 密钥验证通过（Client ID: {CdseCredentials.MaskClientId(credentials.ClientId)}）。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            string safe = SanitizeSensitiveText(ex.Message, credentials.ClientSecret, _cachedToken);
            return (false, safe);
        }
    }

    public async Task<string> GetAccessTokenAsync(
        CdseCredentials credentials,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        TokenAcquisitionResult result = await AcquireTokenCoreAsync(credentials, forceRefresh, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.Token))
        {
            return result.Token;
        }

        if (result.IsInvalidData)
        {
            throw new InvalidDataException(result.SafeErrorDetail ?? "哥白尼 CDSE OAuth2 响应无效。");
        }

        HttpStatusCode status = result.StatusCode ?? HttpStatusCode.InternalServerError;
        throw new HttpRequestException(
            $"哥白尼 CDSE OAuth2 鉴权失败 (HTTP {(int)status}): {result.SafeErrorDetail}",
            null,
            result.StatusCode);
    }

    private readonly record struct TokenAcquisitionResult(
        string? Token,
        HttpStatusCode? StatusCode = null,
        string? SafeErrorDetail = null,
        bool IsInvalidData = false);

    private async Task<TokenAcquisitionResult> AcquireTokenCoreAsync(
        CdseCredentials credentials,
        bool forceRefresh,
        CancellationToken cancellationToken,
        string? extraRedactionToken1 = null,
        string? extraRedactionToken2 = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!credentials.IsConfigured)
        {
            throw new CdseNotConfiguredException();
        }

        string fingerprint = ComputeCredentialFingerprint(credentials);
        DateTimeOffset now = _utcNow();
        if (!forceRefresh &&
            _cachedToken is not null &&
            string.Equals(_cachedCredFingerprint, fingerprint, StringComparison.Ordinal) &&
            now < _cachedTokenExpiresUtc - RefreshLeadTime)
        {
            return new TokenAcquisitionResult(_cachedToken);
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            now = _utcNow();
            if (!forceRefresh &&
                _cachedToken is not null &&
                string.Equals(_cachedCredFingerprint, fingerprint, StringComparison.Ordinal) &&
                now < _cachedTokenExpiresUtc - RefreshLeadTime)
            {
                return new TokenAcquisitionResult(_cachedToken);
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = credentials.ClientId.Trim(),
                    ["client_secret"] = credentials.ClientSecret.Trim(),
                }),
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string snippet = FormatErrorSnippet(body, 200, credentials.ClientSecret, extraRedactionToken1, extraRedactionToken2, _cachedToken);
                return new TokenAcquisitionResult(
                    Token: null,
                    StatusCode: resp.StatusCode,
                    SafeErrorDetail: snippet,
                    IsInvalidData: false);
            }

            string? token = null;
            double expiresIn = 600.0;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return new TokenAcquisitionResult(
                        Token: null,
                        StatusCode: resp.StatusCode,
                        SafeErrorDetail: "哥白尼 CDSE OAuth2 返回内容不是有效的 JSON 对象。",
                        IsInvalidData: true);
                }

                if (doc.RootElement.TryGetProperty("access_token", out JsonElement tokEl) &&
                    tokEl.ValueKind == JsonValueKind.String)
                {
                    token = tokEl.GetString();
                }

                if (doc.RootElement.TryGetProperty("expires_in", out JsonElement expEl) &&
                    expEl.ValueKind == JsonValueKind.Number &&
                    expEl.TryGetDouble(out double parsedExp) &&
                    double.IsFinite(parsedExp) &&
                    parsedExp > 0)
                {
                    expiresIn = parsedExp;
                }
            }
            catch (JsonException)
            {
                return new TokenAcquisitionResult(
                    Token: null,
                    StatusCode: resp.StatusCode,
                    SafeErrorDetail: "哥白尼 CDSE OAuth2 返回内容不是有效的 JSON。",
                    IsInvalidData: true);
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                return new TokenAcquisitionResult(
                    Token: null,
                    StatusCode: resp.StatusCode,
                    SafeErrorDetail: "哥白尼 CDSE OAuth2 响应缺少有效的访问令牌。",
                    IsInvalidData: true);
            }

            _cachedToken = token;
            _cachedTokenExpiresUtc = now.AddSeconds(expiresIn);
            _cachedCredFingerprint = fingerprint;
            return new TokenAcquisitionResult(token);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<byte[]?> FetchTileAsync(
        CdseCredentials credentials,
        int z,
        int x,
        int y,
        DateOnly startDate,
        DateOnly endDate,
        double maxCloudCover,
        RenderPreset preset,
        CancellationToken cancellationToken)
    {
        StreamingTileFetchResult result = await FetchTileDetailedAsync(
            credentials,
            z,
            x,
            y,
            startDate,
            endDate,
            maxCloudCover,
            preset,
            cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? result.Bytes : null;
    }

    public async Task<StreamingTileFetchResult> FetchTileDetailedAsync(
        CdseCredentials credentials,
        int z,
        int x,
        int y,
        DateOnly startDate,
        DateOnly endDate,
        double maxCloudCover,
        RenderPreset preset,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return StreamingTileFetchResult.Failure(StreamingTileFailureCategory.None, null);
        }

        if (z < MinZoomLevel || z > MaxZoomLevel)
        {
            return StreamingTileFetchResult.Failure(StreamingTileFailureCategory.None, null);
        }

        long n = 1L << z;
        if (x < 0 || x >= n || y < 0 || y >= n)
        {
            return StreamingTileFetchResult.Failure(StreamingTileFailureCategory.None, null);
        }

        if (!credentials.IsConfigured)
        {
            return StreamingTileFetchResult.Failure(
                StreamingTileFailureCategory.AuthFailed,
                "未配置 CDSE 密钥，请检查或重新保存 CDSE 密钥");
        }

        double tileMeters = (2.0 * HalfWorldMeters) / n;
        double minX = -HalfWorldMeters + x * tileMeters;
        double maxX = -HalfWorldMeters + (x + 1) * tileMeters;
        double maxY = HalfWorldMeters - y * tileMeters;
        double minY = HalfWorldMeters - (y + 1) * tileMeters;

        string payload = BuildProcessPayloadJson(
            [minX, minY, maxX, maxY],
            Epsg3857CrsUri,
            startDate,
            endDate,
            maxCloudCover,
            TilePixelSize,
            TilePixelSize,
            "image/png",
            preset);

        string? firstToken = null;
        string? secondToken = null;

        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool forceRefresh = attempt > 0;
                TokenAcquisitionResult tokenResult = await AcquireTokenCoreAsync(
                    credentials,
                    forceRefresh,
                    cancellationToken,
                    firstToken,
                    secondToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(tokenResult.Token))
                {
                    if (tokenResult.IsInvalidData)
                    {
                        return StreamingTileFetchResult.Failure(
                            StreamingTileFailureCategory.AuthFailed,
                            "OAuth 换票失败（令牌响应无效），请检查或重新保存 CDSE 密钥");
                    }

                    return ClassifyOAuthHttpFailure(tokenResult.StatusCode);
                }

                string token = tokenResult.Token;
                if (attempt == 0)
                {
                    firstToken = token;
                }
                else
                {
                    secondToken = token;
                }

                using var req = new HttpRequestMessage(HttpMethod.Post, ProcessEndpoint)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/png"));

                using HttpResponseMessage resp = await _http.SendAsync(
                    req,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    // Never forward server free-form response body into tile diagnostics; classify strictly by HTTP status code.
                    return ClassifyProcessHttpFailure(resp.StatusCode);
                }

                byte[] bodyBytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if (bodyBytes.Length < 8 || !PurePngEncoder.HasPngSignature(bodyBytes))
                {
                    return StreamingTileFetchResult.Failure(
                        StreamingTileFailureCategory.InvalidResponse,
                        "返回瓦片异常（非有效 PNG）");
                }

                return StreamingTileFetchResult.Success(bodyBytes);
            }

            return StreamingTileFetchResult.Failure(
                StreamingTileFailureCategory.AuthFailed,
                "鉴权失败（HTTP 401），请检查或重新保存 CDSE 密钥");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return StreamingTileFetchResult.Failure(StreamingTileFailureCategory.None, null);
            }

            return StreamingTileFetchResult.Failure(
                StreamingTileFailureCategory.TimeoutOrNetwork,
                "连接超时或网络异常，将自动冷却后重试");
        }
        catch (TimeoutException)
        {
            return StreamingTileFetchResult.Failure(
                StreamingTileFailureCategory.TimeoutOrNetwork,
                "连接超时或网络异常，将自动冷却后重试");
        }
        catch (CdseNotConfiguredException)
        {
            return StreamingTileFetchResult.Failure(
                StreamingTileFailureCategory.AuthFailed,
                "未配置 CDSE 密钥，请检查或重新保存 CDSE 密钥");
        }
        catch (HttpRequestException ex)
        {
            if (ex.StatusCode is HttpStatusCode status)
            {
                return ClassifyProcessHttpFailure(status);
            }

            return StreamingTileFetchResult.Failure(
                StreamingTileFailureCategory.TimeoutOrNetwork,
                "连接超时或网络异常，将自动冷却后重试");
        }
        catch (ObjectDisposedException)
        {
            return StreamingTileFetchResult.Failure(StreamingTileFailureCategory.None, null);
        }
        catch (Exception)
        {
            return StreamingTileFetchResult.Failure(
                StreamingTileFailureCategory.Other,
                "瓦片请求发生异常，将自动冷却后重试");
        }
    }

    private static StreamingTileFetchResult ClassifyOAuthHttpFailure(HttpStatusCode? statusCode)
    {
        if (statusCode is not HttpStatusCode status)
        {
            return StreamingTileFetchResult.Failure(
                StreamingTileFailureCategory.TimeoutOrNetwork,
                "连接超时或网络异常，将自动冷却后重试");
        }

        int code = (int)status;
        (StreamingTileFailureCategory category, string message) = status switch
        {
            HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                (StreamingTileFailureCategory.AuthFailed, $"OAuth 换票失败（HTTP {code}），请检查或重新保存 CDSE 密钥"),
            HttpStatusCode.TooManyRequests =>
                (StreamingTileFailureCategory.RateLimited, "请求触发限流（HTTP 429），将自动冷却后重试"),
            _ when code >= 500 && code <= 599 =>
                (StreamingTileFailureCategory.ServerError, $"服务临时不可用（HTTP {code}），将自动冷却后重试"),
            _ when code >= 400 && code <= 499 =>
                (StreamingTileFailureCategory.InvalidResponse, $"OAuth 换票响应异常（HTTP {code}）"),
            _ =>
                (StreamingTileFailureCategory.Other, $"OAuth 换票异常（HTTP {code}）"),
        };

        return StreamingTileFetchResult.Failure(category, message);
    }

    private static StreamingTileFetchResult ClassifyProcessHttpFailure(HttpStatusCode status)
    {
        int code = (int)status;
        (StreamingTileFailureCategory category, string message) = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                (StreamingTileFailureCategory.AuthFailed, $"鉴权失败（HTTP {code}），请检查或重新保存 CDSE 密钥"),
            HttpStatusCode.TooManyRequests =>
                (StreamingTileFailureCategory.RateLimited, "请求触发限流（HTTP 429），将自动冷却后重试"),
            _ when code >= 500 && code <= 599 =>
                (StreamingTileFailureCategory.ServerError, $"服务临时不可用（HTTP {code}），将自动冷却后重试"),
            _ when code >= 400 && code <= 499 =>
                (StreamingTileFailureCategory.InvalidResponse, $"返回瓦片异常（HTTP {code}）"),
            _ =>
                (StreamingTileFailureCategory.Other, $"瓦片请求异常（HTTP {code}）"),
        };

        return StreamingTileFetchResult.Failure(category, message);
    }

    public async Task<RenderedImagery> RenderPreviewAsync(
        CdseCredentials credentials,
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        int maxEdgePx,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!credentials.IsConfigured)
        {
            throw new CdseNotConfiguredException();
        }

        if (!bbox.IsValid)
        {
            throw new ArgumentException("Invalid WGS84 bounding box.", nameof(bbox));
        }

        DateOnly endDate = scene.MosaicEndDate ?? DateOnly.FromDateTime(scene.AcquiredUtc.UtcDateTime);
        DateOnly startDate = scene.MosaicStartDate ?? endDate.AddMonths(-5);
        double maxCloud = scene.MosaicMaxCloud ?? 20.0;
        (int width, int height) = bbox.ComputePixelSize(maxEdgePx, PluginSettings.PreviewHardCapPx);

        progress?.Report($"正在通过哥白尼 CDSE Process API 渲染 {ImageryLabels.GetPresetCode(preset)}…");
        string payload = BuildProcessPayloadJson(
            [bbox.MinLon, bbox.MinLat, bbox.MaxLon, bbox.MaxLat],
            Epsg4326CrsUri,
            startDate,
            endDate,
            maxCloud,
            width,
            height,
            "image/png",
            preset);

        byte[] bytes = await SendProcessApiAsync(credentials, payload, "image/png", cancellationToken).ConfigureAwait(false);
        if (!PurePngEncoder.HasPngSignature(bytes))
        {
            throw new InvalidDataException("哥白尼 CDSE Process API 返回内容不是有效的 PNG 影像。");
        }

        string note = string.Format(
            CultureInfo.InvariantCulture,
            "哥白尼 CDSE 官方 S2 L2A (leastCC) · {0} · {1:yyyy-MM-dd}~{2:yyyy-MM-dd} · {3}×{4}px",
            ImageryLabels.GetPresetCode(preset),
            startDate,
            endDate,
            width,
            height);

        // XyzTileUrlTemplate MUST remain null for authenticated CDSE POST endpoints (never leak tokens into URLs).
        return new RenderedImagery(bytes, width, height, scene, preset, bbox, "EPSG:4326", note, XyzTileUrlTemplate: null);
    }

    public async Task<ExportResult> ExportGeoTiffAsync(
        CdseCredentials credentials,
        ImageryScene scene,
        GeoBoundingBox bbox,
        RenderPreset preset,
        int maxEdgePx,
        string outputDirectory,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!credentials.IsConfigured)
        {
            throw new CdseNotConfiguredException();
        }

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        }

        DateOnly endDate = scene.MosaicEndDate ?? DateOnly.FromDateTime(scene.AcquiredUtc.UtcDateTime);
        DateOnly startDate = scene.MosaicStartDate ?? endDate.AddMonths(-5);
        double maxCloud = scene.MosaicMaxCloud ?? 20.0;
        (int width, int height) = bbox.ComputePixelSize(maxEdgePx, PluginSettings.ExportHardCapPx);

        progress?.Report("正在从哥白尼 CDSE 导出 GeoTIFF…");
        string payload = BuildProcessPayloadJson(
            [bbox.MinLon, bbox.MinLat, bbox.MaxLon, bbox.MaxLat],
            Epsg4326CrsUri,
            startDate,
            endDate,
            maxCloud,
            width,
            height,
            "image/tiff",
            preset);

        byte[] bytes = await SendProcessApiAsync(credentials, payload, "image/tiff", cancellationToken).ConfigureAwait(false);
        if (!PurePngEncoder.HasTiffSignature(bytes))
        {
            throw new InvalidDataException("哥白尼 CDSE Process API 返回内容不是有效的 GeoTIFF 文件。");
        }

        await Task.Run(() => Directory.CreateDirectory(outputDirectory), cancellationToken).ConfigureAwait(false);
        string presetCode = ImageryLabels.GetPresetCode(preset);
        string fileName = $"CDSE_S2_{startDate:yyyyMMdd}_{endDate:yyyyMMdd}_{presetCode}.tif";
        string fullPath = Path.Combine(outputDirectory, fileName);
        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken).ConfigureAwait(false);

        return new ExportResult(
            PrimaryFilePath: fullPath,
            SidecarFiles: [],
            Width: width,
            Height: height,
            Crs: "EPSG:4326",
            Bbox: bbox,
            PrimaryFileBytes: bytes.LongLength,
            FormatNote: "哥白尼 CDSE 官方 Sentinel-2 L2A GeoTIFF (EPSG:4326，可直接拖入 GeoPreviewer 主画布)");
    }

    public static string BuildProcessPayloadJson(
        double[] bbox,
        string crsUri,
        DateOnly startDate,
        DateOnly endDate,
        double maxCloudCoverage,
        int width,
        int height,
        string mimeType,
        RenderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(bbox);
        if (bbox.Length != 4)
        {
            throw new ArgumentException("bbox must have 4 elements.", nameof(bbox));
        }

        if (endDate < startDate)
        {
            (startDate, endDate) = (endDate, startDate);
        }

        int safeW = Math.Clamp(width, 64, PluginSettings.ExportHardCapPx);
        int safeH = Math.Clamp(height, 64, PluginSettings.ExportHardCapPx);
        double safeCloud = Math.Clamp(maxCloudCoverage, 0.0, 100.0);

        var payload = new Dictionary<string, object>
        {
            ["input"] = new Dictionary<string, object>
            {
                ["bounds"] = new Dictionary<string, object>
                {
                    ["bbox"] = bbox,
                    ["properties"] = new Dictionary<string, object>
                    {
                        ["crs"] = crsUri,
                    },
                },
                ["data"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = CollectionId,
                        ["dataFilter"] = new Dictionary<string, object>
                        {
                            ["timeRange"] = new Dictionary<string, string>
                            {
                                ["from"] = $"{startDate:yyyy-MM-dd}T00:00:00Z",
                                ["to"] = $"{endDate:yyyy-MM-dd}T23:59:59Z",
                            },
                            ["maxCloudCoverage"] = safeCloud,
                            ["mosaickingOrder"] = "leastCC",
                        },
                    },
                },
            },
            ["output"] = new Dictionary<string, object>
            {
                ["width"] = safeW,
                ["height"] = safeH,
                ["responses"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["identifier"] = "default",
                        ["format"] = new Dictionary<string, string>
                        {
                            ["type"] = mimeType,
                        },
                    },
                },
            },
            ["evalscript"] = GetEvalscript(preset),
        };

        return JsonSerializer.Serialize(payload);
    }

    public static string GetEvalscript(RenderPreset preset) => preset switch
    {
        RenderPreset.TrueColor =>
            "//VERSION=3\n" +
            "function setup(){return{input:[\"B04\",\"B03\",\"B02\",\"dataMask\"],output:{bands:3}};}\n" +
            "function evaluatePixel(s){if(s.dataMask===0)return[0,0,0];return[Math.min(1,s.B04*2.5),Math.min(1,s.B03*2.5),Math.min(1,s.B02*2.5)];}",

        RenderPreset.FalseColor =>
            "//VERSION=3\n" +
            "function setup(){return{input:[\"B08\",\"B04\",\"B03\",\"dataMask\"],output:{bands:3}};}\n" +
            "function evaluatePixel(s){if(s.dataMask===0)return[0,0,0];return[Math.min(1,s.B08*2.5),Math.min(1,s.B04*2.5),Math.min(1,s.B03*2.5)];}",

        RenderPreset.Swir =>
            "//VERSION=3\n" +
            "function setup(){return{input:[\"B12\",\"B08\",\"B04\",\"dataMask\"],output:{bands:3}};}\n" +
            "function evaluatePixel(s){if(s.dataMask===0)return[0,0,0];return[Math.min(1,s.B12*2.5),Math.min(1,s.B08*2.5),Math.min(1,s.B04*2.5)];}",

        RenderPreset.Ndvi =>
            "//VERSION=3\n" +
            "function setup(){return{input:[\"B08\",\"B04\",\"dataMask\"],output:{bands:3}};}\n" +
            "function evaluatePixel(s){if(s.dataMask===0)return[0,0,0];let v=(s.B08-s.B04)/(s.B08+s.B04+1e-6);return colorBlend(v,[-0.2,0.0,0.2,0.4,0.6,0.8],[[0.65,0.0,0.15],[0.96,0.43,0.26],[0.99,0.88,0.55],[0.65,0.85,0.42],[0.10,0.60,0.31],[0.0,0.41,0.22]]);}",

        RenderPreset.Ndwi =>
            "//VERSION=3\n" +
            "function setup(){return{input:[\"B03\",\"B08\",\"dataMask\"],output:{bands:3}};}\n" +
            "function evaluatePixel(s){if(s.dataMask===0)return[0,0,0];let v=(s.B03-s.B08)/(s.B03+s.B08+1e-6);return colorBlend(v,[-0.5,-0.1,0.0,0.2,0.5],[[0.97,0.98,1.0],[0.78,0.86,0.94],[0.42,0.68,0.84],[0.13,0.44,0.71],[0.03,0.19,0.42]]);}",

        RenderPreset.Nbr =>
            "//VERSION=3\n" +
            "function setup(){return{input:[\"B08\",\"B12\",\"dataMask\"],output:{bands:3}};}\n" +
            "function evaluatePixel(s){if(s.dataMask===0)return[0,0,0];let v=(s.B08-s.B12)/(s.B08+s.B12+1e-6);return colorBlend(v,[-0.5,-0.1,0.1,0.35,0.6,0.8],[[0.65,0.0,0.15],[0.96,0.43,0.26],[0.99,0.88,0.55],[0.65,0.85,0.42],[0.10,0.60,0.31],[0.0,0.41,0.22]]);}",

        _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unsupported render preset."),
    };

    public static string SanitizeSensitiveText(string? raw, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        string text = raw;
        if (secrets is not null)
        {
            foreach (string? secret in secrets)
            {
                if (string.IsNullOrWhiteSpace(secret))
                {
                    continue;
                }

                string trimmed = secret.Trim();
                text = RedactSecretWithEquivalentEncodings(text, trimmed);
            }
        }

        text = BearerTokenRegex().Replace(text, "Bearer [REDACTED]");
        text = AuthHeaderBasicRegex().Replace(text, "$1[REDACTED]");
        text = JsonSecretFieldRegex().Replace(text, "$1\"[REDACTED]\"");
        text = KeyValueSecretRegex().Replace(text, "$1[REDACTED]");
        return text;
    }

    private static string RedactSecretWithEquivalentEncodings(string text, string trimmedSecret)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(trimmedSecret))
        {
            return text;
        }

        text = text.Replace(trimmedSecret, "[REDACTED]", StringComparison.Ordinal);

        string uriEscapedUpper = Uri.EscapeDataString(trimmedSecret);
        if (!string.Equals(uriEscapedUpper, trimmedSecret, StringComparison.Ordinal))
        {
            text = text.Replace(uriEscapedUpper, "[REDACTED]", StringComparison.Ordinal);
            string uriEscapedLower = LowercasePercentHex(uriEscapedUpper);
            if (!string.Equals(uriEscapedLower, uriEscapedUpper, StringComparison.Ordinal))
            {
                text = text.Replace(uriEscapedLower, "[REDACTED]", StringComparison.Ordinal);
            }
        }

        string jsonEscaped = JsonEncodedText.Encode(trimmedSecret).ToString();
        if (!string.Equals(jsonEscaped, trimmedSecret, StringComparison.Ordinal))
        {
            text = text.Replace(jsonEscaped, "[REDACTED]", StringComparison.Ordinal);
        }

        string slashQuoteEscaped = trimmedSecret
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("/", "\\/", StringComparison.Ordinal);
        if (!string.Equals(slashQuoteEscaped, trimmedSecret, StringComparison.Ordinal) &&
            !string.Equals(slashQuoteEscaped, jsonEscaped, StringComparison.Ordinal))
        {
            text = text.Replace(slashQuoteEscaped, "[REDACTED]", StringComparison.Ordinal);
        }

        if (trimmedSecret.Length <= 512)
        {
            try
            {
                string pattern = BuildEncodingEquivalentSecretPattern(trimmedSecret);
                text = Regex.Replace(text, pattern, "[REDACTED]", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
            }
            catch (RegexMatchTimeoutException)
            {
                // Fall back to direct replacements above if an adversarial input hits timeout.
            }
        }

        return text;
    }

    private static string LowercasePercentHex(string uriEncoded)
    {
        if (!uriEncoded.Contains('%', StringComparison.Ordinal))
        {
            return uriEncoded;
        }

        char[] chars = uriEncoded.ToCharArray();
        for (int i = 0; i + 2 < chars.Length; i++)
        {
            if (chars[i] == '%')
            {
                chars[i + 1] = char.ToLowerInvariant(chars[i + 1]);
                chars[i + 2] = char.ToLowerInvariant(chars[i + 2]);
                i += 2;
            }
        }

        return new string(chars);
    }

    private static string BuildEncodingEquivalentSecretPattern(string secret)
    {
        var sb = new StringBuilder(secret.Length * 24);
        foreach (char c in secret)
        {
            AppendCharEncodingEquivalents(sb, c);
        }

        return sb.ToString();
    }

    private static void AppendCharEncodingEquivalents(StringBuilder sb, char c)
    {
        var alts = new List<string>(8);

        // Put longer escape sequences before single-character literal to keep matching deterministic and fast.
        switch (c)
        {
            case '/':
                alts.Add(@"\\{1,2}/");
                break;
            case '\\':
                alts.Add(@"\\{2,4}");
                break;
            case '"':
                alts.Add(@"\\{1,2}""");
                break;
            case '\b':
                alts.Add(@"\\{1,2}b");
                break;
            case '\f':
                alts.Add(@"\\{1,2}f");
                break;
            case '\n':
                alts.Add(@"\\{1,2}n");
                break;
            case '\r':
                alts.Add(@"\\{1,2}r");
                break;
            case '\t':
                alts.Add(@"\\{1,2}t");
                break;
            case '&':
                alts.Add("&amp;");
                break;
        }

        string hex4 = ((int)c).ToString("X4", CultureInfo.InvariantCulture);
        alts.Add(@"\\{1,2}u" + BuildCaseInsensitiveHexPattern(hex4));

        byte[] utf8 = Encoding.UTF8.GetBytes([c]);
        var pct = new StringBuilder(utf8.Length * 12);
        foreach (byte b in utf8)
        {
            pct.Append("%(?:25)?");
            pct.Append(BuildCaseInsensitiveHexPattern(b.ToString("X2", CultureInfo.InvariantCulture)));
        }

        alts.Add(pct.ToString());

        if (c == ' ')
        {
            alts.Add(@"\+");
        }

        alts.Add(Regex.Escape(c.ToString()));

        sb.Append("(?:");
        for (int i = 0; i < alts.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('|');
            }

            sb.Append(alts[i]);
        }

        sb.Append(')');
    }

    private static string BuildCaseInsensitiveHexPattern(string upperHex)
    {
        var sb = new StringBuilder(upperHex.Length * 4);
        foreach (char h in upperHex)
        {
            if (h is >= 'A' and <= 'F')
            {
                char lower = (char)(h + ('a' - 'A'));
                sb.Append('[').Append(h).Append(lower).Append(']');
            }
            else
            {
                sb.Append(h);
            }
        }

        return sb.ToString();
    }

    internal static string FormatErrorSnippet(string? rawBody, int maxLength, params string?[] secrets)
    {
        if (string.IsNullOrWhiteSpace(rawBody) || maxLength <= 0)
        {
            return string.Empty;
        }

        if (TryExtractSafeJsonErrorDetail(rawBody, out string? extractedJsonError))
        {
            if (string.IsNullOrWhiteSpace(extractedJsonError))
            {
                return "（服务端未返回可读错误详情）";
            }

            string safeJsonDetail = SanitizeSensitiveText(extractedJsonError, secrets);
            return TruncateSnippet(safeJsonDetail, maxLength);
        }

        string sanitizedFull = SanitizeSensitiveText(rawBody, secrets);
        return TruncateSnippet(sanitizedFull, maxLength);
    }

    private static bool TryExtractSafeJsonErrorDetail(string rawBody, out string? detail)
    {
        detail = null;
        string candidate = rawBody.TrimStart('\uFEFF');
        ReadOnlySpan<char> trimmed = candidate.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '{')
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(candidate);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var parts = new List<string>(4);
            AppendSafeJsonStringField(root, "error", parts);
            if (TryGetPropertyIgnoreCase(root, "error", out JsonElement errorObj) &&
                errorObj.ValueKind == JsonValueKind.Object)
            {
                AppendSafeJsonStringField(errorObj, "code", parts);
                AppendSafeJsonStringField(errorObj, "reason", parts);
                AppendSafeJsonStringField(errorObj, "error_description", parts);
                AppendSafeJsonStringField(errorObj, "message", parts);
                AppendSafeJsonStringField(errorObj, "detail", parts);
            }

            AppendSafeJsonStringField(root, "code", parts);
            AppendSafeJsonStringField(root, "reason", parts);
            AppendSafeJsonStringField(root, "error_description", parts);
            AppendSafeJsonStringField(root, "message", parts);
            AppendSafeJsonStringField(root, "detail", parts);

            detail = parts.Count > 0 ? string.Join(": ", parts) : string.Empty;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void AppendSafeJsonStringField(JsonElement obj, string propertyName, List<string> parts)
    {
        if (!TryGetPropertyIgnoreCase(obj, propertyName, out JsonElement el) ||
            el.ValueKind != JsonValueKind.String)
        {
            return;
        }

        string? value = el.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string trimmed = value.Trim();
        foreach (string existing in parts)
        {
            if (string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        parts.Add(trimmed);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private async Task<byte[]> SendProcessApiAsync(
        CdseCredentials credentials,
        string payloadJson,
        string acceptMime,
        CancellationToken cancellationToken)
    {
        string? firstToken = null;
        string? secondToken = null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool forceRefresh = attempt > 0;
            string token = await GetAccessTokenAsync(credentials, forceRefresh, cancellationToken).ConfigureAwait(false);
            if (attempt == 0) firstToken = token;
            else secondToken = token;

            using var req = new HttpRequestMessage(HttpMethod.Post, ProcessEndpoint)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptMime));

            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue;
            }

            byte[] bodyBytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string rawErr = Encoding.UTF8.GetString(bodyBytes);
                string safeErr = FormatErrorSnippet(rawErr, 240, credentials.ClientSecret, firstToken, secondToken, Volatile.Read(ref _cachedToken));
                throw new HttpRequestException(
                    $"哥白尼 CDSE Process API 请求失败 (HTTP {(int)resp.StatusCode}): {safeErr}",
                    null,
                    resp.StatusCode);
            }

            return bodyBytes;
        }

        throw new HttpRequestException("哥白尼 CDSE Process API 鉴权失败 (HTTP 401)。", null, HttpStatusCode.Unauthorized);
    }

    private static string ComputeCredentialFingerprint(CdseCredentials creds)
    {
        byte[] input = Encoding.UTF8.GetBytes($"{creds.ClientId.Trim()}\0{creds.ClientSecret.Trim()}");
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static string TruncateSnippet(string text, int maxLen) =>
        text.Length > maxLen ? text[..maxLen] : text;

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(\bAuthorization\s*:\s*Basic\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderBasicRegex();

    [GeneratedRegex(@"(""(?:access_token|refresh_token|client_secret|id_token|password|passwd|authorization|client_assertion|api_key|apikey|secret)""\s*:\s*)""(?:\\[\s\S]|[^""\\])*\\?(?:""|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretFieldRegex();

    [GeneratedRegex(@"(\b(?:access_token|refresh_token|client_secret|id_token|password|passwd|client_assertion|api_key|apikey)\s*=\s*)(?!\[REDACTED\])(?:""(?:\\[\s\S]|[^""\\])*\\?(?:""|$)|'(?:\\[\s\S]|[^'\\])*\\?(?:'|$)|[^&\s""'}\],;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _cachedToken = null;
            _cachedCredFingerprint = null;
            _tokenLock.Dispose();
        }
    }
}
