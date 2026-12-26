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
            Assert(root.TryGetProperty("version", out JsonElement verEl) && verEl.GetString() == "0.0.9",
                $"Expected built plugin.json version 0.0.9, got {verEl}.");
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
