using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using GeoPreviewer.Contracts.DataSources;
using GeoPreviewer.Contracts.Rendering;
using GeoPreviewer.PluginContracts;
using RemoteImageryPreview;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;
using RemoteImageryPreview.Services;
using RemoteImageryPreview.UI;

namespace RemoteImageryPreview.Tests;

internal static class Program
{
    private static readonly GeoBoundingBox PublicTestBbox = new(116.32, 39.88, 116.42, 39.96);
    private static readonly double[] AlbersTestExtent = [47805.2527, 3781855.8267, 156678.7691, 4200056.2005];
    private static readonly double[] Gap8K0Extent = [110.00, 30.00, 110.10, 30.10];
    private static readonly double[] Gap8K1Extent = [111.00, 31.00, 111.10, 31.10];
    private static readonly double[] Gap8K2Extent = [112.00, 32.00, 112.10, 32.10];
    private static readonly double[] Gap8K11Extent = [116.40, 39.90, 116.45, 39.95];
    private static readonly double[] Gap8PointCoord = [116.415, 39.915];
    private static readonly double[] Wgs3dExtent6 = [116.30, 39.88, 1200.0, 116.40, 39.96, 2400.0];
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static async Task<int> Main(string[] args)
    {
        bool runLive = args.Contains("--live", StringComparer.OrdinalIgnoreCase);
        string outDir = GetArg(args, "--out") ?? Path.Combine(Path.GetTempPath(), "remote-imagery-tests");
        string? reportPath = GetArg(args, "--report");

        Directory.CreateDirectory(outDir);

        var results = new List<TestCaseReport>();
        var liveArtifacts = new Dictionary<string, object?>();

        await RunTestAsync(results, "Unit.PluginContractAndLifecycle", TestPluginContractAndLifecycle);
        await RunTestAsync(results, "Unit.SettingsParsingAndCaps", TestSettingsParsingAndCaps);
        await RunTestAsync(results, "Unit.BoundingBoxAndPixelGuards", TestBoundingBoxAndPixelGuards);
        await RunTestAsync(results, "Unit.RoiManualAndInvalidCoords", TestRoiManualAndInvalidCoords);
        await RunTestAsync(results, "Unit.ShapefileBinaryHeaderDirectRead", () => TestShapefileBinaryHeaderDirectRead(outDir));
        await RunTestAsync(results, "Unit.RoiHostMockSelectionSchemaAndTransform", () => TestRoiHostMockAsync(outDir));
        await RunTestAsync(results, "Unit.PlanetaryComputerUrlAndPresetGuards", TestPlanetaryComputerUrlGuards);
        await RunTestAsync(results, "Unit.WaybackTileGridCapAndWorldFile", TestWaybackTileGridAndWorldFile);
        await RunTestAsync(results, "Unit.PurePngAndWicRoundtrip", TestPurePngAndWicRoundtrip);
        await RunTestAsync(results, "Unit.DebounceAndCtsLifecycleNoObjectDisposed", TestDebounceAndCtsLifecycleAsync);
        await RunTestAsync(results, "Unit.RoiCurrentLayerShapefileFallbackOffUiThreadAndCancel", () => TestRoiShapefileFallbackOffUiThreadAsync(outDir));
        await RunTestAsync(results, "Unit.RoiPrjMissingProbeCanceledThrowsOce", () => TestRoiPrjMissingProbeCanceledThrowsAsync(outDir));
        await RunTestAsync(results, "Unit.ProjectionFallbackAlbersUtmGkLambert", () => TestProjectionFallbackAsync(outDir));
        await RunTestAsync(results, "Unit.PureGeoTiffEncoderStructure", () => TestPureGeoTiffEncoder(outDir));
        await RunTestAsync(results, "Unit.VectorOverlayAndReticleRendering", TestVectorOverlayAndReticle);
        await RunTestAsync(results, "Unit.SelectionOverlayAlbersAndDateMatch", TestSelectionOverlayAndDateMatchAsync);
        await RunTestAsync(results, "Unit.YearOnlyExtractionAndCrsExclusion", TestYearOnlyExtractionAndCrsExclusionAsync);
        await RunTestAsync(results, "Unit.MultiTableIdProbeAndFullMultiGeometryEnvelope", TestMultiTableIdAndFullEnvelopeAsync);
        await RunTestAsync(results, "Unit.ViewportRpcAndHostBasemapYearSwitch", TestViewportAndBasemapSwitchAsync);
        await RunTestAsync(results, "Unit.ForwardInverseProjectionRoundTripAllCrs", TestForwardProjectionRoundTrip);
        await RunTestAsync(results, "Unit.ProjectedResamplerZeroCracksAndControlPointsAlbers", TestProjectedResamplerAlbersZeroCracksAndAccuracy);
        await RunTestAsync(results, "Unit.ProjectedResamplerStaticSnapshotAndOtherCrs", TestProjectedResamplerStaticSnapshotAndOtherCrs);
        await RunTestAsync(results, "Unit.DefaultMainMapBasemapLifecycleAndPreLoadGuard", TestDefaultMainMapBasemapLifecycleAsync);
        await RunTestAsync(results, "Unit.SameSourcePeriodSwitchClearsStaleWarpedFrame", TestSameSourcePeriodSwitchClearsStaleWarpedFrameAsync);
        await RunTestAsync(results, "Unit.CopernicusEoxCatalogUrlsAndYearClamping", () => TestCopernicusEoxCatalogUrlsAndYearClampingAsync(outDir));
        await RunTestAsync(results, "Unit.PcMosaicDefaultAndGenericStreamingSwitch", TestPcMosaicDefaultAndGenericStreamingSwitchAsync);
        await RunTestAsync(results, "Unit.GrowingSeasonAndTargetDateWindows", TestGrowingSeasonAndTargetDateWindows);
        await RunTestAsync(results, "Unit.CopernicusCdseOAuthProcessApiAndRedaction", () => TestCopernicusCdseOAuthProcessApiAndRedactionAsync(outDir));
        await RunTestAsync(results, "Unit.ProjectedResamplerTilePxGuardAndMinZoomBounds", TestProjectedResamplerTilePxGuardAndMinZoomBounds);
        await RunTestAsync(results, "Unit.TransientTileFailureCooldownAndSelfHeal", TestTransientTileFailureCooldownAndSelfHealAsync);
        await RunTestAsync(results, "Unit.TemporalRangePresetsAndArchiveBounds", TestTemporalRangePresetsAndArchiveBounds);
        await RunTestAsync(results, "Unit.CopernicusEoxDateRangeFilteringAndFallback", TestCopernicusEoxDateRangeFilteringAndFallbackAsync);
        await RunTestAsync(results, "Unit.CustomDatePickerResolutionAndValidation", TestCustomDatePickerResolutionAndValidation);
        await RunTestAsync(results, "Unit.TemporalAutoMatchUiSyncAndPanelState", TestTemporalAutoMatchUiSyncAndPanelStateAsync);
        await RunTestAsync(results, "Unit.CdseManifestCleanupAndLegacyCompat", () => TestCdseManifestCleanupAndLegacyCompat(outDir));
        await RunTestAsync(results, "Unit.StaleAsyncQueryDoesNotOverwriteNewerSourceOrYear", TestStaleAsyncQueryDoesNotOverwriteNewerSourceOrYear);
        await RunTestAsync(results, "Unit.WaybackLockedReleaseFilterExclusionAutoUnlocksConsistently", TestWaybackLockedReleaseFilterExclusionAutoUnlocksConsistentlyAsync);
        await RunTestAsync(results, "Unit.InvalidKeyboardDateValidationErrorBlocksRevertedQueryAndRecovers", TestInvalidKeyboardDateValidationErrorBlocksRevertedQueryAndRecoversAsync);
        await RunTestAsync(results, "Unit.UnconfiguredCdseReportsInvalidCustomDateBeforeMissingCreds", () => TestUnconfiguredCdseReportsInvalidCustomDateBeforeMissingCredsAsync(outDir));
        await RunTestAsync(results, "Unit.CdseAuthErrorCross200CharBoundaryRedaction", TestCdseAuthErrorCross200CharBoundaryRedactionAsync);
        await RunTestAsync(results, "Unit.WaybackMidFlightLockToggleKeepsLockSceneAndOverlayConsistent", TestWaybackMidFlightLockToggleKeepsLockSceneAndOverlayConsistent);
        await RunTestAsync(results, "Unit.EmptySearchClearsMainMapOverlayPreviewAndCopyButtons", TestEmptySearchClearsMainMapOverlayPreviewAndCopyButtons);
        await RunTestAsync(results, "Unit.WaybackPreviewDownloadLockToggleKeepsScenePreviewAndXyzConsistent", TestWaybackPreviewDownloadLockToggleKeepsScenePreviewAndXyzConsistent);
        await RunTestAsync(results, "Unit.OverlappingDelayedSearchCancelDoesNotAbortNewSceneRenderOnLock", TestOverlappingDelayedSearchCancelDoesNotAbortNewSceneRenderOnLock);
        await RunTestAsync(results, "Unit.SparseGap8FileGdbProbingFallbackAndExplicitRetry", TestSparseGap8FileGdbProbingFallbackAndExplicitRetryAsync);
        await RunTestAsync(results, "Unit.LargeTableIdBoundary256AndAllErrorNoCacheGuard", TestLargeTableIdBoundary256AndAllErrorNoCacheGuardAsync);
        await RunTestAsync(results, "Unit.InvalidLayerSchemaResponsesDoNotCacheFakeZeroAndPreserveRowCountFallback", TestInvalidLayerSchemaResponsesNoFakeZeroCacheAsync);
        await RunTestAsync(results, "Unit.GeoPreviewer503ZmCoordinatesDirectGeometryAndPipelines", TestGeoPreviewer503ZmCoordinatesDirectGeometryAndPipelinesAsync);
        await RunTestAsync(results, "Unit.CdseTileDetailedDiagnosticsClassificationAndRedaction", TestCdseTileDetailedDiagnosticsClassificationAndRedactionAsync);
        await RunTestAsync(results, "Unit.OverlayStreamingDiagnosticThresholdThrottleRecoveryAndIsolation", TestOverlayStreamingDiagnosticThresholdThrottleRecoveryAndIsolationAsync);
        await RunTestAsync(results, "Unit.PanelStatusBarStreamingDiagnosticLinkageAndNonClobber", () => TestPanelStatusBarStreamingDiagnosticLinkageAndNonClobber(outDir));

        if (runLive)
        {
            using var service = new ImageryService();
            await RunTestAsync(results, "Live.Sentinel2L2A_SearchPresetsAndGeoTiff", () => TestLiveSentinel2Async(service, outDir, liveArtifacts));
            await RunTestAsync(results, "Live.LandsatC2L2_SearchRgbAndGeoTiff", () => TestLiveLandsatAsync(service, outDir, liveArtifacts));
            await RunTestAsync(results, "Live.EsriWayback_CatalogAndTwoYearExport", () => TestLiveWaybackAsync(service, outDir, liveArtifacts));
            await RunTestAsync(results, "Live.DualPeriodConcurrentCompare", () => TestLiveDualPeriodCompareAsync(service, liveArtifacts));
            await RunTestAsync(results, "Live.OversizedRoiFootprintClipNo504", () => TestLiveOversizedRoiClipAsync(service, liveArtifacts));
        }

        int passed = results.Count(r => r.Passed);
        int failed = results.Count - passed;

        Console.WriteLine($"Summary: {passed}/{results.Count} passed, {failed} failed (live={runLive})");

        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            string? parent = Path.GetDirectoryName(reportPath);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }

            var reportObj = new
            {
                generated_utc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                live_enabled = runLive,
                test_bbox_wgs84 = new[] { PublicTestBbox.MinLon, PublicTestBbox.MinLat, PublicTestBbox.MaxLon, PublicTestBbox.MaxLat },
                passed,
                failed,
                total = results.Count,
                cases = results,
                live_artifacts = liveArtifacts,
            };
            string json = JsonSerializer.Serialize(reportObj, IndentedJson);
            await File.WriteAllTextAsync(reportPath, json);
        }

        return failed == 0 ? 0 : 1;
    }

    private static void TestPluginContractAndLifecycle()
    {
        Assembly asm = typeof(RemoteImageryPlugin).Assembly;
        Type[] pluginTypes = asm.GetExportedTypes()
            .Where(t => !t.IsAbstract && typeof(IGeoPlugin).IsAssignableFrom(t))
            .ToArray();

        Assert(pluginTypes.Length == 1, $"Expected exactly 1 public IGeoPlugin, found {pluginTypes.Length}.");
        Assert(pluginTypes[0] == typeof(RemoteImageryPlugin), "Unexpected IGeoPlugin implementation type.");
        Assert(pluginTypes[0].GetConstructor(Type.EmptyTypes) != null, "IGeoPlugin must have public parameterless ctor.");

        // Guard: GeoPreviewer 5 PluginLoadContext blocks unmanaged P/Invoke DLLs (e.g. ole32.dll).
        var pinvokes = asm.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => (m.Attributes & MethodAttributes.PinvokeImpl) != 0)
            .Select(m => $"{m.DeclaringType?.Name}.{m.Name}")
            .ToList();
        Assert(pinvokes.Count == 0, $"Plugin DLL must contain zero P/Invoke imports, found: {string.Join(", ", pinvokes)}");

        var mockCtx = new MockPluginContext();
        using var plugin = new RemoteImageryPlugin();
        plugin.Activate(mockCtx);
        Assert(mockCtx.RegisteredPanels.ContainsKey("imagery"), "Panel 'imagery' must be registered in Activate.");
        plugin.Dispose();
        plugin.Dispose(); // Idempotent Dispose after Activate

        var unactivated = new RemoteImageryPlugin();
        unactivated.Dispose(); // Safe Dispose even if Activate was not called
    }

    private static void TestSettingsParsingAndCaps()
    {
        JsonElement empty = JsonSerializer.SerializeToElement(new { });
        PluginSettings def = PluginSettings.FromSnapshot(empty);
        Assert(def.DefaultSource == ImagerySource.Sentinel2L2A, "Default source mismatch.");
        Assert(def.PreviewMaxPx == 768 && def.ExportMaxPx == 1536, "Default pixel sizes mismatch.");

        JsonElement extreme = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["setting.default_source"] = "Landsat C2 L2 (30m)",
            ["setting.default_preset"] = "植被指数 (NDVI)",
            ["setting.max_cloud"] = 180,
            ["setting.preview_max_px"] = 9999,
            ["setting.export_max_px"] = 9999,
            ["setting.roi_buffer_pct"] = -20,
            ["setting.export_dir"] = "  ",
        });
        PluginSettings clamped = PluginSettings.FromSnapshot(extreme);
        Assert(clamped.DefaultSource == ImagerySource.LandsatC2L2, "Expected Landsat source.");
        Assert(clamped.DefaultPreset == RenderPreset.Ndvi, "Expected NDVI preset.");
        Assert(clamped.DefaultMaxCloud <= 100.0, "Max cloud must clamp <= 100.");
        Assert(clamped.PreviewMaxPx == PluginSettings.PreviewHardCapPx, "Preview max px must hard-cap at 1024.");
        Assert(clamped.ExportMaxPx == PluginSettings.ExportHardCapPx, "Export max px must hard-cap at 2048.");
        Assert(clamped.RoiBufferPercent == 0.0, "Negative buffer must clamp to 0.");
        Assert(string.IsNullOrEmpty(clamped.CdseClientId) && string.IsNullOrEmpty(clamped.CdseClientSecret), "CDSE settings must default empty.");

        JsonElement copernicus = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["setting.default_source"] = "哥白尼 S2 年度无云 (EOX)",
            ["setting.cdse_client_id"] = "  sh-demo-id  ",
            ["setting.cdse_client_secret"] = "  sh-demo-secret  ",
        });
        PluginSettings copSettings = PluginSettings.FromSnapshot(copernicus);
        Assert(copSettings.DefaultSource == ImagerySource.CopernicusCloudless, "Expected CopernicusCloudless source.");
        Assert(copSettings.CdseClientId == "sh-demo-id" && copSettings.CdseClientSecret == "sh-demo-secret", "CDSE settings trim/parse mismatch.");
        Assert(PluginSettings.ParseSourceLabel("哥白尼 CDSE (官方 S2 · 密钥)") == ImagerySource.CopernicusCdse, "Expected CopernicusCdse source.");
    }

    private static void TestBoundingBoxAndPixelGuards()
    {
        var box = new GeoBoundingBox(116.0, 39.5, 117.0, 40.0);
        Assert(box.IsValid, "Valid box failed validation.");
        (int pw, int ph) = box.ComputePixelSize(4096, PluginSettings.PreviewHardCapPx);
        Assert(pw <= 1024 && ph <= 1024 && Math.Max(pw, ph) == 1024, $"Preview cap violated: {pw}x{ph}");

        (int ew, int eh) = box.ComputePixelSize(4096, PluginSettings.ExportHardCapPx);
        Assert(ew <= 2048 && eh <= 2048 && Math.Max(ew, eh) == 2048, $"Export cap violated: {ew}x{eh}");

        var expanded = box.ExpandByPercent(20.0);
        Assert(expanded.WidthDegrees > box.WidthDegrees && expanded.HeightDegrees > box.HeightDegrees, "Buffer expansion failed.");

        var doubled = box.ScaleAroundCenter(2.0);
        Assert(Math.Abs(doubled.WidthDegrees - box.WidthDegrees * 2.0) < 1e-6 &&
               Math.Abs(doubled.HeightDegrees - box.HeightDegrees * 2.0) < 1e-6, "ScaleAroundCenter(2.0) failed.");
        var shrunk = box.ScaleAroundCenter(0.5);
        Assert(Math.Abs(shrunk.WidthDegrees - box.WidthDegrees * 0.5) < 1e-6, "ScaleAroundCenter(0.5) failed.");

        // Wide elongated bbox (133 x 472 km) + 1.5x (52 tiles <= 64) + 2x (auto-degrades to Landsat z8 <= 64)
        var wideBox = new GeoBoundingBox(105.53601, 35.40417, 106.84362, 39.11525);
        WaybackTileGrid? s2Grid = PlanetaryComputerClient.TryComputeMosaicTileGrid(wideBox, ImagerySource.Sentinel2L2A);
        Assert(s2Grid.HasValue && s2Grid.Value.Zoom >= 9 && s2Grid.Value.TileCount <= 64,
            $"S2 wide mosaic grid invalid: {s2Grid}");
        var wideBox15 = wideBox.ExpandByPercent(15.0).ScaleAroundCenter(1.5);
        WaybackTileGrid? s2Grid15 = PlanetaryComputerClient.TryComputeMosaicTileGrid(wideBox15, ImagerySource.Sentinel2L2A);
        Assert(s2Grid15.HasValue && s2Grid15.Value.Zoom >= 9 && s2Grid15.Value.TileCount <= 64,
            $"S2 1.5x wide mosaic grid invalid: {s2Grid15}");
        var wideBox20 = wideBox.ExpandByPercent(15.0).ScaleAroundCenter(2.0);
        WaybackTileGrid? lsGrid20 = PlanetaryComputerClient.TryComputeMosaicTileGrid(wideBox20, ImagerySource.LandsatC2L2);
        Assert(lsGrid20.HasValue && lsGrid20.Value.Zoom >= 8 && lsGrid20.Value.TileCount <= 64,
            $"Landsat 2.0x fallback mosaic grid invalid: {lsGrid20}");
    }

    private static void TestRoiManualAndInvalidCoords()
    {
        var ok = RoiResolver.ParseManualBbox("116.32，39.88，116.42，39.96");
        Assert(ok.Success && Math.Abs(ok.Bbox.MinLon - 116.32) < 1e-6, "Chinese comma WGS84 parsing failed.");

        var bracketed = RoiResolver.ParseManualBbox("[116.32, 39.88, 116.42, 39.96]");
        Assert(bracketed.Success, "Bracketed WGS84 parsing failed.");

        string[] badInputs =
        [
            "",
            "abc, def, ghi, jkl",
            "116.42, 39.88, 116.32, 39.96", // inverted lon
            "116.32, 39.96, 116.42, 39.88", // inverted lat
            "-200, 39.88, 116.42, 39.96",   // out of range lon
            "116.32, -95, 116.42, 39.96",   // out of range lat
            "NaN, 39.88, 116.42, 39.96",    // NaN
            "Infinity, 39.88, 116.42, 39.96",
            "116.32, 39.88",                // only 2 numbers
        ];
        foreach (string bad in badInputs)
        {
            var r = RoiResolver.ParseManualBbox(bad);
            Assert(!r.Success && !string.IsNullOrWhiteSpace(r.ErrorMessage), $"Invalid input should fail cleanly: '{bad}'");
        }

        // Point degeneracy should auto-expand safely without throwing
        var pt = RoiResolver.ParseManualBbox("116.35, 39.90, 116.35, 39.90");
        Assert(pt.Success && pt.Bbox.IsValid && pt.Bbox.WidthDegrees > 0, "Single-point auto-expansion failed.");
    }

    private static void TestShapefileBinaryHeaderDirectRead(string outDir)
    {
        string shpPath = Path.Combine(outDir, "synthetic_test.shp");
        string prjPath = Path.Combine(outDir, "synthetic_test.prj");
        WriteSyntheticShp(shpPath, 116.30, 39.85, 116.45, 39.98);
        File.WriteAllText(prjPath, "GEOGCS[\"GCS_WGS_1984\",DATUM[\"D_WGS_1984\",SPHEROID[\"WGS_1984\",6378137.0,298.257223563]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]]");

        bool ok = RoiResolver.TryReadShapefileHeaderBbox(shpPath, out var ext, out string? wkt, out string? err);
        Assert(ok && err == null, $"Shapefile header read failed: {err}");
        Assert(Math.Abs(ext.MinX - 116.30) < 1e-9 && Math.Abs(ext.MaxY - 39.98) < 1e-9, "Shapefile bbox doubles mismatch.");
        Assert(!string.IsNullOrWhiteSpace(wkt) && wkt.Contains("WGS_1984", StringComparison.Ordinal), "Companion .prj not loaded.");

        // Corrupt header guard
        string corruptPath = Path.Combine(outDir, "corrupt.shp");
        File.WriteAllBytes(corruptPath, [1, 2, 3, 4, 5]);
        Assert(!RoiResolver.TryReadShapefileHeaderBbox(corruptPath, out _, out _, out _), "Corrupt .shp must be rejected.");
    }

    private static async Task TestRoiHostMockAsync(string outDir)
    {
        // 1. CurrentLayer via layer.schema with stringified extent + projected CRS -> transformBatch
        var ctx1 = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "utm_parcels",
                ["layer.path"] = Path.Combine(outDir, "nonexistent.shp"),
            }),
            OnInvoke = (cmd, _) => cmd switch
            {
                "layer.schema" => JsonSerializer.SerializeToElement(new
                {
                    spatial_reference = "PROJCS[\"WGS 84 / UTM zone 50N\",AUTHORITY[\"EPSG\",\"32650\"]]",
                    extent = "[441000,4414000,451000,4424000]",
                }),
                "geometry.transformBatch" => JsonSerializer.SerializeToElement(new
                {
                    crs = "EPSG:4326",
                    records = "[{\"index\":0,\"x\":116.31,\"y\":39.87},{\"index\":1,\"x\":116.43,\"y\":39.97}]",
                }),
                _ => throw new InvalidOperationException("Unexpected command: " + cmd),
            },
        };
        var r1 = await RoiResolver.ResolveFromHostAsync(ctx1, RoiMode.CurrentLayer, null, 0.0, CancellationToken.None);
        Assert(r1.Success && Math.Abs(r1.Bbox.MinLon - 116.31) < 1e-6 && Math.Abs(r1.Bbox.MaxLat - 39.97) < 1e-6, $"Projected layer.schema failed: {r1.ErrorMessage}");

        // 2. CurrentLayer fallback to .shp binary header when layer.schema throws
        string shpFallback = Path.Combine(outDir, "fallback_box.shp");
        WriteSyntheticShp(shpFallback, 116.33, 39.89, 116.41, 39.95);
        File.WriteAllText(Path.ChangeExtension(shpFallback, ".prj"), "GEOGCS[\"WGS 84\",AUTHORITY[\"EPSG\",\"4326\"]]");
        var ctx2 = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "fallback_box",
                ["layer.path"] = shpFallback,
            }),
            OnInvoke = (cmd, _) => throw new InvalidOperationException("Simulated schema failure for " + cmd),
        };
        var r2 = await RoiResolver.ResolveFromHostAsync(ctx2, RoiMode.CurrentLayer, null, 0.0, CancellationToken.None);
        Assert(r2.Success && r2.SourceDescription.Contains(".shp", StringComparison.OrdinalIgnoreCase), $"Shapefile fallback failed: {r2.ErrorMessage}");

        // 3. SelectedFeatures via geometry.source
        var ctx3 = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "sel_layer",
                ["selection.ids"] = new long[] { 10, 11 },
            }),
            OnInvoke = (cmd, _) =>
            {
                Assert(cmd == "geometry.source", "Expected geometry.source");
                return JsonSerializer.SerializeToElement(new
                {
                    crs = "EPSG:4326",
                    features = "[{\"id\":10,\"type\":\"Polygon\",\"parts\":[{\"coordinates\":[{\"x\":116.32,\"y\":39.88},{\"x\":116.40,\"y\":39.95}]}]}]",
                });
            },
        };
        var r3 = await RoiResolver.ResolveFromHostAsync(ctx3, RoiMode.SelectedFeatures, null, 0.0, CancellationToken.None);
        Assert(r3.Success && Math.Abs(r3.Bbox.MaxLon - 116.40) < 1e-6, $"Selection ROI failed: {r3.ErrorMessage}");
    }

    private static void TestPlanetaryComputerUrlGuards()
    {
        foreach (RenderPreset preset in Enum.GetValues<RenderPreset>())
        {
            string s2Url = PlanetaryComputerClient.BuildTiTilerUrl(ImagerySource.Sentinel2L2A, "S2_TEST_ITEM", PublicTestBbox, preset, 5000, 5000, "png");
            Assert(s2Url.Contains("width=1024&height=1024", StringComparison.Ordinal), $"S2 PNG hard cap failed: {s2Url}");

            string l2Url = PlanetaryComputerClient.BuildTiTilerUrl(ImagerySource.LandsatC2L2, "LC09_TEST_ITEM", PublicTestBbox, preset, 5000, 5000, "tif");
            Assert(l2Url.Contains("width=2048&height=2048", StringComparison.Ordinal), $"Landsat TIF hard cap failed: {l2Url}");
        }
    }

    private static void TestWaybackTileGridAndWorldFile()
    {
        GeoBoundingBox[] testBoxes =
        [
            PublicTestBbox,
            new GeoBoundingBox(116.35, 39.90, 116.36, 39.91),
            new GeoBoundingBox(100.0, 25.0, 125.0, 45.0),
            new GeoBoundingBox(-170.0, -60.0, 170.0, 60.0),
        ];

        foreach (GeoBoundingBox box in testBoxes)
        {
            WaybackTileGrid grid = EsriWaybackClient.ComputeTileGrid(box);
            Assert(grid.Columns <= EsriWaybackClient.MaxTilesPerAxis &&
                   grid.Rows <= EsriWaybackClient.MaxTilesPerAxis &&
                   grid.TileCount <= EsriWaybackClient.MaxTotalTiles,
                $"Wayback tile cap violated: {grid.Columns}x{grid.Rows}={grid.TileCount}");
            Assert(grid.MosaicMaxX > grid.MosaicMinX && grid.MosaicMaxY > grid.MosaicMinY, "Invalid mosaic bounds.");
        }

        string pgw = EsriWaybackClient.FormatWorldFile(1000.0, 5000.0, 2.0, 2.0);
        string[] lines = pgw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert(lines.Length == 6, "PGW must have 6 lines.");
        Assert(lines[0] == "2" && lines[3] == "-2" && lines[4] == "1001" && lines[5] == "4999",
            $"Unexpected PGW content: {string.Join(" | ", lines)}");
    }

    private static void TestPurePngAndWicRoundtrip()
    {
        const int w = 16;
        const int h = 12;
        byte[] rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 3;
                rgb[i] = (byte)(x * 16);
                rgb[i + 1] = (byte)(y * 20);
                rgb[i + 2] = 128;
            }
        }

        byte[] png = PurePngEncoder.EncodeRgb24(rgb, w, h);
        Assert(PurePngEncoder.HasPngSignature(png), "Encoded PNG signature invalid.");

        DecodedRgbImage decoded = WicImageDecoder.DecodeToRgb24(png);
        Assert(decoded.Width == w && decoded.Height == h, $"WIC decoded wrong size: {decoded.Width}x{decoded.Height}");
        Assert(decoded.Rgb24Pixels.SequenceEqual(rgb), "WIC PNG roundtrip pixel mismatch.");
    }

    private static async Task TestDebounceAndCtsLifecycleAsync()
    {
        using var lifetime = new CancellationTokenSource();

        // 1. Exact R1 regression: trigger completes & disposes CTS, then subsequent triggers & Cancel must never throw ObjectDisposedException.
        using (var debounce = new DebouncedTrigger(TimeSpan.FromMilliseconds(25), lifetime.Token))
        {
            int fired = 0;
            await debounce.ScheduleAsync(_ =>
            {
                Interlocked.Increment(ref fired);
                return Task.CompletedTask;
            });
            Assert(fired == 1, $"First debounce did not fire (fired={fired}).");

            // Second trigger AFTER first CTS completed and was disposed.
            await debounce.ScheduleAsync(_ =>
            {
                Interlocked.Increment(ref fired);
                return Task.CompletedTask;
            });
            Assert(fired == 2, $"Second debounce after completion did not fire (fired={fired}).");

            // Cancel after completion must be a clean no-op (zero ObjectDisposedException).
            debounce.Cancel();

            // Rapid burst of 15 consecutive triggers -> only final trigger should fire.
            int burstFired = 0;
            Task? lastTask = null;
            for (int i = 0; i < 15; i++)
            {
                int captured = i;
                lastTask = debounce.ScheduleAsync(_ =>
                {
                    if (captured == 14)
                    {
                        Interlocked.Increment(ref burstFired);
                    }
                    else
                    {
                        Interlocked.Add(ref burstFired, 100);
                    }

                    return Task.CompletedTask;
                });
            }

            Assert(lastTask != null, "Expected burst task.");
            await lastTask!;
            Assert(burstFired == 1, $"Expected only last burst callback to fire, got burstFired={burstFired}.");

            // Schedule then immediately cancel -> callback must not execute.
            int cancelledRun = 0;
            Task cancelledTask = debounce.ScheduleAsync(_ =>
            {
                Interlocked.Increment(ref cancelledRun);
                return Task.CompletedTask;
            });
            debounce.Cancel();
            await cancelledTask;
            Assert(cancelledRun == 0, "Cancelled debounce callback should not run.");
        }

        // 2. Concurrent multi-threaded stress on CancellationSlot + DebouncedTrigger + idempotent Dispose.
        using (var slot = new CancellationSlot(lifetime.Token))
        {
            var tasks = Enumerable.Range(0, 40).Select(i => Task.Run(async () =>
            {
                CancellationTokenSource? cts = slot.Replace();
                if (cts is null)
                {
                    return;
                }

                try
                {
                    if (i % 3 == 0)
                    {
                        slot.CancelCurrent();
                    }

                    await Task.Delay(2, cts.Token);
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    _ = slot.CompleteAndDispose(cts);
                }
            })).ToArray();

            await Task.WhenAll(tasks);
            slot.CancelCurrent();
            slot.Dispose();
            slot.Dispose();
            slot.CancelCurrent();
            Assert(slot.Replace() is null, "Disposed CancellationSlot.Replace must return null.");
        }
    }

    private static async Task TestRoiShapefileFallbackOffUiThreadAsync(string outDir)
    {
        string shpPath = Path.Combine(outDir, "ui_async_fallback.shp");
        string prjPath = Path.ChangeExtension(shpPath, ".prj");
        WriteSyntheticShp(shpPath, 116.34, 39.89, 116.41, 39.95);
        await File.WriteAllTextAsync(prjPath, "GEOGCS[\"WGS 84\",AUTHORITY[\"EPSG\",\"4326\"]]");

        using var uiPump = new SingleThreadUiContext();
        int uiThreadId = uiPump.ThreadId;

        // 1. Run ResolveFromHostAsync ON the simulated UI thread with layer.schema throwing synchronously.
        //    Verify real TryReadShapefileHeaderBboxAsync executes disk reads on a worker thread != uiThreadId.
        int observedReadThreadId = -1;
        var ctxSyncThrow = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "ui_async_fallback",
                ["layer.path"] = shpPath,
            }),
            OnInvoke = (_, _) => throw new InvalidOperationException("Simulated synchronous layer.schema failure"),
        };

        RoiResolutionResult res = await uiPump.InvokeAsync(() =>
            RoiResolver.ResolveFromHostAsync(
                ctxSyncThrow,
                RoiMode.CurrentLayer,
                null,
                0.0,
                async (path, ct) =>
                {
                    ShapefileHeaderReadResult r = await RoiResolver.TryReadShapefileHeaderBboxAsync(path, ct).ConfigureAwait(false);
                    Volatile.Write(ref observedReadThreadId, r.ExecutionThreadId);
                    return r;
                },
                CancellationToken.None));

        Assert(res.Success && res.SourceDescription.Contains(".shp", StringComparison.OrdinalIgnoreCase),
            $"Async .shp fallback failed: {res.ErrorMessage}");
        Assert(Math.Abs(res.Bbox.MinLon - 116.34) < 1e-6 && Math.Abs(res.Bbox.MaxLat - 39.95) < 1e-6,
            "Async .shp fallback bbox mismatch.");
        Assert(observedReadThreadId > 0 && observedReadThreadId != uiThreadId,
            $"Shapefile disk I/O must NOT run on UI thread (ui={uiThreadId}, read={observedReadThreadId}).");

        // 2. Slow I/O + Cancellation test on simulated UI thread: UI thread must return immediately and stay responsive,
        //    and mid-flight cancellation must terminate promptly with OperationCanceledException.
        using var cancelCts = new CancellationTokenSource();
        var slowReadStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (pendingTask, syncReturnMs) = await uiPump.InvokeAsync(() =>
        {
            var sw = Stopwatch.StartNew();
            Task<RoiResolutionResult> t = RoiResolver.ResolveFromHostAsync(
                ctxSyncThrow,
                RoiMode.CurrentLayer,
                null,
                0.0,
                (path, ct) => Task.Run(async () =>
                {
                    slowReadStarted.TrySetResult(Environment.CurrentManagedThreadId);
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    return await RoiResolver.TryReadShapefileHeaderBboxAsync(path, ct).ConfigureAwait(false);
                }, ct),
                cancelCts.Token);
            sw.Stop();
            return Task.FromResult((t, sw.ElapsedMilliseconds));
        });

        Assert(!pendingTask.IsCompleted && syncReturnMs < 150,
            $"ResolveFromHostAsync blocked UI thread (completed={pendingTask.IsCompleted}, elapsed={syncReturnMs}ms).");

        // Prove UI thread can still process messages while slow I/O is pending.
        int pingThread = await uiPump.InvokeAsync(() => Task.FromResult(Environment.CurrentManagedThreadId));
        Assert(pingThread == uiThreadId, "UI pump did not execute ping on UI thread.");

        int slowWorkerThread = await slowReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert(slowWorkerThread != uiThreadId, "Slow reader ran on UI thread.");

        var swCancel = Stopwatch.StartNew();
        cancelCts.Cancel();
        bool threwCancel = false;
        try
        {
            _ = await pendingTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (OperationCanceledException)
        {
            threwCancel = true;
        }

        swCancel.Stop();
        Assert(threwCancel && swCancel.ElapsedMilliseconds < 1000,
            $"Slow .shp fallback did not cancel cleanly (threw={threwCancel}, elapsed={swCancel.ElapsedMilliseconds}ms).");

        // 3. Pre-cancelled token directly into TryReadShapefileHeaderBboxAsync must honor cancellation immediately.
        bool preCancelledThrew = false;
        try
        {
            _ = await RoiResolver.TryReadShapefileHeaderBboxAsync(shpPath, new CancellationToken(canceled: true));
        }
        catch (OperationCanceledException)
        {
            preCancelledThrew = true;
        }

        Assert(preCancelledThrew, "Pre-cancelled TryReadShapefileHeaderBboxAsync must throw OperationCanceledException.");
    }

    private static async Task TestRoiPrjMissingProbeCanceledThrowsAsync(string outDir)
    {
        // Create a valid .shp WITHOUT any companion .prj file.
        string shpPath = Path.Combine(outDir, "no_prj_cancel_probe.shp");
        string prjPath = Path.ChangeExtension(shpPath, ".prj");
        if (File.Exists(prjPath))
        {
            File.Delete(prjPath);
        }

        WriteSyntheticShp(shpPath, 116.33, 39.88, 116.41, 39.96);

        // 1. Direct TryReadShapefileHeaderBboxAsync: cancel WHILE checking missing .prj -> MUST throw OperationCanceledException, never Success=true.
        using (var cts = new CancellationTokenSource())
        {
            int prjProbeCalls = 0;
            bool Probe(string p)
            {
                if (p.EndsWith(".prj", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref prjProbeCalls);
                    cts.Cancel(); // Simulate user cancellation while File.Exists(prjPath) was blocked on a slow share
                    return false; // .prj is absent
                }

                return File.Exists(p);
            }

            bool threwOce = false;
            try
            {
                ShapefileHeaderReadResult unexpected = await RoiResolver.TryReadShapefileHeaderBboxAsync(shpPath, Probe, cts.Token);
                Assert(false, $"Expected OperationCanceledException when canceled during missing .prj probe, but got Success={unexpected.Success}.");
            }
            catch (OperationCanceledException)
            {
                threwOce = true;
            }

            Assert(threwOce && prjProbeCalls == 1, $"Expected OCE after missing .prj probe (threw={threwOce}, probeCalls={prjProbeCalls}).");
        }

        // 2. End-to-end ResolveFromHostAsync(CurrentLayer): layer.schema fails -> async .shp fallback reads real .shp ->
        //    canceled during missing .prj probe -> MUST throw OperationCanceledException, never return Success=true.
        using (var cts = new CancellationTokenSource())
        {
            int prjProbeCalls = 0;
            bool Probe(string p)
            {
                if (p.EndsWith(".prj", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref prjProbeCalls);
                    cts.Cancel();
                    return false;
                }

                return File.Exists(p);
            }

            var ctx = new MockPluginContext
            {
                Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["layer.name"] = "no_prj_cancel_probe",
                    ["layer.path"] = shpPath,
                }),
                OnInvoke = (_, _) => throw new InvalidOperationException("Simulated schema failure"),
            };

            bool threwOce = false;
            try
            {
                RoiResolutionResult unexpected = await RoiResolver.ResolveFromHostAsync(
                    ctx,
                    RoiMode.CurrentLayer,
                    null,
                    0.0,
                    (p, ct) => RoiResolver.TryReadShapefileHeaderBboxAsync(p, Probe, ct),
                    cts.Token);
                Assert(false, $"ResolveFromHostAsync must throw OCE on missing .prj cancel, got Success={unexpected.Success}.");
            }
            catch (OperationCanceledException)
            {
                threwOce = true;
            }

            Assert(threwOce && prjProbeCalls == 1, $"End-to-end OCE check failed (threw={threwOce}, probeCalls={prjProbeCalls}).");
        }

        // 3. Control check: without cancellation, the same .prj-missing .shp resolves cleanly with inferred WGS84.
        ShapefileHeaderReadResult ok = await RoiResolver.TryReadShapefileHeaderBboxAsync(shpPath, File.Exists, CancellationToken.None);
        Assert(ok.Success && ok.PrjWkt is null && Math.Abs(ok.Extent.MinX - 116.33) < 1e-6, "Control read of .prj-missing .shp failed.");
    }

    private static async Task TestProjectionFallbackAsync(string outDir)
    {
        // 1. CGCS2000 Albers (ESRI WKT1 .prj flavor) when host transformBatch throws "Invalid coordinate or projection at index 0"
        const string esriAlbersWkt =
            "PROJCS[\"CGCS2000_Albers\"," +
            "GEOGCS[\"GCS_China_Geodetic_Coordinate_System_2000\"," +
            "DATUM[\"D_China_2000\",SPHEROID[\"CGCS2000\",6378137.0,298.257222101]]," +
            "PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]]," +
            "PROJECTION[\"Albers\"]," +
            "PARAMETER[\"False_Easting\",0.0],PARAMETER[\"False_Northing\",0.0]," +
            "PARAMETER[\"Central_Meridian\",105.0]," +
            "PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0]," +
            "PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

        // 2. OGC WKT1 flavor (Albers_Conic_Equal_Area + longitude_of_center/latitude_of_center)
        const string ogcAlbersWkt =
            "PROJCS[\"CGCS2000_Albers\"," +
            "GEOGCS[\"China Geodetic Coordinate System 2000\"," +
            "DATUM[\"China_2000\",SPHEROID[\"CGCS2000\",6378137,298.257222101]]," +
            "PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]]," +
            "PROJECTION[\"Albers_Conic_Equal_Area\"]," +
            "PARAMETER[\"latitude_of_center\",0],PARAMETER[\"longitude_of_center\",105]," +
            "PARAMETER[\"standard_parallel_1\",25],PARAMETER[\"standard_parallel_2\",47]," +
            "PARAMETER[\"false_easting\",0],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1]]";

        // Known reference point verified against PROJ/pyproj:
        // Albers (0, 3972968.898...) -> (105.0, 37.0) approximately, and (50000, 4000000) -> ~105.565, 37.246
        Assert(ProjectionFallback.TryInverseProjectPoint(esriAlbersWkt, 0.0, 3972968.9, out double lon0, out double lat0),
            "ESRI Albers inverse failed.");
        Assert(Math.Abs(lon0 - 105.0) < 1e-6 && lat0 > 36.5 && lat0 < 37.5,
            $"Unexpected ESRI Albers center point: ({lon0}, {lat0})");

        Assert(ProjectionFallback.TryInverseProjectPoint(ogcAlbersWkt, 0.0, 3972968.9, out double lon1, out double lat1),
            "OGC Albers inverse failed.");
        Assert(Math.Abs(lon1 - lon0) < 1e-9 && Math.Abs(lat1 - lat0) < 1e-9,
            "ESRI and OGC Albers WKT1 inverse must agree.");

        // End-to-end RoiResolver test: host transformBatch rejects Albers WKT, fallback succeeds cleanly
        string shpAlbers = Path.Combine(outDir, "synthetic_albers.shp");
        WriteSyntheticShp(shpAlbers, 47805.2527, 3781855.8267, 156678.7691, 4200056.2005);
        File.WriteAllText(Path.ChangeExtension(shpAlbers, ".prj"), esriAlbersWkt);

        var ctx = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "synthetic_albers",
                ["layer.path"] = shpAlbers,
            }),
            OnInvoke = (cmd, _) => cmd switch
            {
                "layer.schema" => JsonSerializer.SerializeToElement(new
                {
                    spatial_reference = ogcAlbersWkt,
                    extent = AlbersTestExtent,
                }),
                "geometry.transformBatch" => throw new InvalidOperationException("Invalid coordinate or projection at index 0"),
                _ => throw new InvalidOperationException("Unexpected command: " + cmd),
            },
        };

        RoiResolutionResult res = await RoiResolver.ResolveFromHostAsync(ctx, RoiMode.CurrentLayer, null, 0.0, CancellationToken.None);
        Assert(res.Success, $"Albers fallback should succeed: {res.ErrorMessage}");
        Assert(Math.Abs(res.Bbox.MinLon - 105.53601) < 1e-5 &&
               Math.Abs(res.Bbox.MinLat - 35.40417) < 1e-5 &&
               Math.Abs(res.Bbox.MaxLon - 106.84362) < 1e-5 &&
               Math.Abs(res.Bbox.MaxLat - 39.11525) < 1e-5,
            $"Albers fallback bbox mismatch: {res.Bbox.FormatCompact()}");

        // 3. WGS84 UTM 50N (EPSG:32650) check: (441867.78, 4416955.97) -> ~(116.32, 39.90)
        Assert(ProjectionFallback.TryInverseProjectPoint("EPSG:32650", 441867.78, 4416955.97, out double utmLon, out double utmLat),
            "UTM EPSG:32650 inverse failed.");
        Assert(Math.Abs(utmLon - 116.32) < 1e-3 && Math.Abs(utmLat - 39.90) < 1e-3,
            $"UTM 50N mismatch: ({utmLon}, {utmLat})");

        // 4. CGCS2000 3-degree GK Zone 39 (EPSG:4527, CM=117E, FE=39500000): (39500000, 4429699.4) -> (117.0, 40.00153438)
        Assert(ProjectionFallback.TryInverseProjectPoint("EPSG:4527", 39500000.0, 4429699.4, out double gkLon, out double gkLat),
            "CGCS2000 GK EPSG:4527 inverse failed.");
        Assert(Math.Abs(gkLon - 117.0) < 1e-6 && Math.Abs(gkLat - 40.00153438) < 1e-5,
            $"CGCS2000 GK mismatch: ({gkLon}, {gkLat})");

        // 5. Lambert Conformal Conic 2SP check (CM=105, SP1=30, SP2=62, lat0=0): (0, 3980000) -> lon=105.0
        const string lccWkt =
            "PROJCS[\"LCC_Test\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]]," +
            "PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]]," +
            "PROJECTION[\"Lambert_Conformal_Conic_2SP\"]," +
            "PARAMETER[\"standard_parallel_1\",30],PARAMETER[\"standard_parallel_2\",62]," +
            "PARAMETER[\"latitude_of_origin\",0],PARAMETER[\"central_meridian\",105]," +
            "PARAMETER[\"false_easting\",0],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1]]";
        Assert(ProjectionFallback.TryInverseProjectPoint(lccWkt, 0.0, 3980000.0, out double lccLon, out double lccLat),
            "LCC 2SP inverse failed.");
        Assert(Math.Abs(lccLon - 105.0) < 1e-6 && lccLat > 30.0 && lccLat < 45.0,
            $"LCC 2SP mismatch: ({lccLon}, {lccLat})");
    }

    private static void TestPureGeoTiffEncoder(string outDir)
    {
        const int w = 16;
        const int h = 12;
        byte[] rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            rgb[i * 3] = (byte)(i % 255);
            rgb[i * 3 + 1] = (byte)((i * 3) % 255);
            rgb[i * 3 + 2] = 180;
        }

        byte[] tiff = PureGeoTiffEncoder.EncodeRgb24Projected(rgb, w, h, 12948600.0, 4860000.0, 10.0, 10.0, 3857);
        Assert(PurePngEncoder.HasTiffSignature(tiff), "PureGeoTiffEncoder must produce valid TIFF signature.");
        Assert(tiff.Length > w * h * 3 + 180, "GeoTIFF output size unexpectedly small.");

        string path = Path.Combine(outDir, "synthetic_geotiff_3857.tif");
        File.WriteAllBytes(path, tiff);
        Assert(File.Exists(path), "Synthetic GeoTIFF not written.");
    }

    private static void TestVectorOverlayAndReticle()
    {
        const int w = 128;
        const int h = 128;
        byte[] gray = new byte[w * h * 3];
        Array.Fill(gray, (byte)120);
        byte[] basePng = PurePngEncoder.EncodeRgb24(gray, w, h);
        byte[] snapshotBefore = (byte[])basePng.Clone();

        var box = new GeoBoundingBox(116.30, 39.88, 116.31, 39.89);
        var ring = new VectorOverlayRenderer.OverlayRing(
        [
            (116.302, 39.882),
            (116.308, 39.882),
            (116.308, 39.888),
            (116.302, 39.888),
        ], IsClosed: true);

        byte[] overlaid = VectorOverlayRenderer.RenderOverlayOnPng(basePng, box, isWebMercatorProjection: true, [ring], centerTargetBoxMeters: 50.0, drawCrosshair: true);
        Assert(PurePngEncoder.HasPngSignature(overlaid), "Overlaid PNG invalid.");
        Assert(basePng.SequenceEqual(snapshotBefore), "Original PNG bytes must not be mutated.");

        DecodedRgbImage dec = WicImageDecoder.DecodeToRgb24(overlaid);
        bool sawCyan = false;
        bool sawOrangeRed = false;
        for (int i = 0; i < dec.Rgb24Pixels.Length; i += 3)
        {
            byte r = dec.Rgb24Pixels[i];
            byte g = dec.Rgb24Pixels[i + 1];
            byte b = dec.Rgb24Pixels[i + 2];
            if (r < 40 && g > 200 && b > 210) sawCyan = true;
            if (r > 210 && g < 110 && b < 80) sawOrangeRed = true;
        }

        Assert(sawCyan && sawOrangeRed, $"Expected both cyan vector outline ({sawCyan}) and orange-red target box ({sawOrangeRed}).");
    }

    private static async Task TestSelectionOverlayAndDateMatchAsync()
    {
        // 1. Attribute date extraction from Description and explicit wayback_release_date
        JsonElement snap1 = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["layer.name"] = "spots",
            ["selection.ids"] = new long[] { 1 },
            ["selection.features"] = new object[]
            {
                new { id = 1, values = new Dictionary<string, object?> { ["Name"] = "SPOT_001_center", ["Description"] = "SPOT_001 | SRC=2023-10-24 | lap=129.8" } },
            },
        });
        Assert(RoiResolver.TryExtractSelectionDate(snap1, null, out DateOnly d1, out string col1) &&
               d1 == new DateOnly(2023, 10, 24) && col1 == "Description",
            $"Expected 2023-10-24 from Description, got {d1} ({col1}).");

        // 1b. Sibling prefix fallback: selecting SPOT_001_440m_box (empty Description) looks up SPOT_001_center via table.query
        JsonElement snapBox = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["layer.name"] = "spots",
            ["layer.path"] = @"C:\data\spots.kmz",
            ["selection.ids"] = new long[] { 2 },
            ["selection.features"] = new object[]
            {
                new { id = 2, values = new Dictionary<string, object?> { ["Name"] = "SPOT_001_440m_box", ["Description"] = "" } },
            },
        });
        var siblingCtx = new MockPluginContext
        {
            Snapshot = snapBox,
            OnInvoke = (cmd, args) =>
            {
                Assert(cmd == "table.query", $"Expected table.query, got {cmd}");
                if (!args.TryGetProperty("layer", out JsonElement l) || l.GetProperty("path").GetString() != @"C:\data\spots.kmz")
                {
                    throw new InvalidOperationException("No active layer");
                }

                return JsonSerializer.SerializeToElement(new
                {
                    rows = new object[]
                    {
                        new { object_id = 2, values = new Dictionary<string, object?> { ["Name"] = "SPOT_001_440m_box", ["Description"] = "" } },
                        new { object_id = 1, values = new Dictionary<string, object?> { ["Name"] = "SPOT_001_center", ["Description"] = "SPOT_001 | SRC=2023-10-24 | lap=129.8" } },
                    },
                });
            },
        };
        var (siblingFound, siblingDate, siblingSrc) = await RoiResolver.TryResolveSelectionDateAsync(siblingCtx, null, CancellationToken.None);
        Assert(siblingFound && siblingDate == new DateOnly(2023, 10, 24) && siblingSrc.Contains("SPOT_001_center", StringComparison.Ordinal),
            $"Expected sibling date 2023-10-24 from SPOT_001_center, got found={siblingFound}, date={siblingDate}, src={siblingSrc}.");

        // 2. Albers selection ring projection fallback when host transformBatch throws + 440m point expansion
        const string albersWkt =
            "PROJCS[\"CGCS2000_Albers\",GEOGCS[\"CGCS2000\",DATUM[\"D_China_2000\",SPHEROID[\"CGCS2000\",6378137.0,298.257222101]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";
        var ctx = new MockPluginContext
        {
            Snapshot = snap1,
            OnInvoke = (cmd, _) => cmd switch
            {
                "geometry.source" => JsonSerializer.SerializeToElement(new
                {
                    crs = albersWkt,
                    features = new object[]
                    {
                        new { id = 1, type = "Point", parts = new object[] { new { coordinates = new object[] { new { x = 50000.0, y = 4000000.0 } } } } },
                    },
                }),
                "geometry.transformBatch" => throw new InvalidOperationException("Unsupported Albers"),
                _ => throw new InvalidOperationException("Unexpected: " + cmd),
            },
        };

        var (roi, rings) = await RoiResolver.ResolveSelectionWithOverlayAsync(ctx, bufferPercent: 0.0, minSpanMeters: 440.0, CancellationToken.None);
        Assert(roi.Success && rings.Count == 1 && rings[0].Points.Count == 1, $"Albers selection overlay failed: {roi.ErrorMessage}");
        Assert(roi.Bbox.ApproximateHeightKm >= 0.40 && roi.Bbox.ApproximateWidthKm >= 0.40,
            $"Single-point selection should expand to >=440m context: {roi.Bbox.ApproximateWidthKm:F3}x{roi.Bbox.ApproximateHeightKm:F3} km");
    }

    private static async Task TestYearOnlyExtractionAndCrsExclusionAsync()
    {
        Assert(RoiResolver.TryParseYearInText("2017年_示例图斑_v2.1", out int y1) && y1 == 2017, $"Expected 2017, got {y1}");
        Assert(RoiResolver.TryParseYearInText("sample_2021_wgs84", out int y2) && y2 == 2021, $"Expected 2021, got {y2}");
        Assert(RoiResolver.TryParseYearInText("2025-Q3_parcels", out int y3) && y3 == 2025, $"Expected 2025, got {y3}");
        Assert(!RoiResolver.TryParseYearInText("CGCS2000_Albers", out int yNoise1), $"CGCS2000 must not match year: {yNoise1}");
        Assert(!RoiResolver.TryParseYearInText("EPSG:2000_D_China_2000", out int yNoise2), $"EPSG/China_2000 must not match year: {yNoise2}");

        var yearCtx = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "2021年_测试矢量",
                ["layer.path"] = @"C:\data\multi_year.kmz",
            }),
        };
        RoiResolver.TargetDateMatch mYear = await RoiResolver.TryResolveTargetDateAsync(yearCtx, null, CancellationToken.None);
        Assert(mYear.Found && mYear.IsYearOnly && mYear.Year == 2021 && mYear.Date == new DateOnly(2021, 8, 1),
            $"Expected year-only match 2021-08-01, got {mYear}");
    }

    private static async Task TestMultiTableIdAndFullEnvelopeAsync()
    {
        RoiResolver.ClearTableIdCache();
        int? requestedGeomTableId = null;

        // Build 2 rings: ring 0 has 4200 vertices near (116.0, 40.0), ring 1 has 4 vertices at (117.5, 41.2)
        var ring0Coords = new List<double[]>(4200);
        for (int i = 0; i < 4200; i++)
        {
            ring0Coords.Add([116.0 + (i % 100) * 0.0001, 40.0 + (i / 100) * 0.0001]);
        }

        double[][] ring1Coords =
        [
            [117.4, 41.1],
            [117.5, 41.1],
            [117.5, 41.2],
            [117.4, 41.2],
        ];

        var ctx = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "2021年_示例图层",
                ["layer.path"] = @"C:\data\multi_folder.kmz",
                ["layer.count"] = 4,
                ["selection.ids"] = new long[] { 0 },
            }),
            OnInvoke = (cmd, args) =>
            {
                if (cmd == "layer.schema")
                {
                    int tid = args.GetProperty("layer").GetProperty("tableId").GetInt32();
                    return tid switch
                    {
                        0 => JsonSerializer.SerializeToElement(new { name = "区域边界", row_count = 1 }),
                        1 => JsonSerializer.SerializeToElement(new { name = "2025年_示例图层", row_count = 15 }),
                        2 => JsonSerializer.SerializeToElement(new { name = "2021年_示例图层", row_count = 4 }),
                        3 => JsonSerializer.SerializeToElement(new { name = "2017年_示例图层", row_count = 10 }),
                        _ => throw new InvalidOperationException("Table index out of range"),
                    };
                }

                if (cmd == "geometry.source")
                {
                    if (!args.TryGetProperty("layer", out JsonElement layerEl))
                    {
                        throw new InvalidOperationException("No active layer");
                    }

                    requestedGeomTableId = layerEl.GetProperty("tableId").GetInt32();
                    return JsonSerializer.SerializeToElement(new
                    {
                        crs = "EPSG:4326",
                        features = new object[]
                        {
                            new
                            {
                                id = 0,
                                type = "Polygon",
                                parts = new object[]
                                {
                                    new { isClosed = true, coordinates = ring0Coords },
                                    new { isClosed = true, coordinates = ring1Coords },
                                },
                            },
                        },
                    });
                }

                throw new InvalidOperationException("Unexpected command: " + cmd);
            },
        };

        var (roi, rings) = await RoiResolver.ResolveSelectionWithOverlayAsync(ctx, bufferPercent: 0.0, minSpanMeters: 0.0, CancellationToken.None);
        Assert(requestedGeomTableId == 2, $"Expected dynamic tableId=2 for multi-folder KMZ, got {requestedGeomTableId}");
        Assert(roi.Success && rings.Count >= 1, $"Expected valid ROI and overlay rings, got {roi.ErrorMessage}");
        Assert(roi.Bbox.MaxLon >= 117.49 && roi.Bbox.MaxLat >= 41.19,
            $"Full envelope must include far ring beyond 4000-vertex decimation cap, got {roi.Bbox.FormatCompact()}");
    }

    private static async Task TestViewportAndBasemapSwitchAsync()
    {
        // 1. Viewport RPC fallback with EPSG:3857 extent -> WGS84
        (double minMx, double minMy) = RoiResolver.LonLatToWebMercator(116.30, 39.88);
        (double maxMx, double maxMy) = RoiResolver.LonLatToWebMercator(116.42, 39.96);
        string? switchedBasemapId = null;

        var ctx = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["layer.name"] = "2017年_示例" }),
            OnInvoke = (cmd, args) =>
            {
                if (cmd == "viewport.get")
                {
                    return JsonSerializer.SerializeToElement(new
                    {
                        extent = new[] { minMx, minMy, maxMx, maxMy },
                        crs = "EPSG:3857",
                        width = 1280,
                        height = 720,
                    });
                }

                if (cmd == "basemap.list")
                {
                    return JsonSerializer.SerializeToElement(new
                    {
                        enabled = true,
                        layers = new object[]
                        {
                            new { id = "label:year-2017", name = "2017 注记", kind = "annotation" },
                            new { id = "custom:wb-2017", name = "Wayback 2017", kind = "imagery" },
                            new { id = "custom:wb-2021", name = "Wayback 2021", kind = "imagery" },
                        },
                    });
                }

                if (cmd == "basemap.set")
                {
                    switchedBasemapId = args.GetProperty("id").GetString();
                    return JsonSerializer.SerializeToElement(new { enabled = true, active_ids = new[] { switchedBasemapId } });
                }

                throw new InvalidOperationException("Unexpected command: " + cmd);
            },
        };

        RoiResolutionResult vpRoi = await RoiResolver.ResolveViewportAsync(ctx, bufferPercent: 0.0, CancellationToken.None);
        Assert(vpRoi.Success &&
               Math.Abs(vpRoi.Bbox.MinLon - 116.30) < 1e-4 &&
               Math.Abs(vpRoi.Bbox.MaxLat - 39.96) < 1e-4,
            $"Viewport EPSG:3857 resolution mismatch: {vpRoi.Bbox.FormatCompact()} ({vpRoi.ErrorMessage})");

        var (switched2017, name2017) = await RoiResolver.TrySwitchHostBasemapByYearAsync(ctx, 2017, CancellationToken.None);
        Assert(switched2017 && switchedBasemapId == "custom:wb-2017" && name2017 == "Wayback 2017",
            $"Expected basemap.set to custom:wb-2017, got switched={switched2017}, id={switchedBasemapId}, name={name2017}");

        switchedBasemapId = null;
        var (switched2015, _) = await RoiResolver.TrySwitchHostBasemapByYearAsync(ctx, 2015, CancellationToken.None);
        Assert(!switched2015 && switchedBasemapId is null, "Unmatched year 2015 should not call basemap.set.");
    }

    private static void TestForwardProjectionRoundTrip()
    {
        const string krasovskyAlbersWkt =
            "PROJCS[\"Krasovsky_1940_Albers\",GEOGCS[\"GCS_Krasovsky_1940\",DATUM[\"D_Krasovsky_1940\",SPHEROID[\"Krasovsky_1940\",6378245.0,298.3]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"False_Easting\",0.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

        const string cgcsAlbersWkt =
            "PROJCS[\"CGCS2000_Albers\",GEOGCS[\"CGCS2000\",DATUM[\"D_China_2000\",SPHEROID[\"CGCS2000\",6378137.0,298.257222101]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

        const string lccWkt =
            "PROJCS[\"LCC_Test\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Lambert_Conformal_Conic_2SP\"],PARAMETER[\"standard_parallel_1\",30],PARAMETER[\"standard_parallel_2\",62],PARAMETER[\"latitude_of_origin\",0],PARAMETER[\"central_meridian\",105],PARAMETER[\"false_easting\",0],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1]]";

        var cases = new (string Name, string Crs, double Lon, double Lat)[]
        {
            ("Krasovsky_1940_Albers", krasovskyAlbersWkt, 113.25, 34.78),
            ("CGCS2000_Albers", cgcsAlbersWkt, 109.42, 37.56),
            ("UTM_50N", "EPSG:32650", 116.38, 39.92),
            ("CGCS2000_GK_39", "EPSG:4527", 117.15, 40.05),
            ("LCC_2SP", lccWkt, 108.60, 35.20),
            ("WebMercator", "EPSG:3857", 113.25, 34.78),
        };

        foreach (var (name, crs, lon, lat) in cases)
        {
            Assert(ProjectionFallback.CanProject(crs), $"CanProject returned false for {name}");
            Assert(ProjectionFallback.TryForwardProjectPoint(crs, lon, lat, out double x, out double y),
                $"Forward projection failed for {name}");
            Assert(ProjectionFallback.TryInverseProjectPoint(crs, x, y, out double lonBack, out double latBack),
                $"Inverse projection failed for {name}");
            Assert(Math.Abs(lonBack - lon) < 1e-6 && Math.Abs(latBack - lat) < 1e-6,
                $"{name} forward->inverse round-trip drift: ({lon},{lat}) -> ({x:F2},{y:F2}) -> ({lonBack:F7},{latBack:F7})");
            Assert(ProjectionFallback.TryForwardProjectPoint(crs, lonBack, latBack, out double xBack, out double yBack),
                $"Second forward projection failed for {name}");
            Assert(Math.Abs(xBack - x) < 0.01 && Math.Abs(yBack - y) < 0.01,
                $"{name} metric round-trip drift > 0.01m: dx={xBack - x:F4}, dy={yBack - y:F4}");
        }
    }

    private static void TestProjectedResamplerAlbersZeroCracksAndAccuracy()
    {
        const string krasovskyAlbersWkt =
            "PROJCS[\"Krasovsky_1940_Albers\",GEOGCS[\"GCS_Krasovsky_1940\",DATUM[\"D_Krasovsky_1940\",SPHEROID[\"Krasovsky_1940\",6378245.0,298.3]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"False_Easting\",0.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

        const int outW = 800;
        const int outH = 600;

        // Build projected Albers viewport covering ~111..116E, 33..38N.
        SpatialEnvelope extent = BuildProjectedExtentForGeoBox(krasovskyAlbersWkt, 111.0, 33.0, 116.0, 38.0);
        ProjectedTilePlan? maybePlan = ProjectedBasemapResampler.ComputeProjectedTilePlan(
            extent, krasovskyAlbersWkt, outW, outH, maxTilesPerFrame: 42, maxZoom: 18);
        Assert(maybePlan.HasValue, "Failed to compute Krasovsky_1940_Albers tile plan.");
        ProjectedTilePlan plan = maybePlan!.Value;
        Assert(plan.Columns >= 2 && plan.Rows >= 2, $"Expected multi-tile grid to exercise seams, got {plan.Columns}x{plan.Rows} at Z{plan.Zoom}.");

        // 1. Crack-free synthesis test with synthetic non-white tiles (including non-white border stripes).
        var colorTiles = new Dictionary<(int Col, int Row), DecodedRgbImage>();
        for (int r = plan.MinRow; r <= plan.MaxRow; r++)
        {
            for (int c = plan.MinCol; c <= plan.MaxCol; c++)
            {
                byte[] rgb = new byte[256 * 256 * 3];
                byte baseR = (byte)(40 + ((c * 37) % 130));
                byte baseG = (byte)(50 + ((r * 43) % 130));
                byte baseB = (byte)(60 + (((c + r) * 29) % 120));
                for (int y = 0; y < 256; y++)
                {
                    for (int x = 0; x < 256; x++)
                    {
                        int idx = (y * 256 + x) * 3;
                        bool edge = x == 0 || x == 255 || y == 0 || y == 255;
                        rgb[idx] = edge ? (byte)30 : (byte)(baseR + (x >> 4));
                        rgb[idx + 1] = edge ? (byte)110 : (byte)(baseG + (y >> 4));
                        rgb[idx + 2] = edge ? (byte)160 : baseB;
                    }
                }

                colorTiles[(c, r)] = new DecodedRgbImage(256, 256, rgb);
            }
        }

        var sw = Stopwatch.StartNew();
        ResampledBgraImage resampled = ProjectedBasemapResampler.ResampleWebMercatorTilesToProjected(
            extent,
            krasovskyAlbersWkt,
            outW,
            outH,
            plan,
            (c, r) => colorTiles.TryGetValue((c, r), out DecodedRgbImage img) ? img : null);
        sw.Stop();

        Assert(resampled.Width == outW && resampled.Height == outH, $"Unexpected output size {resampled.Width}x{resampled.Height}.");
        Assert(sw.ElapsedMilliseconds < 200, $"800x600 Albers resampling exceeded 200 ms budget: {sw.ElapsedMilliseconds} ms.");

        int uncoveredInterior = 0;
        int whiteCrackInterior = 0;
        byte[] px = resampled.Bgra32Pixels;
        for (int y = 2; y < outH - 2; y++)
        {
            for (int x = 2; x < outW - 2; x++)
            {
                int off = (y * outW + x) * 4;
                byte b = px[off];
                byte g = px[off + 1];
                byte r = px[off + 2];
                byte a = px[off + 3];
                if (a < 255)
                {
                    uncoveredInterior++;
                }
                else if (r >= 245 && g >= 245 && b >= 245)
                {
                    whiteCrackInterior++;
                }
            }
        }

        Assert(uncoveredInterior == 0, $"Interior uncovered crack pixels must be 0, found {uncoveredInterior}.");
        Assert(whiteCrackInterior == 0, $"Interior white crack pixels must be 0, found {whiteCrackInterior}.");

        // 2. Geometric control-point accuracy test: 9 known WGS84 points across 111..116E, 33..38N -> <= 1.5 px error.
        (double Lon, double Lat)[] controlPoints =
        [
            (111.80, 33.85), (113.50, 33.90), (115.20, 34.05),
            (111.90, 35.50), (113.50, 35.50), (115.10, 35.60),
            (112.00, 37.15), (113.60, 37.10), (115.00, 37.00),
        ];

        const double halfWorld = Math.PI * 6378137.0;
        double worldPx = (1L << plan.Zoom) * 256.0;

        var beaconTiles = new Dictionary<(int Col, int Row), byte[]>();
        for (int r = plan.MinRow; r <= plan.MaxRow; r++)
        {
            for (int c = plan.MinCol; c <= plan.MaxCol; c++)
            {
                byte[] dark = new byte[256 * 256 * 3];
                for (int i = 0; i < 256 * 256; i++)
                {
                    dark[i * 3] = 20;
                    dark[i * 3 + 1] = 35;
                    dark[i * 3 + 2] = 45;
                }

                beaconTiles[(c, r)] = dark;
            }
        }

        // Paint crisp 3x3 magenta beacons at each control point's exact Web Mercator pixel (crossing seams cleanly).
        foreach (var (lon, lat) in controlPoints)
        {
            (double mx, double my) = RoiResolver.LonLatToWebMercator(lon, lat);
            double gpx = ((mx + halfWorld) / (2.0 * halfWorld)) * worldPx;
            double gpy = ((halfWorld - my) / (2.0 * halfWorld)) * worldPx;
            int centerGx = (int)Math.Floor(gpx);
            int centerGy = (int)Math.Floor(gpy);

            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int gx = centerGx + dx;
                    int gy = centerGy + dy;
                    int tc = gx >> 8;
                    int tr = gy >> 8;
                    if (beaconTiles.TryGetValue((tc, tr), out byte[]? tileBuf))
                    {
                        int lx = gx & 255;
                        int ly = gy & 255;
                        int off = (ly * 256 + lx) * 3;
                        tileBuf[off] = 255;
                        tileBuf[off + 1] = 0;
                        tileBuf[off + 2] = 255;
                    }
                }
            }
        }

        ResampledBgraImage beaconResampled = ProjectedBasemapResampler.ResampleWebMercatorTilesToProjected(
            extent,
            krasovskyAlbersWkt,
            outW,
            outH,
            plan,
            (c, r) => beaconTiles.TryGetValue((c, r), out byte[]? buf) ? new DecodedRgbImage(256, 256, buf) : null);

        double maxErrPx = 0.0;
        foreach (var (lon, lat) in controlPoints)
        {
            Assert(ProjectionFallback.TryForwardProjectPoint(krasovskyAlbersWkt, lon, lat, out double ax, out double ay),
                $"Forward projection failed for control point ({lon},{lat}).");
            double expX = ((ax - extent.MinX) / (extent.MaxX - extent.MinX)) * outW;
            double expY = ((extent.MaxY - ay) / (extent.MaxY - extent.MinY)) * outH;

            (bool found, double foundX, double foundY) = LocateMagentaCentroid(beaconResampled.Bgra32Pixels, outW, outH, expX, expY, searchRadius: 12);
            Assert(found, $"Control point ({lon},{lat}) beacon not found near ({expX:F1},{expY:F1}).");
            double errPx = double.Hypot(foundX - expX, foundY - expY);
            if (errPx > maxErrPx) maxErrPx = errPx;
            Assert(errPx <= 1.5, $"Control point ({lon},{lat}) error {errPx:F3} px > 1.5 px (expected ({expX:F2},{expY:F2}), found ({foundX:F2},{foundY:F2})).");
        }

        Console.WriteLine($"    Albers 800x600 Z{plan.Zoom} ({plan.Columns}x{plan.Rows} tiles): {sw.ElapsedMilliseconds} ms, cracks=0, maxGcpErr={maxErrPx:F3} px (9 GCPs)");

        // 3. Cancellation token must abort immediately.
        bool threwCancel = false;
        try
        {
            _ = ProjectedBasemapResampler.ResampleWebMercatorTilesToProjected(
                extent, krasovskyAlbersWkt, outW, outH, plan, (_, _) => null, cancellationToken: new CancellationToken(canceled: true));
        }
        catch (OperationCanceledException)
        {
            threwCancel = true;
        }

        Assert(threwCancel, "ResampleWebMercatorTilesToProjected must honor pre-cancelled token.");
    }

    private static void TestProjectedResamplerStaticSnapshotAndOtherCrs()
    {
        const string krasovskyAlbersWkt =
            "PROJCS[\"Krasovsky_1940_Albers\",GEOGCS[\"GCS_Krasovsky_1940\",DATUM[\"D_Krasovsky_1940\",SPHEROID[\"Krasovsky_1940\",6378245.0,298.3]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"False_Easting\",0.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

        const string lccWkt =
            "PROJCS[\"LCC_Test\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Lambert_Conformal_Conic_2SP\"],PARAMETER[\"standard_parallel_1\",30],PARAMETER[\"standard_parallel_2\",62],PARAMETER[\"latitude_of_origin\",0],PARAMETER[\"central_meridian\",105],PARAMETER[\"false_easting\",0],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1]]";

        // 1. Static Sentinel-2 EPSG:4326 snapshot resampled onto Krasovsky_1940_Albers (partial footprint -> transparent outside, accurate inside).
        var s2Box = new GeoBoundingBox(112.0, 34.0, 115.0, 37.0);
        const int srcW = 300;
        const int srcH = 300;
        byte[] s2Rgb = new byte[srcW * srcH * 3];
        for (int i = 0; i < srcW * srcH; i++)
        {
            s2Rgb[i * 3] = 30;
            s2Rgb[i * 3 + 1] = 80;
            s2Rgb[i * 3 + 2] = 50;
        }

        (double Lon, double Lat)[] s2Gcps =
        [
            (112.5, 34.5), (114.5, 34.5), (113.5, 35.5), (112.5, 36.5), (114.5, 36.5),
        ];

        foreach (var (lon, lat) in s2Gcps)
        {
            int cx = (int)Math.Floor(((lon - s2Box.MinLon) / s2Box.WidthDegrees) * srcW);
            int cy = (int)Math.Floor(((s2Box.MaxLat - lat) / s2Box.HeightDegrees) * srcH);
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int x = Math.Clamp(cx + dx, 0, srcW - 1);
                    int y = Math.Clamp(cy + dy, 0, srcH - 1);
                    int off = (y * srcW + x) * 3;
                    s2Rgb[off] = 255;
                    s2Rgb[off + 1] = 0;
                    s2Rgb[off + 2] = 255;
                }
            }
        }

        // Viewport wider than s2Box so outer border stays transparent (alpha == 0).
        SpatialEnvelope widerAlbers = BuildProjectedExtentForGeoBox(krasovskyAlbersWkt, 111.0, 33.0, 116.0, 38.0);
        const int outW = 400;
        const int outH = 300;
        ResampledBgraImage s2Warped = ProjectedBasemapResampler.ResampleStaticSnapshotToProjected(
            widerAlbers,
            krasovskyAlbersWkt,
            outW,
            outH,
            new DecodedRgbImage(srcW, srcH, s2Rgb),
            s2Box,
            sourceIsWebMercator: false);

        Assert(s2Warped.CoveredPixels > 0 && s2Warped.CoveredPixels < outW * outH,
            $"Partial S2 snapshot should cover interior only, got {s2Warped.CoveredPixels}/{outW * outH}.");
        // Corner (0,0) lies outside s2Box -> must remain transparent (alpha == 0), never painted white.
        Assert(s2Warped.Bgra32Pixels[3] == 0, "Pixels outside S2 snapshot footprint must remain transparent (alpha=0).");

        foreach (var (lon, lat) in s2Gcps)
        {
            Assert(ProjectionFallback.TryForwardProjectPoint(krasovskyAlbersWkt, lon, lat, out double ax, out double ay), "Albers forward failed.");
            double expX = ((ax - widerAlbers.MinX) / (widerAlbers.MaxX - widerAlbers.MinX)) * outW;
            double expY = ((widerAlbers.MaxY - ay) / (widerAlbers.MaxY - widerAlbers.MinY)) * outH;
            (bool found, double fx, double fy) = LocateMagentaCentroid(s2Warped.Bgra32Pixels, outW, outH, expX, expY, 10);
            Assert(found, $"S2 static snapshot GCP ({lon},{lat}) not found.");
            double err = double.Hypot(fx - expX, fy - expY);
            Assert(err <= 1.5, $"S2 static snapshot GCP ({lon},{lat}) error {err:F3} px > 1.5 px.");
        }

        // 2. Static EPSG:3857 mosaic snapshot onto LCC_2SP + tile resampling across LCC / UTM / CGCS2000 GK.
        var crsCases = new (string Name, string Crs, double MinLon, double MinLat, double MaxLon, double MaxLat)[]
        {
            ("LCC_2SP", lccWkt, 110.0, 33.0, 115.0, 37.5),
            ("UTM_50N", "EPSG:32650", 115.5, 39.2, 117.2, 40.4),
            ("CGCS2000_GK_39", "EPSG:4527", 116.2, 39.2, 117.8, 40.4),
        };

        byte[] solidTileRgb = new byte[256 * 256 * 3];
        for (int i = 0; i < 256 * 256; i++)
        {
            solidTileRgb[i * 3] = 45;
            solidTileRgb[i * 3 + 1] = 120;
            solidTileRgb[i * 3 + 2] = 90;
        }
        var solidTile = new DecodedRgbImage(256, 256, solidTileRgb);

        foreach (var (name, crs, minLon, minLat, maxLon, maxLat) in crsCases)
        {
            SpatialEnvelope ext = BuildProjectedExtentForGeoBox(crs, minLon, minLat, maxLon, maxLat);
            ProjectedTilePlan? p = ProjectedBasemapResampler.ComputeProjectedTilePlan(ext, crs, 320, 240, 42, 18);
            Assert(p.HasValue, $"Tile plan failed for {name}.");
            ResampledBgraImage img = ProjectedBasemapResampler.ResampleWebMercatorTilesToProjected(
                ext, crs, 320, 240, p!.Value, (_, _) => solidTile);

            int gaps = 0;
            for (int y = 2; y < 238; y++)
            {
                for (int x = 2; x < 318; x++)
                {
                    if (img.Bgra32Pixels[(y * 320 + x) * 4 + 3] < 255)
                    {
                        gaps++;
                    }
                }
            }

            Assert(gaps == 0, $"{name} tile resampling had {gaps} interior gaps.");
        }
    }

    private static async Task TestDefaultMainMapBasemapLifecycleAsync()
    {
        // 1. Default policy assertion: enabled by default iff host supports IMapExtensions.
        Assert(ImageryPanelControl.ShouldEnableMainMapProjectionByDefault(hostSupportsCustomBasemap: true),
            "Main-map basemap projection must default to enabled when host implements IMapExtensions.");
        Assert(!ImageryPanelControl.ShouldEnableMainMapProjectionByDefault(hostSupportsCustomBasemap: false),
            "Main-map basemap projection must default to disabled when host lacks IMapExtensions.");

        using var service = new ImageryService(new HttpClient());

        // 2. Host without IMapExtensions -> overlay gracefully unsupported, SetEnabled is safe no-op.
        var nonMapCtx = new MockPluginContext();
        using (var unsupportedOverlay = new MainMapBasemapOverlay(nonMapCtx, service, static a => a()))
        {
            Assert(!unsupportedOverlay.IsSupportedByHost, "MockPluginContext should not report IMapExtensions support.");
            unsupportedOverlay.SetEnabled(true);
            Assert(!unsupportedOverlay.IsEnabled && !unsupportedOverlay.IsRegistered,
                "Unsupported host must remain disabled and unregistered.");
        }

        // 3. Host implementing IMapExtensions -> enabled by default, pre-load render emits ZERO draw calls,
        //    scene activation immediately marks renderable + invalidates, unchecking immediately unregisters, Dispose cleans up.
        var mapCtx = new MockMapPluginContext();
        using (var overlay = new MainMapBasemapOverlay(mapCtx, service, static a => a()))
        {
            Assert(overlay.IsSupportedByHost, "MockMapPluginContext must report IMapExtensions support.");

            // Simulate panel constructor auto-enabling when host supports custom basemap.
            overlay.SetEnabled(ImageryPanelControl.ShouldEnableMainMapProjectionByDefault(overlay.IsSupportedByHost));
            Assert(overlay.IsEnabled && overlay.IsRegistered, "Overlay must be enabled and registered after default startup.");
            Assert(mapCtx.RegisterBasemapCalls == 1 && mapCtx.ActiveBasemapRegistrations == 1,
                $"Expected 1 active basemap registration, got calls={mapCtx.RegisterBasemapCalls}, active={mapCtx.ActiveBasemapRegistrations}.");
            Assert(!overlay.HasRenderableContent, "Before loading any imagery, HasRenderableContent must be false.");
            Assert(mapCtx.LastBasemapCallback is not null, "RegisterBasemap callback was not captured.");

            // Invoke the real registered callback with a null DrawingContext BEFORE any imagery is loaded:
            // must return early without touching DrawingContext (proves zero white fill / zero host basemap occlusion).
            const string krasovskyWkt =
                "PROJCS[\"Krasovsky_1940_Albers\",GEOGCS[\"GCS_Krasovsky_1940\",DATUM[\"D_Krasovsky_1940\",SPHEROID[\"Krasovsky_1940\",6378245.0,298.3]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"False_Easting\",0.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";
            var albersFrame = new MapFrame(
                BuildProjectedExtentForGeoBox(krasovskyWkt, 111.0, 33.0, 116.0, 38.0),
                krasovskyWkt,
                800,
                600);
            mapCtx.LastBasemapCallback!(null!, albersFrame);

            // Activate a Wayback scene -> immediately renderable and invalidates map without user re-toggling.
            int invBefore = mapCtx.InvalidateCalls;
            var wbScene = new ImageryScene(
                Id: "wb_test",
                Source: ImagerySource.EsriWayback,
                AcquiredUtc: new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero),
                CloudCover: null,
                Platform: "Esri Wayback",
                Title: "Wayback 2024",
                TileUrlTemplate: "https://example.invalid/tile/{level}/{row}/{col}",
                ReleaseNumber: 12345);
            overlay.SetActiveScene(wbScene);
            Assert(overlay.HasRenderableContent, "Wayback scene activation must make overlay renderable.");
            Assert(mapCtx.InvalidateCalls > invBefore, "Activating Wayback scene while enabled must invalidate main map.");

            // Switch to Sentinel-2 static snapshot -> decodes PNG on background thread and invalidates map.
            var s2Scene = new ImageryScene(
                Id: "s2_test",
                Source: ImagerySource.Sentinel2L2A,
                AcquiredUtc: new DateTimeOffset(2024, 8, 1, 0, 0, 0, TimeSpan.Zero),
                CloudCover: 5.0,
                Platform: "sentinel-2a",
                Title: "S2 Test");
            overlay.SetActiveScene(s2Scene);

            byte[] miniRgb = new byte[16 * 16 * 3];
            Array.Fill(miniRgb, (byte)90);
            byte[] miniPng = PurePngEncoder.EncodeRgb24(miniRgb, 16, 16);
            int invBeforeSnap = mapCtx.InvalidateCalls;
            overlay.SetRenderedSnapshot(new RenderedImagery(
                miniPng, 16, 16, s2Scene, RenderPreset.TrueColor, PublicTestBbox, "EPSG:4326", "test"));

            // Wait briefly for background PNG decode to complete and invalidate.
            var swWait = Stopwatch.StartNew();
            while (swWait.ElapsedMilliseconds < 2000 && !overlay.HasRenderableContent)
            {
                await Task.Delay(10);
            }

            Assert(overlay.HasRenderableContent, "Rendered Sentinel-2 snapshot should become renderable after background decode.");
            Assert(mapCtx.InvalidateCalls > invBeforeSnap, "Decoded snapshot must trigger map invalidation.");

            // Manual uncheck -> immediately disposes registration and restores host basemap.
            overlay.SetEnabled(false);
            Assert(!overlay.IsEnabled && !overlay.IsRegistered, "Unchecking must disable and unregister overlay.");
            Assert(mapCtx.ActiveBasemapRegistrations == 0,
                $"Expected 0 active registrations after SetEnabled(false), got {mapCtx.ActiveBasemapRegistrations}.");

            // Re-check -> registers cleanly again.
            overlay.SetEnabled(true);
            Assert(overlay.IsEnabled && overlay.IsRegistered && mapCtx.ActiveBasemapRegistrations == 1,
                "Re-enabling must re-register basemap cleanly.");

            // Explicit Dispose + idempotent second Dispose must release registration and ignore post-dispose calls.
            overlay.Dispose();
            overlay.Dispose();
            Assert(!overlay.IsEnabled && !overlay.IsRegistered && mapCtx.ActiveBasemapRegistrations == 0,
                "Dispose must release active basemap registration.");
            overlay.SetEnabled(true);
            overlay.SetActiveScene(wbScene);
            Assert(mapCtx.ActiveBasemapRegistrations == 0, "Post-dispose calls must be safe no-ops.");
        }

        // 4. Construct ImageryPanelControl directly with IMapExtensions host and non-IMapExtensions host
        //    to assert default toggle state, immediate registration, uncheck unregister, and zero pre-load draw.
        var panelMapCtx = new MockMapPluginContext();
        using (var panel = new ImageryPanelControl(panelMapCtx, service))
        {
            Assert(panel.IsMainMapProjectionChecked, "ImageryPanelControl must default _projectToMainMapToggle to checked when host supports IMapExtensions.");
            Assert(panel.IsMainMapOverlayEnabled && panel.IsMainMapOverlayRegistered,
                "ImageryPanelControl must enable and register MainMapBasemapOverlay immediately upon construction.");
            Assert(panelMapCtx.RegisterBasemapCalls == 1 && panelMapCtx.ActiveBasemapRegistrations == 1,
                $"Panel ctor must register basemap once, got calls={panelMapCtx.RegisterBasemapCalls}, active={panelMapCtx.ActiveBasemapRegistrations}.");
            Assert(!panel.HasMainMapRenderableContent, "Newly constructed panel must have no renderable content yet.");

            // Uncheck toggle -> immediately unregisters and restores host basemap.
            panel.SetMainMapProjectionCheckedForTest(false);
            Assert(!panel.IsMainMapOverlayEnabled && !panel.IsMainMapOverlayRegistered && panelMapCtx.ActiveBasemapRegistrations == 0,
                "Unchecking _projectToMainMapToggle must unregister basemap immediately.");

            // Re-check -> re-registers cleanly.
            panel.SetMainMapProjectionCheckedForTest(true);
            Assert(panel.IsMainMapOverlayEnabled && panel.IsMainMapOverlayRegistered && panelMapCtx.ActiveBasemapRegistrations == 1,
                "Re-checking _projectToMainMapToggle must re-register basemap.");
        }

        Assert(panelMapCtx.ActiveBasemapRegistrations == 0, "Disposing ImageryPanelControl must release basemap registration.");

        var panelNoMapCtx = new MockPluginContext();
        using (var panelNoMap = new ImageryPanelControl(panelNoMapCtx, service))
        {
            Assert(!panelNoMap.IsMainMapProjectionChecked && !panelNoMap.IsMainMapOverlayEnabled && !panelNoMap.IsMainMapOverlayRegistered,
                "Host without IMapExtensions must keep main-map projection unchecked and unregistered.");
        }
    }

    private static async Task TestSameSourcePeriodSwitchClearsStaleWarpedFrameAsync()
    {
        const string krasovskyWkt =
            "PROJCS[\"Krasovsky_1940_Albers\",GEOGCS[\"GCS_Krasovsky_1940\",DATUM[\"D_Krasovsky_1940\",SPHEROID[\"Krasovsky_1940\",6378245.0,298.3]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"False_Easting\",0.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";
        const string lccWkt =
            "PROJCS[\"LCC_Test\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Lambert_Conformal_Conic_2SP\"],PARAMETER[\"standard_parallel_1\",30],PARAMETER[\"standard_parallel_2\",62],PARAMETER[\"latitude_of_origin\",0],PARAMETER[\"central_meridian\",105],PARAMETER[\"false_easting\",0],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1]]";

        SpatialEnvelope extent1 = BuildProjectedExtentForGeoBox(krasovskyWkt, 111.0, 33.0, 116.0, 38.0);
        SpatialEnvelope extent2 = BuildProjectedExtentForGeoBox(krasovskyWkt, 111.4, 33.2, 116.4, 38.2);

        using var service = new ImageryService(new HttpClient());
        var mapCtx = new MockMapPluginContext();
        using var overlay = new MainMapBasemapOverlay(mapCtx, service, static a => a());
        overlay.SetEnabled(true);

        // 1. Wayback same-source release switch (111 -> 222): exact ContentKey gate + immediate stale clear.
        var wb111 = new ImageryScene(
            Id: "wb_111",
            Source: ImagerySource.EsriWayback,
            AcquiredUtc: new DateTimeOffset(2017, 7, 1, 0, 0, 0, TimeSpan.Zero),
            CloudCover: null,
            Platform: "Esri Wayback",
            Title: "Wayback 2017",
            TileUrlTemplate: "https://example.invalid/111/{level}/{row}/{col}",
            ReleaseNumber: 111);
        var wb222 = new ImageryScene(
            Id: "wb_222",
            Source: ImagerySource.EsriWayback,
            AcquiredUtc: new DateTimeOffset(2021, 7, 1, 0, 0, 0, TimeSpan.Zero),
            CloudCover: null,
            Platform: "Esri Wayback",
            Title: "Wayback 2021",
            TileUrlTemplate: "https://example.invalid/222/{level}/{row}/{col}",
            ReleaseNumber: 222);

        overlay.SetActiveScene(wb111);
        overlay.SeedWarpedStateForTest(extent1, krasovskyWkt, "wb:111");
        Assert(overlay.CurrentWarpedContentKey == "wb:111", "Expected seeded warped ContentKey wb:111.");
        Assert(overlay.CanReuseWarpedStateFor(krasovskyWkt, "wb:111"), "Same release must pass exact ContentKey gate.");
        Assert(!overlay.CanReuseWarpedStateFor(krasovskyWkt, "wb:222"),
            "Prefix-only match must NOT pass: wb:111 must be rejected when wb:222 is required.");

        // Idempotent SetActiveScene with identical release & template must NOT clear current warped frame.
        overlay.SetActiveScene(wb111 with { Title = "Wayback 2017 (refresh)" });
        Assert(overlay.CurrentWarpedContentKey == "wb:111",
            "Re-applying the same Wayback release/template must keep current warped state intact.");

        // Switching to release 222 must immediately clear old _warpedState and invalidate map.
        int invBeforeWbSwitch = mapCtx.InvalidateCalls;
        overlay.SetActiveScene(wb222);
        Assert(overlay.CurrentWarpedContentKey is null,
            $"Switching Wayback 111 -> 222 must clear old warped state immediately, got '{overlay.CurrentWarpedContentKey}'.");
        Assert(!overlay.CanReuseWarpedStateFor(krasovskyWkt, "wb:222") && !overlay.CanReuseWarpedStateFor(krasovskyWkt, "wb:111"),
            "Cleared warped state must not pass reuse gate for old or new release.");
        Assert(mapCtx.InvalidateCalls > invBeforeWbSwitch, "Wayback release switch must trigger map invalidation.");

        // 2. Same-release pan/zoom (ContentKey unchanged): warped state stays reusable across shifted extent.
        overlay.SeedWarpedStateForTest(extent1, krasovskyWkt, "wb:222");
        var shiftedFrame = new MapFrame(extent2, krasovskyWkt, 800, 600);
        Assert(overlay.CanReuseWarpedStateFor(shiftedFrame.Crs!, "wb:222"),
            "Same Wayback release during pan/zoom must still allow smooth warped-frame reuse.");
        Assert(!overlay.CanReuseWarpedStateFor(lccWkt, "wb:222"),
            "Different projected CRS must NOT reuse warped frame even with matching ContentKey.");

        // 3. Static snapshot same-source revision switch (rev1 -> rev2): exact ContentKey gate + immediate clear.
        var s2Old = new ImageryScene("s2_old", ImagerySource.Sentinel2L2A, new DateTimeOffset(2020, 7, 1, 0, 0, 0, TimeSpan.Zero), 2.0, "sentinel-2a", "S2 2020");
        var s2New = new ImageryScene("s2_new", ImagerySource.Sentinel2L2A, new DateTimeOffset(2024, 7, 1, 0, 0, 0, TimeSpan.Zero), 3.0, "sentinel-2b", "S2 2024");
        overlay.SetActiveScene(s2Old);
        Assert(overlay.CurrentWarpedContentKey is null, "Switching from Wayback to Sentinel-2 must clear old Wayback warped state.");

        byte[] rgb1 = new byte[16 * 16 * 3];
        Array.Fill(rgb1, (byte)80);
        byte[] png1 = PurePngEncoder.EncodeRgb24(rgb1, 16, 16);
        byte[] rgb2 = new byte[16 * 16 * 3];
        Array.Fill(rgb2, (byte)160);
        byte[] png2 = PurePngEncoder.EncodeRgb24(rgb2, 16, 16);

        overlay.SetRenderedSnapshot(new RenderedImagery(png1, 16, 16, s2Old, RenderPreset.TrueColor, PublicTestBbox, "EPSG:4326", "rev1"));
        long rev1 = overlay.CurrentSnapshotRevision;
        var swWait = Stopwatch.StartNew();
        while (swWait.ElapsedMilliseconds < 2000 && !overlay.HasRenderableContent)
        {
            await Task.Delay(10);
        }

        Assert(overlay.HasRenderableContent, "First Sentinel-2 snapshot should decode and become renderable.");
        overlay.SeedWarpedStateForTest(extent1, krasovskyWkt, $"snap:{rev1}");
        Assert(overlay.CanReuseWarpedStateFor(krasovskyWkt, $"snap:{rev1}"),
            "Same snapshot revision during pan/zoom must pass exact ContentKey reuse gate.");
        Assert(!overlay.CanReuseWarpedStateFor(krasovskyWkt, $"snap:{rev1 + 1}"),
            "Prefix-only match must NOT pass: old snapshot revision must be rejected for next revision.");

        // Pushing a new snapshot revision must synchronously clear old _warpedState BEFORE decode completes.
        int invBeforeSnapSwitch = mapCtx.InvalidateCalls;
        overlay.SetRenderedSnapshot(new RenderedImagery(png2, 16, 16, s2New, RenderPreset.TrueColor, PublicTestBbox, "EPSG:4326", "rev2"));
        long rev2 = overlay.CurrentSnapshotRevision;
        Assert(rev2 == rev1 + 1, $"Expected snapshot revision to increment ({rev1} -> {rev2}).");
        Assert(overlay.CurrentWarpedContentKey is null,
            $"New snapshot revision must clear old warped state immediately, got '{overlay.CurrentWarpedContentKey}'.");
        Assert(!overlay.CanReuseWarpedStateFor(krasovskyWkt, $"snap:{rev1}") &&
               !overlay.CanReuseWarpedStateFor(krasovskyWkt, $"snap:{rev2}"),
            "Cleared snapshot warped state must not pass reuse gate for old or new revision.");
        Assert(mapCtx.InvalidateCalls > invBeforeSnapSwitch, "New snapshot revision must invalidate main map immediately.");
    }

    private static async Task TestCopernicusEoxCatalogUrlsAndYearClampingAsync(string outDir)
    {
        // 1. All 9 annual layers (2017..2025) and exact WMTS GoogleMapsCompatible {z}/{y}/{x}.jpg URL generation
        IReadOnlyList<ImageryScene> catalog = CopernicusEoxClient.GetAnnualCatalog();
        Assert(catalog.Count == 9, $"Expected 9 EOX years (2017-2025), got {catalog.Count}.");
        Assert(catalog[0].ReleaseNumber == 2025 && catalog[^1].ReleaseNumber == 2017, "EOX catalog must be sorted newest-first (2025..2017).");

        for (int year = 2017; year <= 2025; year++)
        {
            string expected = $"https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless-{year}_3857/default/GoogleMapsCompatible/{{z}}/{{y}}/{{x}}.jpg";
            string actual = CopernicusEoxClient.BuildTileUrlTemplate(year);
            Assert(actual == expected, $"EOX URL mismatch for {year}: {actual}");
            int idx = CopernicusEoxClient.FindMatchingYearIndex(catalog, year);
            Assert(idx >= 0 && catalog[idx].ReleaseNumber == year && catalog[idx].TileUrlTemplate == expected,
                $"EOX catalog lookup failed for {year}.");
        }

        // 2. Clamping out-of-range layer years to [2017, 2025]
        Assert(CopernicusEoxClient.ClampYear(2014) == 2017, "2014 must clamp to 2017.");
        Assert(CopernicusEoxClient.ClampYear(2016) == 2017, "2016 must clamp to 2017.");
        Assert(CopernicusEoxClient.ClampYear(2026) == 2025, "2026 must clamp to 2025.");
        Assert(CopernicusEoxClient.ClampYear(2030) == 2025, "2030 must clamp to 2025.");
        Assert(CopernicusEoxClient.BuildTileUrlTemplate(2015).Contains("s2cloudless-2017_3857", StringComparison.Ordinal),
            "Out-of-range low year must clamp in URL.");
        Assert(CopernicusEoxClient.BuildTileUrlTemplate(2028).Contains("s2cloudless-2025_3857", StringComparison.Ordinal),
            "Out-of-range high year must clamp in URL.");
        Assert(catalog[CopernicusEoxClient.FindMatchingYearIndex(catalog, 2015)].ReleaseNumber == 2017,
            "FindMatchingYearIndex(2015) must pick 2017.");
        Assert(catalog[CopernicusEoxClient.FindMatchingYearIndex(catalog, 2027)].ReleaseNumber == 2025,
            "FindMatchingYearIndex(2027) must pick 2025.");

        // 3. Offline Mock HTTP preview stitching + EPSG:3857 GeoTIFF export + XYZ template
        byte[] tileRgb = new byte[256 * 256 * 3];
        for (int i = 0; i < 256 * 256; i++)
        {
            tileRgb[i * 3] = 40;
            tileRgb[i * 3 + 1] = 135;
            tileRgb[i * 3 + 2] = 65;
        }
        byte[] tilePng = PurePngEncoder.EncodeRgb24(tileRgb, 256, 256);

        var requestedUrls = new ConcurrentBag<string>();
        using var mockHttp = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            string u = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(u);
            Assert(u.Contains("/s2cloudless-2021_3857/default/GoogleMapsCompatible/", StringComparison.Ordinal),
                $"Unexpected EOX tile URL: {u}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(tilePng),
            });
        }));

        using var service = new ImageryService(mockHttp);
        IReadOnlyList<ImageryScene> searched = await service.SearchScenesAsync(
            ImagerySource.CopernicusCloudless, PublicTestBbox, new DateOnly(2017, 1, 1), new DateOnly(2025, 12, 31), 20.0, 24, CancellationToken.None);
        Assert(searched.Count == 9, $"Service search expected 9 EOX scenes, got {searched.Count}.");

        ImageryScene scene2021 = searched[CopernicusEoxClient.FindMatchingYearIndex(searched, 2021)];
        RenderedImagery preview = await service.RenderPreviewAsync(scene2021, PublicTestBbox, RenderPreset.TrueColor, 768, CancellationToken.None);
        Assert(PurePngEncoder.HasPngSignature(preview.PngBytes), "EOX stitched preview must be valid PNG.");
        Assert(preview.Crs == "EPSG:3857", $"Expected EPSG:3857 for EOX preview, got {preview.Crs}.");
        Assert(preview.XyzTileUrlTemplate == CopernicusEoxClient.BuildTileUrlTemplate(2021), "EOX XYZ URL template mismatch.");
        Assert(!requestedUrls.IsEmpty, "EOX preview must fetch tiles via HTTP.");

        string eoxExportDir = Path.Combine(outDir, "eox_export");
        ExportResult exp = await service.ExportAsync(scene2021, PublicTestBbox, RenderPreset.TrueColor, 768, eoxExportDir, CancellationToken.None);
        Assert(File.Exists(exp.PrimaryFilePath) && exp.PrimaryFilePath.EndsWith("EOX_S2Cloudless_2021.tif", StringComparison.OrdinalIgnoreCase),
            $"Unexpected EOX export path: {exp.PrimaryFilePath}");
        Assert(PurePngEncoder.HasTiffSignature(File.ReadAllBytes(exp.PrimaryFilePath)), "EOX GeoTIFF signature invalid.");
        Assert(exp.Crs == "EPSG:3857", "EOX export CRS must be EPSG:3857.");
    }

    private static async Task TestPcMosaicDefaultAndGenericStreamingSwitchAsync()
    {
        const string krasovskyWkt =
            "PROJCS[\"Krasovsky_1940_Albers\",GEOGCS[\"GCS_Krasovsky_1940\",DATUM[\"D_Krasovsky_1940\",SPHEROID[\"Krasovsky_1940\",6378245.0,298.3]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"False_Easting\",0.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

        // 1. FormatTileUrl supports {level}/{row}/{col}, {z}/{y}/{x}, and {z}/{x}/{y}
        Assert(MainMapBasemapOverlay.FormatTileUrl("https://ex.invalid/{level}/{row}/{col}", 12, 3400, 1550) == "https://ex.invalid/12/1550/3400",
            "Wayback {level}/{row}/{col} format mismatch.");
        Assert(MainMapBasemapOverlay.FormatTileUrl("https://ex.invalid/{z}/{y}/{x}.jpg", 12, 3400, 1550) == "https://ex.invalid/12/1550/3400.jpg",
            "EOX {z}/{y}/{x} format mismatch.");
        Assert(MainMapBasemapOverlay.FormatTileUrl("https://ex.invalid/{z}/{x}/{y}.png?a=1", 12, 3400, 1550) == "https://ex.invalid/12/3400/1550.png?a=1",
            "XYZ {z}/{x}/{y} format mismatch.");

        // 2. Mock Planetary Computer STAC + /mosaic/register -> index 0 MUST be IsMosaic=true streaming item
        int registerCalls = 0;
        using var mockHttp = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url == PlanetaryComputerClient.StacSearchEndpoint)
            {
                string stacJson = """
                {
                  "type": "FeatureCollection",
                  "features": [
                    {
                      "id": "S2B_MSIL2A_20250812_MOCK_A",
                      "bbox": [116.0, 39.5, 117.0, 40.5],
                      "properties": { "datetime": "2025-08-12T03:05:11Z", "eo:cloud_cover": 3.4, "platform": "Sentinel-2B" }
                    },
                    {
                      "id": "S2A_MSIL2A_20250725_MOCK_B",
                      "bbox": [116.0, 39.5, 117.0, 40.5],
                      "properties": { "datetime": "2025-07-25T03:05:09Z", "eo:cloud_cover": 6.1, "platform": "Sentinel-2A" }
                    }
                  ]
                }
                """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(stacJson, Encoding.UTF8, "application/json"),
                });
            }

            if (url == PlanetaryComputerClient.MosaicRegisterEndpoint)
            {
                Interlocked.Increment(ref registerCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"searchid\":\"mocksearch2025abcdef\"}", Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        using var service = new ImageryService(mockHttp);
        IReadOnlyList<ImageryScene> s2Scenes = await service.SearchScenesAsync(
            ImagerySource.Sentinel2L2A, PublicTestBbox, new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0, 10, CancellationToken.None);
        Assert(s2Scenes.Count == 3, $"Expected 1 mosaic + 2 single S2 scenes, got {s2Scenes.Count}.");
        Assert(s2Scenes[0].IsMosaic, "Index 0 of Sentinel-2 scene list MUST be the multi-scene mosaic.");
        Assert(s2Scenes[0].DisplayLabel.StartsWith("★ 多景无缝镶嵌（流式底图）", StringComparison.Ordinal),
            $"Unexpected mosaic display label: {s2Scenes[0].DisplayLabel}");
        Assert(!s2Scenes[1].IsMosaic && s2Scenes[1].Id == "S2B_MSIL2A_20250812_MOCK_A", "Single scenes must remain selectable below mosaic.");

        StreamingTileSource? s2StreamRgb = await service.ResolveStreamingTileSourceAsync(
            s2Scenes[0], PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None);
        Assert(s2StreamRgb is { IsValid: true }, "S2 mosaic must resolve a valid StreamingTileSource.");
        Assert(s2StreamRgb!.MinZoom == 9 && s2StreamRgb.MaxZoom == 14, $"S2 mosaic zoom bounds expected 9..14, got {s2StreamRgb.MinZoom}..{s2StreamRgb.MaxZoom}.");
        Assert(s2StreamRgb.UrlTemplate!.Contains("/mocksearch2025abcdef/tiles/WebMercatorQuad/{z}/{x}/{y}.png", StringComparison.Ordinal) &&
               s2StreamRgb.UrlTemplate.Contains("assets=visual", StringComparison.Ordinal),
            $"Unexpected S2 TrueColor mosaic URL: {s2StreamRgb.UrlTemplate}");

        StreamingTileSource? s2StreamSwir = await service.ResolveStreamingTileSourceAsync(
            s2Scenes[0], PublicTestBbox, RenderPreset.Swir, CancellationToken.None);
        Assert(s2StreamSwir is { IsValid: true } && s2StreamSwir.StreamKey != s2StreamRgb.StreamKey,
            "Switching preset (TrueColor -> SWIR) must produce distinct StreamKey.");
        Assert(s2StreamSwir!.UrlTemplate!.Contains("assets=B12", StringComparison.Ordinal), "SWIR mosaic URL must use B12.");
        Assert(registerCalls == 1, $"Second preset on same search must reuse cached searchId (expected 1 register call, got {registerCalls}).");

        // Landsat mosaic minZoom == 8
        IReadOnlyList<ImageryScene> lsScenes = await service.SearchScenesAsync(
            ImagerySource.LandsatC2L2, PublicTestBbox, new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0, 10, CancellationToken.None);
        Assert(lsScenes.Count >= 2 && lsScenes[0].IsMosaic, "Landsat scene list must prepend mosaic at index 0.");
        StreamingTileSource? lsStream = await service.ResolveStreamingTileSourceAsync(
            lsScenes[0], PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None);
        Assert(lsStream is { MinZoom: 8, MaxZoom: 14 }, $"Landsat mosaic zoom bounds expected 8..14, got {lsStream?.MinZoom}..{lsStream?.MaxZoom}.");

        // Single scene must NOT return streaming source (preserves single-scene footprint snapshot path)
        StreamingTileSource? singleStream = await service.ResolveStreamingTileSourceAsync(
            s2Scenes[1], PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None);
        Assert(singleStream is null, "Single scene should return null streaming source and use footprint snapshot.");

        // 3. MainMapBasemapOverlay generic streaming switch clears stale warped frame across Wayback -> EOX -> PC RGB -> PC SWIR -> Custom delegate
        var mapCtx = new MockMapPluginContext();
        using var overlay = new MainMapBasemapOverlay(mapCtx, service, static a => a());
        overlay.SetEnabled(true);
        SpatialEnvelope extent = BuildProjectedExtentForGeoBox(krasovskyWkt, 111.0, 33.0, 116.0, 38.0);

        var eox2025 = CopernicusEoxClient.GetAnnualCatalog()[0];
        overlay.SetActiveScene(eox2025);
        Assert(overlay.CurrentStreamKey == "eox:2025" && overlay.HasRenderableContent, "EOX 2025 must activate eox:2025 stream.");
        overlay.SeedWarpedStateForTest(extent, krasovskyWkt, "eox:2025");
        Assert(overlay.CanReuseWarpedStateFor(krasovskyWkt, "eox:2025"), "Same EOX year must reuse warped state.");

        // Switch EOX 2025 -> S2 Mosaic TrueColor -> must clear stale EOX warped state immediately
        overlay.SetStreamingTileSource(s2StreamRgb);
        Assert(overlay.CurrentStreamKey == s2StreamRgb.StreamKey, "Overlay must switch to S2 TrueColor stream.");
        Assert(overlay.CurrentWarpedContentKey is null, "Switching EOX -> S2 Mosaic must clear stale warped state immediately.");

        // Seed warped state for S2 TrueColor, then switch preset to S2 SWIR -> must clear stale RGB frame immediately
        overlay.SeedWarpedStateForTest(extent, krasovskyWkt, s2StreamRgb.StreamKey);
        overlay.SetStreamingTileSource(s2StreamSwir);
        Assert(overlay.CurrentStreamKey == s2StreamSwir.StreamKey && overlay.CurrentWarpedContentKey is null,
            "Switching preset TrueColor -> SWIR must clear stale warped frame immediately.");

        // Switch to pluggable CustomTileFetcher delegate (CDSE POST style)
        int customFetchCalls = 0;
        var customStream = new StreamingTileSource(
            StreamKey: "cdse:20250501:20251015:20.0:TrueColor:v1",
            MinZoom: 9,
            MaxZoom: 14,
            UrlTemplate: null,
            CustomTileFetcher: (_, _, _, _) =>
            {
                Interlocked.Increment(ref customFetchCalls);
                return Task.FromResult<byte[]?>(null);
            });
        overlay.SetStreamingTileSource(customStream);
        Assert(overlay.CurrentStreamKey == customStream.StreamKey && overlay.HasRenderableContent,
            "CustomTileFetcher streaming source must mark overlay renderable.");
    }

    private static void TestGrowingSeasonAndTargetDateWindows()
    {
        // 1. Historical layer years -> snow-free growing season {Y}-05-01 .. {Y}-10-15
        var todayLate2026 = new DateOnly(2026, 12, 14);
        var (s2025, e2025) = ImageryDatePolicy.ComputeGrowingSeasonForYear(2025, todayLate2026);
        Assert(s2025 == new DateOnly(2025, 5, 1) && e2025 == new DateOnly(2025, 10, 15),
            $"2025 growing season mismatch: {s2025}..{e2025}");

        var (s2017, e2017) = ImageryDatePolicy.ComputeGrowingSeasonForYear(2017, todayLate2026);
        Assert(s2017 == new DateOnly(2017, 5, 1) && e2017 == new DateOnly(2017, 10, 15),
            $"2017 growing season mismatch: {s2017}..{e2017}");

        // 2. Current year BEFORE May 1 -> fallback {Y}-01-01 .. today
        var todayEarly2026 = new DateOnly(2026, 3, 15);
        var (sEarly, eEarly) = ImageryDatePolicy.ComputeGrowingSeasonForYear(2026, todayEarly2026);
        Assert(sEarly == new DateOnly(2026, 1, 1) && eEarly == new DateOnly(2026, 3, 15),
            $"Pre-May current-year fallback mismatch: {sEarly}..{eEarly}");

        // 3. Current year DURING growing season (May 1 .. Oct 15) -> {Y}-05-01 .. today
        var todayMid2026 = new DateOnly(2026, 7, 20);
        var (sMid, eMid) = ImageryDatePolicy.ComputeGrowingSeasonForYear(2026, todayMid2026);
        Assert(sMid == new DateOnly(2026, 5, 1) && eMid == new DateOnly(2026, 7, 20),
            $"Mid-season current-year clamp mismatch: {sMid}..{eMid}");

        // 4. Current year AFTER Oct 15 -> {Y}-05-01 .. {Y}-10-15
        var (sAfter, eAfter) = ImageryDatePolicy.ComputeGrowingSeasonForYear(2026, todayLate2026);
        Assert(sAfter == new DateOnly(2026, 5, 1) && eAfter == new DateOnly(2026, 10, 15),
            $"Post-Oct15 current-year window mismatch: {sAfter}..{eAfter}");

        // 5. Exact attribute date D -> D-45 .. min(D+45, today)
        var (dStart1, dEnd1) = ImageryDatePolicy.ComputeWindowAroundDate(new DateOnly(2023, 10, 24), todayLate2026);
        Assert(dStart1 == new DateOnly(2023, 9, 9) && dEnd1 == new DateOnly(2023, 12, 8),
            $"Historical exact-date window mismatch: {dStart1}..{dEnd1}");

        var (dStart2, dEnd2) = ImageryDatePolicy.ComputeWindowAroundDate(new DateOnly(2026, 12, 1), todayLate2026);
        Assert(dStart2 == new DateOnly(2026, 10, 17) && dEnd2 == todayLate2026,
            $"Recent exact-date clamp to today mismatch: {dStart2}..{dEnd2}");
    }

    private static async Task TestCopernicusCdseOAuthProcessApiAndRedactionAsync(string outDir)
    {
        const string fakeClientId = "sh-test-client-987654";
        const string fakeSecret = "SUPER_SECRET_CDSE_VALUE_XYZ987";
        const string fakeToken1 = "eyJhbGciOiJSUzI1NiJ9.MOCK_TOKEN_ONE_ABC123.sig1";
        const string fakeToken2 = "eyJhbGciOiJSUzI1NiJ9.MOCK_TOKEN_TWO_DEF456.sig2";

        // 1. Credential resolution priority: private file > plugin.json settings > environment variables
        string credFile = Path.Combine(outDir, "cdse_cred_test", CdseCredentialStore.PrivateFileName);
        CdseCredentialStore.ClearPrivateFile(credFile);

        var envMap = new Dictionary<string, string?>
        {
            [CdseCredentialStore.EnvClientIdKey] = "env-client-id",
            [CdseCredentialStore.EnvClientSecretKey] = "env-client-secret",
        };
        string? ReadEnv(string k) => envMap.TryGetValue(k, out string? v) ? v : null;

        // Only env set -> env wins
        var resEnv = CdseCredentialStore.Resolve(credFile, PluginSettings.Defaults, ReadEnv);
        Assert(resEnv.Credentials.IsConfigured && resEnv.SourceLabel == "环境变量" && resEnv.Credentials.ClientId == "env-client-id",
            $"Expected env fallback, got {resEnv.SourceLabel}");

        // Settings + env -> settings wins over env
        var settingsWithCreds = PluginSettings.Defaults with { CdseClientId = "cfg-client-id", CdseClientSecret = "cfg-client-secret" };
        var resCfg = CdseCredentialStore.Resolve(credFile, settingsWithCreds, ReadEnv);
        Assert(resCfg.Credentials.IsConfigured && resCfg.SourceLabel == "插件设置" && resCfg.Credentials.ClientId == "cfg-client-id",
            $"Expected plugin settings over env, got {resCfg.SourceLabel}");

        // Private file + settings + env -> private file wins
        CdseCredentialStore.SavePrivateFile(credFile, new CdseCredentials(fakeClientId, fakeSecret));
        var resFile = CdseCredentialStore.Resolve(credFile, settingsWithCreds, ReadEnv);
        Assert(resFile.Credentials.IsConfigured && resFile.SourceLabel == "私有文件" && resFile.Credentials.ClientId == fakeClientId,
            $"Expected private file highest priority, got {resFile.SourceLabel}");

        // ToString must NEVER expose raw secret
        Assert(!resFile.Credentials.ToString().Contains(fakeSecret, StringComparison.Ordinal),
            "CdseCredentials.ToString leaked client_secret.");

        // Clear private file -> falls back cleanly
        CdseCredentialStore.ClearPrivateFile(credFile);
        Assert(!File.Exists(credFile), "ClearPrivateFile must remove credential file.");

        // 2. Process API JSON payload & all 6 Evalscripts verification
        foreach (RenderPreset preset in Enum.GetValues<RenderPreset>())
        {
            string eval = CopernicusCdseClient.GetEvalscript(preset);
            Assert(eval.StartsWith("//VERSION=3", StringComparison.Ordinal) && eval.Contains("evaluatePixel", StringComparison.Ordinal),
                $"Invalid CDSE Evalscript for {preset}.");

            string payload = CopernicusCdseClient.BuildProcessPayloadJson(
                [116.32, 39.88, 116.42, 39.96],
                CopernicusCdseClient.Epsg4326CrsUri,
                new DateOnly(2025, 5, 1),
                new DateOnly(2025, 10, 15),
                20.0,
                512,
                512,
                "image/png",
                preset);
            using var doc = JsonDocument.Parse(payload);
            JsonElement data0 = doc.RootElement.GetProperty("input").GetProperty("data")[0];
            Assert(data0.GetProperty("type").GetString() == "sentinel-2-l2a", "CDSE collection must be sentinel-2-l2a.");
            JsonElement filter = data0.GetProperty("dataFilter");
            Assert(filter.GetProperty("mosaickingOrder").GetString() == "leastCC", "CDSE mosaickingOrder must be leastCC.");
            Assert(Math.Abs(filter.GetProperty("maxCloudCoverage").GetDouble() - 20.0) < 1e-6, "CDSE maxCloudCoverage mismatch.");
            Assert(filter.GetProperty("timeRange").GetProperty("from").GetString() == "2025-05-01T00:00:00Z", "CDSE timeRange.from mismatch.");
            Assert(filter.GetProperty("timeRange").GetProperty("to").GetString() == "2025-10-15T23:59:59Z", "CDSE timeRange.to mismatch.");
        }

        // 3. OAuth2 Mock token cache + proactive 60s renewal + 401 forced refresh retry once + preview/tile/GeoTIFF + strict redaction
        DateTimeOffset clock = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        int tokenCalls = 0;
        int processCalls = 0;
        bool simulate401Once = false;
        bool simulateErrorLeak = false;

        byte[] sampleRgb = new byte[256 * 256 * 3];
        Array.Fill(sampleRgb, (byte)110);
        byte[] samplePng = PurePngEncoder.EncodeRgb24(sampleRgb, 256, 256);
        byte[] sampleTiff = PureGeoTiffEncoder.EncodeRgb24Projected(sampleRgb, 256, 256, 12948600.0, 4860000.0, 10.0, 10.0, 3857);

        using var mockHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url == CopernicusCdseClient.TokenEndpoint)
            {
                int callNum = Interlocked.Increment(ref tokenCalls);
                string form = await req.Content!.ReadAsStringAsync(ct);
                Assert(form.Contains("grant_type=client_credentials", StringComparison.Ordinal), "OAuth must use client_credentials.");
                if (simulateErrorLeak)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent(
                            $"{{\"error\":\"invalid_client\",\"detail\":\"bad client_secret {fakeSecret} and Bearer {fakeToken1}\",\"access_token\":\"{fakeToken2}\"}}",
                            Encoding.UTF8,
                            "application/json"),
                    };
                }

                string issued = callNum == 1 ? fakeToken1 : fakeToken2;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"access_token\":\"{issued}\",\"expires_in\":300}}", Encoding.UTF8, "application/json"),
                };
            }

            if (url == CopernicusCdseClient.ProcessEndpoint)
            {
                Interlocked.Increment(ref processCalls);
                if (simulate401Once)
                {
                    simulate401Once = false;
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent($"{{\"message\":\"expired Bearer {fakeToken1}\"}}", Encoding.UTF8, "application/json"),
                    };
                }

                if (simulateErrorLeak)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent($"Error echoing {fakeSecret} Bearer {fakeToken2}", Encoding.UTF8, "text/plain"),
                    };
                }

                string body = await req.Content!.ReadAsStringAsync(ct);
                bool wantsTiff = body.Contains("image/tiff", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(wantsTiff ? sampleTiff : samplePng),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var service = new ImageryService(mockHttp, () => clock);

        // 3a. Unconfigured CDSE must throw friendly CdseNotConfiguredException (never unhandled crash) & return null stream
        bool caughtNotConfigured = false;
        try
        {
            _ = await service.SearchScenesAsync(
                ImagerySource.CopernicusCdse, PublicTestBbox, new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0, 10, CancellationToken.None);
        }
        catch (CdseNotConfiguredException ex)
        {
            caughtNotConfigured = ex.Message.Contains("未配置", StringComparison.Ordinal);
        }
        Assert(caughtNotConfigured, "Unconfigured CDSE search must raise friendly CdseNotConfiguredException.");

        var virtualScene = CopernicusCdseClient.CreateVirtualScene(new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0);
        Assert(await service.ResolveStreamingTileSourceAsync(virtualScene, PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None) is null,
            "Unconfigured CDSE must return null streaming source.");

        // 3b. Configure credentials -> token cache hit within validity, proactive refresh at T+245s (>= expires-60s)
        service.SetCdseCredentials(new CdseCredentials(fakeClientId, fakeSecret));
        IReadOnlyList<ImageryScene> cdseScenes = await service.SearchScenesAsync(
            ImagerySource.CopernicusCdse, PublicTestBbox, new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0, 10, CancellationToken.None);
        Assert(cdseScenes.Count == 1 && cdseScenes[0].Source == ImagerySource.CopernicusCdse, "Configured CDSE must return virtual mosaic scene.");

        RenderedImagery p1 = await service.RenderPreviewAsync(cdseScenes[0], PublicTestBbox, RenderPreset.TrueColor, 512, CancellationToken.None);
        Assert(PurePngEncoder.HasPngSignature(p1.PngBytes), "CDSE preview must return valid PNG.");
        Assert(p1.XyzTileUrlTemplate is null, "CDSE XyzTileUrlTemplate MUST be null (never leak token into XYZ link).");
        Assert(tokenCalls == 1, $"First CDSE request should call token endpoint once, got {tokenCalls}.");

        // Second call 100s later (< 300 - 60 = 240s) -> must reuse cached token (tokenCalls stays 1)
        clock = clock.AddSeconds(100);
        _ = await service.RenderPreviewAsync(cdseScenes[0], PublicTestBbox, RenderPreset.Swir, 512, CancellationToken.None);
        Assert(tokenCalls == 1, $"Cached CDSE token must be reused within lead window, got tokenCalls={tokenCalls}.");

        // 3c. Simulate 401 on Process API -> must force-refresh token ONCE and succeed
        simulate401Once = true;
        int procBefore401 = processCalls;
        RenderedImagery pRetry = await service.RenderPreviewAsync(cdseScenes[0], PublicTestBbox, RenderPreset.Ndvi, 512, CancellationToken.None);
        Assert(PurePngEncoder.HasPngSignature(pRetry.PngBytes), "CDSE 401 retry must succeed.");
        Assert(tokenCalls == 2, $"CDSE 401 must force 1 token refresh (expected tokenCalls=2, got {tokenCalls}).");
        Assert(processCalls == procBefore401 + 2, "CDSE 401 must retry Process API exactly once.");

        // 3d. Advance clock past proactive 60s renewal margin (expires at T+100+300=400s -> T+345s triggers refresh)
        clock = clock.AddSeconds(245);
        ExportResult cdseExp = await service.ExportAsync(
            cdseScenes[0], PublicTestBbox, RenderPreset.Nbr, 512, Path.Combine(outDir, "cdse_export"), CancellationToken.None);
        Assert(tokenCalls == 3, $"Proactive 60s renewal must refresh token (expected tokenCalls=3, got {tokenCalls}).");
        Assert(File.Exists(cdseExp.PrimaryFilePath) && PurePngEncoder.HasTiffSignature(File.ReadAllBytes(cdseExp.PrimaryFilePath)),
            "CDSE GeoTIFF export must produce valid TIFF.");
        Assert(!cdseExp.PrimaryFilePath.Contains(fakeSecret, StringComparison.Ordinal) &&
               !cdseExp.PrimaryFilePath.Contains(fakeToken1, StringComparison.Ordinal) &&
               !cdseExp.PrimaryFilePath.Contains(fakeToken2, StringComparison.Ordinal),
            "CDSE export filename must NEVER contain secrets or tokens.");

        // 3e. Streaming tile fetcher (Z9..Z14 valid, Z8 out-of-range returns null)
        StreamingTileSource? cdseStream = await service.ResolveStreamingTileSourceAsync(
            cdseScenes[0], PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None);
        Assert(cdseStream is { IsValid: true, MinZoom: 9, MaxZoom: 14, UrlTemplate: null } && cdseStream.CustomTileFetcher is not null,
            "CDSE streaming source must use CustomTileFetcher with Z9..Z14.");
        byte[]? z10Tile = await cdseStream!.CustomTileFetcher!(10, 842, 388, CancellationToken.None);
        Assert(z10Tile is { Length: >= 8 } && PurePngEncoder.HasPngSignature(z10Tile), "CDSE Z10 tile fetch must return valid PNG.");
        byte[]? z8Tile = await cdseStream.CustomTileFetcher(8, 210, 97, CancellationToken.None);
        Assert(z8Tile is null, "CDSE out-of-range Z8 tile must return null.");

        // 3f. Strict redaction on HTTP error responses containing secret and Bearer token
        simulateErrorLeak = true;
        string? procErrMsg = null;
        try
        {
            _ = await service.RenderPreviewAsync(cdseScenes[0], PublicTestBbox, RenderPreset.TrueColor, 512, CancellationToken.None);
        }
        catch (HttpRequestException ex)
        {
            procErrMsg = ex.Message;
        }

        Assert(!string.IsNullOrWhiteSpace(procErrMsg), "Expected HttpRequestException from simulated 400.");
        Assert(!procErrMsg!.Contains(fakeSecret, StringComparison.Ordinal) &&
               !procErrMsg.Contains(fakeToken1, StringComparison.Ordinal) &&
               !procErrMsg.Contains(fakeToken2, StringComparison.Ordinal) &&
               procErrMsg.Contains("[REDACTED]", StringComparison.Ordinal),
            $"Process API error leaked sensitive data: {procErrMsg}");

        var (valOk, valMsg) = await service.ValidateCdseCredentialsAsync(new CdseCredentials(fakeClientId, fakeSecret), CancellationToken.None);
        Assert(!valOk, "Simulated 401 validation must return Ok=false.");
        Assert(!valMsg.Contains(fakeSecret, StringComparison.Ordinal) &&
               !valMsg.Contains(fakeToken1, StringComparison.Ordinal) &&
               !valMsg.Contains(fakeToken2, StringComparison.Ordinal) &&
               valMsg.Contains("[REDACTED]", StringComparison.Ordinal),
            $"Validation error leaked sensitive data: {valMsg}");
    }

    private static void TestProjectedResamplerTilePxGuardAndMinZoomBounds()
    {
        // T2 R2 micro-optimization guard: TilePx == 256 == (1 << TilePxShift)
        Assert(ProjectedBasemapResampler.TilePx == 256 &&
               ProjectedBasemapResampler.TilePx == (1 << ProjectedBasemapResampler.TilePxShift),
            "ProjectedBasemapResampler TilePx shift consistency check failed.");

        const string krasovskyAlbersWkt =
            "PROJCS[\"Krasovsky_1940_Albers\",GEOGCS[\"GCS_Krasovsky_1940\",DATUM[\"D_Krasovsky_1940\",SPHEROID[\"Krasovsky_1940\",6378245.0,298.3]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"False_Easting\",0.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

        // County-scale viewport with S2 minZoom=9 -> produces valid plan with Zoom >= 9 and TileCount <= 42
        SpatialEnvelope countyExtent = BuildProjectedExtentForGeoBox(krasovskyAlbersWkt, 119.3, 40.8, 120.2, 41.5);
        ProjectedTilePlan? countyPlan = ProjectedBasemapResampler.ComputeProjectedTilePlan(
            countyExtent, krasovskyAlbersWkt, 800, 600, maxTilesPerFrame: 42, maxZoom: 14, minZoom: 9);
        Assert(countyPlan.HasValue && countyPlan.Value.Zoom >= 9 && countyPlan.Value.Zoom <= 14 && countyPlan.Value.TileCount <= 42,
            $"County-scale S2 Albers plan invalid: {countyPlan}");

        // Huge national-scale viewport with S2 minZoom=9 -> returns null instead of flooding hundreds of tiles
        SpatialEnvelope hugeExtent = BuildProjectedExtentForGeoBox(krasovskyAlbersWkt, 90.0, 22.0, 125.0, 48.0);
        ProjectedTilePlan? hugePlanS2 = ProjectedBasemapResampler.ComputeProjectedTilePlan(
            hugeExtent, krasovskyAlbersWkt, 800, 600, maxTilesPerFrame: 42, maxZoom: 14, minZoom: 9);
        Assert(!hugePlanS2.HasValue, "Oversized viewport at minZoom=9 exceeding tile budget must return null rather than flooding.");

        // Same huge viewport with EOX minZoom=1 -> gracefully steps down to low zoom within tile budget
        ProjectedTilePlan? hugePlanEox = ProjectedBasemapResampler.ComputeProjectedTilePlan(
            hugeExtent, krasovskyAlbersWkt, 800, 600, maxTilesPerFrame: 42, maxZoom: 14, minZoom: 1);
        Assert(hugePlanEox.HasValue && hugePlanEox.Value.TileCount <= 42,
            $"Huge viewport at minZoom=1 should step down cleanly: {hugePlanEox}");
    }

    private static async Task TestTransientTileFailureCooldownAndSelfHealAsync()
    {
        byte[] tileRgb = new byte[256 * 256 * 3];
        for (int i = 0; i < 256 * 256; i++)
        {
            tileRgb[i * 3] = 55;
            tileRgb[i * 3 + 1] = 145;
            tileRgb[i * 3 + 2] = 85;
        }
        byte[] validPng = PurePngEncoder.EncodeRgb24(tileRgb, 256, 256);

        DateTimeOffset clock = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        using var service = new ImageryService(new HttpClient());
        var mapCtx = new MockMapPluginContext();
        using var overlay = new MainMapBasemapOverlay(
            mapCtx,
            service,
            static a => a(),
            utcNowProvider: () => clock,
            failedTileCooldown: TimeSpan.FromSeconds(7));
        overlay.SetEnabled(true);

        // 1. Tile A: 1st fetch returns null (429/504), 2nd fetch returns valid 256x256 PNG
        const string streamKey = "pc:sentinel-2-l2a:r2-self-heal:TrueColor";
        int tileAAttempts = 0;
        var firstFailDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondOkDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var stream = new StreamingTileSource(
            StreamKey: streamKey,
            MinZoom: 9,
            MaxZoom: 14,
            UrlTemplate: null,
            CustomTileFetcher: (_, x, _, _) =>
            {
                if (x == 842)
                {
                    int n = Interlocked.Increment(ref tileAAttempts);
                    if (n == 1)
                    {
                        firstFailDone.TrySetResult(true);
                        return Task.FromResult<byte[]?>(null); // transient 429/504
                    }

                    secondOkDone.TrySetResult(true);
                    return Task.FromResult<byte[]?>(validPng);
                }

                // Tile B (x == 843): 1st fetch returns corrupt bytes -> decode fails, 2nd returns valid PNG
                return Task.FromResult<byte[]?>(null);
            });

        overlay.SetStreamingTileSource(stream);
        overlay.ScheduleTileFetchForTest(streamKey, 10, 842, 388, stream);
        await firstFailDone.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Wait briefly for ScheduleTileFetch worker to record failure and clear _inFlight
        var swWaitFail = Stopwatch.StartNew();
        while (swWaitFail.ElapsedMilliseconds < 2000 && overlay.FailedTileCooldownCount == 0)
        {
            await Task.Delay(10);
        }

        Assert(tileAAttempts == 1, $"Expected 1 initial fetch attempt, got {tileAAttempts}.");
        Assert(overlay.CachedTileCount == 0 && !overlay.HasCachedTilePixels(streamKey, 10, 842, 388),
            "Failed tile (bytes==null) MUST NOT be inserted into _tileCache.");
        Assert(overlay.FailedTileCooldownCount == 1,
            $"Failed tile should enter bounded cooldown cache, got count={overlay.FailedTileCooldownCount}.");

        // 2. Within cooldown (+3s < 7s): repeated scheduling must NOT hammer fetcher
        clock = clock.AddSeconds(3);
        for (int i = 0; i < 6; i++)
        {
            overlay.ScheduleTileFetchForTest(streamKey, 10, 842, 388, stream);
        }

        await Task.Delay(50);
        Assert(tileAAttempts == 1, $"Fetcher must not be hammered during cooldown (expected 1, got {tileAAttempts}).");
        Assert(overlay.CachedTileCount == 0, "Cache must remain empty during cooldown.");

        // 3. After cooldown expires (+5s -> total +8s >= 7s): same TileKey automatically retries, heals _tileCache, and invalidates map
        clock = clock.AddSeconds(5);
        int invBeforeHeal = mapCtx.InvalidateCalls;
        overlay.ScheduleTileFetchForTest(streamKey, 10, 842, 388, stream);
        await secondOkDone.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var swWaitHeal = Stopwatch.StartNew();
        while (swWaitHeal.ElapsedMilliseconds < 2000 && !overlay.HasCachedTilePixels(streamKey, 10, 842, 388))
        {
            await Task.Delay(10);
        }

        Assert(tileAAttempts == 2, $"Expected automatic retry after cooldown expiry (expected 2, got {tileAAttempts}).");
        Assert(overlay.HasCachedTilePixels(streamKey, 10, 842, 388) && overlay.CachedTileCount == 1,
            "Self-healed tile must be stored with valid 256x256 RGB24 pixels in _tileCache.");
        Assert(overlay.FailedTileCooldownCount == 0,
            $"Successful retry must clear tile from cooldown cache, got count={overlay.FailedTileCooldownCount}.");
        Assert(mapCtx.InvalidateCalls > invBeforeHeal,
            "Self-healed tile must trigger map invalidation.");

        // 4. Corrupt decode failure + manual ClearFailedTiles() bypasses cooldown immediately
        int tileBAttempts = 0;
        var tileBStream = new StreamingTileSource(
            StreamKey: "eox:2025",
            MinZoom: 1,
            MaxZoom: 14,
            UrlTemplate: null,
            CustomTileFetcher: (_, _, _, _) =>
            {
                int n = Interlocked.Increment(ref tileBAttempts);
                return Task.FromResult<byte[]?>(n == 1 ? [1, 2, 3, 4, 5, 6, 7, 8, 9, 10] : validPng);
            });
        overlay.SetStreamingTileSource(tileBStream);
        overlay.ScheduleTileFetchForTest("eox:2025", 10, 843, 388, tileBStream);

        var swWaitB1 = Stopwatch.StartNew();
        while (swWaitB1.ElapsedMilliseconds < 2000 && overlay.FailedTileCooldownCount == 0)
        {
            await Task.Delay(10);
        }

        Assert(tileBAttempts == 1 && !overlay.HasCachedTilePixels("eox:2025", 10, 843, 388),
            "Corrupt tile bytes must not populate _tileCache and must enter cooldown.");

        // ClearFailedTiles allows immediate retry without advancing clock
        overlay.ClearFailedTiles();
        Assert(overlay.FailedTileCooldownCount == 0, "ClearFailedTiles must empty cooldown cache.");
        overlay.ScheduleTileFetchForTest("eox:2025", 10, 843, 388, tileBStream);

        var swWaitB2 = Stopwatch.StartNew();
        while (swWaitB2.ElapsedMilliseconds < 2000 && !overlay.HasCachedTilePixels("eox:2025", 10, 843, 388))
        {
            await Task.Delay(10);
        }

        Assert(tileBAttempts == 2 && overlay.HasCachedTilePixels("eox:2025", 10, 843, 388),
            "Manual ClearFailedTiles must allow immediate self-heal retry.");
    }

    private static void TestTemporalRangePresetsAndArchiveBounds()
    {
        // 1. All 8 presets and exact ordered Chinese labels
        string[] expectedLabels =
        [
            "近 30 天",
            "近 3 个月",
            "近 6 个月",
            "近 1 年",
            "全部存档",
            "按年份（生长季 5–10月）",
            "按年份（全年）",
            "自定义日期…",
        ];
        Assert(TemporalSelectionPolicy.Presets.Count == 8, $"Expected 8 temporal presets, got {TemporalSelectionPolicy.Presets.Count}.");
        for (int i = 0; i < expectedLabels.Length; i++)
        {
            Assert(TemporalSelectionPolicy.Presets[i].Label == expectedLabels[i],
                $"Preset[{i}] label mismatch: expected '{expectedLabels[i]}', got '{TemporalSelectionPolicy.Presets[i].Label}'.");
        }

        // 2. Archive min/max years and descending year lists per source
        var today = new DateOnly(2026, 12, 26);
        Assert(TemporalSelectionPolicy.GetMinArchiveYear(ImagerySource.EsriWayback) == 2014, "Wayback min year must be 2014.");
        Assert(TemporalSelectionPolicy.GetMinArchiveYear(ImagerySource.Sentinel2L2A) == 2015, "S2 min year must be 2015.");
        Assert(TemporalSelectionPolicy.GetMinArchiveYear(ImagerySource.LandsatC2L2) == 1984, "Landsat min year must be 1984.");
        Assert(TemporalSelectionPolicy.GetMinArchiveYear(ImagerySource.CopernicusCdse) == 2015, "CDSE min year must be 2015.");
        Assert(TemporalSelectionPolicy.GetMinArchiveYear(ImagerySource.CopernicusCloudless) == 2017, "EOX min year must be 2017.");
        Assert(TemporalSelectionPolicy.GetMaxArchiveYear(ImagerySource.CopernicusCloudless, today) == 2025, "EOX max year must be 2025.");

        IReadOnlyList<int> wbYears = TemporalSelectionPolicy.GetAvailableYears(ImagerySource.EsriWayback, today);
        Assert(wbYears[0] == 2026 && wbYears[^1] == 2014 && wbYears.Count == 13, $"Wayback years mismatch: {wbYears[0]}..{wbYears[^1]} ({wbYears.Count}).");
        IReadOnlyList<int> s2Years = TemporalSelectionPolicy.GetAvailableYears(ImagerySource.Sentinel2L2A, today);
        Assert(s2Years[0] == 2026 && s2Years[^1] == 2015 && s2Years.Count == 12, $"S2 years mismatch: {s2Years[0]}..{s2Years[^1]}.");
        IReadOnlyList<int> lsYears = TemporalSelectionPolicy.GetAvailableYears(ImagerySource.LandsatC2L2, today);
        Assert(lsYears[0] == 2026 && lsYears[^1] == 1984 && lsYears.Count == 43, $"Landsat years mismatch: {lsYears[0]}..{lsYears[^1]}.");
        IReadOnlyList<int> eoxYears = TemporalSelectionPolicy.GetAvailableYears(ImagerySource.CopernicusCloudless, today);
        Assert(eoxYears[0] == 2025 && eoxYears[^1] == 2017 && eoxYears.Count == 9, $"EOX years mismatch: {eoxYears[0]}..{eoxYears[^1]}.");

        // 3. Relative & AllArchive presets
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.Sentinel2L2A, TemporalRangePreset.Last30Days, null, today) ==
               (today.AddDays(-30), today), "Last30Days mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.Sentinel2L2A, TemporalRangePreset.Last3Months, null, today) ==
               (today.AddMonths(-3), today), "Last3Months mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.Sentinel2L2A, TemporalRangePreset.Last6Months, null, today) ==
               (today.AddMonths(-6), today), "Last6Months mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.Sentinel2L2A, TemporalRangePreset.Last1Year, null, today) ==
               (today.AddYears(-1), today), "Last1Year mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.EsriWayback, TemporalRangePreset.AllArchive, null, today) ==
               (new DateOnly(2014, 1, 1), today), "Wayback AllArchive mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.Sentinel2L2A, TemporalRangePreset.AllArchive, null, today) ==
               (new DateOnly(2015, 1, 1), today), "S2 AllArchive mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.LandsatC2L2, TemporalRangePreset.AllArchive, null, today) ==
               (new DateOnly(1984, 1, 1), today), "Landsat AllArchive mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.CopernicusCdse, TemporalRangePreset.AllArchive, null, today) ==
               (new DateOnly(2015, 1, 1), today), "CDSE AllArchive mismatch.");

        // 4. YearGrowingSeason (reusing ImageryDatePolicy) & YearFull (with current-year truncation + source clamping)
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.Sentinel2L2A, TemporalRangePreset.YearGrowingSeason, 2021, today) ==
               (new DateOnly(2021, 5, 1), new DateOnly(2021, 10, 15)), "S2 2021 growing season mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.Sentinel2L2A, TemporalRangePreset.YearGrowingSeason, 2010, today) ==
               (new DateOnly(2015, 5, 1), new DateOnly(2015, 10, 15)), "S2 pre-2015 growing season must clamp to 2015.");
        var todayEarly = new DateOnly(2026, 3, 10);
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.CopernicusCdse, TemporalRangePreset.YearGrowingSeason, 2026, todayEarly) ==
               (new DateOnly(2026, 1, 1), todayEarly), "Pre-May current-year growing season fallback mismatch.");
        var todayMid = new DateOnly(2026, 7, 15);
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.LandsatC2L2, TemporalRangePreset.YearGrowingSeason, 2026, todayMid) ==
               (new DateOnly(2026, 5, 1), todayMid), "Mid-season current-year truncation mismatch.");

        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.LandsatC2L2, TemporalRangePreset.YearFull, 1998, today) ==
               (new DateOnly(1998, 1, 1), new DateOnly(1998, 12, 31)), "Landsat 1998 YearFull mismatch.");
        Assert(TemporalSelectionPolicy.ResolvePresetDateRange(ImagerySource.EsriWayback, TemporalRangePreset.YearFull, 2026, todayMid) ==
               (new DateOnly(2026, 1, 1), todayMid), "Current-year YearFull must truncate at today.");
    }

    private static async Task TestCopernicusEoxDateRangeFilteringAndFallbackAsync()
    {
        // 1. Direct CopernicusEoxClient.FilterCatalogByDateRange cases
        var full = CopernicusEoxClient.FilterCatalogByDateRange(new DateOnly(2017, 1, 1), new DateOnly(2025, 12, 31));
        Assert(full.Count == 9 && full[0].ReleaseNumber == 2025 && full[^1].ReleaseNumber == 2017,
            $"Full EOX range mismatch: count={full.Count}.");

        var multi = CopernicusEoxClient.FilterCatalogByDateRange(new DateOnly(2020, 5, 1), new DateOnly(2022, 10, 15));
        Assert(multi.Count == 3 && multi[0].ReleaseNumber == 2022 && multi[1].ReleaseNumber == 2021 && multi[2].ReleaseNumber == 2020,
            $"Multi-year EOX range mismatch: {string.Join(",", multi.Select(s => s.ReleaseNumber))}");

        var single = CopernicusEoxClient.FilterCatalogByDateRange(new DateOnly(2021, 1, 1), new DateOnly(2021, 12, 31));
        Assert(single.Count == 1 && single[0].ReleaseNumber == 2021, $"Single-year EOX filter mismatch: count={single.Count}.");

        var swapped = CopernicusEoxClient.FilterCatalogByDateRange(new DateOnly(2023, 6, 1), new DateOnly(2021, 3, 1));
        Assert(swapped.Count == 3 && swapped[0].ReleaseNumber == 2023 && swapped[^1].ReleaseNumber == 2021,
            "Swapped EOX date range must normalize cleanly.");

        var below = CopernicusEoxClient.FilterCatalogByDateRange(new DateOnly(2010, 1, 1), new DateOnly(2016, 12, 31));
        Assert(below.Count == 1 && below[0].ReleaseNumber == 2017,
            $"Below-2017 EOX filter must safely clamp to [2017], got {string.Join(",", below.Select(s => s.ReleaseNumber))}");

        var above = CopernicusEoxClient.FilterCatalogByDateRange(new DateOnly(2026, 1, 1), new DateOnly(2028, 12, 31));
        Assert(above.Count == 1 && above[0].ReleaseNumber == 2025,
            $"Above-2025 EOX filter must safely clamp to [2025], got {string.Join(",", above.Select(s => s.ReleaseNumber))}");

        // 2. Through ImageryService.SearchScenesAsync(CopernicusCloudless, ...)
        using var service = new ImageryService(new HttpClient());
        var svcRange = await service.SearchScenesAsync(
            ImagerySource.CopernicusCloudless, PublicTestBbox, new DateOnly(2019, 1, 1), new DateOnly(2021, 12, 31), 20.0, 24, CancellationToken.None);
        Assert(svcRange.Count == 3 && svcRange[0].ReleaseNumber == 2021 && svcRange[^1].ReleaseNumber == 2019,
            $"ImageryService EOX search ignored date range: {string.Join(",", svcRange.Select(s => s.ReleaseNumber))}");

        var svcAbove = await service.SearchScenesAsync(
            ImagerySource.CopernicusCloudless, PublicTestBbox, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 26), 20.0, 24, CancellationToken.None);
        Assert(svcAbove.Count == 1 && svcAbove[0].ReleaseNumber == 2025,
            "ImageryService EOX search for 2026 must safely clamp to 2025.");
    }

    private static void TestCustomDatePickerResolutionAndValidation()
    {
        // 1. Valid from SelectedDate (rawText null)
        Assert(TemporalSelectionPolicy.TryResolveCustomDateRange(
                new DateTime(2024, 5, 1), null, new DateTime(2024, 10, 15), null,
                out DateOnly s1, out DateOnly e1, out string? err1) &&
               s1 == new DateOnly(2024, 5, 1) && e1 == new DateOnly(2024, 10, 15) && err1 is null,
            $"Valid SelectedDate range failed: {err1}");

        // 2. Valid single-day (start == end)
        Assert(TemporalSelectionPolicy.TryResolveCustomDateRange(
                new DateTime(2025, 6, 1), "2025-06-01", new DateTime(2025, 6, 1), "2025-06-01",
                out DateOnly sEq, out DateOnly eEq, out string? errEq) &&
               sEq == new DateOnly(2025, 6, 1) && eEq == sEq && errEq is null,
            $"Same-day custom range should be valid: {errEq}");

        // 3. Typed valid YYYY-MM-DD overrides stale SelectedDate
        Assert(TemporalSelectionPolicy.TryResolveCustomDateRange(
                new DateTime(2026, 1, 1), "2023-04-05", new DateTime(2026, 2, 1), "2023-09-20",
                out DateOnly sTyped, out DateOnly eTyped, out string? errTyped) &&
               sTyped == new DateOnly(2023, 4, 5) && eTyped == new DateOnly(2023, 9, 20) && errTyped is null,
            $"Typed text should override stale SelectedDate: {errTyped}");

        // 4. Reject startDate > endDate with clear Chinese error
        Assert(!TemporalSelectionPolicy.TryResolveCustomDateRange(
                new DateTime(2025, 10, 1), "2025-10-01", new DateTime(2025, 5, 1), "2025-05-01",
                out _, out _, out string? errInverted) &&
               !string.IsNullOrWhiteSpace(errInverted) && errInverted.Contains("不能晚于", StringComparison.Ordinal),
            $"Inverted custom date range must be rejected with Chinese message, got: {errInverted}");

        // 5. Reject null/empty dates
        Assert(!TemporalSelectionPolicy.TryResolveCustomDateRange(
                null, null, new DateTime(2025, 5, 1), "2025-05-01",
                out _, out _, out string? errNullStart) &&
               !string.IsNullOrWhiteSpace(errNullStart) && errNullStart.Contains("开始日期", StringComparison.Ordinal),
            $"Null start date must be rejected, got: {errNullStart}");

        // 6. Cleared textbox (empty string) MUST NOT silently fall back to stale SelectedDate
        Assert(!TemporalSelectionPolicy.TryResolveCustomDateRange(
                new DateTime(2025, 1, 1), "   ", new DateTime(2025, 5, 1), "2025-05-01",
                out _, out _, out string? errCleared) &&
               !string.IsNullOrWhiteSpace(errCleared) && errCleared.Contains("开始日期", StringComparison.Ordinal),
            $"Cleared textbox with stale SelectedDate must be rejected, got: {errCleared}");

        // 7. Invalid typed text MUST NOT silently fall back to stale SelectedDate
        Assert(!TemporalSelectionPolicy.TryResolveCustomDateRange(
                new DateTime(2025, 1, 1), "2025-01-01", new DateTime(2025, 5, 1), "2025-99-99",
                out _, out _, out string? errInvalidText) &&
               !string.IsNullOrWhiteSpace(errInvalidText) && errInvalidText.Contains("格式无效", StringComparison.Ordinal),
            $"Invalid typed text with stale SelectedDate must be rejected, got: {errInvalidText}");
    }

    private static async Task TestTemporalAutoMatchUiSyncAndPanelStateAsync()
    {
        var today = new DateOnly(2026, 12, 26);

        // 1. Pure policy auto-match state synchronization across all 5 sources
        TemporalUiSyncState s2Year = TemporalSelectionPolicy.BuildStateForAutoMatchedYear(
            ImagerySource.Sentinel2L2A, 2021, TemporalRangePreset.Last1Year, null, today.AddYears(-1), today, today);
        Assert(s2Year.RequiresUiSync && s2Year.Preset == TemporalRangePreset.YearGrowingSeason && s2Year.SelectedYear == 2021 &&
               s2Year.StartDate == new DateOnly(2021, 5, 1) && s2Year.EndDate == new DateOnly(2021, 10, 15),
            $"S2 year auto-match sync mismatch: {s2Year}");

        TemporalUiSyncState lsExact = TemporalSelectionPolicy.BuildStateForAutoMatchedExactDate(
            ImagerySource.LandsatC2L2, new DateOnly(2023, 10, 24), TemporalRangePreset.Last1Year, null, today.AddYears(-1), today, today);
        Assert(lsExact.RequiresUiSync && lsExact.Preset == TemporalRangePreset.CustomRange &&
               lsExact.StartDate == new DateOnly(2023, 9, 9) && lsExact.EndDate == new DateOnly(2023, 12, 8),
            $"Landsat exact-date auto-match sync mismatch: {lsExact}");

        TemporalUiSyncState cdseYear = TemporalSelectionPolicy.BuildStateForAutoMatchedYear(
            ImagerySource.CopernicusCdse, 2012, TemporalRangePreset.Last30Days, null, today.AddDays(-30), today, today);
        Assert(cdseYear.RequiresUiSync && cdseYear.Preset == TemporalRangePreset.YearGrowingSeason && cdseYear.SelectedYear == 2015,
            $"CDSE pre-2015 auto-match should clamp to 2015, got {cdseYear}");

        TemporalUiSyncState eoxLow = TemporalSelectionPolicy.BuildStateForAutoMatchedYear(
            ImagerySource.CopernicusCloudless, 2014, TemporalRangePreset.YearFull, 2025, new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), today);
        Assert(eoxLow.RequiresUiSync && eoxLow.SelectedYear == 2017 && eoxLow.StartDate == new DateOnly(2017, 1, 1),
            $"EOX pre-2017 auto-match must clamp to 2017, got {eoxLow}");

        TemporalUiSyncState eoxHigh = TemporalSelectionPolicy.BuildStateForAutoMatchedExactDate(
            ImagerySource.CopernicusCloudless, new DateOnly(2026, 8, 15), TemporalRangePreset.YearFull, 2021, new DateOnly(2021, 1, 1), new DateOnly(2021, 12, 31), today);
        Assert(eoxHigh.RequiresUiSync && eoxHigh.SelectedYear == 2025 && eoxHigh.EndDate == new DateOnly(2025, 12, 31),
            $"EOX post-2025 auto-match must clamp to 2025, got {eoxHigh}");

        // Wayback: narrowed range missing matched year -> must expand to AllArchive (RequiresUiSync=true)
        TemporalUiSyncState wbExpand = TemporalSelectionPolicy.BuildStateForAutoMatchedYear(
            ImagerySource.EsriWayback, 2021, TemporalRangePreset.Last30Days, null, today.AddDays(-30), today, today);
        Assert(wbExpand.RequiresUiSync && wbExpand.Preset == TemporalRangePreset.AllArchive &&
               wbExpand.StartDate == new DateOnly(2014, 1, 1) && wbExpand.EndDate == today,
            $"Wayback narrowed range must expand to AllArchive on 2021 auto-match, got {wbExpand}");

        // Wayback: already AllArchive -> keep current range (RequiresUiSync=false)
        TemporalUiSyncState wbKeep = TemporalSelectionPolicy.BuildStateForAutoMatchedExactDate(
            ImagerySource.EsriWayback, new DateOnly(2021, 6, 15), TemporalRangePreset.AllArchive, null, new DateOnly(2014, 1, 1), today, today);
        Assert(!wbKeep.RequiresUiSync && wbKeep.Preset == TemporalRangePreset.AllArchive,
            $"Wayback AllArchive covering matched date should not needlessly resync, got {wbKeep}");

        // 2. Real ImageryPanelControl Scheme A UI behavior & synchronization
        int httpCalls = 0;
        const string wbConfigJson = """
        {
          "100": {
            "itemTitle": "World Imagery (Wayback 2026-12-10)",
            "itemURL": "https://wayback.maptiles.arcgis.com/arcgis/rest/services/World_Imagery/WMTS/1.0.0/default028mm/MapServer/tile/100/{level}/{row}/{col}"
          },
          "200": {
            "itemTitle": "World Imagery (Wayback 2021-08-04)",
            "itemURL": "https://wayback.maptiles.arcgis.com/arcgis/rest/services/World_Imagery/WMTS/1.0.0/default028mm/MapServer/tile/200/{level}/{row}/{col}"
          }
        }
        """;
        byte[] miniTileRgb = new byte[256 * 256 * 3];
        Array.Fill(miniTileRgb, (byte)100);
        byte[] miniTilePng = PurePngEncoder.EncodeRgb24(miniTileRgb, 256, 256);

        using var mockHttp = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            string url = req.RequestUri!.AbsoluteUri;
            if (url == EsriWaybackClient.ConfigEndpoint)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(wbConfigJson, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(miniTilePng),
            });
        }));

        using var service = new ImageryService(mockHttp);
        var mapCtx = new MockMapPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "2021年_测试矢量",
            }),
        };

        using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);

        // Default startup: Wayback + AllArchive, standard panel visible, year/custom/eox hidden
        Assert(panel.SelectedSourceForTest == ImagerySource.EsriWayback, "Default source must be EsriWayback.");
        Assert(panel.IsStandardTemporalVisibleForTest && !panel.IsEoxYearPanelVisibleForTest, "Standard temporal panel should be visible for Wayback.");
        Assert(panel.SelectedTemporalPresetForTest == TemporalRangePreset.AllArchive, "Wayback default preset must be AllArchive.");
        Assert(!panel.IsYearComboVisibleForTest && !panel.IsCustomDatePanelVisibleForTest, "Year and custom panels must start hidden.");
        Assert(panel.AvailableYearsForTest[^1] == 2014, "Wayback year list min must be 2014.");

        // Preset -> YearGrowingSeason shows year combo only
        panel.SelectTemporalPresetForTest(TemporalRangePreset.YearGrowingSeason);
        Assert(panel.IsYearComboVisibleForTest && !panel.IsCustomDatePanelVisibleForTest, "YearGrowingSeason must show year combo and hide custom panel.");
        panel.SelectYearForTest(2021);
        Assert(panel.TryResolveActiveDateRangeForTest(today, out DateOnly gsS, out DateOnly gsE, out _) &&
               gsS == new DateOnly(2021, 5, 1) && gsE == new DateOnly(2021, 10, 15),
            $"Panel growing season resolution mismatch: {gsS}..{gsE}");

        // Preset -> CustomRange expands custom pickers; inverted dates abort query BEFORE HTTP with Chinese error
        panel.SelectTemporalPresetForTest(TemporalRangePreset.CustomRange);
        Assert(!panel.IsYearComboVisibleForTest && panel.IsCustomDatePanelVisibleForTest, "CustomRange must show custom date pickers and hide year combo.");
        panel.SetCustomDatesForTest(new DateTime(2025, 10, 1), new DateTime(2025, 5, 1));
        Assert(!panel.TryResolveActiveDateRangeForTest(today, out _, out _, out string? panelDateErr) &&
               !string.IsNullOrWhiteSpace(panelDateErr) && panelDateErr.Contains("不能晚于", StringComparison.Ordinal),
            $"Panel must reject start > end: {panelDateErr}");

        int callsBeforeInvalid = Volatile.Read(ref httpCalls);
        var (invalidFound, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(invalidFound.Count == 0 && Volatile.Read(ref httpCalls) == callsBeforeInvalid, "Invalid custom range must abort BEFORE calling ImageryService/HTTP.");
        Assert(panel.StatusTextForTest.Contains("不能晚于", StringComparison.Ordinal),
            $"Expected Chinese start>end status error, got: {panel.StatusTextForTest}");

        // Switch to EOX -> hides standard temporal panel, shows target-year dropdown (2025..2017), changing year updates active scene & overlay immediately
        panel.SelectSourceForTest(ImagerySource.CopernicusCloudless);
        Assert(!panel.IsStandardTemporalVisibleForTest && panel.IsEoxYearPanelVisibleForTest, "EOX must hide standard temporal panel and show target year row.");
        Assert(panel.EoxYearsForTest.Count == 9 && panel.EoxYearsForTest[0] == 2025 && panel.EoxYearsForTest[^1] == 2017, "EOX years must be 2025..2017.");
        panel.SelectEoxYearForTest(2021);
        Assert(panel.SelectedEoxYearForTest == 2021, "EOX year selection failed.");
        Assert(panel.LoadedScenesForTest.Count == 1 && panel.LoadedScenesForTest[0].ReleaseNumber == 2021,
            "Switching EOX year dropdown must immediately update active EOX scene.");
        Assert(panel.HasMainMapRenderableContent, "Switching EOX year dropdown must activate main-map streaming overlay.");

        // Switch to Sentinel-2 & Landsat -> archive year bounds update & auto-match sync updates UI controls
        panel.SelectSourceForTest(ImagerySource.Sentinel2L2A);
        Assert(panel.AvailableYearsForTest[^1] == 2015 && panel.SelectedTemporalPresetForTest == TemporalRangePreset.Last1Year,
            "S2 switch must populate 2015+ years and reset preset to Last1Year.");
        panel.ApplyTemporalSyncForTest(s2Year, today);
        Assert(panel.SelectedTemporalPresetForTest == TemporalRangePreset.YearGrowingSeason &&
               panel.IsYearComboVisibleForTest && panel.SelectedYearForTest == 2021,
            "Applying S2 year auto-match sync must switch panel to YearGrowingSeason + 2021.");

        panel.SelectSourceForTest(ImagerySource.LandsatC2L2);
        Assert(panel.AvailableYearsForTest[^1] == 1984, "Landsat year list min must be 1984.");
        panel.ApplyTemporalSyncForTest(lsExact, today);
        Assert(panel.SelectedTemporalPresetForTest == TemporalRangePreset.CustomRange &&
               panel.IsCustomDatePanelVisibleForTest &&
               panel.CustomStartSelectedDateForTest == new DateTime(2023, 9, 9) &&
               panel.CustomEndSelectedDateForTest == new DateTime(2023, 12, 8) &&
               panel.TryResolveActiveDateRangeForTest(today, out DateOnly syncedS, out DateOnly syncedE, out _) &&
               syncedS == new DateOnly(2023, 9, 9) && syncedE == new DateOnly(2023, 12, 8),
            $"Applying Landsat exact-date auto-match sync must expand CustomRange with ±45d dates (start={panel.CustomStartSelectedDateForTest}, end={panel.CustomEndSelectedDateForTest}, textStart='{panel.CustomStartTextForTest}', textEnd='{panel.CustomEndTextForTest}').");

        // Wayback narrowed to Last30Days + auto-matched 2021 layer -> expands UI to AllArchive and loads 2021 release (never stuck on stale narrowed scenes)
        panel.SelectSourceForTest(ImagerySource.EsriWayback);
        panel.SelectTemporalPresetForTest(TemporalRangePreset.Last30Days);
        var (wbFound, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(panel.SelectedTemporalPresetForTest == TemporalRangePreset.AllArchive,
            $"Wayback auto-match for 2021 layer must expand UI preset to AllArchive, got {panel.SelectedTemporalPresetForTest}.");
        Assert(wbFound.Any(s => s.ReleaseNumber == 200 && s.AcquiredUtc.Year == 2021) &&
               panel.LoadedScenesForTest.Any(s => s.ReleaseNumber == 200 && s.AcquiredUtc.Year == 2021),
            "Wayback auto-match must re-query expanded range and include 2021 release.");

        // Wayback stuck on invalid CustomRange + layer-year follow -> must resync to AllArchive cleanly
        panel.SelectSourceForTest(ImagerySource.EsriWayback);
        panel.SelectTemporalPresetForTest(TemporalRangePreset.CustomRange);
        panel.SetCustomDatesForTest(new DateTime(2025, 10, 1), new DateTime(2025, 5, 1));
        Assert(!panel.TryResolveActiveDateRangeForTest(today, out _, out _, out _),
            "Invalid inverted custom range on Wayback must fail validation before layer-year sync.");
        panel.SyncTemporalForLayerYearOnUi(2021, today);
        Assert(panel.SelectedTemporalPresetForTest == TemporalRangePreset.AllArchive && !panel.IsCustomDatePanelVisibleForTest,
            $"Layer-year follow from invalid Wayback CustomRange must resync to AllArchive, got {panel.SelectedTemporalPresetForTest}.");
        Assert(panel.TryResolveActiveDateRangeForTest(today, out DateOnly wbRecS, out DateOnly wbRecE, out _) &&
               wbRecS == new DateOnly(2014, 1, 1) && wbRecE == today,
            $"Recovered Wayback range after layer-year sync mismatch: {wbRecS}..{wbRecE}");

        // EOX auto-match on pre-2017 layer clamps target year dropdown & returned scene to 2017
        mapCtx.Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["layer.name"] = "2014年_历史矢量" });
        panel.SelectSourceForTest(ImagerySource.CopernicusCloudless);
        var (eoxClampedFound, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(panel.SelectedEoxYearForTest == 2017 && eoxClampedFound.Count == 1 && eoxClampedFound[0].ReleaseNumber == 2017,
            $"EOX auto-match on 2014 layer must clamp dropdown and scene to 2017, got year={panel.SelectedEoxYearForTest}, count={eoxClampedFound.Count}.");
    }

    private static void TestCdseManifestCleanupAndLegacyCompat(string outDir)
    {
        // 1. Guidance message points to panel private file + env vars, NOT plaintext host plugin settings
        string guidance = CdseNotConfiguredException.DefaultGuidanceMessage;
        Assert(guidance.Contains("cdse_credentials.json", StringComparison.Ordinal) &&
               guidance.Contains("CDSE_CLIENT_ID", StringComparison.Ordinal) &&
               guidance.Contains("CDSE_CLIENT_SECRET", StringComparison.Ordinal),
            $"CDSE guidance message should reference private file & env vars: {guidance}");
        Assert(!guidance.Contains("插件设置", StringComparison.Ordinal),
            $"CDSE guidance message should not direct users to plaintext host settings: {guidance}");

        // 2. Legacy host snapshot containing setting.cdse_client_secret / setting.cdse_client_id does NOT crash & resolves cleanly
        const string legacySecret = "LEGACY_HOST_SECRET_XYZ123";
        JsonElement legacySnap = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["setting.default_source"] = "哥白尼 CDSE (官方 S2 · 密钥)",
            ["setting.cdse_client_id"] = "legacy-client-id",
            ["setting.cdse_client_secret"] = legacySecret,
        });
        PluginSettings legacySettings = PluginSettings.FromSnapshot(legacySnap);
        Assert(legacySettings.CdseClientId == "legacy-client-id" && legacySettings.CdseClientSecret == legacySecret,
            "Legacy snapshot CDSE fields must parse without crashing.");

        string emptyCredFile = Path.Combine(outDir, "cdse_legacy_compat", CdseCredentialStore.PrivateFileName);
        CdseCredentialStore.ClearPrivateFile(emptyCredFile);
        CdseCredentialResolution resLegacy = CdseCredentialStore.Resolve(emptyCredFile, legacySettings, _ => null);
        Assert(resLegacy.Credentials.IsConfigured && resLegacy.Credentials.ClientId == "legacy-client-id",
            "Legacy CDSE credentials should remain backward-compatible when private file is absent.");

        string sanitized = CopernicusCdseClient.SanitizeSensitiveText($"Error: {legacySecret}", legacySettings.CdseClientSecret);
        Assert(!sanitized.Contains(legacySecret, StringComparison.Ordinal) && sanitized.Contains("[REDACTED]", StringComparison.Ordinal),
            "Legacy CDSE secret must still be redacted from diagnostics.");

        // 3. Built plugin.json manifest check (when copied alongside build output)
        string? manifestPath = TryFindBuiltManifestPath();
        if (manifestPath is not null)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            Assert(root.TryGetProperty("version", out JsonElement verEl) && verEl.GetString() == "0.0.10",
                $"Expected built plugin.json version 0.0.10, got {verEl}.");
            Assert(root.TryGetProperty("author", out JsonElement authorEl) && authorEl.GetString() == "aduhappy",
                $"Expected built plugin.json author 'aduhappy', got {authorEl}.");

            JsonElement settingsArr = root.GetProperty("contributes").GetProperty("settings");
            foreach (JsonElement item in settingsArr.EnumerateArray())
            {
                string? bind = item.TryGetProperty("bind", out JsonElement b) ? b.GetString() : null;
                Assert(!string.Equals(bind, "cdse_client_secret", StringComparison.Ordinal) &&
                       !string.Equals(bind, "cdse_client_id", StringComparison.Ordinal),
                    $"Plaintext CDSE setting '{bind}' must not appear in plugin.json contributes.settings.");
            }
        }
    }

    private static void TestStaleAsyncQueryDoesNotOverwriteNewerSourceOrYear()
    {
        TaskCompletionSource<bool>? hold = null;
        ManualResetEventSlim? started = null;
        string? capturedRange = null;

        using var mockHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.Content is not null)
            {
                string body = await req.Content.ReadAsStringAsync(ct);
                string dt = JsonDocument.Parse(body).RootElement.GetProperty("datetime").GetString() ?? string.Empty;
                Volatile.Write(ref capturedRange, dt);
                started?.Set();
                if (hold is not null)
                {
                    await hold.Task.WaitAsync(ct);
                }

                const string stacResp = """{"features":[{"id":"S2A_20210615_TEST","properties":{"datetime":"2021-06-15T12:00:00Z","eo:cloud_cover":3.2}}]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(stacResp, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }));

        using var service = new ImageryService(mockHttp);
        var mapCtx = new MockMapPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "2021年果园",
            }),
        };

        using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);

        // 1. Cross-source switch during delayed Sentinel-2 2021 query: switching to EOX 2018 must NOT be overwritten
        panel.SelectSourceForTest(ImagerySource.Sentinel2L2A);
        hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started1 = new ManualResetEventSlim(false);
        started = started1;
        Volatile.Write(ref capturedRange, null);

        Task<(IReadOnlyList<ImageryScene> Found, string DateMatchNote)> pendingCrossSource =
            panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: true, CancellationToken.None);

        Assert(started1.Wait(TimeSpan.FromSeconds(5)), "Delayed S2 cross-source HTTP request did not start.");
        string sentRange1 = Volatile.Read(ref capturedRange) ?? string.Empty;
        Assert(sentRange1.StartsWith("2021-05-01", StringComparison.Ordinal), $"Expected 2021 growing-season STAC request, got {sentRange1}.");

        panel.SelectSourceForTest(ImagerySource.CopernicusCloudless);
        panel.SelectEoxYearForTest(2018);
        Assert(panel.SelectedSourceForTest == ImagerySource.CopernicusCloudless &&
               panel.SelectedEoxYearForTest == 2018 &&
               panel.SelectedSceneForTest?.ReleaseNumber == 2018,
            "EOX 2018 selection should be active before stale S2 response arrives.");

        hold.SetResult(true);
        Assert(pendingCrossSource.Wait(TimeSpan.FromSeconds(5)), "Stale cross-source S2 task did not finish.");
        var (staleCrossFound, _) = pendingCrossSource.Result;
        Assert(staleCrossFound.Count == 0, "Stale S2 response after cross-source switch must be discarded.");
        Assert(panel.SelectedSourceForTest == ImagerySource.CopernicusCloudless && panel.SelectedEoxYearForTest == 2018,
            $"UI drifted after stale S2 response: source={panel.SelectedSourceForTest}, eoxYear={panel.SelectedEoxYearForTest}.");
        Assert(panel.SelectedSceneForTest?.Source == ImagerySource.CopernicusCloudless &&
               panel.SelectedSceneForTest?.ReleaseNumber == 2018,
            $"EOX 2018 scene was overwritten by stale S2 response: {panel.SelectedSceneForTest?.Source}/{panel.SelectedSceneForTest?.Id}.");

        // 2. Same-source year switch during delayed Sentinel-2 2021 query: switching to 2023 must NOT be overwritten by 2021 scene
        panel.SelectSourceForTest(ImagerySource.Sentinel2L2A);
        hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started2 = new ManualResetEventSlim(false);
        started = started2;
        Volatile.Write(ref capturedRange, null);

        Task<(IReadOnlyList<ImageryScene> Found, string DateMatchNote)> pendingSameSource =
            panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: true, CancellationToken.None);

        Assert(started2.Wait(TimeSpan.FromSeconds(5)), "Delayed S2 same-source HTTP request did not start.");
        string sentRange2 = Volatile.Read(ref capturedRange) ?? string.Empty;
        Assert(sentRange2.StartsWith("2021-05-01", StringComparison.Ordinal), $"Expected second 2021 STAC request, got {sentRange2}.");

        panel.SelectYearForTest(2023);
        Assert(panel.SelectedYearForTest == 2023, "Year dropdown should switch to 2023 while S2 2021 query is in-flight.");

        hold.SetResult(true);
        Assert(pendingSameSource.Wait(TimeSpan.FromSeconds(5)), "Stale same-source S2 task did not finish.");
        var (staleYearFound, _) = pendingSameSource.Result;
        Assert(staleYearFound.Count == 0, "Stale S2 2021 response after switching year to 2023 must be discarded.");
        Assert(panel.SelectedSourceForTest == ImagerySource.Sentinel2L2A &&
               panel.SelectedTemporalPresetForTest == TemporalRangePreset.YearGrowingSeason &&
               panel.SelectedYearForTest == 2023,
            $"UI drifted after stale same-source response: preset={panel.SelectedTemporalPresetForTest}, year={panel.SelectedYearForTest}.");
        Assert(panel.LoadedScenesForTest.Count == 0 && panel.SelectedSceneForTest is null,
            $"Stale S2 2021 scene overwrote newer 2023 selection: {panel.SelectedSceneForTest?.Id}.");
    }

    private static async Task TestWaybackLockedReleaseFilterExclusionAutoUnlocksConsistentlyAsync()
    {
        const string wbConfigJson = """
        {
          "101": {
            "itemTitle": "World Imagery (Wayback 2021-06-15)",
            "itemURL": "https://wayback.maptiles.arcgis.com/arcgis/rest/services/World_Imagery/WMTS/1.0.0/default028mm/MapServer/tile/101/{level}/{row}/{col}"
          },
          "104": {
            "itemTitle": "World Imagery (Wayback 2024-08-08)",
            "itemURL": "https://wayback.maptiles.arcgis.com/arcgis/rest/services/World_Imagery/WMTS/1.0.0/default028mm/MapServer/tile/104/{level}/{row}/{col}"
          }
        }
        """;

        using var mockHttp = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            Assert(req.RequestUri!.AbsoluteUri == EsriWaybackClient.ConfigEndpoint, $"Unexpected URL: {req.RequestUri}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(wbConfigJson, Encoding.UTF8, "application/json"),
            });
        }));

        using var service = new ImageryService(mockHttp);
        var mapCtx = new MockMapPluginContext();
        using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);

        panel.SelectSourceForTest(ImagerySource.EsriWayback);
        var (allFound, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert(allFound.Count == 2 && panel.SelectedSceneForTest?.ReleaseNumber == 104,
            $"Expected #104 initially selected, got {panel.SelectedSceneForTest?.ReleaseNumber}.");

        // Lock #104
        panel.SetWaybackLockCheckedForTest(true);
        Assert(panel.IsWaybackLockedCheckedForTest && panel.LockedWaybackReleaseForTest == 104,
            "Lock checkbox and internal release ID must both reflect #104.");

        // Positive control: filter to 2024 (includes #104) -> stays locked on #104
        panel.SelectTemporalPresetForTest(TemporalRangePreset.YearFull);
        panel.SelectYearForTest(2024);
        await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert(panel.IsWaybackLockedCheckedForTest && panel.LockedWaybackReleaseForTest == 104 &&
               panel.SelectedSceneForTest?.ReleaseNumber == 104,
            "Filtering to 2024 should keep #104 locked and selected.");

        // Conflict case: filter to 2021 (excludes #104) -> MUST auto-unlock cleanly and sync scene + lock state
        panel.SelectYearForTest(2021);
        await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert(panel.SelectedSceneForTest?.ReleaseNumber == 101,
            $"Expected #101 selected under 2021 filter, got {panel.SelectedSceneForTest?.ReleaseNumber}.");
        Assert(!panel.IsWaybackLockedCheckedForTest && panel.LockedWaybackReleaseForTest is null,
            $"Excluded locked release #104 must auto-unlock (checked={panel.IsWaybackLockedCheckedForTest}, locked={panel.LockedWaybackReleaseForTest}).");
        Assert(panel.StatusTextForTest.Contains("#104", StringComparison.Ordinal) &&
               panel.StatusTextForTest.Contains("解除锁定", StringComparison.Ordinal),
            $"Expected clear unlock status feedback, got: {panel.StatusTextForTest}");

        // Subsequent auto-follow remains consistent (still unlocked, still showing #101)
        await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert(!panel.IsWaybackLockedCheckedForTest && panel.LockedWaybackReleaseForTest is null &&
               panel.SelectedSceneForTest?.ReleaseNumber == 101,
            $"Subsequent auto-follow drifted lock/scene state (checked={panel.IsWaybackLockedCheckedForTest}, locked={panel.LockedWaybackReleaseForTest}, scene={panel.SelectedSceneForTest?.ReleaseNumber}).");
    }

    private static async Task TestInvalidKeyboardDateValidationErrorBlocksRevertedQueryAndRecoversAsync()
    {
        int httpCalls = 0;
        using var mockHttp = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            const string stacResp = """{"features":[{"id":"LC09_20210615","properties":{"datetime":"2021-06-15T12:00:00Z","eo:cloud_cover":2.0}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(stacResp, Encoding.UTF8, "application/json"),
            });
        }));

        using var service = new ImageryService(mockHttp);
        var mapCtx = new MockMapPluginContext();
        using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);

        var today = new DateOnly(2026, 12, 26);
        panel.SelectSourceForTest(ImagerySource.LandsatC2L2);
        panel.SelectTemporalPresetForTest(TemporalRangePreset.CustomRange);
        panel.SetMatchAttrDateCheckedForTest(false);
        // Apply minimal pure-Avalonia templates (PART_TextBox + PART_Calendar, zero third-party/Fluent packages) to exercise template TextBox revert & edit behavior
        TextBox? startTemplateBox = null;
        TextBox? endTemplateBox = null;
        CalendarDatePicker startPicker = panel.CustomStartDatePickerForTest;
        CalendarDatePicker endPicker = panel.CustomEndDatePickerForTest;
        startPicker.Template = new FuncControlTemplate<CalendarDatePicker>((_, scope) =>
        {
            startTemplateBox = new TextBox { Name = "PART_TextBox" };
            var cal = new Avalonia.Controls.Calendar { Name = "PART_Calendar" };
            scope.Register("PART_TextBox", startTemplateBox);
            scope.Register("PART_Calendar", cal);
            return new StackPanel { Children = { startTemplateBox, cal } };
        });
        endPicker.Template = new FuncControlTemplate<CalendarDatePicker>((_, scope) =>
        {
            endTemplateBox = new TextBox { Name = "PART_TextBox" };
            var cal = new Avalonia.Controls.Calendar { Name = "PART_Calendar" };
            scope.Register("PART_TextBox", endTemplateBox);
            scope.Register("PART_Calendar", cal);
            return new StackPanel { Children = { endTemplateBox, cal } };
        });
        startPicker.ApplyTemplate();
        endPicker.ApplyTemplate();
        Assert(startTemplateBox is not null && endTemplateBox is not null, "Template PART_TextBox should be applied.");

        panel.SetCustomDatesForTest(new DateTime(2020, 4, 1), new DateTime(2022, 7, 1));
        startTemplateBox!.Text = "2020-04-01";
        endTemplateBox!.Text = "2022-07-01";
        Assert(panel.TryResolveActiveDateRangeForTest(today, out DateOnly s0, out DateOnly e0, out _) &&
               s0 == new DateOnly(2020, 4, 1) && e0 == new DateOnly(2022, 7, 1),
            "Baseline custom dates should resolve cleanly.");

        // Invoke real CalendarDatePicker.OnDateValidationError + synchronous PART_TextBox revert to "2020-04-01" (matching Fluent template behavior on "2022-02-31" + Enter)
        MethodInfo? onValidationError = typeof(CalendarDatePicker).GetMethod(
            "OnDateValidationError",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert(onValidationError is not null, "CalendarDatePicker.OnDateValidationError method not found.");

        startTemplateBox!.Text = "2022-02-31";
        onValidationError!.Invoke(
            startPicker,
            [new CalendarDatePickerDateValidationErrorEventArgs(new FormatException("Invalid date"), "2022-02-31")]);
        startTemplateBox.Text = "2020-04-01"; // Simulate Fluent reverting PART_TextBox.Text to previous SelectedDate right after DateValidationError

        Assert(panel.CustomStartInvalidTextForTest == "2022-02-31",
            $"Expected preserved invalid text '2022-02-31' after revert, got '{panel.CustomStartInvalidTextForTest}'.");
        Assert(!panel.TryResolveActiveDateRangeForTest(today, out _, out _, out string? startErr) &&
               !string.IsNullOrWhiteSpace(startErr) &&
               startErr.Contains("2022-02-31", StringComparison.Ordinal) &&
               startErr.Contains("格式无效", StringComparison.Ordinal),
            $"Expected Chinese invalid-date error referencing 2022-02-31, got: {startErr}");

        int callsBeforeInvalid = Volatile.Read(ref httpCalls);
        var (blockedScenes, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert(blockedScenes.Count == 0 && Volatile.Read(ref httpCalls) == callsBeforeInvalid,
            "Query must be blocked with 0 HTTP calls when CalendarDatePicker reported DateValidationError and reverted to old value.");
        Assert(panel.StatusTextForTest.Contains("2022-02-31", StringComparison.Ordinal),
            $"Status bar must display invalid date error, got: {panel.StatusTextForTest}");

        // Recovery 1: entering/selecting a valid date clears error state and allows query
        startPicker.SelectedDate = new DateTime(2021, 5, 1);
        startTemplateBox.Text = "2021-05-01";
        Assert(panel.CustomStartInvalidTextForTest is null,
            $"Selecting a valid date must clear invalid state, got '{panel.CustomStartInvalidTextForTest}'.");
        Assert(panel.TryResolveActiveDateRangeForTest(today, out DateOnly recoveredS, out DateOnly recoveredE, out string? recErr) &&
               recoveredS == new DateOnly(2021, 5, 1) && recoveredE == new DateOnly(2022, 7, 1) && recErr is null,
            $"Expected recovered range 2021-05-01..2022-07-01, got {recoveredS}..{recoveredE} err={recErr}");

        var (recoveredScenes, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert(recoveredScenes.Count > 0 && Volatile.Read(ref httpCalls) == callsBeforeInvalid + 1,
            "Query should succeed after recovering with a valid date.");

        // Recovery 2: end picker validation error blocks query, and switching away from CustomRange clears error state
        endTemplateBox!.Text = "2023-02-30";
        onValidationError.Invoke(
            endPicker,
            [new CalendarDatePickerDateValidationErrorEventArgs(new FormatException("Invalid date"), "2023-02-30")]);
        endTemplateBox.Text = "2022-07-01";
        Assert(panel.CustomEndInvalidTextForTest == "2023-02-30",
            $"End picker invalid text was not preserved after revert: '{panel.CustomEndInvalidTextForTest}'.");
        Assert(!panel.TryResolveActiveDateRangeForTest(today, out _, out _, out string? endErr) &&
               !string.IsNullOrWhiteSpace(endErr) && endErr.Contains("2023-02-30", StringComparison.Ordinal),
            $"End picker invalid date must fail resolution after revert: {endErr}");

        panel.SelectTemporalPresetForTest(TemporalRangePreset.Last1Year);
        Assert(panel.CustomEndInvalidTextForTest is null &&
               panel.TryResolveActiveDateRangeForTest(today, out _, out _, out _),
            "Switching away from CustomRange must clear invalid date state.");
    }

    private static async Task TestUnconfiguredCdseReportsInvalidCustomDateBeforeMissingCredsAsync(string outDir)
    {
        string? origId = Environment.GetEnvironmentVariable("CDSE_CLIENT_ID");
        string? origSecret = Environment.GetEnvironmentVariable("CDSE_CLIENT_SECRET");
        string emptyDataDir = Path.Combine(outDir, "cdse_unconfigured_date_order_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDataDir);

        try
        {
            Environment.SetEnvironmentVariable("CDSE_CLIENT_ID", null);
            Environment.SetEnvironmentVariable("CDSE_CLIENT_SECRET", null);

            int httpCalls = 0;
            using var mockHttp = new HttpClient(new StubHttpMessageHandler((_, _) =>
            {
                Interlocked.Increment(ref httpCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }));
            using var service = new ImageryService(mockHttp);
            var mapCtx = new MockMapPluginContext
            {
                Paths = new PluginPaths(emptyDataDir, emptyDataDir, emptyDataDir),
            };
            using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);

            panel.SelectSourceForTest(ImagerySource.CopernicusCdse);
            panel.SelectTemporalPresetForTest(TemporalRangePreset.CustomRange);
            Assert(!service.GetCdseCredentials().IsConfigured, "Test precondition failed: CDSE should be unconfigured.");

            // 1. Inverted dates (start > end) MUST report Chinese date error, NOT missing credentials guidance
            panel.SetCustomDatesForTest(new DateTime(2022, 7, 1), new DateTime(2022, 6, 1));
            var (invFound, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert(invFound.Count == 0 && Volatile.Read(ref httpCalls) == 0, "Inverted CDSE dates must abort without HTTP.");
            Assert(panel.StatusTextForTest.Contains("不能晚于", StringComparison.Ordinal),
                $"Expected Chinese start>end date error BEFORE missing-credentials guidance, got: {panel.StatusTextForTest}");

            // 2. Missing start date MUST report Chinese date error, NOT missing credentials guidance
            panel.SetCustomDatesForTest(null, new DateTime(2022, 7, 1));
            var (nullFound, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert(nullFound.Count == 0 && Volatile.Read(ref httpCalls) == 0, "Null CDSE start date must abort without HTTP.");
            Assert(panel.StatusTextForTest.Contains("开始日期", StringComparison.Ordinal),
                $"Expected missing start-date error BEFORE missing-credentials guidance, got: {panel.StatusTextForTest}");

            // 3. Valid custom dates on unconfigured CDSE now proceed to missing credentials guidance
            panel.SetCustomDatesForTest(new DateTime(2022, 6, 1), new DateTime(2022, 7, 1));
            var (validFound, _) = await panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert(validFound.Count == 0 && Volatile.Read(ref httpCalls) == 0, "Unconfigured CDSE with valid dates must abort before HTTP.");
            Assert(panel.StatusTextForTest.Contains("cdse_credentials.json", StringComparison.Ordinal),
                $"Expected CDSE missing-credentials guidance once dates are valid, got: {panel.StatusTextForTest}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CDSE_CLIENT_ID", origId);
            Environment.SetEnvironmentVariable("CDSE_CLIENT_SECRET", origSecret);
        }
    }

    private static async Task TestCdseAuthErrorCross200CharBoundaryRedactionAsync()
    {
        string secret = Guid.NewGuid().ToString("N");
        string prefix12 = secret[..12];
        var creds = new CdseCredentials("cdse-test-client", secret);

        // 1. End-to-end ValidateCdseCredentialsAsync: secret starts early (~29) AND straddling 200-char boundary (~179)
        foreach (int pad in new[] { 0, 150 })
        {
            string body = JsonSerializer.Serialize(new
            {
                error = new string('x', pad),
                client_secret = secret,
            });
            using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                })));
            using var svc = new ImageryService(http);

            var (ok, msg) = await svc.ValidateCdseCredentialsAsync(creds, CancellationToken.None);
            Assert(!ok, $"Expected auth failure for pad={pad}.");
            Assert(!msg.Contains(secret, StringComparison.Ordinal) && !msg.Contains(prefix12, StringComparison.Ordinal),
                $"Secret leaked in CDSE auth error (pad={pad}, secretIdx={body.IndexOf(secret, StringComparison.Ordinal)}): {msg}");
        }

        // 2. Secret embedded inside allowlisted error_description straddling char 200 (pad=165 shows full [REDACTED]; pad=180 straddles cap with zero prefix leak)
        foreach (int descPad in new[] { 165, 180 })
        {
            string body = JsonSerializer.Serialize(new
            {
                error = "invalid_client",
                error_description = new string('x', descPad) + secret,
            });
            using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                })));
            using var svc = new ImageryService(http);

            var (ok, msg) = await svc.ValidateCdseCredentialsAsync(creds, CancellationToken.None);
            Assert(!ok, $"Expected auth failure for error_description straddling secret (pad={descPad}).");
            Assert(!msg.Contains(secret, StringComparison.Ordinal) && !msg.Contains(prefix12, StringComparison.Ordinal),
                $"Secret prefix leaked from error_description straddling 200-char cap (pad={descPad}): {msg}");
            if (descPad == 165)
            {
                Assert(msg.Contains("[REDACTED]", StringComparison.Ordinal),
                    $"Expected [REDACTED] marker in sanitized error_description: {msg}");
            }
        }

        // 3. Direct FormatErrorSnippet on malformed/truncated JSON straddling 200/240 chars (even WITHOUT passing secret in secrets)
        foreach (int malPad in new[] { 155, 170 })
        {
            string malformedBody = "{\"error\":\"" + new string('a', malPad) + "\",\"client_secret\":\"" + secret[..18];
            string snippetWithSecret = CopernicusCdseClient.FormatErrorSnippet(malformedBody, 200, secret);
            Assert(!snippetWithSecret.Contains(prefix12, StringComparison.Ordinal),
                $"FormatErrorSnippet(with secret, pad={malPad}) leaked prefix: {snippetWithSecret}");

            string snippetWithoutSecret = CopernicusCdseClient.FormatErrorSnippet(malformedBody, 200);
            Assert(!snippetWithoutSecret.Contains(prefix12, StringComparison.Ordinal),
                $"FormatErrorSnippet(pattern-only, pad={malPad}) leaked unclosed JSON secret prefix: {snippetWithoutSecret}");
            if (malPad == 155)
            {
                Assert(snippetWithoutSecret.Contains("[REDACTED]", StringComparison.Ordinal),
                    $"FormatErrorSnippet(pattern-only, pad={malPad}) missing [REDACTED] marker: {snippetWithoutSecret}");
            }
        }
    }

    private static void TestWaybackMidFlightLockToggleKeepsLockSceneAndOverlayConsistent()
    {
        const string wbConfigJson = """
        {
          "101": {
            "itemTitle": "World Imagery (Wayback 2021-07-11)",
            "itemURL": "https://tiles.invalid/101/{level}/{row}/{col}"
          },
          "104": {
            "itemTitle": "World Imagery (Wayback 2024-07-11)",
            "itemURL": "https://tiles.invalid/104/{level}/{row}/{col}"
          }
        }
        """;

        using var mockHttp = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri == EsriWaybackClient.ConfigEndpoint)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(wbConfigJson, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        using var service = new ImageryService(mockHttp);
        TaskCompletionSource<JsonElement>? tableQueryTcs = null;
        ManualResetEventSlim? tableQueryStarted = null;

        var mapCtx = new MockMapPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "2021年_测试",
                ["selection.features"] = new[] { new { values = new { Name = "riverbank" } } },
            }),
            OnInvokeAsync = (cmd, _, _) =>
            {
                if (cmd == "table.query" && tableQueryTcs is not null)
                {
                    tableQueryStarted?.Set();
                    // Intentionally ignore cancellation token to mirror host RPCs that finish late.
                    return tableQueryTcs.Task;
                }

                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            },
        };

        using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);
        panel.SelectSourceForTest(ImagerySource.EsriWayback);
        panel.SetMatchAttrDateCheckedForTest(false);

        var (initFound, _) = panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert(initFound.Count == 2 &&
               panel.SelectedSceneForTest?.Id == "wayback-104" &&
               panel.MainMapStreamKeyForTest == "wb:104",
            $"Expected initial #104 loaded, got scene={panel.SelectedSceneForTest?.Id}, stream={panel.MainMapStreamKeyForTest}.");

        // 1. Mid-flight lock during paused table.query RPC (via ExecuteAsync operation slot)
        panel.SetMatchAttrDateCheckedForTest(true);
        panel.SelectTemporalPresetForTest(TemporalRangePreset.YearFull);
        panel.SelectYearForTest(2021);
        // Inline continuation ensures ExecuteAsync's finally runs on this UI thread when SetResult is called.
        tableQueryTcs = new TaskCompletionSource<JsonElement>();
        using var started1 = new ManualResetEventSlim(false);
        tableQueryStarted = started1;

        Task pendingOp = panel.ExecuteSearchViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
        Assert(started1.Wait(TimeSpan.FromSeconds(5)), "Paused table.query RPC did not start.");
        Assert(!panel.IsSearchButtonEnabledForTest, "Search button should be disabled while query is in flight.");

        // User checks lock while table.query is pending -> locks #104 and invalidates in-flight query
        panel.SetWaybackLockCheckedForTest(true);
        Assert(panel.IsWaybackLockedCheckedForTest &&
               panel.LockedWaybackReleaseForTest == 104 &&
               panel.SelectedSceneForTest?.Id == "wayback-104" &&
               panel.MainMapStreamKeyForTest == "wb:104",
            $"Mid-flight lock state mismatch: checked={panel.IsWaybackLockedCheckedForTest}, lock={panel.LockedWaybackReleaseForTest}, scene={panel.SelectedSceneForTest?.Id}, stream={panel.MainMapStreamKeyForTest}.");

        // Release paused table.query -> stale response must be discarded and busy state must recover cleanly
        tableQueryTcs.SetResult(JsonSerializer.SerializeToElement(new { }));
        Assert(pendingOp.Wait(TimeSpan.FromSeconds(5)), "Invalidated mid-flight operation did not complete.");
        tableQueryTcs = null;
        tableQueryStarted = null;

        Assert(panel.IsSearchButtonEnabledForTest, "Search button must re-enable in finally after mid-flight lock invalidation.");
        Assert(panel.IsWaybackLockedCheckedForTest &&
               panel.LockedWaybackReleaseForTest == 104 &&
               panel.SelectedSceneForTest?.Id == "wayback-104" &&
               panel.MainMapStreamKeyForTest == "wb:104",
            $"Post-response state drifted out of sync: checked={panel.IsWaybackLockedCheckedForTest}, lock={panel.LockedWaybackReleaseForTest}, scene={panel.SelectedSceneForTest?.Id}, stream={panel.MainMapStreamKeyForTest}.");

        // Subsequent auto-follow with 2021 filter now evaluates cleanly against locked #104 -> unlocks and switches to #101
        _ = panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: true, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert(!panel.IsWaybackLockedCheckedForTest &&
               panel.LockedWaybackReleaseForTest is null &&
               panel.SelectedSceneForTest?.Id == "wayback-101" &&
               panel.MainMapStreamKeyForTest == "wb:101",
            $"Subsequent follow mismatch: checked={panel.IsWaybackLockedCheckedForTest}, lock={panel.LockedWaybackReleaseForTest}, scene={panel.SelectedSceneForTest?.Id}, stream={panel.MainMapStreamKeyForTest}.");

        // 2. Also verify direct ExecuteSearchAndSyncForTestAsync (without ExecuteAsync) discards stale response on mid-flight lock toggle
        panel.SelectTemporalPresetForTest(TemporalRangePreset.AllArchive);
        panel.SetMatchAttrDateCheckedForTest(false);
        _ = panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert(panel.SelectedSceneForTest?.Id == "wayback-104" && panel.MainMapStreamKeyForTest == "wb:104",
            "Reloading AllArchive should select #104.");

        panel.SetMatchAttrDateCheckedForTest(true);
        panel.SelectTemporalPresetForTest(TemporalRangePreset.YearFull);
        panel.SelectYearForTest(2021);
        tableQueryTcs = new TaskCompletionSource<JsonElement>();
        using var started2 = new ManualResetEventSlim(false);
        tableQueryStarted = started2;

        Task<(IReadOnlyList<ImageryScene> Found, string DateMatchNote)> directPending =
            panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None);
        Assert(started2.Wait(TimeSpan.FromSeconds(5)), "Second paused table.query RPC did not start.");

        panel.SetWaybackLockCheckedForTest(true);
        tableQueryTcs.SetResult(JsonSerializer.SerializeToElement(new { }));
        Assert(directPending.Wait(TimeSpan.FromSeconds(5)), "Direct mid-flight search did not finish.");
        var (discarded, _) = directPending.Result;
        tableQueryTcs = null;
        tableQueryStarted = null;

        Assert(discarded.Count == 0 &&
               panel.IsWaybackLockedCheckedForTest &&
               panel.LockedWaybackReleaseForTest == 104 &&
               panel.SelectedSceneForTest?.Id == "wayback-104" &&
               panel.MainMapStreamKeyForTest == "wb:104",
            $"Direct mid-flight lock toggle must discard stale query and keep #104 locked/selected/streamed (discarded={discarded.Count}, checked={panel.IsWaybackLockedCheckedForTest}, lock={panel.LockedWaybackReleaseForTest}, scene={panel.SelectedSceneForTest?.Id}, stream={panel.MainMapStreamKeyForTest}).");
    }

    private static void TestEmptySearchClearsMainMapOverlayPreviewAndCopyButtons()
    {
        const string wbConfigJson = """
        {
          "101": {
            "itemTitle": "World Imagery (Wayback 2021-07-11)",
            "itemURL": "https://tiles.invalid/101/{level}/{row}/{col}"
          },
          "104": {
            "itemTitle": "World Imagery (Wayback 2024-07-11)",
            "itemURL": "https://tiles.invalid/104/{level}/{row}/{col}"
          }
        }
        """;

        byte[] tileRgb = new byte[256 * 256 * 3];
        Array.Fill(tileRgb, (byte)140);
        byte[] samplePng = PurePngEncoder.EncodeRgb24(tileRgb, 256, 256);
        var requestedTiles = new ConcurrentQueue<string>();

        using var mockHttp = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "tiles.invalid")
            {
                requestedTiles.Enqueue(req.RequestUri.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(samplePng),
                });
            }

            if (req.RequestUri.AbsoluteUri == EsriWaybackClient.ConfigEndpoint)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(wbConfigJson, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        using var service = new ImageryService(mockHttp);
        var mapCtx = new MockMapPluginContext();
        using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);
        Assert(mapCtx.LastBasemapCallback is not null, "Main map basemap callback must be registered by default.");

        void LoadAndLock104WithSeededPreview()
        {
            panel.SelectSourceForTest(ImagerySource.EsriWayback);
            panel.SetMatchAttrDateCheckedForTest(false);
            panel.SelectTemporalPresetForTest(TemporalRangePreset.AllArchive);
            var (found, _) = panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert(found.Count == 2 && panel.SelectedSceneForTest?.Id == "wayback-104", "Failed to load #104.");
            panel.SetWaybackLockCheckedForTest(true);

            ImageryScene scene104 = panel.SelectedSceneForTest!;
            panel.SeedRenderedPreviewStateForTest(new RenderedImagery(
                samplePng,
                256,
                256,
                scene104,
                RenderPreset.TrueColor,
                PublicTestBbox,
                "EPSG:3857",
                "seed-104",
                "https://tiles.invalid/104/{z}/{y}/{x}"));

            Assert(panel.IsWaybackLockedCheckedForTest &&
                   panel.LockedWaybackReleaseForTest == 104 &&
                   panel.MainMapStreamKeyForTest == "wb:104" &&
                   panel.HasMainMapRenderableContent &&
                   panel.HasLastRenderedPreviewForTest &&
                   panel.IsCopyXyzEnabledForTest &&
                   panel.IsPopoutEnabledForTest,
                "Precondition failed: #104 must be locked with active stream, preview, and enabled buttons.");
        }

        // Positive control: painting a new uncached viewport while #104 is active requests #104 tiles
        LoadAndLock104WithSeededPreview();
        while (requestedTiles.TryDequeue(out _)) { }
        mapCtx.LastBasemapCallback!(null!, new MapFrame(new SpatialEnvelope(110.0, 35.0, 110.1, 35.1), "EPSG:4326", 256, 256));
        var swPos = Stopwatch.StartNew();
        while (swPos.ElapsedMilliseconds < 2000 && requestedTiles.IsEmpty)
        {
            Thread.Sleep(10);
        }
        Assert(!requestedTiles.IsEmpty && requestedTiles.All(p => p.StartsWith("/104/", StringComparison.Ordinal)),
            $"Positive control failed: expected tile requests for /104/, got count={requestedTiles.Count}.");

        // 1. YearFull 2022 -> 0 scenes: must unlock, clear overlay/preview, disable Copy XYZ & Popout, and issue 0 tile requests on new viewport
        panel.SelectTemporalPresetForTest(TemporalRangePreset.YearFull);
        panel.SelectYearForTest(2022);
        var (emptyYearFound, _) = panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert(emptyYearFound.Count == 0 &&
               panel.LoadedScenesForTest.Count == 0 &&
               panel.SelectedSceneForTest is null &&
               !panel.IsWaybackLockedCheckedForTest &&
               panel.LockedWaybackReleaseForTest is null &&
               panel.MainMapStreamKeyForTest is null &&
               !panel.HasMainMapRenderableContent &&
               !panel.HasLastRenderedPreviewForTest &&
               !panel.IsCopyXyzEnabledForTest &&
               !panel.IsPopoutEnabledForTest,
            $"Empty year filter did not fully clear state: stream={panel.MainMapStreamKeyForTest}, renderable={panel.HasMainMapRenderableContent}, raw={panel.HasLastRenderedPreviewForTest}, copy={panel.IsCopyXyzEnabledForTest}, popout={panel.IsPopoutEnabledForTest}.");

        while (requestedTiles.TryDequeue(out _)) { }
        mapCtx.LastBasemapCallback!(null!, new MapFrame(new SpatialEnvelope(111.0, 35.0, 111.1, 35.1), "EPSG:4326", 256, 256));
        Thread.Sleep(150);
        Assert(requestedTiles.IsEmpty,
            $"Expected 0 tile requests after empty year filter, got {requestedTiles.Count} (first={requestedTiles.FirstOrDefault()}).");

        // 2. Custom single-day 2024-07-12..2024-07-12 -> 0 scenes: must also clear overlay/preview/buttons and issue 0 tile requests
        LoadAndLock104WithSeededPreview();
        panel.SelectTemporalPresetForTest(TemporalRangePreset.CustomRange);
        panel.SetCustomDatesForTest(new DateTime(2024, 7, 12), new DateTime(2024, 7, 12));
        var (emptyCustomFound, _) = panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert(emptyCustomFound.Count == 0 &&
               panel.LoadedScenesForTest.Count == 0 &&
               panel.SelectedSceneForTest is null &&
               !panel.IsWaybackLockedCheckedForTest &&
               panel.LockedWaybackReleaseForTest is null &&
               panel.MainMapStreamKeyForTest is null &&
               !panel.HasMainMapRenderableContent &&
               !panel.HasLastRenderedPreviewForTest &&
               !panel.IsCopyXyzEnabledForTest &&
               !panel.IsPopoutEnabledForTest,
            $"Empty custom date filter did not fully clear state: stream={panel.MainMapStreamKeyForTest}, renderable={panel.HasMainMapRenderableContent}, raw={panel.HasLastRenderedPreviewForTest}, copy={panel.IsCopyXyzEnabledForTest}, popout={panel.IsPopoutEnabledForTest}.");

        while (requestedTiles.TryDequeue(out _)) { }
        mapCtx.LastBasemapCallback!(null!, new MapFrame(new SpatialEnvelope(112.0, 35.0, 112.1, 35.1), "EPSG:4326", 256, 256));
        Thread.Sleep(150);
        Assert(requestedTiles.IsEmpty,
            $"Expected 0 tile requests after empty custom date filter, got {requestedTiles.Count} (first={requestedTiles.FirstOrDefault()}).");

        // 3. Direct MainMapBasemapOverlay.Clear() also clears static single-scene rendered snapshots (non-streaming S2/Landsat)
        using var overlay = new MainMapBasemapOverlay(mapCtx, service, static a => a());
        overlay.SetEnabled(true);
        var singleScene = new ImageryScene(
            "S2A_SINGLE_TEST",
            ImagerySource.Sentinel2L2A,
            new DateTimeOffset(2024, 7, 11, 0, 0, 0, TimeSpan.Zero),
            2.0,
            "Sentinel-2A",
            "S2A Test");
        overlay.SetRenderedSnapshot(new RenderedImagery(
            samplePng,
            256,
            256,
            singleScene,
            RenderPreset.TrueColor,
            PublicTestBbox,
            "EPSG:3857",
            "snap-test",
            null));
        var swSnap = Stopwatch.StartNew();
        while (swSnap.ElapsedMilliseconds < 2000 && !overlay.HasRenderableContent)
        {
            Thread.Sleep(10);
        }
        Assert(overlay.HasRenderableContent, "Snapshot should mark overlay renderable after decode.");

        overlay.Clear();
        Assert(!overlay.HasRenderableContent && overlay.CurrentStreamKey is null,
            "MainMapBasemapOverlay.Clear() must clear static snapshot and mark overlay non-renderable.");
    }

    private static void TestWaybackPreviewDownloadLockToggleKeepsScenePreviewAndXyzConsistent()
    {
        const string wbConfigJson = """
        {
          "101": {
            "itemTitle": "World Imagery (Wayback 2021-07-11)",
            "itemURL": "https://tiles.invalid/101/{level}/{row}/{col}"
          },
          "104": {
            "itemTitle": "World Imagery (Wayback 2024-07-11)",
            "itemURL": "https://tiles.invalid/104/{level}/{row}/{col}"
          }
        }
        """;

        byte[] rgb104 = new byte[256 * 256 * 3];
        Array.Fill(rgb104, (byte)200);
        byte[] png104 = PurePngEncoder.EncodeRgb24(rgb104, 256, 256);

        byte[] rgb101 = new byte[256 * 256 * 3];
        Array.Fill(rgb101, (byte)60);
        byte[] png101 = PurePngEncoder.EncodeRgb24(rgb101, 256, 256);

        TaskCompletionSource<bool>? gate101 = null;
        ManualResetEventSlim? tile101Requested = null;

        using var mockHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsoluteUri == EsriWaybackClient.ConfigEndpoint)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(wbConfigJson, Encoding.UTF8, "application/json"),
                };
            }

            if (req.RequestUri.Host == "tiles.invalid")
            {
                if (req.RequestUri.AbsolutePath.StartsWith("/104/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(png104),
                    };
                }

                if (req.RequestUri.AbsolutePath.StartsWith("/101/", StringComparison.Ordinal))
                {
                    tile101Requested?.Set();
                    TaskCompletionSource<bool>? currentGate = gate101;
                    if (currentGate is not null)
                    {
                        await currentGate.Task.WaitAsync(ct).ConfigureAwait(false);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(png101),
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var service = new ImageryService(mockHttp);
        var mapCtx = new MockMapPluginContext();
        var prevSyncCtx = SynchronizationContext.Current;
        using var uiQueue = new BlockingCollection<(SendOrPostCallback Callback, object? State)>();
        var pumpSyncCtx = new InlinePumpSynchronizationContext(uiQueue);
        SynchronizationContext.SetSynchronizationContext(pumpSyncCtx);

        void PumpUntil(Func<bool> condition, TimeSpan timeout, string failMsg)
        {
            var deadline = Stopwatch.StartNew();
            while (!condition())
            {
                if (deadline.Elapsed > timeout)
                {
                    throw new TimeoutException(failMsg);
                }

                if (uiQueue.TryTake(out var work, TimeSpan.FromMilliseconds(10)))
                {
                    work.Callback(work.State);
                }
            }

            while (uiQueue.TryTake(out var trailing))
            {
                trailing.Callback(trailing.State);
            }
        }

        try
        {
            using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);
            panel.SelectSourceForTest(ImagerySource.EsriWayback);
            panel.SetMatchAttrDateCheckedForTest(false);
            panel.SelectTemporalPresetForTest(TemporalRangePreset.AllArchive);

            // 1. Load #104 completely (search + preview render)
            Task initRender = panel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
            PumpUntil(() => initRender.IsCompleted, TimeSpan.FromSeconds(10), "Initial #104 render timed out.");
            initRender.GetAwaiter().GetResult();

            byte[]? display104 = panel.LastDisplayPngForTest;
            Assert(panel.SelectedSceneForTest?.Id == "wayback-104" &&
                   panel.MainMapStreamKeyForTest == "wb:104" &&
                   panel.RenderedSceneIdForTest == "wayback-104" &&
                   panel.RenderedXyzUrlForTest == "https://tiles.invalid/104/{z}/{y}/{x}" &&
                   panel.IsCopyXyzEnabledForTest &&
                   panel.IsPopoutEnabledForTest &&
                   display104 is { Length: > 0 },
                $"Initial #104 full render failed: scene={panel.SelectedSceneForTest?.Id}, rendered={panel.RenderedSceneIdForTest}, xyz={panel.RenderedXyzUrlForTest}.");

            // 2. Switch to YearFull 2021 and pause during #101 preview tile download
            panel.SelectTemporalPresetForTest(TemporalRangePreset.YearFull);
            panel.SelectYearForTest(2021);
            gate101 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var tileStarted = new ManualResetEventSlim(false);
            tile101Requested = tileStarted;

            Task pendingRender = panel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
            PumpUntil(() => tileStarted.IsSet, TimeSpan.FromSeconds(5), "#101 preview tile request did not start.");

            // While #101 tiles are still downloading, stale #104 preview and copy/popout buttons must already be cleared/disabled
            Assert(panel.SelectedSceneForTest?.Id == "wayback-101" &&
                   panel.MainMapStreamKeyForTest == "wb:101" &&
                   panel.RenderedSceneIdForTest is null &&
                   panel.RenderedXyzUrlForTest is null &&
                   !panel.IsCopyXyzEnabledForTest &&
                   !panel.IsPopoutEnabledForTest,
                $"Stale #104 preview leaked during #101 download: scene={panel.SelectedSceneForTest?.Id}, rendered={panel.RenderedSceneIdForTest}, copy={panel.IsCopyXyzEnabledForTest}, popout={panel.IsPopoutEnabledForTest}.");

            // Guard check: invoking CopyXyz during download must not emit /104/
            panel.CopyXyzUrlForTestAsync().GetAwaiter().GetResult();
            Assert(!panel.StatusTextForTest.Contains("/104/", StringComparison.Ordinal),
                $"CopyXyz during download leaked stale /104/ URL: {panel.StatusTextForTest}");

            // User checks Wayback lock during #101 preview download -> locks #101 without killing #101's own preview render
            panel.SetWaybackLockCheckedForTest(true);
            Assert(panel.IsWaybackLockedCheckedForTest && panel.LockedWaybackReleaseForTest == 101,
                $"Locking during #101 preview download must lock #101, got checked={panel.IsWaybackLockedCheckedForTest}, lock={panel.LockedWaybackReleaseForTest}.");

            // Release #101 tiles -> preview finishes cleanly with #101 image, caption, and /101/ XYZ URL
            gate101.SetResult(true);
            PumpUntil(() => pendingRender.IsCompleted, TimeSpan.FromSeconds(10), "#101 preview render did not finish after releasing tiles.");
            pendingRender.GetAwaiter().GetResult();
            gate101 = null;
            tile101Requested = null;

            byte[]? display101 = panel.LastDisplayPngForTest;
            Assert(panel.IsSearchButtonEnabledForTest &&
                   panel.IsWaybackLockedCheckedForTest &&
                   panel.LockedWaybackReleaseForTest == 101 &&
                   panel.SelectedSceneForTest?.Id == "wayback-101" &&
                   panel.MainMapStreamKeyForTest == "wb:101" &&
                   panel.RenderedSceneIdForTest == "wayback-101" &&
                   panel.RenderedXyzUrlForTest == "https://tiles.invalid/101/{z}/{y}/{x}" &&
                   panel.PreviewCaptionForTest.Contains("2021-07-11", StringComparison.Ordinal) &&
                   panel.IsCopyXyzEnabledForTest &&
                   panel.IsPopoutEnabledForTest &&
                   display101 is { Length: > 0 } &&
                   !display101.SequenceEqual(display104!),
                $"Post-download locked #101 state mismatch: lock={panel.LockedWaybackReleaseForTest}, scene={panel.SelectedSceneForTest?.Id}, stream={panel.MainMapStreamKeyForTest}, rendered={panel.RenderedSceneIdForTest}, xyz={panel.RenderedXyzUrlForTest}, caption={panel.PreviewCaptionForTest}.");

            panel.CopyXyzUrlForTestAsync().GetAwaiter().GetResult();
            Assert(panel.StatusTextForTest.Contains("/101/{z}/{y}/{x}", StringComparison.Ordinal) &&
                   !panel.StatusTextForTest.Contains("/104/", StringComparison.Ordinal),
                $"CopyXyz after download must return /101/ URL, got: {panel.StatusTextForTest}");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
        }
    }

    private sealed class InlinePumpSynchronizationContext(BlockingCollection<(SendOrPostCallback Callback, object? State)> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                queue.Add((d, state));
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static void TestOverlappingDelayedSearchCancelDoesNotAbortNewSceneRenderOnLock()
    {
        const string wbConfigJson = """
        {
          "101": {
            "itemTitle": "World Imagery (Wayback 2021-07-11)",
            "itemURL": "https://tiles.invalid/101/{level}/{row}/{col}"
          },
          "104": {
            "itemTitle": "World Imagery (Wayback 2024-07-11)",
            "itemURL": "https://tiles.invalid/104/{level}/{row}/{col}"
          }
        }
        """;

        byte[] rgb104 = new byte[256 * 256 * 3];
        Array.Fill(rgb104, (byte)200);
        byte[] png104 = PurePngEncoder.EncodeRgb24(rgb104, 256, 256);

        byte[] rgb101 = new byte[256 * 256 * 3];
        Array.Fill(rgb101, (byte)60);
        byte[] png101 = PurePngEncoder.EncodeRgb24(rgb101, 256, 256);

        TaskCompletionSource<bool>? gate101 = null;
        ManualResetEventSlim? tile101Started = null;

        using var mockHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsoluteUri == EsriWaybackClient.ConfigEndpoint)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(wbConfigJson, Encoding.UTF8, "application/json"),
                };
            }

            if (req.RequestUri.Host == "tiles.invalid")
            {
                if (req.RequestUri.AbsolutePath.StartsWith("/104/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(png104),
                    };
                }

                if (req.RequestUri.AbsolutePath.StartsWith("/101/", StringComparison.Ordinal))
                {
                    tile101Started?.Set();
                    TaskCompletionSource<bool>? currentGate = gate101;
                    if (currentGate is not null)
                    {
                        await currentGate.Task.WaitAsync(ct).ConfigureAwait(false);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(png101),
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        foreach (bool cancelOldSearchWithOce in new[] { false, true })
        {
            using var service = new ImageryService(mockHttp);
            TaskCompletionSource<JsonElement>? tableQueryTcs = null;
            ManualResetEventSlim? tableQueryStarted = null;
            var mapCtx = new MockMapPluginContext
            {
                Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["layer.name"] = "2021年_重叠测试",
                    ["selection.features"] = new[] { new { values = new { Name = "riverbank" } } },
                }),
                OnInvokeAsync = (cmd, _, _) =>
                {
                    if (cmd == "table.query" && tableQueryTcs is not null)
                    {
                        tableQueryStarted?.Set();
                        // Intentionally ignore ct so old query stays in flight until manually released.
                        return tableQueryTcs.Task;
                    }

                    return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
                },
            };

            var prevSyncCtx = SynchronizationContext.Current;
            using var uiQueue = new BlockingCollection<(SendOrPostCallback Callback, object? State)>();
            SynchronizationContext.SetSynchronizationContext(new InlinePumpSynchronizationContext(uiQueue));

            void PumpUntil(Func<bool> condition, TimeSpan timeout, string failMsg)
            {
                var deadline = Stopwatch.StartNew();
                while (!condition())
                {
                    if (deadline.Elapsed > timeout)
                    {
                        throw new TimeoutException(failMsg);
                    }

                    if (uiQueue.TryTake(out var work, TimeSpan.FromMilliseconds(10)))
                    {
                        work.Callback(work.State);
                    }
                }

                while (uiQueue.TryTake(out var trailing))
                {
                    trailing.Callback(trailing.State);
                }
            }

            try
            {
                using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);
                panel.SelectSourceForTest(ImagerySource.EsriWayback);
                panel.SetMatchAttrDateCheckedForTest(false);
                panel.SelectTemporalPresetForTest(TemporalRangePreset.AllArchive);

                // 1. Load catalog (#104, #101) and render #104
                Task initTask = panel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
                PumpUntil(() => initTask.IsCompleted, TimeSpan.FromSeconds(10), "Initial #104 render timed out.");
                initTask.GetAwaiter().GetResult();
                Assert(panel.SelectedSceneForTest?.Id == "wayback-104" && panel.RenderedSceneIdForTest == "wayback-104",
                    "Precondition failed: #104 must be loaded and rendered.");

                // 2. Start a 2021 query whose table.query stays hung even after cancellation is requested
                panel.SetMatchAttrDateCheckedForTest(true);
                panel.SelectTemporalPresetForTest(TemporalRangePreset.YearFull);
                panel.SelectYearForTest(2021);
                tableQueryTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var tqStarted = new ManualResetEventSlim(false);
                tableQueryStarted = tqStarted;

                Task oldSearchTask = panel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
                PumpUntil(() => tqStarted.IsSet, TimeSpan.FromSeconds(5), "Old table.query did not start.");

                // 3. While old table.query is still hung, manually switch scene combo to #101 and start #101 preview render
                gate101 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var t101Started = new ManualResetEventSlim(false);
                tile101Started = t101Started;

                panel.SelectSceneIndexForTest(1); // #101
                Assert(panel.SelectedSceneForTest?.Id == "wayback-101" &&
                       panel.RenderedSceneIdForTest is null &&
                       !panel.IsCopyXyzEnabledForTest,
                    "Manual switch to #101 must immediately clear stale #104 preview.");

                Task newRenderTask = panel.ExecuteRenderViaOperationSlotForTestAsync(PublicTestBbox);
                PumpUntil(() => t101Started.IsSet, TimeSpan.FromSeconds(5), "#101 preview render did not start.");

                // 4. Check Wayback lock while oldSearchTask is STILL hung and #101 tiles are downloading
                panel.SetWaybackLockCheckedForTest(true);
                Assert(panel.IsWaybackLockedCheckedForTest && panel.LockedWaybackReleaseForTest == 101,
                    $"Locking during overlapping #101 render must lock #101 (oce={cancelOldSearchWithOce}).");

                // 5. Now finish oldSearchTask (either return or canceled) and release #101 tiles
                if (cancelOldSearchWithOce)
                {
                    tableQueryTcs.SetCanceled();
                }
                else
                {
                    tableQueryTcs.SetResult(JsonSerializer.SerializeToElement(new { }));
                }

                gate101.SetResult(true);
                PumpUntil(() => oldSearchTask.IsCompleted && newRenderTask.IsCompleted, TimeSpan.FromSeconds(10),
                    $"Overlapping tasks did not settle (oce={cancelOldSearchWithOce}).");
                oldSearchTask.GetAwaiter().GetResult();
                newRenderTask.GetAwaiter().GetResult();
                tableQueryTcs = null;
                tableQueryStarted = null;
                gate101 = null;
                tile101Started = null;

                // 6. Verify #101 preview completed WITHOUT manual refresh and all states match #101
                Assert(panel.IsSearchButtonEnabledForTest &&
                       panel.IsWaybackLockedCheckedForTest &&
                       panel.LockedWaybackReleaseForTest == 101 &&
                       panel.SelectedSceneForTest?.Id == "wayback-101" &&
                       panel.MainMapStreamKeyForTest == "wb:101" &&
                       panel.RenderedSceneIdForTest == "wayback-101" &&
                       panel.RenderedXyzUrlForTest == "https://tiles.invalid/101/{z}/{y}/{x}" &&
                       panel.IsCopyXyzEnabledForTest &&
                       panel.IsPopoutEnabledForTest &&
                       panel.LastDisplayPngForTest is { Length: > 0 },
                    $"Overlapping lock aborted #101 render (oce={cancelOldSearchWithOce}): rendered={panel.RenderedSceneIdForTest}, copy={panel.IsCopyXyzEnabledForTest}, busy={!panel.IsSearchButtonEnabledForTest}, caption={panel.PreviewCaptionForTest}.");

                panel.CopyXyzUrlForTestAsync().GetAwaiter().GetResult();
                Assert(panel.StatusTextForTest.Contains("/101/{z}/{y}/{x}", StringComparison.Ordinal),
                    $"CopyXyz after overlapping render must emit /101/ (oce={cancelOldSearchWithOce}), got: {panel.StatusTextForTest}");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
            }
        }
    }

    private static async Task TestSparseGap8FileGdbProbingFallbackAndExplicitRetryAsync()
    {
        const string gap8Path = @"C:\data\gap8.gdb";
        const string singleSparsePath = @"C:\data\single_sparse.gdb";

        // 0. Direct MatchesSchemaLayerName contract (table_name -> display_name -> name -> layer_name, Trim + IgnoreCase)
        JsonElement schemaTableDisplayOnly = JsonSerializer.SerializeToElement(new
        {
            table_name = "  K11 ",
            display_name = "  显示_K11 ",
            row_count = 9,
        });
        Assert(RoiResolver.MatchesSchemaLayerName(schemaTableDisplayOnly, "k11"), "MatchesSchemaLayerName must match table_name case-insensitively with Trim.");
        Assert(RoiResolver.MatchesSchemaLayerName(schemaTableDisplayOnly, " 显示_k11 "), "MatchesSchemaLayerName must match display_name case-insensitively with Trim.");
        Assert(!RoiResolver.MatchesSchemaLayerName(schemaTableDisplayOnly, "K0"), "MatchesSchemaLayerName must reject non-matching layer name.");

        JsonElement schemaLegacyKeys = JsonSerializer.SerializeToElement(new { name = "LegacyName", layer_name = "LayerAlias" });
        Assert(RoiResolver.MatchesSchemaLayerName(schemaLegacyKeys, "legacyname"), "MatchesSchemaLayerName must support legacy name key.");
        Assert(RoiResolver.MatchesSchemaLayerName(schemaLegacyKeys, "LAYERALIAS"), "MatchesSchemaLayerName must support layer_name key.");

        JsonElement gap8Schema9 = JsonSerializer.SerializeToElement(new
        {
            table_name = "K0",
            display_name = "显示_K0",
            row_count = 3,
            crs = "EPSG:4326",
            extent = Gap8K0Extent,
        });
        JsonElement gap8Schema10 = JsonSerializer.SerializeToElement(new
        {
            table_name = "K1",
            display_name = "显示_K1",
            row_count = 3,
            crs = "EPSG:4326",
            extent = Gap8K1Extent,
        });
        JsonElement gap8Schema11 = JsonSerializer.SerializeToElement(new
        {
            table_name = "K2",
            display_name = "显示_K2",
            row_count = 3,
            crs = "EPSG:4326",
            extent = Gap8K2Extent,
        });
        JsonElement gap8Schema20 = JsonSerializer.SerializeToElement(new
        {
            table_name = "K11",
            display_name = "显示_K11",
            row_count = 9,
            crs = "EPSG:4326",
            extent = Gap8K11Extent,
        });

        JsonElement Gap8SchemaHandler(string cmd, JsonElement args)
        {
            Assert(cmd == "layer.schema", $"Unexpected cmd in Gap8SchemaHandler: {cmd}");
            int tid = args.GetProperty("layer").GetProperty("tableId").GetInt32();
            return tid switch
            {
                // 0..8 throw, 9/10/11 valid, 12..19 (8-table gap) throw, 20 valid.
                // Real GeoPreviewer 5 FileGDB schema returns ONLY table_name & display_name (NO "name" key).
                9 => gap8Schema9,
                10 => gap8Schema10,
                11 => gap8Schema11,
                20 => gap8Schema20,
                _ => throw new InvalidOperationException($"Table or layer with table_id={tid} was not found in '{gap8Path}'."),
            };
        }

        // 1a. Resolve K11 across 8-table gap (12..19) by table_name (Trim + IgnoreCase) -> must hit 20 (NOT 9 or 0)
        RoiResolver.ClearTableIdCache();
        var ctxByTableName = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = gap8Path,
                ["layer.name"] = "  k11  ",
                ["layer.count"] = 9,
            }),
            OnInvoke = Gap8SchemaHandler,
        };
        Dictionary<string, object?>? refByTable = await RoiResolver.ResolveExplicitLayerRefAsync(ctxByTableName, CancellationToken.None);
        Assert(refByTable is not null && (int)refByTable["tableId"]! == 20,
            $"gap8 table_name resolve failed: expected 20, got {refByTable?["tableId"]}");

        // 1b. Resolve K11 across 8-table gap by display_name (Trim + IgnoreCase) -> must hit 20
        RoiResolver.ClearTableIdCache();
        var ctxByDisplayName = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = gap8Path,
                ["layer.name"] = "  显示_k11  ",
                ["layer.count"] = 3, // intentionally mismatched count to prove exactNameMatch beats countOnlyMatch
            }),
            OnInvoke = Gap8SchemaHandler,
        };
        Dictionary<string, object?>? refByDisplay = await RoiResolver.ResolveExplicitLayerRefAsync(ctxByDisplayName, CancellationToken.None);
        Assert(refByDisplay is not null && (int)refByDisplay["tableId"]! == 20,
            $"gap8 display_name resolve failed: expected 20, got {refByDisplay?["tableId"]}");

        // 2. Fallback without layer.name matching by row_count == expectedCount (countOnlyMatch) -> hits 20
        RoiResolver.ClearTableIdCache();
        var ctxCountOnly = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = gap8Path,
                ["layer.count"] = 9,
            }),
            OnInvoke = Gap8SchemaHandler,
        };
        Dictionary<string, object?>? refCountOnly = await RoiResolver.ResolveExplicitLayerRefAsync(ctxCountOnly, CancellationToken.None);
        Assert(refCountOnly is not null && (int)refCountOnly["tableId"]! == 20,
            $"gap8 countOnlyMatch fallback failed: expected 20, got {refCountOnly?["tableId"]}");

        // 3. Unique valid table fallback (validTableCount == 1, only tid=9 valid) with minimal snapshot (only layer.path)
        //    Must probe full 0..256 (257 calls) and return 9.
        RoiResolver.ClearTableIdCache();
        int uniqueProbes = 0;
        var ctxUniqueMinimal = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = singleSparsePath,
            }),
            OnInvoke = (cmd, args) =>
            {
                Assert(cmd == "layer.schema", $"Unexpected cmd in unique probe: {cmd}");
                uniqueProbes++;
                int tid = args.GetProperty("layer").GetProperty("tableId").GetInt32();
                if (tid == 9)
                {
                    return JsonSerializer.SerializeToElement(new { table_name = "OnlyLayer", display_name = "OnlyLayer", row_count = 42 });
                }

                throw new InvalidOperationException($"Table or layer with table_id={tid} was not found.");
            },
        };
        Dictionary<string, object?>? refUnique = await RoiResolver.ResolveExplicitLayerRefAsync(ctxUniqueMinimal, CancellationToken.None);
        Assert(refUnique is not null && (int)refUnique["tableId"]! == 9 && uniqueProbes == 257,
            $"Unique valid table fallback failed: tid={refUnique?["tableId"]}, probes={uniqueProbes} (expected 9 & 257).");

        // 4. First valid table fallback (validTableCount > 1, no name/count match) -> returns firstValidTid=9 (NOT 0)
        RoiResolver.ClearTableIdCache();
        int firstValidProbes = 0;
        var ctxFirstValid = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = gap8Path,
                ["layer.name"] = "UnmatchedLayer",
                ["layer.count"] = 999,
            }),
            OnInvoke = (cmd, args) =>
            {
                firstValidProbes++;
                return Gap8SchemaHandler(cmd, args);
            },
        };
        Dictionary<string, object?>? refFirstValid = await RoiResolver.ResolveExplicitLayerRefAsync(ctxFirstValid, CancellationToken.None);
        Assert(refFirstValid is not null && (int)refFirstValid["tableId"]! == 9 && firstValidProbes == 257,
            $"First valid table fallback failed: tid={refFirstValid?["tableId"]}, probes={firstValidProbes} (expected 9 & 257).");

        // 4b. Explicit numeric & numeric-string layer.tableId / layer.table_id shortcuts without probing
        var ctxExplicitStr = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = gap8Path,
                ["layer.table_id"] = "20",
            }),
            OnInvoke = (_, _) => throw new InvalidOperationException("Must not probe when layer.table_id is present."),
        };
        Dictionary<string, object?>? refExplicitStr = await RoiResolver.ResolveExplicitLayerRefAsync(ctxExplicitStr, CancellationToken.None);
        Assert(refExplicitStr is not null && (int)refExplicitStr["tableId"]! == 20,
            $"Explicit string layer.table_id shortcut failed: got {refExplicitStr?["tableId"]}");

        // 5. End-to-end explicit layer retry on sparse FileGDB ("No active layer" on implicit calls):
        //    (a) ResolveFromHostAsync(CurrentLayer) -> layer.schema hits tid=20
        //    (b) ResolveSelectionWithOverlayAsync   -> geometry.source hits tid=20 (both array+layer and string+layer fallback)
        //    (c) TryResolveTargetDateAsync          -> sibling feature table.query hits tid=20
        RoiResolver.ClearTableIdCache();
        int? currentLayerExplicitTid = null;
        int? geomExplicitTid = null;
        int? tableQueryExplicitTid = null;

        var e2eCtx = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = gap8Path,
                ["layer.name"] = "K11",
                ["layer.count"] = 9,
                ["selection.ids"] = new long[] { 202 },
                ["selection.features"] = new object[]
                {
                    new
                    {
                        id = 202,
                        values = new Dictionary<string, object?>
                        {
                            ["Name"] = "SPOT_K11_440m_box",
                            ["Description"] = "",
                        },
                    },
                },
            }),
            OnInvoke = (cmd, args) =>
            {
                if (!args.TryGetProperty("layer", out JsonElement layerEl) || layerEl.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("No active layer");
                }

                int tid = layerEl.GetProperty("tableId").GetInt32();
                if (cmd == "layer.schema")
                {
                    JsonElement res = Gap8SchemaHandler(cmd, args);
                    if (tid == 20)
                    {
                        currentLayerExplicitTid = tid;
                    }

                    return res;
                }

                if (cmd == "geometry.source")
                {
                    geomExplicitTid = tid;
                    Assert(tid == 20, $"geometry.source explicit retry expected tid=20, got {tid}.");
                    return JsonSerializer.SerializeToElement(new
                    {
                        crs = "EPSG:4326",
                        features = new object[]
                        {
                            new
                            {
                                id = 202,
                                type = "Polygon",
                                parts = new object[]
                                {
                                    new
                                    {
                                        isClosed = true,
                                        coordinates = new double[][]
                                        {
                                            [116.41, 39.91],
                                            [116.42, 39.91],
                                            [116.42, 39.92],
                                            [116.41, 39.92],
                                        },
                                    },
                                },
                            },
                        },
                    });
                }

                if (cmd == "table.query")
                {
                    tableQueryExplicitTid = tid;
                    Assert(tid == 20, $"table.query explicit retry expected tid=20, got {tid}.");
                    return JsonSerializer.SerializeToElement(new
                    {
                        rows = new object[]
                        {
                            new { object_id = 202, values = new Dictionary<string, object?> { ["Name"] = "SPOT_K11_440m_box", ["Description"] = "" } },
                            new { object_id = 201, values = new Dictionary<string, object?> { ["Name"] = "SPOT_K11_center", ["Description"] = "SRC=2024-07-19" } },
                        },
                    });
                }

                throw new InvalidOperationException("Unexpected command: " + cmd);
            },
        };

        // 5a. CurrentLayer via layer.schema explicit retry -> must return K11 extent (116.40..116.45), NOT K0 (110.0..110.1)
        RoiResolutionResult layerRoi = await RoiResolver.ResolveFromHostAsync(e2eCtx, RoiMode.CurrentLayer, null, 0.0, CancellationToken.None);
        Assert(layerRoi.Success && currentLayerExplicitTid == 20,
            $"CurrentLayer explicit retry failed: success={layerRoi.Success}, tid={currentLayerExplicitTid}, err={layerRoi.ErrorMessage}");
        Assert(Math.Abs(layerRoi.Bbox.MinLon - 116.40) < 1e-6 && Math.Abs(layerRoi.Bbox.MaxLat - 39.95) < 1e-6,
            $"CurrentLayer resolved wrong sublayer extent: {layerRoi.Bbox.FormatCompact()}");

        // 5b. ResolveSelectionWithOverlayAsync via geometry.source explicit retry -> tid=20
        var (selRoi, selRings) = await RoiResolver.ResolveSelectionWithOverlayAsync(e2eCtx, bufferPercent: 0.0, minSpanMeters: 0.0, CancellationToken.None);
        Assert(selRoi.Success && geomExplicitTid == 20 && selRings.Count == 1,
            $"Selection explicit retry failed: success={selRoi.Success}, tid={geomExplicitTid}, rings={selRings.Count}, err={selRoi.ErrorMessage}");
        Assert(Math.Abs(selRoi.Bbox.MinLon - 116.41) < 1e-6 && Math.Abs(selRoi.Bbox.MaxLat - 39.92) < 1e-6,
            $"Selection bbox mismatch: {selRoi.Bbox.FormatCompact()}");

        // 5b-ii. Verify stringPayload + layer fallback when host rejects array ids AND requires explicit layer
        int? stringLayerGeomTid = null;
        JsonElement stringPayloadPointResp = JsonSerializer.SerializeToElement(new
        {
            crs = "EPSG:4326",
            features = new object[]
            {
                new { id = 202, type = "Point", coordinates = Gap8PointCoord },
            },
        });
        var stringPayloadCtx = new MockPluginContext
        {
            Snapshot = e2eCtx.Snapshot,
            OnInvoke = (cmd, args) =>
            {
                if (cmd == "layer.schema")
                {
                    return Gap8SchemaHandler(cmd, args);
                }

                if (cmd == "geometry.source")
                {
                    if (!args.TryGetProperty("layer", out JsonElement lEl) || lEl.ValueKind != JsonValueKind.Object)
                    {
                        throw new InvalidOperationException("No active layer");
                    }

                    if (!args.TryGetProperty("ids", out JsonElement idsEl) || idsEl.ValueKind != JsonValueKind.String)
                    {
                        throw new InvalidOperationException("ids must be JSON string");
                    }

                    stringLayerGeomTid = lEl.GetProperty("tableId").GetInt32();
                    return stringPayloadPointResp;
                }

                throw new InvalidOperationException("Unexpected command: " + cmd);
            },
        };
        var (strSelRoi, strSelRings) = await RoiResolver.ResolveSelectionWithOverlayAsync(stringPayloadCtx, 0.0, 440.0, CancellationToken.None);
        Assert(strSelRoi.Success && stringLayerGeomTid == 20 && strSelRings.Count == 1,
            $"stringPayload + layer fallback failed: success={strSelRoi.Success}, tid={stringLayerGeomTid}, err={strSelRoi.ErrorMessage}");

        // 5c. TryResolveTargetDateAsync sibling feature table.query explicit retry -> tid=20
        RoiResolver.TargetDateMatch dateMatch = await RoiResolver.TryResolveTargetDateAsync(e2eCtx, null, CancellationToken.None);
        Assert(dateMatch.Found && !dateMatch.IsYearOnly && dateMatch.Date == new DateOnly(2024, 7, 19) &&
               tableQueryExplicitTid == 20 && dateMatch.MatchedSource.Contains("SPOT_K11_center", StringComparison.Ordinal),
            $"Sibling table.query explicit retry failed: match={dateMatch}, tid={tableQueryExplicitTid}");
    }

    private static async Task TestLargeTableIdBoundary256AndAllErrorNoCacheGuardAsync()
    {
        Assert(RoiResolver.MaxProbeTableId == 256, $"Expected MaxProbeTableId == 256, got {RoiResolver.MaxProbeTableId}.");

        const string largeGdbPath = @"C:\data\province_large.gdb";
        const string transientGdbPath = @"C:\data\transient_all_error.gdb";

        static JsonElement LargeGdbSchemaHandler(string cmd, JsonElement args)
        {
            Assert(cmd == "layer.schema", $"Unexpected cmd in LargeGdbSchemaHandler: {cmd}");
            int tid = args.GetProperty("layer").GetProperty("tableId").GetInt32();
            if (tid is >= 9 and <= 78)
            {
                return JsonSerializer.SerializeToElement(new
                {
                    table_name = $"T{tid - 8}",
                    display_name = $"图层_{tid - 8}",
                    row_count = 100,
                });
            }

            if (tid == 120)
            {
                return JsonSerializer.SerializeToElement(new
                {
                    table_name = "Parcel_120",
                    display_name = "地块_120",
                    row_count = 240,
                });
            }

            if (tid == 256)
            {
                return JsonSerializer.SerializeToElement(new
                {
                    table_name = "Boundary_256",
                    display_name = "边界_256",
                    row_count = 512,
                });
            }

            throw new InvalidOperationException($"Table or layer with table_id={tid} was not found in '{largeGdbPath}'.");
        }

        // 1. Large tableId=78 (>64)
        RoiResolver.ClearTableIdCache();
        var ctx78 = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = largeGdbPath,
                ["layer.name"] = "T70",
                ["layer.count"] = 100,
            }),
            OnInvoke = LargeGdbSchemaHandler,
        };
        Dictionary<string, object?>? ref78 = await RoiResolver.ResolveExplicitLayerRefAsync(ctx78, CancellationToken.None);
        Assert(ref78 is not null && (int)ref78["tableId"]! == 78, $"Large FileGDB tid=78 failed: got {ref78?["tableId"]}");

        // 2. Large tableId=120 across gap 79..119 (both by display_name and by table_name)
        RoiResolver.ClearTableIdCache();
        var ctx120Display = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = largeGdbPath,
                ["layer.name"] = "地块_120",
                ["layer.count"] = 240,
            }),
            OnInvoke = LargeGdbSchemaHandler,
        };
        Dictionary<string, object?>? ref120Display = await RoiResolver.ResolveExplicitLayerRefAsync(ctx120Display, CancellationToken.None);
        Assert(ref120Display is not null && (int)ref120Display["tableId"]! == 120,
            $"Large FileGDB tid=120 display_name failed: got {ref120Display?["tableId"]}");

        RoiResolver.ClearTableIdCache();
        var ctx120Table = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = largeGdbPath,
                ["layer.name"] = "Parcel_120",
                ["layer.count"] = 240,
            }),
            OnInvoke = LargeGdbSchemaHandler,
        };
        Dictionary<string, object?>? ref120Table = await RoiResolver.ResolveExplicitLayerRefAsync(ctx120Table, CancellationToken.None);
        Assert(ref120Table is not null && (int)ref120Table["tableId"]! == 120,
            $"Large FileGDB tid=120 table_name failed: got {ref120Table?["tableId"]}");

        // 3. Exact inclusive upper bound tableId=256 (across gap 121..255)
        RoiResolver.ClearTableIdCache();
        int probes256 = 0;
        var ctx256 = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = largeGdbPath,
                ["layer.name"] = "Boundary_256",
                ["layer.count"] = 512,
            }),
            OnInvoke = (cmd, args) =>
            {
                probes256++;
                return LargeGdbSchemaHandler(cmd, args);
            },
        };
        Dictionary<string, object?>? ref256 = await RoiResolver.ResolveExplicitLayerRefAsync(ctx256, CancellationToken.None);
        Assert(ref256 is not null && (int)ref256["tableId"]! == 256 && probes256 == 257,
            $"Inclusive boundary tid=256 failed: tid={ref256?["tableId"]}, probes={probes256} (expected 256 & 257).");

        // 4. All-error no-cache guard (seenAnyValid == false):
        //    First call: ALL 0..256 throw -> returns tableId=0 and MUST NOT cache it.
        //    Second call (WITHOUT ClearTableIdCache): tid=20 becomes available -> probes again and returns 20.
        //    Third call (WITHOUT ClearTableIdCache): cached 20 is returned with 0 probes.
        RoiResolver.ClearTableIdCache();
        bool tid20Available = false;
        bool failIfProbed = false;
        int call1Probes = 0;
        int call2Probes = 0;

        JsonElement transientSnap = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["layer.path"] = transientGdbPath,
            ["layer.name"] = "K11",
            ["layer.count"] = 9,
        });

        var transientCtx = new MockPluginContext
        {
            Snapshot = transientSnap,
            OnInvoke = (cmd, args) =>
            {
                Assert(cmd == "layer.schema", $"Unexpected cmd: {cmd}");
                if (failIfProbed)
                {
                    throw new InvalidOperationException("Cached valid tableId=20 should not trigger another probe.");
                }

                int tid = args.GetProperty("layer").GetProperty("tableId").GetInt32();
                if (!tid20Available)
                {
                    call1Probes++;
                    throw new InvalidOperationException($"Transient host error for table_id={tid}");
                }

                call2Probes++;
                if (tid == 20)
                {
                    return JsonSerializer.SerializeToElement(new { table_name = "K11", display_name = "K11", row_count = 9 });
                }

                throw new InvalidOperationException($"Table {tid} not found");
            },
        };

        Dictionary<string, object?>? allErrRef = await RoiResolver.ResolveExplicitLayerRefAsync(transientCtx, CancellationToken.None);
        Assert(allErrRef is not null && (int)allErrRef["tableId"]! == 0 && call1Probes == 257,
            $"All-error probe should return 0 after 257 attempts: tid={allErrRef?["tableId"]}, probes={call1Probes}");

        // Now make tid=20 available WITHOUT calling ClearTableIdCache()
        tid20Available = true;
        Dictionary<string, object?>? recoveredRef = await RoiResolver.ResolveExplicitLayerRefAsync(transientCtx, CancellationToken.None);
        Assert(recoveredRef is not null && (int)recoveredRef["tableId"]! == 20 && call2Probes == 21,
            $"All-error fallback must NOT cache 0; expected recovery to tid=20 in 21 probes, got tid={recoveredRef?["tableId"]}, probes={call2Probes}");

        // Confirm valid result (seenAnyValid == true) IS cached on third call
        failIfProbed = true;
        Dictionary<string, object?>? cachedRef = await RoiResolver.ResolveExplicitLayerRefAsync(transientCtx, CancellationToken.None);
        Assert(cachedRef is not null && (int)cachedRef["tableId"]! == 20,
            $"Valid resolved tid=20 should be cached on subsequent call, got {cachedRef?["tableId"]}");
    }

    private static async Task TestGeoPreviewer503ZmCoordinatesDirectGeometryAndPipelinesAsync()
    {
        // 1. TryReadPointXY: [x,y,z], [x,y,z,m], [x,y,null,null], {x,y,z,m}, {X,Y,z:null,m:null}, {lon,lat,z,m}
        (string Json, double ExpX, double ExpY)[] pointSamples =
        [
            ("[116.35, 39.91, 48.2]", 116.35, 39.91),
            ("[116.36, 39.92, 50.0, 12.5]", 116.36, 39.92),
            ("[116.37, 39.93, null]", 116.37, 39.93),
            ("[116.38, 39.94, null, null]", 116.38, 39.94),
            ("""{"x":116.39,"y":39.95,"z":62.1,"m":3.4}""", 116.39, 39.95),
            ("""{"X":116.40,"Y":39.96,"Z":null,"M":null}""", 116.40, 39.96),
            ("""{"lon":116.41,"lat":39.97,"z":100.0,"m":0.0}""", 116.41, 39.97),
        ];
        foreach (var (json, expX, expY) in pointSamples)
        {
            using var doc = JsonDocument.Parse(json);
            Assert(RoiResolver.TryReadPointXY(doc.RootElement, out double x, out double y) &&
                   Math.Abs(x - expX) < 1e-9 && Math.Abs(y - expY) < 1e-9,
                $"TryReadPointXY failed for {json}: got ({x}, {y})");
        }

        // 2. 6-element RFC-7946 3D extent [minX,minY,minZ,maxX,maxY,maxZ] & object extent with minZ/maxZ/minM/maxM
        using (var ext6Doc = JsonDocument.Parse("[116.30, 39.88, 1500.0, 116.40, 39.96, 2800.0]"))
        {
            Assert(RoiResolver.TryReadExtentElement(ext6Doc.RootElement, out var ext6) &&
                   Math.Abs(ext6.MinX - 116.30) < 1e-9 && Math.Abs(ext6.MinY - 39.88) < 1e-9 &&
                   Math.Abs(ext6.MaxX - 116.40) < 1e-9 && Math.Abs(ext6.MaxY - 39.96) < 1e-9,
                $"6-element 3D extent parse failed: {ext6}");
        }

        using (var extObjDoc = JsonDocument.Parse("""{"minX":116.31,"minY":39.89,"minZ":120.5,"maxX":116.41,"maxY":39.97,"maxZ":450.2,"minM":0.0,"maxM":99.0}"""))
        {
            Assert(RoiResolver.TryReadExtentElement(extObjDoc.RootElement, out var extObj) &&
                   Math.Abs(extObj.MinX - 116.31) < 1e-9 && Math.Abs(extObj.MinY - 39.89) < 1e-9 &&
                   Math.Abs(extObj.MaxX - 116.41) < 1e-9 && Math.Abs(extObj.MaxY - 39.97) < 1e-9,
                $"Object 3D/4D extent parse failed: {extObj}");
        }

        JsonElement strExtSchema = JsonSerializer.SerializeToElement(new
        {
            extent = "[116.32, 39.90, 900.0, 116.42, 39.98, 1200.0]",
        });
        Assert(RoiResolver.TryExtractExtent(strExtSchema, out var parsedStrExt6) &&
               Math.Abs(parsedStrExt6.MinX - 116.32) < 1e-9 && Math.Abs(parsedStrExt6.MaxX - 116.42) < 1e-9 &&
               Math.Abs(parsedStrExt6.MinY - 39.90) < 1e-9 && Math.Abs(parsedStrExt6.MaxY - 39.98) < 1e-9,
            $"Stringified 6-element extent parse failed: {parsedStrExt6}");

        // 3. All 9 Z/M geometry types (PointZ, PointM, PointZM, PolylineZ, PolylineZM, LineStringZ, PolygonZ, PolygonZM, MultiPolygonZM)
        //    covering BOTH parts-wrapped AND direct coordinates AND GeoJSON geometry.coordinates, with 3D/4D arrays, objects, and null Z/M.
        const string allZmFeaturesJson = """
        {
          "crs": "EPSG:4326",
          "features": [
            {
              "id": 1,
              "type": "PointZ",
              "parts": [
                { "coordinates": [ [116.310, 39.890, 42.5] ] }
              ]
            },
            {
              "id": 2,
              "type": "PointM",
              "coordinates": { "x": 116.312, "y": 39.892, "z": null, "m": 15.2 }
            },
            {
              "id": 3,
              "type": "Feature",
              "geometry": {
                "type": "PointZM",
                "coordinates": [116.314, 39.894, 55.0, null]
              }
            },
            {
              "id": 4,
              "type": "PolylineZ",
              "parts": [
                {
                  "isClosed": false,
                  "coordinates": [
                    [116.315, 39.895, 10.0],
                    [116.325, 39.900, 12.0]
                  ]
                }
              ]
            },
            {
              "id": 5,
              "type": "PolylineZM",
              "coordinates": [
                [116.320, 39.896, 11.0, 0.0],
                [116.330, 39.902, 13.5, 120.5]
              ]
            },
            {
              "id": 6,
              "type": "Feature",
              "geometry": {
                "type": "LineStringZ",
                "coordinates": [
                  [116.322, 39.898, 20.0],
                  [116.335, 39.908, 25.0]
                ]
              }
            },
            {
              "id": 7,
              "type": "PolygonZ",
              "parts": [
                {
                  "coordinates": [
                    { "x": 116.330, "y": 39.910, "z": 30.0, "m": null },
                    { "x": 116.345, "y": 39.910, "z": 31.0, "m": null },
                    { "x": 116.345, "y": 39.922, "z": 32.0, "m": null },
                    { "x": 116.330, "y": 39.922, "z": 30.5, "m": null }
                  ]
                }
              ]
            },
            {
              "id": 8,
              "type": "PolygonZM",
              "coordinates": [
                [
                  [116.350, 39.920, 40.0, 1.0],
                  [116.365, 39.920, 41.0, 2.0],
                  [116.365, 39.932, 42.0, 3.0],
                  [116.350, 39.932, 40.5, 4.0]
                ]
              ]
            },
            {
              "id": 9,
              "type": "Feature",
              "geometry": {
                "type": "MultiPolygonZM",
                "coordinates": [
                  [
                    [
                      [116.370, 39.930, 50.0, 10.0],
                      [116.380, 39.930, 51.0, 11.0],
                      [116.380, 39.940, 52.0, 12.0],
                      [116.370, 39.940, 50.5, 13.0]
                    ]
                  ],
                  [
                    [
                      [116.382, 39.942, 60.0, 20.0],
                      [116.390, 39.942, 61.0, 21.0],
                      [116.390, 39.950, 62.0, 22.0],
                      [116.382, 39.950, 60.5, 23.0]
                    ]
                  ]
                ]
              }
            }
          ]
        }
        """;

        using var allZmDoc = JsonDocument.Parse(allZmFeaturesJson);
        JsonElement allZmResp = allZmDoc.RootElement.Clone();

        var extractedRings = RoiResolver.ExtractRawFeatureRings(allZmResp, maxTotalVertices: 4000);
        // 3 points + 3 lines + 1 PolygonZ + 1 PolygonZM + 2 rings from MultiPolygonZM = 10 rings
        Assert(extractedRings.Count == 10, $"Expected 10 extracted Z/M rings, got {extractedRings.Count}.");
        int closedCount = extractedRings.Count(r => r.IsClosed);
        int openCount = extractedRings.Count(r => !r.IsClosed);
        Assert(closedCount == 4 && openCount == 6,
            $"Expected 4 closed (PolygonZ/PolygonZM/2xMultiPolygonZM) and 6 open (3 points + 3 lines) rings, got closed={closedCount}, open={openCount}.");

        Assert(RoiResolver.TryExtractFeaturesEnvelope(allZmResp, out var zmEnv, out int zmVertexCount) &&
               zmVertexCount == 25 &&
               Math.Abs(zmEnv.MinX - 116.310) < 1e-6 && Math.Abs(zmEnv.MinY - 39.890) < 1e-6 &&
               Math.Abs(zmEnv.MaxX - 116.390) < 1e-6 && Math.Abs(zmEnv.MaxY - 39.950) < 1e-6,
            $"TryExtractFeaturesEnvelope Z/M mismatch: env={zmEnv}, vertices={zmVertexCount}");

        // 4. Pipeline (a): WGS84 direct path end-to-end (selection overlay + 6-element 3D CurrentLayer extent)
        JsonElement wgsSchema3dResp = JsonSerializer.SerializeToElement(new
        {
            crs = "EPSG:4326",
            extent = Wgs3dExtent6,
        });
        var wgsCtx = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "zm_wgs84_layer",
                ["selection.ids"] = new long[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 },
            }),
            OnInvoke = (cmd, _) => cmd switch
            {
                "geometry.source" => allZmResp,
                "layer.schema" => wgsSchema3dResp,
                _ => throw new InvalidOperationException("Unexpected command in WGS84 pipeline: " + cmd),
            },
        };

        var (wgsRoi, wgsRings) = await RoiResolver.ResolveSelectionWithOverlayAsync(wgsCtx, bufferPercent: 0.0, minSpanMeters: 0.0, CancellationToken.None);
        Assert(wgsRoi.Success && wgsRings.Count == 10 &&
               Math.Abs(wgsRoi.Bbox.MinLon - 116.310) < 1e-6 && Math.Abs(wgsRoi.Bbox.MaxLon - 116.390) < 1e-6 &&
               Math.Abs(wgsRoi.Bbox.MinLat - 39.890) < 1e-6 && Math.Abs(wgsRoi.Bbox.MaxLat - 39.950) < 1e-6,
            $"WGS84 Z/M selection pipeline failed: success={wgsRoi.Success}, rings={wgsRings.Count}, bbox={wgsRoi.Bbox.FormatCompact()}, err={wgsRoi.ErrorMessage}");

        RoiResolutionResult wgsLayerRoi = await RoiResolver.ResolveFromHostAsync(wgsCtx, RoiMode.CurrentLayer, null, 0.0, CancellationToken.None);
        Assert(wgsLayerRoi.Success &&
               Math.Abs(wgsLayerRoi.Bbox.MinLon - 116.30) < 1e-6 && Math.Abs(wgsLayerRoi.Bbox.MaxLon - 116.40) < 1e-6 &&
               Math.Abs(wgsLayerRoi.Bbox.MinLat - 39.88) < 1e-6 && Math.Abs(wgsLayerRoi.Bbox.MaxLat - 39.96) < 1e-6,
            $"WGS84 6-element 3D CurrentLayer extent failed: {wgsLayerRoi.Bbox.FormatCompact()} ({wgsLayerRoi.ErrorMessage})");

        // 5. Pipeline (b): CGCS2000 Albers pure-C# inverse projection fallback (host geometry.transformBatch throws)
        const string cgcsAlbersWkt =
            "PROJCS[\"CGCS2000_Albers\",GEOGCS[\"CGCS2000\",DATUM[\"D_China_2000\",SPHEROID[\"CGCS2000\",6378137.0,298.257222101]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Albers\"],PARAMETER[\"Central_Meridian\",105.0],PARAMETER[\"Standard_Parallel_1\",25.0],PARAMETER[\"Standard_Parallel_2\",47.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

        static (double X, double Y) ToAlbers(double lon, double lat)
        {
            Assert(ProjectionFallback.TryForwardProjectPoint(cgcsAlbersWkt, lon, lat, out double x, out double y),
                $"Forward Albers projection failed for ({lon},{lat}).");
            return (x, y);
        }

        var ap0 = ToAlbers(109.400, 37.550);
        var ap1 = ToAlbers(109.430, 37.550);
        var ap2 = ToAlbers(109.430, 37.575);
        var ap3 = ToAlbers(109.400, 37.575);
        var al0 = ToAlbers(109.405, 37.555);
        var al1 = ToAlbers(109.425, 37.570);
        var apt = ToAlbers(109.415, 37.562);

        JsonElement albersZmResp = JsonSerializer.SerializeToElement(new
        {
            crs = cgcsAlbersWkt,
            features = new object[]
            {
                // parts-wrapped PolygonZM with [x, y, z, m]
                new
                {
                    id = 10,
                    type = "PolygonZM",
                    parts = new object[]
                    {
                        new
                        {
                            coordinates = new double[][]
                            {
                                [ap0.X, ap0.Y, 1050.0, 0.0],
                                [ap1.X, ap1.Y, 1060.0, 10.0],
                                [ap2.X, ap2.Y, 1070.0, 20.0],
                                [ap3.X, ap3.Y, 1055.0, 30.0],
                            },
                        },
                    },
                },
                // direct coordinates LineStringZ without parts wrapper
                new
                {
                    id = 11,
                    type = "LineStringZ",
                    coordinates = new double[][]
                    {
                        [al0.X, al0.Y, 1100.0],
                        [al1.X, al1.Y, 1120.0],
                    },
                },
                // GeoJSON nested geometry PointZM with object {x, y, z, m}
                new
                {
                    id = 12,
                    type = "Feature",
                    geometry = new
                    {
                        type = "PointZM",
                        coordinates = new { x = apt.X, y = apt.Y, z = 1088.5, m = 7.5 },
                    },
                },
            },
        });

        double albersMinX = Math.Min(Math.Min(ap0.X, ap1.X), Math.Min(ap2.X, ap3.X));
        double albersMaxX = Math.Max(Math.Max(ap0.X, ap1.X), Math.Max(ap2.X, ap3.X));
        double albersMinY = Math.Min(Math.Min(ap0.Y, ap1.Y), Math.Min(ap2.Y, ap3.Y));
        double albersMaxY = Math.Max(Math.Max(ap0.Y, ap1.Y), Math.Max(ap2.Y, ap3.Y));

        int albersTransformAttempts = 0;
        var albersCtx = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.name"] = "zm_albers_layer",
                ["selection.ids"] = new long[] { 10, 11, 12 },
            }),
            OnInvoke = (cmd, _) => cmd switch
            {
                "geometry.source" => albersZmResp,
                "layer.schema" => JsonSerializer.SerializeToElement(new
                {
                    crs = cgcsAlbersWkt,
                    extent = new[] { albersMinX, albersMinY, 950.0, albersMaxX, albersMaxY, 1450.0 },
                }),
                "geometry.transformBatch" => throw new InvalidOperationException($"Unsupported Albers (#{++albersTransformAttempts})"),
                _ => throw new InvalidOperationException("Unexpected command in Albers pipeline: " + cmd),
            },
        };

        var (albersRoi, albersRings) = await RoiResolver.ResolveSelectionWithOverlayAsync(albersCtx, bufferPercent: 0.0, minSpanMeters: 0.0, CancellationToken.None);
        Assert(albersRoi.Success && albersTransformAttempts > 0 && albersRings.Count == 3,
            $"Albers Z/M fallback pipeline failed: success={albersRoi.Success}, attempts={albersTransformAttempts}, rings={albersRings.Count}, err={albersRoi.ErrorMessage}");
        Assert(albersRings[0].IsClosed && albersRings[0].Points.Count == 4 &&
               !albersRings[1].IsClosed && albersRings[1].Points.Count == 2 &&
               !albersRings[2].IsClosed && albersRings[2].Points.Count == 1,
            "Albers Z/M overlay ring closed/open flags or point counts mismatch.");
        Assert(Math.Abs(albersRings[0].Points[0].Lon - 109.400) < 1e-5 && Math.Abs(albersRings[0].Points[0].Lat - 37.550) < 1e-5 &&
               Math.Abs(albersRings[2].Points[0].Lon - 109.415) < 1e-5 && Math.Abs(albersRings[2].Points[0].Lat - 37.562) < 1e-5,
            $"Albers Z/M inverse projection drift: poly0={albersRings[0].Points[0]}, pt={albersRings[2].Points[0]}");
        Assert(albersRoi.Bbox.MinLon <= 109.401 && albersRoi.Bbox.MaxLon >= 109.429 &&
               albersRoi.Bbox.MinLat <= 37.551 && albersRoi.Bbox.MaxLat >= 37.574,
            $"Albers Z/M ROI bbox mismatch: {albersRoi.Bbox.FormatCompact()}");

        RoiResolutionResult albersLayerRoi = await RoiResolver.ResolveFromHostAsync(albersCtx, RoiMode.CurrentLayer, null, 0.0, CancellationToken.None);
        Assert(albersLayerRoi.Success &&
               albersLayerRoi.Bbox.MinLon <= 109.401 && albersLayerRoi.Bbox.MaxLon >= 109.429 &&
               albersLayerRoi.Bbox.MinLat <= 37.551 && albersLayerRoi.Bbox.MaxLat >= 37.574,
            $"Albers 6-element 3D CurrentLayer extent fallback failed: {albersLayerRoi.Bbox.FormatCompact()} ({albersLayerRoi.ErrorMessage})");

        // 6. Pipeline (c): VectorOverlayRenderer produces valid closed/open overlay rings & cyan pixels for BOTH WGS84 and Albers outputs
        static int CountCyanPixels(byte[] pngBytes)
        {
            Assert(PurePngEncoder.HasPngSignature(pngBytes), "Rendered overlay PNG signature invalid.");
            DecodedRgbImage dec = WicImageDecoder.DecodeToRgb24(pngBytes);
            int cyan = 0;
            for (int i = 0; i < dec.Rgb24Pixels.Length; i += 3)
            {
                byte r = dec.Rgb24Pixels[i];
                byte g = dec.Rgb24Pixels[i + 1];
                byte b = dec.Rgb24Pixels[i + 2];
                if (r < 40 && g > 200 && b > 210)
                {
                    cyan++;
                }
            }

            return cyan;
        }

        const int canvasW = 160;
        const int canvasH = 160;
        byte[] grayRgb = new byte[canvasW * canvasH * 3];
        Array.Fill(grayRgb, (byte)110);
        byte[] baseCanvasPng = PurePngEncoder.EncodeRgb24(grayRgb, canvasW, canvasH);

        // 6a. Render WGS84 closed rings & open rings separately and together
        var wgsClosedOnly = wgsRings.Where(r => r.IsClosed).ToList();
        var wgsOpenOnly = wgsRings.Where(r => !r.IsClosed && r.Points.Count >= 2).ToList();
        int wgsClosedCyan = CountCyanPixels(VectorOverlayRenderer.RenderOverlayOnPng(
            baseCanvasPng, wgsRoi.Bbox.ExpandByPercent(10.0), isWebMercatorProjection: true, wgsClosedOnly, centerTargetBoxMeters: 0.0, drawCrosshair: false));
        int wgsOpenCyan = CountCyanPixels(VectorOverlayRenderer.RenderOverlayOnPng(
            baseCanvasPng, wgsRoi.Bbox.ExpandByPercent(10.0), isWebMercatorProjection: true, wgsOpenOnly, centerTargetBoxMeters: 0.0, drawCrosshair: false));
        Assert(wgsClosedCyan > 40 && wgsOpenCyan > 20,
            $"WGS84 Z/M vector overlay rendered too few cyan pixels: closed={wgsClosedCyan}, open={wgsOpenCyan}");

        // 6b. Render Albers-derived closed + open + point rings
        int albersClosedCyan = CountCyanPixels(VectorOverlayRenderer.RenderOverlayOnPng(
            baseCanvasPng, albersRoi.Bbox.ExpandByPercent(10.0), isWebMercatorProjection: true, [albersRings[0]], centerTargetBoxMeters: 0.0, drawCrosshair: false));
        int albersOpenCyan = CountCyanPixels(VectorOverlayRenderer.RenderOverlayOnPng(
            baseCanvasPng, albersRoi.Bbox.ExpandByPercent(10.0), isWebMercatorProjection: true, [albersRings[1]], centerTargetBoxMeters: 0.0, drawCrosshair: false));
        int albersAllCyan = CountCyanPixels(VectorOverlayRenderer.RenderOverlayOnPng(
            baseCanvasPng, albersRoi.Bbox.ExpandByPercent(10.0), isWebMercatorProjection: true, albersRings, centerTargetBoxMeters: 50.0, drawCrosshair: true));
        Assert(albersClosedCyan > 40 && albersOpenCyan > 20 && albersAllCyan >= albersClosedCyan,
            $"Albers Z/M vector overlay rendered too few cyan pixels: closed={albersClosedCyan}, open={albersOpenCyan}, all={albersAllCyan}");
    }

    private static async Task TestInvalidLayerSchemaResponsesNoFakeZeroCacheAsync()
    {
        // Direct predicate checks on invalid vs valid schema responses
        Assert(!RoiResolver.IsValidLayerSchemaResponse(JsonSerializer.SerializeToElement<object?>(null)), "null schema must be invalid.");
        Assert(!RoiResolver.IsValidLayerSchemaResponse(JsonSerializer.SerializeToElement(new { })), "empty object schema must be invalid.");
        Assert(!RoiResolver.IsValidLayerSchemaResponse(JsonSerializer.SerializeToElement(new { error = "not found" })), "error-only schema must be invalid.");
        Assert(!RoiResolver.IsValidLayerSchemaResponse(JsonSerializer.SerializeToElement(new { ok = false, row_count = 12 })), "ok=false schema must be invalid.");
        Assert(!RoiResolver.IsValidLayerSchemaResponse(JsonSerializer.SerializeToElement(new { error = "table missing", table_name = "K120" })), "schema with non-empty error must be invalid.");
        Assert(RoiResolver.IsValidLayerSchemaResponse(JsonSerializer.SerializeToElement(new { row_count = 42 })), "unnamed table with row_count must be valid.");
        Assert(RoiResolver.IsValidLayerSchemaResponse(JsonSerializer.SerializeToElement(new { row_count = 0 })), "unnamed 0-row table with row_count=0 must be valid.");
        Assert(RoiResolver.IsValidLayerSchemaResponse(JsonSerializer.SerializeToElement(new { error = (string?)null, table_name = "K120" })), "null error with table_name must be valid.");

        // 1. All 0..256 returning null / {} / {"error":"not found"} / {"ok":false} must NOT cache fake 0,
        // and subsequent recovery at tid=120 must probe again and hit 120!
        var invalidPayloads = new (string Label, JsonElement Payload)[]
        {
            ("null", JsonSerializer.SerializeToElement<object?>(null)),
            ("empty-obj", JsonSerializer.SerializeToElement(new { })),
            ("error-obj", JsonSerializer.SerializeToElement(new { error = "not found" })),
            ("ok-false", JsonSerializer.SerializeToElement(new { ok = false, error_message = "missing", row_count = 9 })),
        };

        foreach (var (label, invalidPayload) in invalidPayloads)
        {
            RoiResolver.ClearTableIdCache();
            string gdbPath = $@"C:\data\recover_{label}.gdb";
            bool recovered = false;
            int probeCalls = 0;

            var ctx = new MockPluginContext
            {
                Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["layer.path"] = gdbPath,
                    ["layer.name"] = "Parcel_120",
                    ["layer.count"] = 240,
                }),
                OnInvoke = (cmd, args) =>
                {
                    Assert(cmd == "layer.schema", $"Unexpected cmd: {cmd}");
                    probeCalls++;
                    int tid = args.GetProperty("layer").GetProperty("tableId").GetInt32();
                    if (recovered && tid == 120)
                    {
                        return JsonSerializer.SerializeToElement(new { table_name = "Parcel_120", display_name = "Parcel_120", row_count = 240 });
                    }

                    return invalidPayload;
                },
            };

            Dictionary<string, object?>? first = await RoiResolver.ResolveExplicitLayerRefAsync(ctx, CancellationToken.None);
            Assert(first is not null && (int)first["tableId"]! == 0 && probeCalls == 257,
                $"[{label}] All-invalid probe must scan 257 and return default 0, got tid={first?["tableId"]}, probes={probeCalls}");

            recovered = true;
            int beforeRecover = probeCalls;
            Dictionary<string, object?>? second = await RoiResolver.ResolveExplicitLayerRefAsync(ctx, CancellationToken.None);
            Assert(second is not null && (int)second["tableId"]! == 120 && (probeCalls - beforeRecover) == 121,
                $"[{label}] Recovery after invalid responses must NOT use cached 0; expected tid=120 in 121 probes, got tid={second?["tableId"]}, delta={probeCalls - beforeRecover}");

            int beforeCached = probeCalls;
            Dictionary<string, object?>? third = await RoiResolver.ResolveExplicitLayerRefAsync(ctx, CancellationToken.None);
            Assert(third is not null && (int)third["tableId"]! == 120 && probeCalls == beforeCached,
                $"[{label}] Post-recovery call must hit TableIdCache with 0 probes, got tid={third?["tableId"]}, delta={probeCalls - beforeCached}");
        }

        // 2. Mixed invalid responses (0..119 return {} or {"error":"not found"}) + unnamed valid table at tid=120 with only row_count=42
        RoiResolver.ClearTableIdCache();
        int unnamedProbes = 0;
        var unnamedCtx = new MockPluginContext
        {
            Snapshot = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["layer.path"] = @"C:\data\unnamed_rowcount.gdb",
                ["layer.count"] = 42,
            }),
            OnInvoke = (cmd, args) =>
            {
                Assert(cmd == "layer.schema", $"Unexpected cmd: {cmd}");
                unnamedProbes++;
                int tid = args.GetProperty("layer").GetProperty("tableId").GetInt32();
                return tid switch
                {
                    9 => JsonSerializer.SerializeToElement(new { row_count = 10 }),
                    120 => JsonSerializer.SerializeToElement(new { row_count = 42 }),
                    _ when tid % 2 == 0 => JsonSerializer.SerializeToElement(new { }),
                    _ => JsonSerializer.SerializeToElement(new { error = "not found" }),
                };
            },
        };
        Dictionary<string, object?>? unnamedRef = await RoiResolver.ResolveExplicitLayerRefAsync(unnamedCtx, CancellationToken.None);
        Assert(unnamedRef is not null && (int)unnamedRef["tableId"]! == 120 && unnamedProbes == 257,
            $"Unnamed valid table row_count match with invalid neighbors failed: expected tid=120 (257 probes), got tid={unnamedRef?["tableId"]} ({unnamedProbes})");
    }

    private static async Task TestCdseTileDetailedDiagnosticsClassificationAndRedactionAsync()
    {
        const string clientId = "sh-t6-diag-client";
        const string secret = "CdseSec+ret/With\"Quote\\And=Amp&Key987654321";
        string urlEscapedSecret = Uri.EscapeDataString(secret);
        string urlEscapedLowerSecret = urlEscapedSecret
            .Replace("%2B", "%2b", StringComparison.Ordinal)
            .Replace("%2F", "%2f", StringComparison.Ordinal)
            .Replace("%5C", "%5c", StringComparison.Ordinal)
            .Replace("%3D", "%3d", StringComparison.Ordinal);
        string jsonEscapedSecret = JsonEncodedText.Encode(secret).ToString();
        string mixedJsonEscapedSecret = secret
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("/", "\\/", StringComparison.Ordinal)
            .Replace("&", "\\u0026", StringComparison.Ordinal)
            .Replace("+", "\\u002b", StringComparison.Ordinal);
        string secretPrefix8 = secret[..8];
        const string freeFormSentinel = "SERVER_FREEFORM_ECHO_SENTINEL_ZZ99";
        const string firstToken = "eyJhbGciOiJSUzI1NiJ9.CDSE_TILE_FIRST_TOK_111111.sigA";
        const string secondToken = "eyJhbGciOiJSUzI1NiJ9.CDSE_TILE_SECOND_TOK_222222.sigB";
        const string thirdBearerToken = "eyJhbGciOiJSUzI1NiJ9.CDSE_TILE_THIRD_BEARER_333333.sigC";

        byte[] tileRgb = new byte[256 * 256 * 3];
        Array.Fill(tileRgb, (byte)96);
        byte[] validPng = PurePngEncoder.EncodeRgb24(tileRgb, 256, 256);

        void AssertDiagnosticRedacted(string? msg, string label)
        {
            Assert(!string.IsNullOrWhiteSpace(msg), $"[{label}] Expected non-empty diagnostic message.");
            Assert(msg!.Length <= 200, $"[{label}] Diagnostic message exceeded 200-char cap ({msg.Length}): {msg}");
            string[] forbidden =
            [
                secret,
                urlEscapedSecret,
                urlEscapedLowerSecret,
                jsonEscapedSecret,
                mixedJsonEscapedSecret,
                secretPrefix8,
                freeFormSentinel,
                firstToken,
                secondToken,
                thirdBearerToken,
                "CDSE_TILE_FIRST_TOK",
                "CDSE_TILE_SECOND_TOK",
                "CDSE_TILE_THIRD_BEARER",
                "Bearer eyJ",
                "%2b",
                "%2f",
                "\\u0026",
            ];
            foreach (string needle in forbidden)
            {
                Assert(!msg.Contains(needle, StringComparison.OrdinalIgnoreCase),
                    $"[{label}] Diagnostic message leaked sensitive or free-form needle '{needle}': {msg}");
            }
        }

        var creds = new CdseCredentials(clientId, secret);
        var startDate = new DateOnly(2025, 5, 1);
        var endDate = new DateOnly(2025, 10, 15);

        int tokenCalls = 0;
        int processCalls = 0;
        Func<int, CancellationToken, Task<HttpResponseMessage>> tokenResponder = (callNum, _) =>
        {
            string issued = callNum % 2 == 1 ? firstToken : secondToken;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"access_token\":\"{issued}\",\"expires_in\":300}}", Encoding.UTF8, "application/json"),
            });
        };
        Func<int, CancellationToken, Task<HttpResponseMessage>> processResponder = (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(validPng),
            });

        using var http = new HttpClient(new StubHttpMessageHandler((req, ct) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url == CopernicusCdseClient.TokenEndpoint)
            {
                int n = Interlocked.Increment(ref tokenCalls);
                return tokenResponder(n, ct);
            }

            if (url == CopernicusCdseClient.ProcessEndpoint)
            {
                int n = Interlocked.Increment(ref processCalls);
                return processResponder(n, ct);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        using var client = new CopernicusCdseClient(http);

        // 1. Out-of-range zoom Z8 / Z15 / invalid x -> FailureCategory.None & Bytes == null, zero HTTP calls
        foreach (var (z, x, y) in new[] { (8, 210, 97), (15, 1000, 1000), (10, -1, 388), (10, 1024, 388) })
        {
            StreamingTileFetchResult outRes = await client.FetchTileDetailedAsync(
                creds, z, x, y, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
            Assert(!outRes.IsSuccess && outRes.Bytes is null &&
                   outRes.FailureCategory == StreamingTileFailureCategory.None &&
                   outRes.DiagnosticMessage is null,
                $"Out-of-range ({z}/{x}/{y}) expected None/null, got {outRes.FailureCategory} / '{outRes.DiagnosticMessage}'");
            byte[]? compatOut = await client.FetchTileAsync(
                creds, z, x, y, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
            Assert(compatOut is null, "FetchTileAsync out-of-range must return null.");
        }
        Assert(tokenCalls == 0 && processCalls == 0, "Out-of-range tile checks must make 0 HTTP calls.");

        // 2. Unconfigured credentials -> AuthFailed, zero HTTP calls
        StreamingTileFetchResult unconfRes = await client.FetchTileDetailedAsync(
            CdseCredentials.Empty, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
        Assert(!unconfRes.IsSuccess && unconfRes.Bytes is null &&
               unconfRes.FailureCategory == StreamingTileFailureCategory.AuthFailed &&
               !string.IsNullOrWhiteSpace(unconfRes.DiagnosticMessage),
            $"Unconfigured creds expected AuthFailed, got {unconfRes.FailureCategory}");
        Assert(await client.FetchTileAsync(
                   CdseCredentials.Empty, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None) is null,
            "FetchTileAsync unconfigured must return null.");
        Assert(tokenCalls == 0 && processCalls == 0, "Unconfigured tile check must make 0 HTTP calls.");

        // 3. Process 401 -> refresh once -> still 401 -> AuthFailed (exact 2 token calls + 2 process calls) + full redaction
        client.InvalidateTokenCache();
        tokenCalls = 0;
        processCalls = 0;
        processResponder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                $"401 unauthorized plain={secret} url={urlEscapedSecret} json={jsonEscapedSecret} t1={firstToken} t2={secondToken} hdr=Bearer {thirdBearerToken}",
                Encoding.UTF8,
                "text/plain"),
        });

        StreamingTileFetchResult auth401 = await client.FetchTileDetailedAsync(
            creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
        Assert(!auth401.IsSuccess && auth401.Bytes is null && auth401.FailureCategory == StreamingTileFailureCategory.AuthFailed,
            $"401-after-refresh expected AuthFailed, got {auth401.FailureCategory}");
        Assert(tokenCalls == 2 && processCalls == 2,
            $"401-after-refresh must perform exactly 2 token calls and 2 process calls, got token={tokenCalls}, process={processCalls}");
        AssertDiagnosticRedacted(auth401.DiagnosticMessage, "Process-401-after-refresh");

        // 4. Process 403 -> AuthFailed
        processResponder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(
                $"{{\"error\":{{\"code\":403,\"message\":\"Forbidden secret={secret} url={urlEscapedSecret} Bearer {secondToken}\"}}}}",
                Encoding.UTF8,
                "application/json"),
        });
        StreamingTileFetchResult auth403 = await client.FetchTileDetailedAsync(
            creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
        Assert(!auth403.IsSuccess && auth403.FailureCategory == StreamingTileFailureCategory.AuthFailed,
            $"Process 403 expected AuthFailed, got {auth403.FailureCategory}");
        AssertDiagnosticRedacted(auth403.DiagnosticMessage, "Process-403");

        // 5. OAuth 400 / 401 / invalid JSON / missing access_token / non-object JSON roots (null/[]/number/string/bool) -> AuthFailed
        foreach (var (oauthLabel, oauthCode, oauthBody) in new (string, HttpStatusCode, string)[]
        {
            ("OAuth-400", HttpStatusCode.BadRequest, $"{{\"error\":\"invalid_client\",\"error_description\":\"{freeFormSentinel} {mixedJsonEscapedSecret} url={urlEscapedLowerSecret}\"}}"),
            ("OAuth-401", HttpStatusCode.Unauthorized, $"{freeFormSentinel} oauth unauthorized {secret} Bearer {thirdBearerToken}"),
            ("OAuth-InvalidJson", HttpStatusCode.OK, "{invalid-json-" + secret),
            ("OAuth-MissingToken", HttpStatusCode.OK, "{\"expires_in\":300}"),
            ("OAuth-JsonNull", HttpStatusCode.OK, "null"),
            ("OAuth-JsonArray", HttpStatusCode.OK, "[]"),
            ("OAuth-JsonNumber", HttpStatusCode.OK, "12345"),
            ("OAuth-JsonString", HttpStatusCode.OK, "\"unexpected-string-token\""),
            ("OAuth-JsonBool", HttpStatusCode.OK, "true"),
        })
        {
            client.InvalidateTokenCache();
            int procBefore = processCalls;
            tokenResponder = (_, _) => Task.FromResult(new HttpResponseMessage(oauthCode)
            {
                Content = new StringContent(oauthBody, Encoding.UTF8, "application/json"),
            });

            StreamingTileFetchResult oauthFail = await client.FetchTileDetailedAsync(
                creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
            Assert(!oauthFail.IsSuccess && oauthFail.FailureCategory == StreamingTileFailureCategory.AuthFailed,
                $"[{oauthLabel}] Expected AuthFailed, got {oauthFail.FailureCategory}");
            Assert(processCalls == procBefore, $"[{oauthLabel}] Process endpoint must not be called when OAuth fails.");
            AssertDiagnosticRedacted(oauthFail.DiagnosticMessage, oauthLabel);
        }

        // Restore valid OAuth token responder
        tokenResponder = (callNum, _) =>
        {
            string issued = callNum % 2 == 1 ? firstToken : secondToken;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"access_token\":\"{issued}\",\"expires_in\":300}}", Encoding.UTF8, "application/json"),
            });
        };

        // 6. 429 -> RateLimited (Process 429 & OAuth 429)
        processResponder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent($"rate limit 429 {secret} Bearer {firstToken}", Encoding.UTF8, "text/plain"),
        });
        StreamingTileFetchResult rateRes = await client.FetchTileDetailedAsync(
            creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
        Assert(!rateRes.IsSuccess && rateRes.FailureCategory == StreamingTileFailureCategory.RateLimited,
            $"Process 429 expected RateLimited, got {rateRes.FailureCategory}");
        AssertDiagnosticRedacted(rateRes.DiagnosticMessage, "Process-429");

        // 7. 500 & 503 -> ServerError
        foreach (HttpStatusCode srvStatus in new[] { HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable })
        {
            processResponder = (_, _) => Task.FromResult(new HttpResponseMessage(srvStatus)
            {
                Content = new StringContent($"upstream {(int)srvStatus} {urlEscapedSecret} Bearer {secondToken}", Encoding.UTF8, "text/plain"),
            });
            StreamingTileFetchResult srvRes = await client.FetchTileDetailedAsync(
                creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
            Assert(!srvRes.IsSuccess && srvRes.FailureCategory == StreamingTileFailureCategory.ServerError,
                $"Process {(int)srvStatus} expected ServerError, got {srvRes.FailureCategory}");
            AssertDiagnosticRedacted(srvRes.DiagnosticMessage, $"Process-{(int)srvStatus}");
        }

        // 8. HttpClient timeout (non-caller TaskCanceledException) & network HttpRequestException -> TimeoutOrNetwork
        processResponder = (_, _) => throw new TaskCanceledException($"HttpClient.Timeout of 45s elapsed ({secret})");
        StreamingTileFetchResult timeoutRes = await client.FetchTileDetailedAsync(
            creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
        Assert(!timeoutRes.IsSuccess && timeoutRes.FailureCategory == StreamingTileFailureCategory.TimeoutOrNetwork,
            $"Non-caller TaskCanceledException expected TimeoutOrNetwork, got {timeoutRes.FailureCategory}");
        AssertDiagnosticRedacted(timeoutRes.DiagnosticMessage, "HttpClient-Timeout");

        processResponder = (_, _) => throw new HttpRequestException($"Socket reset {secret} Bearer {thirdBearerToken}");
        StreamingTileFetchResult netRes = await client.FetchTileDetailedAsync(
            creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
        Assert(!netRes.IsSuccess && netRes.FailureCategory == StreamingTileFailureCategory.TimeoutOrNetwork,
            $"Network HttpRequestException expected TimeoutOrNetwork, got {netRes.FailureCategory}");
        AssertDiagnosticRedacted(netRes.DiagnosticMessage, "Network-HttpRequestException");

        // 9. Caller CancellationToken canceled -> MUST rethrow OperationCanceledException (not swallowed as failure)
        using (var preCanceledCts = new CancellationTokenSource())
        {
            preCanceledCts.Cancel();
            bool preThrew = false;
            try
            {
                _ = await client.FetchTileDetailedAsync(
                    creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, preCanceledCts.Token);
            }
            catch (OperationCanceledException)
            {
                preThrew = true;
            }
            Assert(preThrew, "Pre-canceled caller token must rethrow OperationCanceledException.");
        }

        using (var inFlightCallerCts = new CancellationTokenSource())
        {
            processResponder = (_, ct) =>
            {
                inFlightCallerCts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            };

            bool midFlightThrew = false;
            try
            {
                _ = await client.FetchTileDetailedAsync(
                    creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, inFlightCallerCts.Token);
            }
            catch (OperationCanceledException)
            {
                midFlightThrew = true;
            }
            Assert(midFlightThrew, "Mid-flight caller cancellation must rethrow OperationCanceledException.");
        }

        // 10. HTTP 200 non-PNG & short bytes -> InvalidResponse
        foreach (var (badLabel, badBytes) in new (string, byte[])[]
        {
            ("200-NonPngHtml", Encoding.UTF8.GetBytes("<html><body>unexpected html proxy page</body></html>")),
            ("200-ShortBytes", [0x89, 0x50, 0x4E]),
        })
        {
            processResponder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(badBytes),
            });
            StreamingTileFetchResult bad200 = await client.FetchTileDetailedAsync(
                creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
            Assert(!bad200.IsSuccess && bad200.Bytes is null &&
                   bad200.FailureCategory == StreamingTileFailureCategory.InvalidResponse,
                $"[{badLabel}] Expected InvalidResponse, got {bad200.FailureCategory}");
            AssertDiagnosticRedacted(bad200.DiagnosticMessage, badLabel);
            Assert(await client.FetchTileAsync(
                       creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None) is null,
                $"[{badLabel}] FetchTileAsync must return null on invalid PNG.");
        }

        // 11. Cross-boundary & equivalent-encoding redaction sweep (including lowercase %2b%2f, mixed JSON \/+\u0026, and 158-char padding)
        string directSanitizedLowerUrl = CopernicusCdseClient.SanitizeSensitiveText($"echo={urlEscapedLowerSecret}", secret);
        Assert(!directSanitizedLowerUrl.Contains(secretPrefix8, StringComparison.OrdinalIgnoreCase) &&
               !directSanitizedLowerUrl.Contains("%2b", StringComparison.OrdinalIgnoreCase) &&
               directSanitizedLowerUrl.Contains("[REDACTED]", StringComparison.Ordinal),
            $"SanitizeSensitiveText failed to redact lowercase URL-encoded secret: {directSanitizedLowerUrl}");

        string directSanitizedMixedJson = CopernicusCdseClient.SanitizeSensitiveText($"msg={mixedJsonEscapedSecret}", secret);
        Assert(!directSanitizedMixedJson.Contains(secretPrefix8, StringComparison.OrdinalIgnoreCase) &&
               !directSanitizedMixedJson.Contains("\\u0026", StringComparison.OrdinalIgnoreCase) &&
               directSanitizedMixedJson.Contains("[REDACTED]", StringComparison.Ordinal),
            $"SanitizeSensitiveText failed to redact mixed JSON-escaped secret: {directSanitizedMixedJson}");

        string pad158LowerUrlSnippet = CopernicusCdseClient.FormatErrorSnippet(new string('p', 158) + urlEscapedLowerSecret, 200, secret);
        Assert(!pad158LowerUrlSnippet.Contains(secretPrefix8, StringComparison.OrdinalIgnoreCase) &&
               pad158LowerUrlSnippet.Contains("[REDACTED]", StringComparison.Ordinal),
            $"FormatErrorSnippet(158-pad lowercase URL) leaked prefix: {pad158LowerUrlSnippet}");

        string pad158MixedJsonSnippet = CopernicusCdseClient.FormatErrorSnippet(new string('p', 158) + mixedJsonEscapedSecret, 200, secret);
        Assert(!pad158MixedJsonSnippet.Contains(secretPrefix8, StringComparison.OrdinalIgnoreCase) &&
               pad158MixedJsonSnippet.Contains("[REDACTED]", StringComparison.Ordinal),
            $"FormatErrorSnippet(158-pad mixed JSON) leaked prefix: {pad158MixedJsonSnippet}");

        foreach (int pad in new[] { 90, 120, 145, 158, 165, 180, 195, 215 })
        {
            string padding = new('x', pad);
            string[] leakPayloads =
            [
                $"{{\"error\":\"invalid_request\",\"error_description\":\"{padding}{freeFormSentinel} {mixedJsonEscapedSecret} url={urlEscapedLowerSecret} t1={firstToken} t2={secondToken} Bearer {thirdBearerToken}\"}}",
                $"{padding}{freeFormSentinel} plain={secret} url={urlEscapedLowerSecret} mix={mixedJsonEscapedSecret} t1={firstToken} t2={secondToken} Bearer {thirdBearerToken}",
                "{\"error\":\"" + padding + "\",\"client_secret\":\"" + mixedJsonEscapedSecret,
            ];

            for (int pIdx = 0; pIdx < leakPayloads.Length; pIdx++)
            {
                string payloadBody = leakPayloads[pIdx];
                processResponder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(payloadBody, Encoding.UTF8, "text/plain"),
                });
                StreamingTileFetchResult procSweep = await client.FetchTileDetailedAsync(
                    creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
                AssertDiagnosticRedacted(procSweep.DiagnosticMessage, $"Sweep-Proc-pad{pad}-p{pIdx}");

                client.InvalidateTokenCache();
                tokenResponder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent(payloadBody, Encoding.UTF8, "text/plain"),
                });
                StreamingTileFetchResult oauthSweep = await client.FetchTileDetailedAsync(
                    creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
                AssertDiagnosticRedacted(oauthSweep.DiagnosticMessage, $"Sweep-OAuth-pad{pad}-p{pIdx}");

                // Restore valid OAuth token responder for next iteration
                tokenResponder = (callNum, _) =>
                {
                    string issued = callNum % 2 == 1 ? firstToken : secondToken;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"access_token\":\"{issued}\",\"expires_in\":300}}", Encoding.UTF8, "application/json"),
                    });
                };
            }
        }

        // 12. Backward compatibility of FetchTileAsync + ImageryService.ResolveStreamingTileSourceAsync dual fetchers
        processResponder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(validPng),
        });
        StreamingTileFetchResult okDetailed = await client.FetchTileDetailedAsync(
            creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
        Assert(okDetailed.IsSuccess && okDetailed.FailureCategory == StreamingTileFailureCategory.None &&
               okDetailed.Bytes is not null && PurePngEncoder.HasPngSignature(okDetailed.Bytes),
            "FetchTileDetailedAsync valid PNG should succeed.");

        byte[]? okCompat = await client.FetchTileAsync(
            creds, 10, 842, 388, startDate, endDate, 20.0, RenderPreset.TrueColor, CancellationToken.None);
        Assert(okCompat is not null && PurePngEncoder.HasPngSignature(okCompat),
            "FetchTileAsync backward compatibility must return valid PNG bytes on success.");

        using var service = new ImageryService(http);
        service.SetCdseCredentials(creds);
        ImageryScene virtualScene = CopernicusCdseClient.CreateVirtualScene(startDate, endDate, 20.0);
        StreamingTileSource? stream = await service.ResolveStreamingTileSourceAsync(
            virtualScene, PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None);
        Assert(stream is { IsValid: true } &&
               stream.CustomTileFetcher is not null &&
               stream.CustomTileResultFetcher is not null,
            "Configured CDSE ResolveStreamingTileSourceAsync must populate both CustomTileFetcher and CustomTileResultFetcher.");
        StreamingTileFetchResult streamOk = await stream!.CustomTileResultFetcher!(10, 842, 388, CancellationToken.None);
        Assert(streamOk.IsSuccess && PurePngEncoder.HasPngSignature(streamOk.Bytes!),
            "CustomTileResultFetcher from ImageryService must return valid PNG.");
    }

    private static async Task TestOverlayStreamingDiagnosticThresholdThrottleRecoveryAndIsolationAsync()
    {
        static async Task WaitUntilAsync(Func<bool> predicate, string timeoutMessage, int timeoutMs = 2500)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (predicate())
                {
                    return;
                }

                await Task.Delay(10);
            }

            Assert(predicate(), timeoutMessage);
        }

        byte[] tileRgb = new byte[256 * 256 * 3];
        Array.Fill(tileRgb, (byte)128);
        byte[] validPng = PurePngEncoder.EncodeRgb24(tileRgb, 256, 256);

        DateTimeOffset clock = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        using var service = new ImageryService(new HttpClient());
        var mapCtx = new MockMapPluginContext();
        using var overlay = new MainMapBasemapOverlay(
            mapCtx,
            service,
            static a => a(),
            utcNowProvider: () => clock,
            failedTileCooldown: TimeSpan.FromSeconds(7),
            consecutiveFailureThreshold: 3,
            diagnosticThrottleWindow: TimeSpan.FromSeconds(10));
        overlay.SetEnabled(true);

        object notifLock = new();
        var events = new List<StreamingDiagnosticNotification>();
        overlay.StreamingDiagnosticChanged += n =>
        {
            lock (notifLock)
            {
                events.Add(n);
            }
        };

        int EventCount()
        {
            lock (notifLock)
            {
                return events.Count;
            }
        }

        StreamingDiagnosticNotification GetEvent(int index)
        {
            lock (notifLock)
            {
                return events[index];
            }
        }

        const string streamAKey = "cdse:20250501:20251015:20.0:TrueColor:v1";
        var lateOldTileStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateOldTileGate = new TaskCompletionSource<StreamingTileFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var streamA = new StreamingTileSource(
            StreamKey: streamAKey,
            MinZoom: 9,
            MaxZoom: 14,
            UrlTemplate: null,
            CustomTileResultFetcher: async (_, x, _, _) =>
            {
                return x switch
                {
                    840 or 841 or 842 or 843 =>
                        StreamingTileFetchResult.Failure(StreamingTileFailureCategory.TimeoutOrNetwork, "连接超时或网络异常，将自动冷却后重试"),
                    844 or 845 =>
                        StreamingTileFetchResult.Failure(StreamingTileFailureCategory.AuthFailed, "鉴权失败（HTTP 401），请检查或重新保存 CDSE 密钥"),
                    846 =>
                        StreamingTileFetchResult.Success([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF, 0xAA]), // corrupt PNG -> decode failure
                    847 =>
                        StreamingTileFetchResult.Success(validPng),
                    899 =>
                        await WaitOnOldStreamGateAsync(),
                    _ =>
                        StreamingTileFetchResult.Failure(StreamingTileFailureCategory.ServerError, "服务临时不可用（HTTP 503），将自动冷却后重试"),
                };

                async Task<StreamingTileFetchResult> WaitOnOldStreamGateAsync()
                {
                    lateOldTileStarted.TrySetResult(true);
                    return await lateOldTileGate.Task;
                }
            });

        overlay.SetStreamingTileSource(streamA);

        // 1. < threshold (2 failures with threshold=3) -> 0 diagnostic notifications
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 840, 388, streamA);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 1, "1st failure did not record.");
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 841, 388, streamA);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 2, "2nd failure did not record.");
        await Task.Delay(25);
        Assert(EventCount() == 0 && !overlay.HasActiveStreamDiagnostic,
            $"< threshold (2 failures) must emit 0 notifications, got count={EventCount()}, active={overlay.HasActiveStreamDiagnostic}.");

        // 2. == threshold (3rd failure) -> 1 Failure notification with ConsecutiveFailures == 3
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 842, 388, streamA);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 3 && EventCount() == 1, "3rd failure did not emit diagnostic.");
        StreamingDiagnosticNotification e0 = GetEvent(0);
        Assert(e0.StreamKey == streamAKey &&
               e0.Kind == StreamingDiagnosticKind.Failure &&
               !e0.IsRecovered &&
               e0.FailureCategory == StreamingTileFailureCategory.TimeoutOrNetwork &&
               e0.ConsecutiveFailures == 3 &&
               overlay.HasActiveStreamDiagnostic,
            $"3rd failure diagnostic mismatch: {e0}");

        // 3. 4th same-category failure within throttle window (+4s < 10s) -> throttled (no duplicate)
        clock = clock.AddSeconds(4);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 843, 388, streamA);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 4, "4th failure did not increment count.");
        await Task.Delay(25);
        Assert(EventCount() == 1, $"4th same-category failure within 10s throttle must not emit duplicate, got {EventCount()}.");

        // 4. Category escalation within throttle window (TimeoutOrNetwork -> AuthFailed at +5s) -> emits immediately
        clock = clock.AddSeconds(1);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 844, 388, streamA);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 5 && EventCount() == 2, "Category escalation did not emit immediately.");
        StreamingDiagnosticNotification e1 = GetEvent(1);
        Assert(e1.Kind == StreamingDiagnosticKind.Failure &&
               e1.FailureCategory == StreamingTileFailureCategory.AuthFailed &&
               e1.ConsecutiveFailures == 5,
            $"Escalated diagnostic mismatch: {e1}");

        // 5. Same-category failure after throttle window (+11s >= 10s) -> emits again
        clock = clock.AddSeconds(11);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 845, 388, streamA);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 6 && EventCount() == 3, "Post-throttle failure did not re-emit.");
        StreamingDiagnosticNotification e2 = GetEvent(2);
        Assert(e2.Kind == StreamingDiagnosticKind.Failure &&
               e2.FailureCategory == StreamingTileFailureCategory.AuthFailed &&
               e2.ConsecutiveFailures == 6,
            $"Post-throttle diagnostic mismatch: {e2}");

        // 6. Corrupt PNG decode failure on CustomTileResultFetcher -> classified as InvalidResponse
        clock = clock.AddSeconds(1);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 846, 388, streamA);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 7 && EventCount() == 4, "Corrupt PNG decode failure did not emit InvalidResponse.");
        StreamingDiagnosticNotification e3 = GetEvent(3);
        Assert(e3.Kind == StreamingDiagnosticKind.Failure &&
               e3.FailureCategory == StreamingTileFailureCategory.InvalidResponse &&
               e3.ConsecutiveFailures == 7 &&
               !overlay.HasCachedTilePixels(streamAKey, 10, 846, 388),
            $"Corrupt PNG decode diagnostic mismatch: {e3}");

        // 7. Valid tile success for same StreamKey -> resets count to 0 and emits 1 Recovered notification
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 847, 388, streamA);
        await WaitUntilAsync(
            () => overlay.HasCachedTilePixels(streamAKey, 10, 847, 388) &&
                  overlay.ConsecutiveStreamFailureCount == 0 &&
                  !overlay.HasActiveStreamDiagnostic &&
                  EventCount() == 5,
            "Valid tile success did not recover diagnostic state.");
        StreamingDiagnosticNotification e4 = GetEvent(4);
        Assert(e4.StreamKey == streamAKey &&
               e4.Kind == StreamingDiagnosticKind.Recovered &&
               e4.IsRecovered &&
               e4.ConsecutiveFailures == 0,
            $"Recovered notification mismatch: {e4}");

        // 8. Late failure from old StreamKey after switching to new StreamKey -> ignored (neither increments new stream count, emits, nor pollutes cooldown cache)
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 899, 388, streamA);
        await lateOldTileStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        const string streamBKey = "cdse:20250501:20251015:20.0:SWIR:v1";
        var streamB = new StreamingTileSource(
            StreamKey: streamBKey,
            MinZoom: 9,
            MaxZoom: 14,
            UrlTemplate: null,
            CustomTileResultFetcher: (_, _, _, _) =>
                Task.FromResult(StreamingTileFetchResult.Failure(StreamingTileFailureCategory.RateLimited, "请求触发限流（HTTP 429），将自动冷却后重试")));
        overlay.SetStreamingTileSource(streamB);
        int eventsAfterSwitchToB = EventCount();

        lateOldTileGate.TrySetResult(
            StreamingTileFetchResult.Failure(StreamingTileFailureCategory.AuthFailed, "late old stream failure"));
        await Task.Delay(50);
        Assert(overlay.CurrentStreamKey == streamBKey &&
               overlay.ConsecutiveStreamFailureCount == 0 &&
               overlay.FailedTileCooldownCount == 0 &&
               !overlay.HasActiveStreamDiagnostic &&
               EventCount() == eventsAfterSwitchToB,
            $"Late failure from old StreamKey must not pollute new stream or cooldown cache: count={overlay.ConsecutiveStreamFailureCount}, cooldown={overlay.FailedTileCooldownCount}, events={EventCount()} vs {eventsAfterSwitchToB}");

        // 8b. Regression (Codex R1 #2): A -> B -> A same-key re-entry must isolate old generation failures
        int abaStartedCount = 0;
        var abaAllStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var abaReleaseGate = new TaskCompletionSource<StreamingTileFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int clearHangStartedCount = 0;
        var clearHangAllStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clearHangReleaseGate = new TaskCompletionSource<StreamingTileFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldSuccessStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldSuccessReleaseGate = new TaskCompletionSource<StreamingTileFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var streamGenTest = new StreamingTileSource(
            StreamKey: streamAKey,
            MinZoom: 9,
            MaxZoom: 14,
            UrlTemplate: null,
            CustomTileResultFetcher: async (_, x, _, _) =>
            {
                if (x is 901 or 902 or 903)
                {
                    if (Interlocked.Increment(ref abaStartedCount) == 3)
                    {
                        abaAllStarted.TrySetResult(true);
                    }

                    return await abaReleaseGate.Task;
                }

                if (x is 911 or 912 or 913)
                {
                    if (Interlocked.Increment(ref clearHangStartedCount) == 3)
                    {
                        clearHangAllStarted.TrySetResult(true);
                    }

                    return await clearHangReleaseGate.Task;
                }

                if (x == 920)
                {
                    oldSuccessStarted.TrySetResult(true);
                    return await oldSuccessReleaseGate.Task;
                }

                return StreamingTileFetchResult.Failure(StreamingTileFailureCategory.ServerError, "服务临时不可用（HTTP 503），将自动冷却后重试");
            });

        overlay.SetStreamingTileSource(streamGenTest);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 901, 388, streamGenTest);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 902, 388, streamGenTest);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 903, 388, streamGenTest);
        await abaAllStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Switch A -> B -> A (same StreamKey, new generation)
        overlay.SetStreamingTileSource(streamB);
        overlay.SetStreamingTileSource(streamGenTest);
        int eventsAfterAba = EventCount();

        abaReleaseGate.TrySetResult(
            StreamingTileFetchResult.Failure(StreamingTileFailureCategory.AuthFailed, "stale A->B->A failure"));
        await Task.Delay(60);
        Assert(overlay.CurrentStreamKey == streamAKey &&
               overlay.ConsecutiveStreamFailureCount == 0 &&
               overlay.FailedTileCooldownCount == 0 &&
               !overlay.HasActiveStreamDiagnostic &&
               EventCount() == eventsAfterAba,
            $"A->B->A re-entry must ignore stale gen failures: count={overlay.ConsecutiveStreamFailureCount}, cooldown={overlay.FailedTileCooldownCount}, events={EventCount()} vs {eventsAfterAba}");

        // 8c. Regression (Codex R1 #2): ClearFailedTiles() while requests are in flight must discard stale completions
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 911, 388, streamGenTest);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 912, 388, streamGenTest);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 913, 388, streamGenTest);
        await clearHangAllStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        overlay.ClearFailedTiles();
        int eventsAfterInFlightClear = EventCount();

        clearHangReleaseGate.TrySetResult(
            StreamingTileFetchResult.Failure(StreamingTileFailureCategory.RateLimited, "stale post-ClearFailedTiles failure"));
        await Task.Delay(60);
        Assert(overlay.ConsecutiveStreamFailureCount == 0 &&
               overlay.FailedTileCooldownCount == 0 &&
               !overlay.HasActiveStreamDiagnostic &&
               EventCount() == eventsAfterInFlightClear,
            $"In-flight requests released after ClearFailedTiles() must be discarded: count={overlay.ConsecutiveStreamFailureCount}, cooldown={overlay.FailedTileCooldownCount}");

        // 8d. Regression (Codex R1 #2): Old-generation success interleaved with new-generation failures must not reset failure count or cache stale tile
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 920, 388, streamGenTest);
        await oldSuccessStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        overlay.ClearFailedTiles(); // advances stream generation
        int eventsBeforeInterleave = EventCount();

        overlay.ScheduleTileFetchForTest(streamAKey, 10, 921, 388, streamGenTest);
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 922, 388, streamGenTest);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 2, "New generation 2 failures did not record.");

        // Release old-generation success between 2nd and 3rd new-generation failures
        oldSuccessReleaseGate.TrySetResult(StreamingTileFetchResult.Success(validPng));
        await Task.Delay(50);
        Assert(!overlay.HasCachedTilePixels(streamAKey, 10, 920, 388) &&
               overlay.ConsecutiveStreamFailureCount == 2 &&
               EventCount() == eventsBeforeInterleave,
            $"Old-generation success must not pollute cache or reset new-generation failure count (count={overlay.ConsecutiveStreamFailureCount}, cached={overlay.HasCachedTilePixels(streamAKey, 10, 920, 388)}).");

        // 3rd new-generation failure must still hit threshold=3 and emit Failure
        overlay.ScheduleTileFetchForTest(streamAKey, 10, 923, 388, streamGenTest);
        await WaitUntilAsync(() => overlay.ConsecutiveStreamFailureCount == 3 && EventCount() == eventsBeforeInterleave + 1,
            "3rd new-generation failure did not emit diagnostic after old-generation success.");
        StreamingDiagnosticNotification interleaveFailEvt = GetEvent(eventsBeforeInterleave);
        Assert(interleaveFailEvt is { StreamKey: streamAKey, Kind: StreamingDiagnosticKind.Failure, ConsecutiveFailures: 3 } &&
               interleaveFailEvt.StreamGeneration > 0 &&
               interleaveFailEvt.Sequence > 0 &&
               overlay.IsDiagnosticStillCurrent(interleaveFailEvt) &&
               overlay.TryGetActiveStreamingDiagnostic() == interleaveFailEvt,
            $"Expected current Failure notification with generation/sequence metadata, got {interleaveFailEvt}");

        // 8e. Regression (Codex R2 #1 & #2): Same-tile race under ClearFailedTiles() and A->B->A (structured + legacy) must preserve cached=False / cooldown=3 / failures=3, and invalidate stale notification sequence
        foreach (bool useAba in new[] { false, true })
        {
            var sameTileStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sameTileGate = new TaskCompletionSource<StreamingTileFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            int sameTileCalls = 0;
            var raceStream = new StreamingTileSource(
                StreamKey: streamAKey,
                MinZoom: 9,
                MaxZoom: 14,
                UrlTemplate: null,
                CustomTileResultFetcher: async (_, x, _, _) =>
                {
                    if (x == 930 && Interlocked.Increment(ref sameTileCalls) == 1)
                    {
                        sameTileStart.TrySetResult(true);
                        return await sameTileGate.Task;
                    }

                    return StreamingTileFetchResult.Failure(StreamingTileFailureCategory.RateLimited, "请求触发限流（HTTP 429），将自动冷却后重试");
                });

            overlay.SetStreamingTileSource(raceStream);
            overlay.ScheduleTileFetchForTest(streamAKey, 10, 930, 388, raceStream);
            await sameTileStart.Task.WaitAsync(TimeSpan.FromSeconds(2));

            if (useAba)
            {
                overlay.SetStreamingTileSource(streamB);
                overlay.SetStreamingTileSource(raceStream);
            }
            else
            {
                overlay.ClearFailedTiles();
            }

            // New generation fails on the exact same tile (930) plus two neighbors (931, 932)
            overlay.ScheduleTileFetchForTest(streamAKey, 10, 930, 388, raceStream);
            overlay.ScheduleTileFetchForTest(streamAKey, 10, 931, 388, raceStream);
            overlay.ScheduleTileFetchForTest(streamAKey, 10, 932, 388, raceStream);
            await WaitUntilAsync(
                () => overlay.FailedTileCooldownCount == 3 &&
                      overlay.ConsecutiveStreamFailureCount == 3 &&
                      overlay.HasActiveStreamDiagnostic,
                $"[{useAba}] New generation 3 failures did not settle.");

            StreamingDiagnosticNotification? activeBeforeRelease = overlay.TryGetActiveStreamingDiagnostic();
            Assert(activeBeforeRelease is not null && overlay.IsDiagnosticStillCurrent(activeBeforeRelease),
                $"[{useAba}] Expected active diagnostic before releasing stale success.");

            // Release stale old-generation success on tile 930 -> MUST NOT write cache or remove tile 930 from _failedTiles!
            sameTileGate.TrySetResult(StreamingTileFetchResult.Success(validPng));
            await Task.Delay(60);
            Assert(!overlay.HasCachedTilePixels(streamAKey, 10, 930, 388) &&
                   overlay.FailedTileCooldownCount == 3 &&
                   overlay.ConsecutiveStreamFailureCount == 3 &&
                   overlay.HasActiveStreamDiagnostic &&
                   overlay.IsDiagnosticStillCurrent(activeBeforeRelease!),
                $"[{useAba}] Stale success corrupted new generation: cached={overlay.HasCachedTilePixels(streamAKey, 10, 930, 388)}, cooldown={overlay.FailedTileCooldownCount}, failures={overlay.ConsecutiveStreamFailureCount}");

            // After ClearFailedTiles(), previously captured Failure notification MUST no longer be current
            overlay.ClearFailedTiles();
            Assert(!overlay.IsDiagnosticStillCurrent(activeBeforeRelease!) &&
                   overlay.TryGetActiveStreamingDiagnostic() is null,
                $"[{useAba}] ClearFailedTiles() must invalidate IsDiagnosticStillCurrent and TryGetActiveStreamingDiagnostic.");
        }

        // Legacy CustomTileFetcher branch atomic commit isolation under ClearFailedTiles()
        var legacyStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var legacyGate = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int legacyCalls = 0;
        const string legacyRaceKey = "eox:2025:r3-legacy-race";
        var legacyRaceStream = new StreamingTileSource(
            StreamKey: legacyRaceKey,
            MinZoom: 1,
            MaxZoom: 14,
            UrlTemplate: null,
            CustomTileFetcher: async (_, x, _, _) =>
            {
                if (x == 935 && Interlocked.Increment(ref legacyCalls) == 1)
                {
                    legacyStart.TrySetResult(true);
                    return await legacyGate.Task;
                }

                return null;
            });
        overlay.SetStreamingTileSource(legacyRaceStream);
        overlay.ScheduleTileFetchForTest(legacyRaceKey, 10, 935, 388, legacyRaceStream);
        await legacyStart.Task.WaitAsync(TimeSpan.FromSeconds(2));
        overlay.ClearFailedTiles();
        overlay.ScheduleTileFetchForTest(legacyRaceKey, 10, 935, 388, legacyRaceStream);
        overlay.ScheduleTileFetchForTest(legacyRaceKey, 10, 936, 388, legacyRaceStream);
        overlay.ScheduleTileFetchForTest(legacyRaceKey, 10, 937, 388, legacyRaceStream);
        await WaitUntilAsync(() => overlay.FailedTileCooldownCount == 3, "Legacy new generation 3 failures did not settle.");
        legacyGate.TrySetResult(validPng);
        await Task.Delay(60);
        Assert(!overlay.HasCachedTilePixels(legacyRaceKey, 10, 935, 388) &&
               overlay.FailedTileCooldownCount == 3,
            $"Legacy stale success corrupted cache/cooldown: cached={overlay.HasCachedTilePixels(legacyRaceKey, 10, 935, 388)}, cooldown={overlay.FailedTileCooldownCount}");

        overlay.SetStreamingTileSource(streamB);
        eventsAfterSwitchToB = EventCount();

        // 9a. ClearFailedTiles() immediately resets count and emits Cleared when active
        overlay.ScheduleTileFetchForTest(streamBKey, 10, 850, 388, streamB);
        overlay.ScheduleTileFetchForTest(streamBKey, 10, 851, 388, streamB);
        overlay.ScheduleTileFetchForTest(streamBKey, 10, 852, 388, streamB);
        await WaitUntilAsync(() => overlay.HasActiveStreamDiagnostic && EventCount() == eventsAfterSwitchToB + 1,
            "streamB 3 failures did not activate diagnostic.");

        overlay.ClearFailedTiles();
        Assert(overlay.ConsecutiveStreamFailureCount == 0 &&
               !overlay.HasActiveStreamDiagnostic &&
               EventCount() == eventsAfterSwitchToB + 2 &&
               GetEvent(eventsAfterSwitchToB + 1) is { StreamKey: streamBKey, Kind: StreamingDiagnosticKind.Cleared, IsRecovered: true },
            "ClearFailedTiles must reset count and emit Cleared.");

        // 9b. SetStreamingTileSource switch / null immediately resets count and emits Cleared when active
        overlay.ScheduleTileFetchForTest(streamBKey, 10, 850, 388, streamB);
        overlay.ScheduleTileFetchForTest(streamBKey, 10, 851, 388, streamB);
        overlay.ScheduleTileFetchForTest(streamBKey, 10, 852, 388, streamB);
        int expectedAfterSecondBFail = eventsAfterSwitchToB + 3;
        await WaitUntilAsync(() => overlay.HasActiveStreamDiagnostic && EventCount() == expectedAfterSecondBFail,
            "streamB second failure burst did not activate diagnostic.");

        overlay.SetStreamingTileSource(null);
        Assert(overlay.ConsecutiveStreamFailureCount == 0 &&
               !overlay.HasActiveStreamDiagnostic &&
               EventCount() == expectedAfterSecondBFail + 1 &&
               GetEvent(expectedAfterSecondBFail) is { StreamKey: streamBKey, Kind: StreamingDiagnosticKind.Cleared },
            "SetStreamingTileSource(null) must reset count and emit Cleared.");

        // 9c. SetEnabled(false) immediately resets count and emits Cleared when active
        var postDisposeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var postDisposeGate = new TaskCompletionSource<StreamingTileFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string streamCKey = "cdse:20250501:20251015:20.0:NDVI:v1";
        var streamC = new StreamingTileSource(
            StreamKey: streamCKey,
            MinZoom: 9,
            MaxZoom: 14,
            UrlTemplate: null,
            CustomTileResultFetcher: async (_, x, _, _) =>
            {
                if (x == 898)
                {
                    postDisposeStarted.TrySetResult(true);
                    return await postDisposeGate.Task;
                }

                return StreamingTileFetchResult.Failure(StreamingTileFailureCategory.ServerError, "服务临时不可用（HTTP 503），将自动冷却后重试");
            });

        overlay.SetStreamingTileSource(streamC);
        overlay.ScheduleTileFetchForTest(streamCKey, 10, 860, 388, streamC);
        overlay.ScheduleTileFetchForTest(streamCKey, 10, 861, 388, streamC);
        overlay.ScheduleTileFetchForTest(streamCKey, 10, 862, 388, streamC);
        int expectedAfterCFail1 = expectedAfterSecondBFail + 2;
        await WaitUntilAsync(() => overlay.HasActiveStreamDiagnostic && EventCount() == expectedAfterCFail1,
            "streamC failure burst did not activate diagnostic.");

        overlay.SetEnabled(false);
        Assert(overlay.ConsecutiveStreamFailureCount == 0 &&
               !overlay.HasActiveStreamDiagnostic &&
               EventCount() == expectedAfterCFail1 + 1 &&
               GetEvent(expectedAfterCFail1) is { StreamKey: streamCKey, Kind: StreamingDiagnosticKind.Cleared },
            "SetEnabled(false) must reset count and emit Cleared.");

        // 10. Dispose() -> clears state and emits ZERO notifications during or after Dispose() (even if late fetches finish)
        overlay.SetEnabled(true);
        overlay.SetStreamingTileSource(streamC);
        overlay.ScheduleTileFetchForTest(streamCKey, 10, 870, 388, streamC);
        overlay.ScheduleTileFetchForTest(streamCKey, 10, 871, 388, streamC);
        overlay.ScheduleTileFetchForTest(streamCKey, 10, 872, 388, streamC);
        int expectedBeforeDispose = expectedAfterCFail1 + 2;
        await WaitUntilAsync(() => overlay.HasActiveStreamDiagnostic && EventCount() == expectedBeforeDispose,
            "streamC pre-dispose failure burst did not activate diagnostic.");

        overlay.ScheduleTileFetchForTest(streamCKey, 10, 898, 388, streamC);
        await postDisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        int countBeforeDispose = EventCount();
        overlay.Dispose();
        overlay.Dispose(); // idempotent

        postDisposeGate.TrySetResult(
            StreamingTileFetchResult.Failure(StreamingTileFailureCategory.AuthFailed, "late failure after dispose"));
        await Task.Delay(40);
        Assert(EventCount() == countBeforeDispose,
            $"Dispose() must emit ZERO notifications during or after Dispose (before={countBeforeDispose}, after={EventCount()}).");
    }

    private static void TestPanelStatusBarStreamingDiagnosticLinkageAndNonClobber(string outDir)
    {
        const string secret = "PANEL+CDSE/SUPER&SECRET_778899";
        string urlEscapedLowerSecret = Uri.EscapeDataString(secret)
            .Replace("%2B", "%2b", StringComparison.Ordinal)
            .Replace("%2F", "%2f", StringComparison.Ordinal)
            .Replace("%26", "%26", StringComparison.Ordinal);
        string mixedJsonSecret = secret
            .Replace("/", "\\/", StringComparison.Ordinal)
            .Replace("&", "\\u0026", StringComparison.Ordinal);
        const string panelFreeFormSentinel = "PANEL_FREEFORM_ECHO_SHOULD_NEVER_SHOW";
        const string token = "eyJhbGciOiJSUzI1NiJ9.PANEL_MOCK_JWT_556677.sig";
        byte[] tileRgb = new byte[256 * 256 * 3];
        Array.Fill(tileRgb, (byte)120);
        byte[] validPng = PurePngEncoder.EncodeRgb24(tileRgb, 256, 256);

        // failMode: 1 = 401 fail, 2 = 429 fail echoing lowercase URL + mixed JSON secret, 3 = timeout, 0 = 200 valid PNG
        int failMode = 1;
        TaskCompletionSource<bool>? lateProcessGate = null;
        ManualResetEventSlim? lateProcessStarted = null;
        int lateProcessStartedCount = 0;
        int lateProcessExpectedStarts = 1;
        using var mockHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url == CopernicusCdseClient.TokenEndpoint)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"access_token\":\"{token}\",\"expires_in\":600}}", Encoding.UTF8, "application/json"),
                };
            }

            if (url == CopernicusCdseClient.ProcessEndpoint)
            {
                TaskCompletionSource<bool>? gate = Volatile.Read(ref lateProcessGate);
                if (gate is not null)
                {
                    if (Interlocked.Increment(ref lateProcessStartedCount) >= Volatile.Read(ref lateProcessExpectedStarts))
                    {
                        lateProcessStarted?.Set();
                    }

                    await gate.Task.WaitAsync(ct).ConfigureAwait(false);
                }

                int mode = Volatile.Read(ref failMode);
                if (mode == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent($"{panelFreeFormSentinel} secret={secret} url={urlEscapedLowerSecret} mix={mixedJsonSecret} Bearer {token}", Encoding.UTF8, "text/plain"),
                    };
                }

                if (mode == 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent($"{panelFreeFormSentinel} rate_limit url={urlEscapedLowerSecret} mix={mixedJsonSecret} Bearer {token}", Encoding.UTF8, "text/plain"),
                    };
                }

                if (mode == 3)
                {
                    throw new TaskCanceledException($"{panelFreeFormSentinel} simulated HttpClient timeout {urlEscapedLowerSecret}");
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(validPng),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        string panelDataDir = Path.Combine(outDir, "t6_panel_cdse_diag_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(panelDataDir);
        string credFile = CdseCredentialStore.GetPrivateFilePath(panelDataDir);
        CdseCredentialStore.SavePrivateFile(credFile, new CdseCredentials("sh-panel-client", secret));

        SynchronizationContext? prevSyncCtx = SynchronizationContext.Current;
        using var uiQueue = new BlockingCollection<(SendOrPostCallback Callback, object? State)>();
        var pumpSyncCtx = new InlinePumpSynchronizationContext(uiQueue);
        SynchronizationContext.SetSynchronizationContext(pumpSyncCtx);

        void DrainPendingUiWork()
        {
            while (uiQueue.TryTake(out var item))
            {
                item.Callback(item.State);
            }
        }

        void PumpUntil(Func<bool> predicate, string timeoutMessage, int timeoutMs = 3000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                DrainPendingUiWork();
                if (predicate())
                {
                    DrainPendingUiWork();
                    return;
                }

                if (uiQueue.TryTake(out var work, TimeSpan.FromMilliseconds(10)))
                {
                    work.Callback(work.State);
                }
            }

            DrainPendingUiWork();
            Assert(predicate(), timeoutMessage);
        }

        try
        {
            using var service = new ImageryService(mockHttp);
            var mapCtx = new MockMapPluginContext
            {
                Paths = new PluginPaths(panelDataDir, panelDataDir, panelDataDir),
            };
            using var panel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);
            panel.SelectSourceForTest(ImagerySource.CopernicusCdse);

            ImageryScene cdseScene = CopernicusCdseClient.CreateVirtualScene(new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0);
            StreamingTileSource? cdseStream = service.ResolveStreamingTileSourceAsync(
                cdseScene, PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert(cdseStream is { IsValid: true } && cdseStream.CustomTileResultFetcher is not null,
                "Expected valid CDSE StreamingTileSource with CustomTileResultFetcher.");

            panel.SetStreamingSourceForTest(cdseStream);
            MainMapBasemapOverlay overlay = panel.MainMapOverlayForTest;

            void TriggerThreeFailuresAndWaitForWarning(int baseX, string label)
            {
                Volatile.Write(ref failMode, 1);
                overlay.ClearFailedTiles();
                DrainPendingUiWork();
                overlay.ScheduleTileFetchForTest(cdseStream!.StreamKey, 10, baseX, 388, cdseStream);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, baseX + 1, 388, cdseStream);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, baseX + 2, 388, cdseStream);
                PumpUntil(
                    () => overlay.HasActiveStreamDiagnostic &&
                          panel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻：", StringComparison.Ordinal),
                    $"[{label}] Expected CDSE status bar warning after 3 failures, got: '{panel.StatusTextForTest}'");
            }

            // 1. Trigger 3 CDSE tile failures (401 + 429 echoing lowercase %2b%2f & mixed \/+\u0026) -> sanitized fixed warning, ZERO server free-form text
            TriggerThreeFailuresAndWaitForWarning(840, "Initial-3-Failures");
            Assert(!panel.StatusTextForTest.Contains(secret, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains(urlEscapedLowerSecret, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains(mixedJsonSecret, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains(panelFreeFormSentinel, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains("PANEL_MOCK_JWT", StringComparison.OrdinalIgnoreCase),
                $"Status bar leaked secret, encoded secret, token, or server free-form text: {panel.StatusTextForTest}");

            // 1b. Regression (Codex R1 #1): 3 consecutive 429 responses echoing lowercase %2b%2f + mixed JSON escapes through full Service->Overlay->Panel chain
            Volatile.Write(ref failMode, 2);
            overlay.ClearFailedTiles();
            DrainPendingUiWork();
            overlay.ScheduleTileFetchForTest(cdseStream!.StreamKey, 10, 845, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 846, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 847, 388, cdseStream);
            PumpUntil(
                () => overlay.HasActiveStreamDiagnostic &&
                      panel.StatusTextForTest.Contains("429", StringComparison.Ordinal),
                $"Expected fixed 429 CDSE warning, got: '{panel.StatusTextForTest}'");
            Assert(!panel.StatusTextForTest.Contains(secret, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains(urlEscapedLowerSecret, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains(mixedJsonSecret, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains(panelFreeFormSentinel, StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains("%2b", StringComparison.OrdinalIgnoreCase) &&
                   !panel.StatusTextForTest.Contains("\\u0026", StringComparison.OrdinalIgnoreCase),
                $"429 status bar leaked encoded secret or free-form text: {panel.StatusTextForTest}");

            // 2. Trigger 1 succeeding tile -> StatusTextForTest updates to recovery text ("已恢复")
            Volatile.Write(ref failMode, 0);
            overlay.ScheduleTileFetchForTest(cdseStream!.StreamKey, 10, 843, 388, cdseStream);
            PumpUntil(
                () => overlay.HasCachedTilePixels(cdseStream.StreamKey, 10, 843, 388) &&
                      !overlay.HasActiveStreamDiagnostic &&
                      panel.StatusTextForTest.Contains("已恢复", StringComparison.Ordinal),
                $"Expected recovery status text after valid tile, got: '{panel.StatusTextForTest}'");

            // 3a. Non-clobber on recovery: 3 failures -> user triggers newer status (invalid custom date search) -> succeeding tile MUST NOT overwrite newer status
            TriggerThreeFailuresAndWaitForWarning(850, "Second-3-Failures");
            panel.SelectTemporalPresetForTest(TemporalRangePreset.CustomRange);
            panel.SetCustomDatesForTest(new DateTime(2025, 10, 1), new DateTime(2025, 5, 1));
            _ = panel.ExecuteSearchAndSyncForTestAsync(PublicTestBbox, isAutoFollow: false, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            string userDateErrStatus = panel.StatusTextForTest;
            Assert(userDateErrStatus.Contains("不能晚于", StringComparison.Ordinal),
                $"Expected newer user date-validation status, got: '{userDateErrStatus}'");

            Volatile.Write(ref failMode, 0);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 853, 388, cdseStream);
            PumpUntil(
                () => overlay.HasCachedTilePixels(cdseStream.StreamKey, 10, 853, 388) && !overlay.HasActiveStreamDiagnostic,
                "Tile recovery after user status did not complete.");
            DrainPendingUiWork();
            Assert(panel.StatusTextForTest == userDateErrStatus,
                $"Recovery notification clobbered newer user status: expected '{userDateErrStatus}', got '{panel.StatusTextForTest}'");

            // 3b. Non-clobber on toggle:
            panel.SelectTemporalPresetForTest(TemporalRangePreset.Last1Year);
            panel.SetStreamingSourceForTest(cdseStream);
            TriggerThreeFailuresAndWaitForWarning(860, "Third-3-Failures");
            panel.SetMainMapProjectionCheckedForTest(false);
            DrainPendingUiWork();
            Assert(panel.StatusTextForTest.Contains("已关闭主图底图投射", StringComparison.Ordinal),
                $"Unchecking main-map projection must preserve toggle status message, got: '{panel.StatusTextForTest}'");
            panel.SetMainMapProjectionCheckedForTest(true);
            panel.SetStreamingSourceForTest(cdseStream);

            // 3c. Regression (Codex R1 #3): Late failures after invalid custom-date search MUST NOT overwrite date validation error
            var searchGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var started3Evt = new ManualResetEventSlim(false))
            {
                Volatile.Write(ref failMode, 1);
                overlay.ClearFailedTiles();
                DrainPendingUiWork();
                Volatile.Write(ref lateProcessStartedCount, 0);
                Volatile.Write(ref lateProcessExpectedStarts, 3);
                lateProcessStarted = started3Evt;
                Volatile.Write(ref lateProcessGate, searchGate);

                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 864, 388, cdseStream);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 865, 388, cdseStream);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 866, 388, cdseStream);
                Assert(started3Evt.Wait(TimeSpan.FromSeconds(2)), "3 hung CDSE tile fetches did not start.");

                panel.SelectTemporalPresetForTest(TemporalRangePreset.CustomRange);
                panel.SetCustomDatesForTest(new DateTime(2025, 10, 1), new DateTime(2025, 5, 1));
                Task invalidDateSearchTask = panel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
                PumpUntil(() => invalidDateSearchTask.IsCompleted, "Invalid-date search did not finish.");
                invalidDateSearchTask.GetAwaiter().GetResult();
                string invalidDateStatus = panel.StatusTextForTest;
                Assert(invalidDateStatus.Contains("不能晚于", StringComparison.Ordinal),
                    $"Expected invalid custom date error status, got: '{invalidDateStatus}'");

                Volatile.Write(ref lateProcessGate, null);
                lateProcessStarted = null;
                searchGate.TrySetResult(true);
                Thread.Sleep(60);
                DrainPendingUiWork();
                Assert(panel.StatusTextForTest == invalidDateStatus &&
                       !panel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻", StringComparison.Ordinal),
                    $"Late CDSE failures overwrote invalid custom date error: expected '{invalidDateStatus}', got '{panel.StatusTextForTest}'");
            }

            // 3d. Regression (Codex R1 #3): Hung CDSE failures released WHILE panel is actively searching/rendering MUST NOT overwrite "正在查询影像…" / in-flight status, and new stream re-arms alerts on completion
            panel.SelectTemporalPresetForTest(TemporalRangePreset.Last1Year);
            var hungFailRelease = new TaskCompletionSource<StreamingTileFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            int hungFailStarted = 0;
            var hungFailAllStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hungFailStream = new StreamingTileSource(
                StreamKey: "cdse:20250501:20251015:20.0:TrueColor:v-busy-check",
                MinZoom: 9,
                MaxZoom: 14,
                UrlTemplate: null,
                CustomTileResultFetcher: async (_, _, _, _) =>
                {
                    if (Interlocked.Increment(ref hungFailStarted) == 3)
                    {
                        hungFailAllStarted.TrySetResult(true);
                    }

                    return await hungFailRelease.Task;
                });
            panel.SetStreamingSourceForTest(hungFailStream);
            overlay.ScheduleTileFetchForTest(hungFailStream.StreamKey, 10, 881, 388, hungFailStream);
            overlay.ScheduleTileFetchForTest(hungFailStream.StreamKey, 10, 882, 388, hungFailStream);
            overlay.ScheduleTileFetchForTest(hungFailStream.StreamKey, 10, 883, 388, hungFailStream);
            hungFailAllStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

            var holdPreviewGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var previewHeldEvt = new ManualResetEventSlim(false))
            {
                Volatile.Write(ref lateProcessStartedCount, 0);
                Volatile.Write(ref lateProcessExpectedStarts, 1);
                lateProcessStarted = previewHeldEvt;
                Volatile.Write(ref failMode, 0);
                Volatile.Write(ref lateProcessGate, holdPreviewGate);

                Task heldSearchTask = panel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
                PumpUntil(() => previewHeldEvt.IsSet, "Held preview render did not reach ProcessEndpoint.");
                string statusWhileSearching = panel.StatusTextForTest;
                Assert(statusWhileSearching.Contains("正在查询影像", StringComparison.Ordinal) ||
                       statusWhileSearching.Contains("已选定", StringComparison.Ordinal),
                    $"Expected in-flight search status while preview held, got: '{statusWhileSearching}'");

                // Release the 3 hung CDSE tile failures while search/render is still in progress -> MUST NOT overwrite status!
                hungFailRelease.TrySetResult(
                    StreamingTileFetchResult.Failure(StreamingTileFailureCategory.AuthFailed, "鉴权失败（HTTP 401），请检查或重新保存 CDSE 密钥"));
                Thread.Sleep(60);
                DrainPendingUiWork();
                Assert(panel.StatusTextForTest == statusWhileSearching &&
                       !panel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻", StringComparison.Ordinal),
                    $"Hung CDSE failures overwrote in-flight search status: expected '{statusWhileSearching}', got '{panel.StatusTextForTest}'");

                Volatile.Write(ref lateProcessGate, null);
                lateProcessStarted = null;
                holdPreviewGate.TrySetResult(true);
                PumpUntil(() => heldSearchTask.IsCompleted, "Held search+render did not complete after releasing gate.");
                heldSearchTask.GetAwaiter().GetResult();
                Assert(panel.StatusTextForTest.Contains("加载完成", StringComparison.Ordinal),
                    $"Expected completed render status after releasing preview gate, got: '{panel.StatusTextForTest}'");
            }

            // Verify new active stream from completed search+render IS re-armed for future warnings
            panel.SetStreamingSourceForTest(cdseStream);

            // 4. Trigger 3 failures -> ClearFailedTiles() clears the diagnostic warning when no newer status replaced it
            TriggerThreeFailuresAndWaitForWarning(870, "Fourth-3-Failures");
            overlay.ClearFailedTiles();
            DrainPendingUiWork();
            Assert(string.IsNullOrEmpty(panel.StatusTextForTest),
                $"ClearFailedTiles() should clear active diagnostic warning when not replaced, got: '{panel.StatusTextForTest}'");

            // 5. Regression (Verifier #1): Source switch to Sentinel-2 clears _mainMapOverlay AND late/subsequent CDSE failures never clobber Sentinel-2 status
            TriggerThreeFailuresAndWaitForWarning(875, "Pre-S2-Switch-Failures");
            var gateTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var startedEvt = new ManualResetEventSlim(false))
            {
                lateProcessStarted = startedEvt;
                Volatile.Write(ref lateProcessGate, gateTcs);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 879, 388, cdseStream);
                Assert(startedEvt.Wait(TimeSpan.FromSeconds(2)), "In-flight CDSE tile before Sentinel-2 switch did not start.");

                panel.SelectSourceForTest(ImagerySource.Sentinel2L2A);
                DrainPendingUiWork();
                string s2SwitchStatus = panel.StatusTextForTest;
                Assert(panel.MainMapStreamKeyForTest is null &&
                       !panel.HasMainMapRenderableContent &&
                       s2SwitchStatus.Contains("Sentinel-2 L2A", StringComparison.Ordinal),
                    $"Switching source to Sentinel-2 must clear _mainMapOverlay stream and show Sentinel-2 status, got stream='{panel.MainMapStreamKeyForTest}', status='{s2SwitchStatus}'");

                Volatile.Write(ref lateProcessGate, null);
                lateProcessStarted = null;
                gateTcs.TrySetResult(true);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 885, 388, cdseStream);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 886, 388, cdseStream);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 887, 388, cdseStream);
                Thread.Sleep(40);
                DrainPendingUiWork();
                Assert(panel.StatusTextForTest == s2SwitchStatus &&
                       !panel.StatusTextForTest.StartsWith("⚠ CDSE", StringComparison.Ordinal),
                    $"Late CDSE failure after switching to Sentinel-2 clobbered status: '{panel.StatusTextForTest}'");
            }

            // 6. Regression (Verifier #2 + Codex R1 #3): Temporal preset / year / custom-date switches dismiss warning AND disarm stale category escalations until a new stream takes effect
            panel.SelectSourceForTest(ImagerySource.CopernicusCdse);
            panel.SetStreamingSourceForTest(cdseStream);
            Volatile.Write(ref failMode, 3); // timeout failures first
            overlay.ClearFailedTiles();
            DrainPendingUiWork();
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 890, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 891, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 892, 388, cdseStream);
            PumpUntil(
                () => overlay.HasActiveStreamDiagnostic &&
                      panel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻：", StringComparison.Ordinal),
                $"Expected timeout warning before preset switch, got: '{panel.StatusTextForTest}'");

            panel.SelectTemporalPresetForTest(TemporalRangePreset.YearGrowingSeason);
            DrainPendingUiWork();
            Assert(string.IsNullOrEmpty(panel.StatusTextForTest),
                $"Switching temporal preset to YearGrowingSeason must dismiss active CDSE warning, got: '{panel.StatusTextForTest}'");

            // Category escalation (Timeout -> AuthFailed) on the old stream after preset switch MUST NOT re-show warning!
            Volatile.Write(ref failMode, 1);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 893, 388, cdseStream);
            Thread.Sleep(50);
            DrainPendingUiWork();
            Assert(string.IsNullOrEmpty(panel.StatusTextForTest),
                $"Stale category escalation after temporal preset switch must NOT re-show warning, got: '{panel.StatusTextForTest}'");

            // Once a new stream takes effect, alerts work again; switching year dismisses & disarms
            panel.SetStreamingSourceForTest(cdseStream);
            TriggerThreeFailuresAndWaitForWarning(895, "Year-Switch-Dismiss");
            panel.SelectYearForTest(2024);
            DrainPendingUiWork();
            Assert(string.IsNullOrEmpty(panel.StatusTextForTest),
                $"Switching year dropdown to 2024 must dismiss active CDSE warning, got: '{panel.StatusTextForTest}'");

            panel.SelectTemporalPresetForTest(TemporalRangePreset.CustomRange);
            panel.SetStreamingSourceForTest(cdseStream);
            TriggerThreeFailuresAndWaitForWarning(900, "Custom-Date-Dismiss");
            panel.SetCustomDatesForTest(new DateTime(2025, 6, 1), new DateTime(2025, 7, 1));
            DrainPendingUiWork();
            Assert(string.IsNullOrEmpty(panel.StatusTextForTest),
                $"Changing custom dates must dismiss active CDSE warning, got: '{panel.StatusTextForTest}'");

            // 7. ClearCdseCredentialsForTest() clears private file, overlay stream/cooldown/diagnostic, and updates status cleanly
            panel.SetStreamingSourceForTest(cdseStream);
            TriggerThreeFailuresAndWaitForWarning(905, "Pre-Clear-Creds");
            panel.ClearCdseCredentialsForTest();
            DrainPendingUiWork();
            Assert(!File.Exists(credFile) &&
                   panel.MainMapStreamKeyForTest is null &&
                   !overlay.HasActiveStreamDiagnostic &&
                   overlay.FailedTileCooldownCount == 0 &&
                   panel.StatusTextForTest.Contains("已清除", StringComparison.Ordinal),
                $"ClearCdseCredentialsForTest did not clean state: stream='{panel.MainMapStreamKeyForTest}', status='{panel.StatusTextForTest}'");

            // Restore private credentials for remaining checks
            CdseCredentialStore.SavePrivateFile(credFile, new CdseCredentials("sh-panel-client", secret));
            panel.SelectSourceForTest(ImagerySource.CopernicusCloudless);
            panel.SelectSourceForTest(ImagerySource.CopernicusCdse);
            cdseStream = service.ResolveStreamingTileSourceAsync(
                cdseScene, PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert(cdseStream is { IsValid: true }, "Re-resolved CDSE stream after restoring credentials should be valid.");
            panel.SetStreamingSourceForTest(cdseStream);

            // 7b. Regression (Codex R2 #2): Queued 429 notification followed by ClearFailedTiles() BEFORE draining UI queue MUST NOT re-light stale warning; out-of-order Failure->Recovered->Failure2 keeps Failure2
            panel.SelectSourceForTest(ImagerySource.CopernicusCdse);
            panel.SetStreamingSourceForTest(cdseStream);
            Volatile.Write(ref failMode, 2); // 429
            overlay.ClearFailedTiles();
            DrainPendingUiWork();
            string statusBeforeQueued429 = panel.StatusTextForTest;
            Assert(!statusBeforeQueued429.StartsWith("⚠ CDSE", StringComparison.Ordinal),
                $"Expected non-warning status before queued-429 clear test, got: '{statusBeforeQueued429}'");

            overlay.ScheduleTileFetchForTest(cdseStream!.StreamKey, 10, 931, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 932, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 933, 388, cdseStream);
            // Wait for background thread to activate diagnostic and enqueue the 429 UI callback WITHOUT draining uiQueue
            var swWaitQueued = Stopwatch.StartNew();
            while (swWaitQueued.ElapsedMilliseconds < 2500 && !overlay.HasActiveStreamDiagnostic)
            {
                Thread.Sleep(10);
            }
            Assert(overlay.HasActiveStreamDiagnostic, "Queued 429 diagnostic did not activate.");
            Thread.Sleep(25); // allow RunOnUi enqueue

            // UI thread calls ClearFailedTiles() BEFORE running queued UI jobs!
            overlay.ClearFailedTiles();
            DrainPendingUiWork();
            Assert(panel.StatusTextForTest == statusBeforeQueued429 &&
                   !panel.StatusTextForTest.Contains("429", StringComparison.Ordinal),
                $"Queued 429 re-lit warning after ClearFailedTiles(): '{panel.StatusTextForTest}'");

            // Out-of-order queue check: Failure1 (429) shown -> Recovered enqueued -> new Failure2 (401) enqueued -> drain must display 401 (never "已恢复")
            Volatile.Write(ref failMode, 2);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 934, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 935, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 936, 388, cdseStream);
            PumpUntil(() => panel.StatusTextForTest.Contains("429", StringComparison.Ordinal),
                $"Expected 429 warning before out-of-order test, got: '{panel.StatusTextForTest}'");

            // Now trigger 1 recovery followed immediately by 3x 401 failures WITHOUT draining uiQueue in between
            Volatile.Write(ref failMode, 0);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 937, 388, cdseStream);
            var swWaitRec = Stopwatch.StartNew();
            while (swWaitRec.ElapsedMilliseconds < 2500 && overlay.HasActiveStreamDiagnostic)
            {
                Thread.Sleep(10);
            }
            Assert(!overlay.HasActiveStreamDiagnostic, "Expected recovery before new 401 burst.");

            Volatile.Write(ref failMode, 1); // 401
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 938, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 939, 388, cdseStream);
            overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 940, 388, cdseStream);
            var swWait401 = Stopwatch.StartNew();
            while (swWait401.ElapsedMilliseconds < 2500 && !overlay.HasActiveStreamDiagnostic)
            {
                Thread.Sleep(10);
            }
            Assert(overlay.HasActiveStreamDiagnostic, "Expected new 401 failure to activate.");
            Thread.Sleep(25);
            DrainPendingUiWork();
            Assert(panel.StatusTextForTest.Contains("401", StringComparison.Ordinal) &&
                   !panel.StatusTextForTest.Contains("已恢复", StringComparison.Ordinal),
                $"Out-of-order Recovered->Failure2 should show 401 warning, got: '{panel.StatusTextForTest}'");

            // 7c. Regression (Codex R2 #3): 3x 429 failures during preview load MUST be surfaced when preview completes (even if 4th 429 is throttled), while recovered-before-preview-complete stays "加载完成"
            {
                int previewTileMode = 2; // 2 = 429 for 3857 tiles, 0 = 200 PNG for 3857 tiles
                TaskCompletionSource<bool>? previewOnlyGate = null;
                ManualResetEventSlim? previewOnlyStarted = null;
                using var previewRaceHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
                {
                    string url = req.RequestUri!.AbsoluteUri;
                    if (url == CopernicusCdseClient.TokenEndpoint)
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent($"{{\"access_token\":\"{token}\",\"expires_in\":600}}", Encoding.UTF8, "application/json"),
                        };
                    }

                    if (url == CopernicusCdseClient.ProcessEndpoint)
                    {
                        string reqBody = await req.Content!.ReadAsStringAsync(ct).ConfigureAwait(false);
                        bool isPreviewReq = reqBody.Contains("EPSG/0/4326", StringComparison.Ordinal);
                        if (isPreviewReq)
                        {
                            TaskCompletionSource<bool>? gate = Volatile.Read(ref previewOnlyGate);
                            if (gate is not null)
                            {
                                previewOnlyStarted?.Set();
                                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
                            }

                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new ByteArrayContent(validPng),
                            };
                        }

                        if (Volatile.Read(ref previewTileMode) == 2)
                        {
                            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                            {
                                Content = new StringContent($"{panelFreeFormSentinel} tile 429 {urlEscapedLowerSecret}", Encoding.UTF8, "text/plain"),
                            };
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(validPng),
                        };
                    }

                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }));

                using var previewRaceSvc = new ImageryService(previewRaceHttp);
                using var previewRacePanel = new ImageryPanelControl(mapCtx, previewRaceSvc, inlineUiDispatchForTest: true);
                previewRacePanel.SelectSourceForTest(ImagerySource.CopernicusCdse);
                MainMapBasemapOverlay prOverlay = previewRacePanel.MainMapOverlayForTest;

                // Subcase A: 3 tiles fail with 429 while preview is loading, then preview succeeds, then 4th tile fails with 429 (throttled)
                var gateA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var startedA = new ManualResetEventSlim(false))
                {
                    Volatile.Write(ref previewTileMode, 2);
                    previewOnlyStarted = startedA;
                    Volatile.Write(ref previewOnlyGate, gateA);

                    Task searchRenderTaskA = previewRacePanel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
                    PumpUntil(() => startedA.IsSet, "Preview request A did not reach ProcessEndpoint.");

                    string activeKeyA = previewRacePanel.MainMapStreamKeyForTest!;
                    Assert(!string.IsNullOrWhiteSpace(activeKeyA), "Expected active CDSE stream applied before preview completed.");
                    ImageryScene prScene = CopernicusCdseClient.CreateVirtualScene(new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0);
                    StreamingTileSource? resolvedStreamA = previewRaceSvc.ResolveStreamingTileSourceAsync(
                        prScene, PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    Assert(resolvedStreamA is not null, "Expected resolved CDSE stream for preview race test.");
                    // Schedule 3 tiles using the panel's active stream key (real CDSE fetcher via resolvedStreamA)
                    var activeStreamA = resolvedStreamA! with { StreamKey = activeKeyA };
                    prOverlay.ScheduleTileFetchForTest(activeKeyA, 10, 941, 388, activeStreamA);
                    prOverlay.ScheduleTileFetchForTest(activeKeyA, 10, 942, 388, activeStreamA);
                    prOverlay.ScheduleTileFetchForTest(activeKeyA, 10, 943, 388, activeStreamA);
                    PumpUntil(
                        () => prOverlay.ConsecutiveStreamFailureCount == 3 && prOverlay.HasActiveStreamDiagnostic,
                        $"Expected 3x 429 failures during preview load, got count={prOverlay.ConsecutiveStreamFailureCount}.");
                    // While preview is still loading, status MUST NOT be overwritten by CDSE warning!
                    Assert(!previewRacePanel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻", StringComparison.Ordinal),
                        $"Preview in-flight status was overwritten prematurely: '{previewRacePanel.StatusTextForTest}'");

                    // Release preview -> preview finishes -> MUST surface active 429 warning immediately!
                    Volatile.Write(ref previewOnlyGate, null);
                    previewOnlyStarted = null;
                    gateA.TrySetResult(true);
                    PumpUntil(() => searchRenderTaskA.IsCompleted, "Search+render A did not complete.");
                    searchRenderTaskA.GetAwaiter().GetResult();
                    DrainPendingUiWork();
                    Assert(previewRacePanel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻：", StringComparison.Ordinal) &&
                           previewRacePanel.StatusTextForTest.Contains("429", StringComparison.Ordinal),
                        $"Preview completion dropped active 429 warning: '{previewRacePanel.StatusTextForTest}'");

                    // 4th 429 tile (within 10s throttle window) keeps warning visible and count == 4
                    prOverlay.ScheduleTileFetchForTest(activeKeyA, 10, 944, 388, activeStreamA);
                    PumpUntil(() => prOverlay.ConsecutiveStreamFailureCount == 4, "4th 429 tile did not increment count.");
                    Assert(previewRacePanel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻：", StringComparison.Ordinal) &&
                           previewRacePanel.StatusTextForTest.Contains("429", StringComparison.Ordinal),
                        $"4th throttled 429 tile should keep 429 warning visible: '{previewRacePanel.StatusTextForTest}'");
                }

                // Subcase B (negative control): 3 tiles fail 429 during preview, then 4th tile SUCCEEDS before preview completes -> status stays "加载完成"
                var gateB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var startedB = new ManualResetEventSlim(false))
                {
                    Volatile.Write(ref previewTileMode, 2);
                    previewOnlyStarted = startedB;
                    Volatile.Write(ref previewOnlyGate, gateB);

                    Task searchRenderTaskB = previewRacePanel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
                    PumpUntil(() => startedB.IsSet, "Preview request B did not reach ProcessEndpoint.");

                    string activeKeyB = previewRacePanel.MainMapStreamKeyForTest!;
                    ImageryScene prSceneB = CopernicusCdseClient.CreateVirtualScene(new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0);
                    StreamingTileSource? resolvedStreamB = previewRaceSvc.ResolveStreamingTileSourceAsync(
                        prSceneB, PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    var activeStreamB = resolvedStreamB! with { StreamKey = activeKeyB };
                    prOverlay.ScheduleTileFetchForTest(activeKeyB, 10, 951, 388, activeStreamB);
                    prOverlay.ScheduleTileFetchForTest(activeKeyB, 10, 952, 388, activeStreamB);
                    prOverlay.ScheduleTileFetchForTest(activeKeyB, 10, 953, 388, activeStreamB);
                    PumpUntil(() => prOverlay.HasActiveStreamDiagnostic, "3x 429 during preview B did not activate.");

                    // Recover BEFORE preview completes
                    Volatile.Write(ref previewTileMode, 0);
                    prOverlay.ScheduleTileFetchForTest(activeKeyB, 10, 954, 388, activeStreamB);
                    PumpUntil(() => !prOverlay.HasActiveStreamDiagnostic && prOverlay.TryGetActiveStreamingDiagnostic() is null,
                        "Tile recovery before preview B completion did not clear active diagnostic.");

                    Volatile.Write(ref previewOnlyGate, null);
                    previewOnlyStarted = null;
                    gateB.TrySetResult(true);
                    PumpUntil(() => searchRenderTaskB.IsCompleted, "Search+render B did not complete.");
                    searchRenderTaskB.GetAwaiter().GetResult();
                    DrainPendingUiWork();
                    Assert(previewRacePanel.StatusTextForTest.Contains("加载完成", StringComparison.Ordinal) &&
                           !previewRacePanel.StatusTextForTest.StartsWith("⚠ CDSE", StringComparison.Ordinal),
                        $"Recovered stream before preview completion must stay on '加载完成', got: '{previewRacePanel.StatusTextForTest}'");
                }

                // Subcase C (Regression Codex R3 #2): Switching render preset while preview is hung + 3x 429 MUST invalidate stale preview (neither resurface old 429 nor commit stale preview)
                var gateC = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var startedC = new ManualResetEventSlim(false))
                {
                    previewRacePanel.SelectPresetForTest(RenderPreset.TrueColor);
                    DrainPendingUiWork();
                    Volatile.Write(ref previewTileMode, 2);
                    previewOnlyStarted = startedC;
                    Volatile.Write(ref previewOnlyGate, gateC);

                    Task searchRenderTaskC = previewRacePanel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
                    PumpUntil(() => startedC.IsSet, "Preview request C did not reach ProcessEndpoint.");

                    string activeKeyC = previewRacePanel.MainMapStreamKeyForTest!;
                    ImageryScene prSceneC = CopernicusCdseClient.CreateVirtualScene(new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0);
                    StreamingTileSource? resolvedStreamC = previewRaceSvc.ResolveStreamingTileSourceAsync(
                        prSceneC, PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    var activeStreamC = resolvedStreamC! with { StreamKey = activeKeyC };
                    prOverlay.ScheduleTileFetchForTest(activeKeyC, 10, 961, 388, activeStreamC);
                    prOverlay.ScheduleTileFetchForTest(activeKeyC, 10, 962, 388, activeStreamC);
                    prOverlay.ScheduleTileFetchForTest(activeKeyC, 10, 963, 388, activeStreamC);
                    PumpUntil(() => prOverlay.HasActiveStreamDiagnostic && prOverlay.ConsecutiveStreamFailureCount == 3,
                        "3x 429 during preview C did not activate.");

                    // Switch render preset BEFORE preview returns and BEFORE debounce fires
                    previewRacePanel.SelectPresetForTest(RenderPreset.FalseColor);
                    DrainPendingUiWork();
                    string statusAfterPresetSwitch = previewRacePanel.StatusTextForTest;

                    // Release old hung preview PNG -> MUST NOT resurface old 429 or overwrite status with stale TrueColor completion
                    Volatile.Write(ref previewOnlyGate, null);
                    previewOnlyStarted = null;
                    gateC.TrySetResult(true);
                    PumpUntil(() => searchRenderTaskC.IsCompleted, "Stale preview C did not finish.");
                    searchRenderTaskC.GetAwaiter().GetResult();
                    DrainPendingUiWork();
                    Assert(!previewRacePanel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻", StringComparison.Ordinal) &&
                           !previewRacePanel.StatusTextForTest.Contains("TrueColor", StringComparison.Ordinal) &&
                           previewRacePanel.StatusTextForTest == statusAfterPresetSwitch,
                        $"Stale preview after render-preset switch resurfaced 429 or committed stale status: '{previewRacePanel.StatusTextForTest}'");
                }

                // Subcase D (Regression Codex R3 #3): Clearing CDSE credentials while CDSE preview is hung + 3x 429 MUST cancel/reject stale preview and preserve credential-cleared confirmation
                // Also test with a non-canceling HTTP wait to prove commit-time guard rejects stale response even if HTTP handler ignores CancellationToken!
                {
                    var gateD = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var startedD = new ManualResetEventSlim(false);
                    using var ignoreCancelHttp = new HttpClient(new StubHttpMessageHandler(async (req, _) =>
                    {
                        string url = req.RequestUri!.AbsoluteUri;
                        if (url == CopernicusCdseClient.TokenEndpoint)
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent($"{{\"access_token\":\"{token}\",\"expires_in\":600}}", Encoding.UTF8, "application/json"),
                            };
                        }

                        if (url == CopernicusCdseClient.ProcessEndpoint)
                        {
                            string reqBody = await req.Content!.ReadAsStringAsync(CancellationToken.None).ConfigureAwait(false);
                            if (reqBody.Contains("EPSG/0/4326", StringComparison.Ordinal))
                            {
                                startedD.Set();
                                await gateD.Task.ConfigureAwait(false); // intentionally ignores CancellationToken
                                return new HttpResponseMessage(HttpStatusCode.OK)
                                {
                                    Content = new ByteArrayContent(validPng),
                                };
                            }

                            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                            {
                                Content = new StringContent("429", Encoding.UTF8, "text/plain"),
                            };
                        }

                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }));

                    CdseCredentialStore.SavePrivateFile(credFile, new CdseCredentials("sh-panel-client", secret));
                    using var clearCredSvc = new ImageryService(ignoreCancelHttp);
                    using var clearCredPanel = new ImageryPanelControl(mapCtx, clearCredSvc, inlineUiDispatchForTest: true);
                    clearCredPanel.SelectSourceForTest(ImagerySource.CopernicusCdse);
                    MainMapBasemapOverlay ccOverlay = clearCredPanel.MainMapOverlayForTest;

                    Task searchRenderTaskD = clearCredPanel.ExecuteSearchAndRenderViaOperationSlotForTestAsync(PublicTestBbox, isAutoFollow: false);
                    PumpUntil(() => startedD.IsSet, "Preview request D did not reach ProcessEndpoint.");

                    string activeKeyD = clearCredPanel.MainMapStreamKeyForTest!;
                    ImageryScene prSceneD = CopernicusCdseClient.CreateVirtualScene(new DateOnly(2025, 5, 1), new DateOnly(2025, 10, 15), 20.0);
                    StreamingTileSource? resolvedStreamD = clearCredSvc.ResolveStreamingTileSourceAsync(
                        prSceneD, PublicTestBbox, RenderPreset.TrueColor, CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    var activeStreamD = resolvedStreamD! with { StreamKey = activeKeyD };
                    ccOverlay.ScheduleTileFetchForTest(activeKeyD, 10, 971, 388, activeStreamD);
                    ccOverlay.ScheduleTileFetchForTest(activeKeyD, 10, 972, 388, activeStreamD);
                    ccOverlay.ScheduleTileFetchForTest(activeKeyD, 10, 973, 388, activeStreamD);
                    PumpUntil(() => ccOverlay.HasActiveStreamDiagnostic && ccOverlay.ConsecutiveStreamFailureCount == 3,
                        "3x 429 during preview D did not activate.");

                    // Clear CDSE credentials while preview is hung
                    clearCredPanel.ClearCdseCredentialsForTest();
                    DrainPendingUiWork();
                    Assert(!File.Exists(credFile) &&
                           !clearCredSvc.GetCdseCredentials().IsConfigured &&
                           clearCredPanel.MainMapStreamKeyForTest is null &&
                           clearCredPanel.StatusTextForTest == "已清除本地保存的哥白尼 CDSE 凭据。",
                        $"ClearCdseCredentialsForTest during hung preview failed: '{clearCredPanel.StatusTextForTest}'");

                    // Release non-canceling stale CDSE preview -> MUST NOT overwrite cleared confirmation or re-arm alerts!
                    gateD.TrySetResult(true);
                    PumpUntil(() => searchRenderTaskD.IsCompleted, "Stale preview D did not finish.");
                    searchRenderTaskD.GetAwaiter().GetResult();
                    DrainPendingUiWork();
                    Assert(clearCredPanel.StatusTextForTest == "已清除本地保存的哥白尼 CDSE 凭据。" &&
                           clearCredPanel.MainMapStreamKeyForTest is null,
                        $"Stale CDSE preview overwrote credential-cleared confirmation: '{clearCredPanel.StatusTextForTest}'");

                    // Restore credentials for subsequent tests
                    CdseCredentialStore.SavePrivateFile(credFile, new CdseCredentials("sh-panel-client", secret));
                }
            }

            // 7d. Regression (Codex R3 #1): Displayed 429 -> 4th tile succeeds (Recovered queued, NOT drained yet) -> direct ClearFailedTiles / SetEnabled(false) / A->B->A -> drain MUST reclaim stale 429!
            {
                panel.SelectSourceForTest(ImagerySource.CopernicusCdse);
                panel.SetStreamingSourceForTest(cdseStream);
                var altStream = cdseStream! with { StreamKey = "cdse:20250501:20251015:20.0:SWIR:alt-aba" };

                foreach (string resetMode in new[] { "recover-clear", "recover-off", "recover-aba" })
                {
                    int xBase = resetMode switch { "recover-clear" => 980, "recover-off" => 985, _ => 990 };
                    overlay.SetEnabled(true);
                    panel.SetStreamingSourceForTest(cdseStream);
                    Volatile.Write(ref failMode, 2); // 429
                    overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, xBase, 388, cdseStream);
                    overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, xBase + 1, 388, cdseStream);
                    overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, xBase + 2, 388, cdseStream);
                    PumpUntil(
                        () => overlay.HasActiveStreamDiagnostic &&
                              panel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻：", StringComparison.Ordinal) &&
                              panel.StatusTextForTest.Contains("429", StringComparison.Ordinal),
                        $"[{resetMode}] Expected displayed 429 warning.");

                    // 4th tile succeeds -> overlay marks !HasActiveStreamDiagnostic and enqueues Recovered WITHOUT draining uiQueue
                    Volatile.Write(ref failMode, 0);
                    overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, xBase + 3, 388, cdseStream);
                    var swRecQ = Stopwatch.StartNew();
                    while (swRecQ.ElapsedMilliseconds < 2500 && overlay.HasActiveStreamDiagnostic)
                    {
                        Thread.Sleep(10);
                    }
                    Assert(!overlay.HasActiveStreamDiagnostic, $"[{resetMode}] 4th tile recovery did not clear overlay active flag.");
                    Thread.Sleep(25); // allow Recovered to enqueue onto uiQueue

                    // Reset directly on overlay BEFORE draining queued Recovered
                    if (resetMode == "recover-clear")
                    {
                        overlay.ClearFailedTiles();
                    }
                    else if (resetMode == "recover-off")
                    {
                        overlay.SetEnabled(false);
                    }
                    else
                    {
                        overlay.SetStreamingTileSource(altStream);
                        overlay.SetStreamingTileSource(cdseStream);
                    }

                    DrainPendingUiWork();
                    Assert(string.IsNullOrEmpty(panel.StatusTextForTest) &&
                           !panel.StatusTextForTest.Contains("429", StringComparison.Ordinal),
                        $"[{resetMode}] Stale 429 warning remained after queued Recovered + reset: '{panel.StatusTextForTest}'");

                    // 5th tile succeeds -> still clean
                    if (resetMode == "recover-clear")
                    {
                        overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, xBase + 4, 388, cdseStream);
                        PumpUntil(() => overlay.HasCachedTilePixels(cdseStream.StreamKey, 10, xBase + 4, 388),
                            $"[{resetMode}] 5th tile success did not cache.");
                        DrainPendingUiWork();
                        Assert(string.IsNullOrEmpty(panel.StatusTextForTest),
                            $"[{resetMode}] 5th tile success left stale status: '{panel.StatusTextForTest}'");
                    }
                }

                // Control: if Recovered IS drained first ("CDSE 主图瓦片加载已恢复。"), subsequent ClearFailedTiles() preserves recovery message!
                overlay.SetEnabled(true);
                panel.SetStreamingSourceForTest(cdseStream);
                Volatile.Write(ref failMode, 2);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 995, 388, cdseStream);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 996, 388, cdseStream);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 997, 388, cdseStream);
                PumpUntil(() => panel.StatusTextForTest.Contains("429", StringComparison.Ordinal), "Control expected 429.");
                Volatile.Write(ref failMode, 0);
                overlay.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 998, 388, cdseStream);
                PumpUntil(() => panel.StatusTextForTest.Contains("已恢复", StringComparison.Ordinal), "Control expected recovery status.");
                overlay.ClearFailedTiles();
                DrainPendingUiWork();
                Assert(panel.StatusTextForTest.Contains("已恢复", StringComparison.Ordinal),
                    $"ClearFailedTiles() after drained Recovered must preserve recovery status, got: '{panel.StatusTextForTest}'");
            }

            // 8. Dispose() cleanly unsubscribes so no further updates occur
            TriggerThreeFailuresAndWaitForWarning(910, "Pre-Dispose-Failures");
            string statusAtDispose = panel.StatusTextForTest;
            panel.Dispose();
            panel.Dispose(); // idempotent
            overlay.ClearFailedTiles();
            Volatile.Write(ref failMode, 0);
            overlay.ScheduleTileFetchForTest(cdseStream!.StreamKey, 10, 915, 388, cdseStream);
            Thread.Sleep(40);
            DrainPendingUiWork();
            Assert(panel.StatusTextForTest == statusAtDispose,
                $"Disposed panel must not receive further status updates (expected '{statusAtDispose}', got '{panel.StatusTextForTest}').");

            // 9. Regression (Verifier #3): Headless StatusTextForTest with SynchronizationContext.Current == null pumps Dispatcher.UIThread.RunJobs() cleanly
            SynchronizationContext.SetSynchronizationContext(null);
            using var barePanel = new ImageryPanelControl(mapCtx, service, inlineUiDispatchForTest: true);
            barePanel.SelectSourceForTest(ImagerySource.CopernicusCdse);
            barePanel.SetStreamingSourceForTest(cdseStream);
            Volatile.Write(ref failMode, 1);
            barePanel.MainMapOverlayForTest.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 920, 388, cdseStream);
            barePanel.MainMapOverlayForTest.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 921, 388, cdseStream);
            barePanel.MainMapOverlayForTest.ScheduleTileFetchForTest(cdseStream.StreamKey, 10, 922, 388, cdseStream);
            var swBare = Stopwatch.StartNew();
            while (swBare.ElapsedMilliseconds < 2500 &&
                   !barePanel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻：", StringComparison.Ordinal))
            {
                Thread.Sleep(10);
            }
            Assert(barePanel.StatusTextForTest.StartsWith("⚠ CDSE 瓦片加载受阻：", StringComparison.Ordinal),
                $"Headless StatusTextForTest with null SynchronizationContext failed to display warning, got: '{barePanel.StatusTextForTest}'");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
            CdseCredentialStore.ClearPrivateFile(credFile);
        }
    }

    private static string? TryFindBuiltManifestPath()
    {
        string direct = Path.Combine(AppContext.BaseDirectory, "plugin.json");
        if (File.Exists(direct))
        {
            return direct;
        }

        string configDirName = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;
        string sibling = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "RemoteImageryPreview", configDirName, "plugin.json"));
        return File.Exists(sibling) ? sibling : null;
    }

    private static SpatialEnvelope BuildProjectedExtentForGeoBox(
        string crs,
        double minLon,
        double minLat,
        double maxLon,
        double maxLat)
    {
        (double Lon, double Lat)[] pts =
        [
            (minLon, minLat), (maxLon, minLat), (maxLon, maxLat), (minLon, maxLat),
            ((minLon + maxLon) * 0.5, minLat), ((minLon + maxLon) * 0.5, maxLat),
            (minLon, (minLat + maxLat) * 0.5), (maxLon, (minLat + maxLat) * 0.5),
        ];

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var (lon, lat) in pts)
        {
            Assert(ProjectionFallback.TryForwardProjectPoint(crs, lon, lat, out double x, out double y),
                $"Forward projection failed for ({lon},{lat}) in {crs}.");
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        return new SpatialEnvelope(minX, minY, maxX, maxY);
    }

    private static (bool Found, double CenterX, double CenterY) LocateMagentaCentroid(
        byte[] bgra,
        int width,
        int height,
        double approxX,
        double approxY,
        int searchRadius)
    {
        int x0 = Math.Max(0, (int)Math.Floor(approxX) - searchRadius);
        int x1 = Math.Min(width - 1, (int)Math.Ceiling(approxX) + searchRadius);
        int y0 = Math.Max(0, (int)Math.Floor(approxY) - searchRadius);
        int y1 = Math.Min(height - 1, (int)Math.Ceiling(approxY) + searchRadius);

        double sumW = 0.0, sumX = 0.0, sumY = 0.0;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                int off = (y * width + x) * 4;
                byte b = bgra[off];
                byte g = bgra[off + 1];
                byte r = bgra[off + 2];
                byte a = bgra[off + 3];
                if (a < 255)
                {
                    continue;
                }

                int score = ((r - g) + (b - g)) / 2;
                if (score > 45)
                {
                    sumW += score;
                    sumX += (x + 0.5) * score;
                    sumY += (y + 0.5) * score;
                }
            }
        }

        return sumW > 0.0 ? (true, sumX / sumW, sumY / sumW) : (false, 0.0, 0.0);
    }

    private static async Task TestLiveSentinel2Async(ImageryService service, string outDir, Dictionary<string, object?> artifacts)
    {
        DateOnly end = DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly start = end.AddYears(-2);

        IReadOnlyList<ImageryScene> scenes = await service.SearchScenesAsync(
            ImagerySource.Sentinel2L2A, PublicTestBbox, start, end, maxCloudCover: 25.0, limit: 10, CancellationToken.None);
        Assert(scenes.Count >= 2, $"Expected >=2 Sentinel-2 scenes, got {scenes.Count}.");

        ImageryScene scene = scenes[0];
        RenderPreset[] presetsToTest =
        [
            RenderPreset.TrueColor,
            RenderPreset.FalseColor,
            RenderPreset.Swir,
            RenderPreset.Ndvi,
            RenderPreset.Ndwi,
            RenderPreset.Nbr,
        ];

        var presetResults = new Dictionary<string, object>();
        foreach (RenderPreset preset in presetsToTest)
        {
            var sw = Stopwatch.StartNew();
            RenderedImagery png = await service.RenderPreviewAsync(scene, PublicTestBbox, preset, maxEdgePx: 512, CancellationToken.None);
            sw.Stop();
            Assert(PurePngEncoder.HasPngSignature(png.PngBytes), $"S2 {preset} invalid PNG.");
            Assert(png.Width <= 1024 && png.Height <= 1024, $"S2 {preset} exceeded preview cap.");
            string pngPath = Path.Combine(outDir, $"s2_{ImageryLabels.GetPresetCode(preset)}.png");
            await File.WriteAllBytesAsync(pngPath, png.PngBytes);
            presetResults[ImageryLabels.GetPresetCode(preset)] = new
            {
                bytes = png.PngBytes.Length,
                width = png.Width,
                height = png.Height,
                elapsed_ms = sw.ElapsedMilliseconds,
                path = pngPath,
            };
        }

        var swTif = Stopwatch.StartNew();
        ExportResult tif = await service.ExportAsync(scene, PublicTestBbox, RenderPreset.TrueColor, maxEdgePx: 512, outDir, CancellationToken.None);
        swTif.Stop();
        Assert(File.Exists(tif.PrimaryFilePath) && tif.PrimaryFileBytes > 1000, "S2 GeoTIFF export missing or empty.");

        ExportResult ndviTif = await service.ExportAsync(scene, PublicTestBbox, RenderPreset.Ndvi, maxEdgePx: 512, outDir, CancellationToken.None);
        Assert(File.Exists(ndviTif.PrimaryFilePath) && ndviTif.PrimaryFileBytes > 1000, "S2 NDVI GeoTIFF export missing or empty.");

        artifacts["sentinel2_l2a"] = new
        {
            scene_count = scenes.Count,
            selected_scene_id = scene.Id,
            acquired_utc = scene.AcquiredUtc.ToString("O", CultureInfo.InvariantCulture),
            cloud_cover = scene.CloudCover,
            presets = presetResults,
            geotiff_truecolor = tif.PrimaryFilePath,
            geotiff_truecolor_bytes = tif.PrimaryFileBytes,
            geotiff_truecolor_ms = swTif.ElapsedMilliseconds,
            geotiff_ndvi = ndviTif.PrimaryFilePath,
            geotiff_ndvi_bytes = ndviTif.PrimaryFileBytes,
        };
    }

    private static async Task TestLiveLandsatAsync(ImageryService service, string outDir, Dictionary<string, object?> artifacts)
    {
        DateOnly end = DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly start = end.AddYears(-3);

        IReadOnlyList<ImageryScene> scenes = await service.SearchScenesAsync(
            ImagerySource.LandsatC2L2, PublicTestBbox, start, end, maxCloudCover: 25.0, limit: 10, CancellationToken.None);
        Assert(scenes.Count >= 1, $"Expected >=1 Landsat scene, got {scenes.Count}.");

        ImageryScene scene = scenes[0];
        RenderedImagery rgbPng = await service.RenderPreviewAsync(scene, PublicTestBbox, RenderPreset.TrueColor, maxEdgePx: 512, CancellationToken.None);
        Assert(PurePngEncoder.HasPngSignature(rgbPng.PngBytes), "Landsat RGB PNG invalid.");
        string rgbPath = Path.Combine(outDir, "landsat_TrueColor.png");
        await File.WriteAllBytesAsync(rgbPath, rgbPng.PngBytes);

        RenderedImagery ndviPng = await service.RenderPreviewAsync(scene, PublicTestBbox, RenderPreset.Ndvi, maxEdgePx: 512, CancellationToken.None);
        Assert(PurePngEncoder.HasPngSignature(ndviPng.PngBytes), "Landsat NDVI PNG invalid.");

        ExportResult tif = await service.ExportAsync(scene, PublicTestBbox, RenderPreset.TrueColor, maxEdgePx: 512, outDir, CancellationToken.None);
        Assert(File.Exists(tif.PrimaryFilePath) && tif.PrimaryFileBytes > 1000, "Landsat GeoTIFF export missing or empty.");

        // Also check historical 1998-2005 Landsat archive availability
        IReadOnlyList<ImageryScene> historic = await service.SearchScenesAsync(
            ImagerySource.LandsatC2L2, PublicTestBbox, new DateOnly(1998, 1, 1), new DateOnly(2005, 12, 31), maxCloudCover: 30.0, limit: 5, CancellationToken.None);

        artifacts["landsat_c2_l2"] = new
        {
            scene_count = scenes.Count,
            selected_scene_id = scene.Id,
            acquired_utc = scene.AcquiredUtc.ToString("O", CultureInfo.InvariantCulture),
            cloud_cover = scene.CloudCover,
            rgb_png_bytes = rgbPng.PngBytes.Length,
            rgb_png_path = rgbPath,
            ndvi_png_bytes = ndviPng.PngBytes.Length,
            geotiff_path = tif.PrimaryFilePath,
            geotiff_bytes = tif.PrimaryFileBytes,
            historic_1998_2005_count = historic.Count,
            historic_sample_id = historic.Count > 0 ? historic[0].Id : null,
        };
    }

    private static async Task TestLiveWaybackAsync(ImageryService service, string outDir, Dictionary<string, object?> artifacts)
    {
        IReadOnlyList<ImageryScene> releases = await service.SearchScenesAsync(
            ImagerySource.EsriWayback,
            PublicTestBbox,
            new DateOnly(2014, 1, 1),
            DateOnly.FromDateTime(DateTime.UtcNow),
            100.0,
            250,
            CancellationToken.None);

        Assert(releases.Count >= 100, $"Expected >=100 Wayback releases, got {releases.Count}.");

        ImageryScene latest = releases[0];
        ImageryScene older = releases.FirstOrDefault(r => r.AcquiredUtc.Year <= latest.AcquiredUtc.Year - 4) ?? releases[^1];
        Assert(latest.AcquiredUtc.Year != older.AcquiredUtc.Year, "Expected two different Wayback years.");

        ExportResult expNew = await service.ExportAsync(latest, PublicTestBbox, RenderPreset.TrueColor, 1024, outDir, CancellationToken.None);
        ExportResult expOld = await service.ExportAsync(older, PublicTestBbox, RenderPreset.TrueColor, 1024, outDir, CancellationToken.None);

        foreach (ExportResult exp in new[] { expNew, expOld })
        {
            Assert(File.Exists(exp.PrimaryFilePath) && exp.PrimaryFilePath.EndsWith(".tif", StringComparison.OrdinalIgnoreCase),
                $"Wayback GeoTIFF missing: {exp.PrimaryFilePath}");
            Assert(PurePngEncoder.HasTiffSignature(File.ReadAllBytes(exp.PrimaryFilePath)), "Wayback GeoTIFF signature invalid.");
            Assert(exp.Crs == "EPSG:3857", "Wayback CRS mismatch.");
        }

        artifacts["esri_wayback"] = new
        {
            release_count = releases.Count,
            latest_release = new
            {
                release = latest.ReleaseNumber,
                date = latest.AcquiredUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                title = latest.Title,
                geotiff_path = expNew.PrimaryFilePath,
                width = expNew.Width,
                height = expNew.Height,
                bytes = expNew.PrimaryFileBytes,
            },
            older_release = new
            {
                release = older.ReleaseNumber,
                date = older.AcquiredUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                title = older.Title,
                geotiff_path = expOld.PrimaryFilePath,
                width = expOld.Width,
                height = expOld.Height,
                bytes = expOld.PrimaryFileBytes,
            },
        };
    }

    private static async Task TestLiveDualPeriodCompareAsync(ImageryService service, Dictionary<string, object?> artifacts)
    {
        DateOnly end = DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly start = end.AddYears(-2);
        IReadOnlyList<ImageryScene> scenes = await service.SearchScenesAsync(
            ImagerySource.Sentinel2L2A, PublicTestBbox, start, end, 25.0, 12, CancellationToken.None);
        var dated = scenes.Where(s => !s.IsMosaic).ToList();
        Assert(dated.Count >= 2, "Need >=2 dated scenes for dual-period compare.");

        var (before, after) = await service.RenderComparisonAsync(
            dated[^1], dated[0], PublicTestBbox, RenderPreset.TrueColor, 512, CancellationToken.None);
        Assert(PurePngEncoder.HasPngSignature(before.PngBytes) && PurePngEncoder.HasPngSignature(after.PngBytes),
            "Dual-period PNG signatures invalid.");

        artifacts["dual_period_compare"] = new
        {
            before_scene = dated[^1].Id,
            before_date = dated[^1].AcquiredUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            before_bytes = before.PngBytes.Length,
            after_scene = dated[0].Id,
            after_date = dated[0].AcquiredUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            after_bytes = after.PngBytes.Length,
        };
    }

    private static async Task TestLiveOversizedRoiClipAsync(ImageryService service, Dictionary<string, object?> artifacts)
    {
        // National-scale oversized bbox (~6900 x 6300 km) must NOT cause HTTP 504:
        // ClipBboxToSceneFootprint intersects ROI with the scene's actual STAC footprint.
        var hugeBox = new GeoBoundingBox(68.88209, 0.10868, 139.70756, 57.25);
        DateOnly end = DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly start = end.AddYears(-1);

        IReadOnlyList<ImageryScene> scenes = await service.SearchScenesAsync(
            ImagerySource.Sentinel2L2A, hugeBox, start, end, maxCloudCover: 20.0, limit: 10, CancellationToken.None);
        ImageryScene? firstSingle = scenes.FirstOrDefault(s => !s.IsMosaic);
        Assert(firstSingle is { FootprintBbox.IsValid: true },
            "Sentinel-2 STAC search must return single scene with valid FootprintBbox.");

        RenderedImagery png = await service.RenderPreviewAsync(firstSingle!, hugeBox, RenderPreset.TrueColor, maxEdgePx: 512, CancellationToken.None);
        Assert(PurePngEncoder.HasPngSignature(png.PngBytes), "Oversized ROI clipped Sentinel-2 PNG invalid.");
        Assert(png.Bbox.ApproximateWidthKm < 300.0 && png.Bbox.ApproximateHeightKm < 300.0,
            $"Clipped scene bbox still unexpectedly huge: {png.Bbox.ApproximateWidthKm:F1}x{png.Bbox.ApproximateHeightKm:F1} km");

        artifacts["oversized_roi_clip"] = new
        {
            scene_id = firstSingle!.Id,
            rendered_bbox = png.Bbox.FormatCompact(),
            width = png.Width,
            height = png.Height,
            bytes = png.PngBytes.Length,
            detail = png.DetailNote,
        };
    }

    private static void WriteSyntheticShp(string path, double minX, double minY, double maxX, double maxY)
    {
        byte[] header = new byte[100];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), 9994);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(24, 4), 50);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28, 4), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(32, 4), 5);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(36, 8), minX);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(44, 8), minY);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(52, 8), maxX);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(60, 8), maxY);
        File.WriteAllBytes(path, header);
    }

    private static async Task RunTestAsync(List<TestCaseReport> results, string name, Action body)
    {
        await RunTestAsync(results, name, () =>
        {
            body();
            return Task.CompletedTask;
        });
    }

    private static async Task RunTestAsync(List<TestCaseReport> results, string name, Func<Task> body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await body();
            sw.Stop();
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
            results.Add(new TestCaseReport(name, true, sw.ElapsedMilliseconds, null));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Console.WriteLine($"[FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex.Message}\n{ex.StackTrace}");
            results.Add(new TestCaseReport(name, false, sw.ElapsedMilliseconds, ex.Message));
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private sealed record TestCaseReport(string Name, bool Passed, long ElapsedMs, string? Error);

    private sealed class MockPluginContext : IPluginContext
    {
        public PluginPaths Paths { get; init; } = new(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath());
        public string Id => "remote.imagery.preview";
        public CancellationToken Stopping => CancellationToken.None;
        public JsonElement Snapshot { get; set; } = JsonSerializer.SerializeToElement(new { });
        public event Action<JsonElement>? ContextChanged;

        public Dictionary<string, Func<Control>> RegisteredPanels { get; } = new(StringComparer.Ordinal);
        public Func<string, JsonElement, JsonElement>? OnInvoke { get; set; }

        public void RegisterPanel(string id, Func<Control> factory) => RegisteredPanels[id] = factory;
        public void RegisterCommand(string name, Func<JsonElement, CancellationToken, Task<IReadOnlyDictionary<string, string>>> handler) { }
        public void RegisterProvider(string extension, Func<IDataProvider> factory) { }

        public Task<JsonElement> InvokeAsync(string command, JsonElement arguments, CancellationToken cancellationToken = default)
        {
            if (OnInvoke == null)
            {
                throw new InvalidOperationException("No mock handler configured for " + command);
            }

            return Task.FromResult(OnInvoke(command, arguments));
        }

        public void RaiseContextChanged(JsonElement snapshot)
        {
            Snapshot = snapshot;
            ContextChanged?.Invoke(snapshot);
        }
    }

    private sealed class MockMapPluginContext : IPluginContext, IMapExtensions
    {
        private int _registerBasemapCalls;
        private int _activeBasemapRegistrations;
        private int _invalidateCalls;

        public PluginPaths Paths { get; init; } = new(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath());
        public string Id => "remote.imagery.preview";
        public CancellationToken Stopping => CancellationToken.None;
        public JsonElement Snapshot { get; set; } = JsonSerializer.SerializeToElement(new { });
        public event Action<JsonElement>? ContextChanged;

        public int RegisterBasemapCalls => Volatile.Read(ref _registerBasemapCalls);
        public int ActiveBasemapRegistrations => Volatile.Read(ref _activeBasemapRegistrations);
        public int InvalidateCalls => Volatile.Read(ref _invalidateCalls);
        public Action<DrawingContext, MapFrame>? LastBasemapCallback { get; private set; }
        public Func<string, JsonElement, CancellationToken, Task<JsonElement>>? OnInvokeAsync { get; set; }

        public MapFrame CurrentFrame => new(new SpatialEnvelope(0, 0, 1, 1), "EPSG:4326", 800, 600);

        public void RegisterPanel(string id, Func<Control> factory) { }
        public void RegisterCommand(string name, Func<JsonElement, CancellationToken, Task<IReadOnlyDictionary<string, string>>> handler) { }
        public void RegisterProvider(string extension, Func<IDataProvider> factory) { }

        public Task<JsonElement> InvokeAsync(string command, JsonElement arguments, CancellationToken cancellationToken = default) =>
            OnInvokeAsync is not null
                ? OnInvokeAsync(command, arguments, cancellationToken)
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }));

        public IDisposable RegisterBasemap(Action<DrawingContext, MapFrame> render)
        {
            Interlocked.Increment(ref _registerBasemapCalls);
            Interlocked.Increment(ref _activeBasemapRegistrations);
            LastBasemapCallback = render;
            return new ActionDisposable(() => Interlocked.Decrement(ref _activeBasemapRegistrations));
        }

        public IDisposable RegisterDrawingLayer(Action<DrawingContext, MapFrame> render) => new ActionDisposable(() => { });
        public IDisposable RegisterRenderer(Func<MapFrame, GeometryPreviewFeature, SymbolPreviewSpec?> renderer) => new ActionDisposable(() => { });
        public IDisposable RegisterTool(Func<MapPointer, bool> handler) => new ActionDisposable(() => { });
        public IDisposable RegisterLabels(Func<MapFrame, IReadOnlyList<GeometryPreviewFeature>, IEnumerable<MapLabel>> provider) => new ActionDisposable(() => { });
        public IDisposable AddTemporaryLayer(string name, IReadOnlyList<GeometryPreviewFeature> features) => new ActionDisposable(() => { });
        public void InvalidateMap() => Interlocked.Increment(ref _invalidateCalls);
        public Task AnimateToAsync(SpatialEnvelope extent, TimeSpan duration, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IMapCanvas CreateCanvas(GeometryPreview preview) => throw new NotSupportedException();

        public void RaiseContextChanged(JsonElement snapshot)
        {
            Snapshot = snapshot;
            ContextChanged?.Invoke(snapshot);
        }

        private sealed class ActionDisposable(Action onDispose) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    onDispose();
                }
            }
        }
    }

    private sealed class SingleThreadUiContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;

        public int ThreadId { get; }

        public SingleThreadUiContext()
        {
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "SimulatedAvaloniaUiThread",
            };
            ThreadId = _thread.ManagedThreadId;
            _thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public Task<T> InvokeAsync<T>(Func<Task<T>> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try
                {
                    T value = await action();
                    tcs.TrySetResult(value);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        private void RunLoop()
        {
            SetSynchronizationContext(this);
            foreach (var (cb, state) in _queue.GetConsumingEnumerable())
            {
                cb(state);
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(2));
            _queue.Dispose();
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
