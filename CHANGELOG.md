# Changelog

## v0.0.10 (2026-12-26)

- **CDSE streaming tile failure diagnostics & status-bar surfacing (T6)**: Eliminated silent tile failure swallowing in `CopernicusCdseClient` (`FetchTileDetailedAsync`) via structured, pre-truncation sanitized failure classification (`AuthFailed` for 401 post-refresh / 403 / OAuth auth failure, `RateLimited` for 429, `ServerError` for 5xx, `TimeoutOrNetwork`, `InvalidResponse` for invalid PNG / decode failure, with zero leakage of `client_secret` or OAuth tokens across truncation boundaries) wired through `MainMapBasemapOverlay` (per-`StreamKey` isolation, consecutive-failure threshold = 3, 10 s throttle with immediate category-change update, auto-recovery & clean reset on source switch / disable / dispose) to `ImageryPanelControl` status bar (`⚠ CDSE 瓦片加载受阻：…`) without clobbering newer user status messages.
- **FileGDB sparse tableId probing, GeoPreviewer 5.0.3 Z/M compatibility & isolated build guards (T5)**: Expanded `RoiResolver` `tableId` probing to `0..256` without premature break, added invalid-schema response guard (preventing fake `tableId=0` caching while preserving unnamed `row_count` fallback) and explicit `layer` retry, hardened 3D/4D Z/M coordinates, 6-element extents, and direct `coordinates` geometry parsing for GeoPreviewer `5.0.3`, and added `-Plugin`/`-DistDir` build isolation plus exact DLL + unpacked `plugin.json` privacy scanning in `build_and_pack.ps1`.

## v0.0.9 (2026-12-26)

- **Source-adaptive temporal range selector (Scheme A)**: Replaced manual start/end date text inputs with a unified "时间范围" preset dropdown (`近 30 天`, `近 3 个月`, `近 6 个月`, `近 1 年`, `全部存档`, `按年份（生长季 5–10月）`, `按年份（全年）`, `自定义日期…`) with source-specific year bounds and growing-season presets; switched `哥白尼 S2 年度无云 (EOX)` to a direct target-year dropdown (`2025`–`2017`) with date-range filtering and boundary clamping in `ImageryService`; added an expandable dual Avalonia `CalendarDatePicker` for custom ranges with `start <= end` validation and full UI synchronization when auto-matching layer years or feature dates.
- **Security & GeoMarket compliance cleanup**: Removed plaintext `cdse_client_secret` and `cdse_client_id` from `plugin.json` `contributes.settings` (converging optional CDSE OAuth2 credentials to local private `cdse_credentials.json` and `CDSE_CLIENT_ID` / `CDSE_CLIENT_SECRET` environment variables while keeping crash-free compatibility with legacy host setting snapshots); added `"author": "aduhappy"` manifest metadata.

## v0.0.8 (2026-12-15)

- **Universal streaming main-map tile engine**: Extended `MainMapBasemapOverlay` to support `{level}/{row}/{col}`, `{z}/{y}/{x}`, `{z}/{x}/{y}` templates and pluggable async `POST` tile fetchers with per-stream cache isolation, per-source zoom bounds, off-lock bitmap creation, and bounded 7 s failure-cooldown self-healing (transient network/429 failures no longer stick as blank tiles).
- **Zero-login Copernicus S2 Annual Cloudless (EOX 2017–2025)**: Added `哥白尼 S2 年度无云 (EOX)` covering 2017–2025 with automatic layer-year matching, live main-map streaming, preview stitching, GeoTIFF export, and XYZ URL copy.
- **Default multi-scene streaming mosaic & growing-season matching**: Upgraded Planetary Computer Sentinel-2 L2A / Landsat to default-select multi-scene streaming mosaic tiles (`Z9–Z14` / `Z8–Z14`) to eliminate single-MGRS half-frame truncation and black borders; extended layer-year matching across all sources with automatic snow-free growing season (`5/1–10/15`).
- **Optional-key Copernicus CDSE**: Added `哥白尼 CDSE (官方 S2 · 密钥)` with optional settings + masked panel credentials UI, OAuth2 `client_credentials` token caching & 401 retry, Process API 6-preset Evalscripts, and strict secret/token redaction.
- **Compact 4-button quick-switch bar**: `Wayback 高分`, `S2 无云(年)`, `S2 镶嵌`, `S2 SWIR`.

## v0.0.7 (2026-12-14)

- Enabled main-map custom basemap replacement by default when supported by host (zero draw calls before imagery loads; immediate unregister when unchecked).
- Replaced 3-corner affine tile drawing on projected canvases with background inverse-projection grid resampling (`ProjectedBasemapResampler`) to eliminate triangular white wedge cracks on Albers/LCC/UTM/Gauss-Kruger canvases.
- Enforced exact `ContentKey` gating and immediate stale-frame clearing on same-source period/snapshot switches.

## v0.0.6 (2026-12-14)

- Added pure-C# cached forward/inverse ellipsoid projections (`Albers`, `UTM`, `Gauss-Kruger`, `Lambert Conformal Conic`, `Web Mercator`) to support custom basemap rendering on projected host map frames.

## v0.0.5 (2026-12-14)

- Adapted to GeoPreviewer 5.0.0 stable (`minApiVersion: "1.1"`): live custom basemap registration (`IMapExtensions.RegisterBasemap`), `viewport.get` / `viewport.changed` tracking, layer-year matching, `basemap.set` integration, multi-layer `tableId` probing, and full `MultiGeometry` envelope support.

## v0.0.4 (2026-12-13)

- Pure managed image decoding (`Avalonia.Media.Imaging.WriteableBitmap.Decode` + pure-C# PNG fallback) with zero P/Invoke imports and deterministic builds.
