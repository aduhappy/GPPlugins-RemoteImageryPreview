using GeoPreviewer.Contracts.Rendering;
using RemoteImageryPreview.Imaging;
using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Services;

/// <summary>
/// Resampled BGRA32 (premultiplied-compatible: opaque covered pixels use alpha=255, uncovered pixels use 0,0,0,0)
/// image synthesized purely in managed C# on a background worker thread.
/// </summary>
public readonly record struct ResampledBgraImage(
    int Width,
    int Height,
    byte[] Bgra32Pixels,
    int CoveredPixels);

/// <summary>
/// Web Mercator WMTS tile plan covering a projected MapFrame viewport computed from a dense inverse-projection grid.
/// </summary>
public readonly record struct ProjectedTilePlan(
    int Zoom,
    int MinCol,
    int MaxCol,
    int MinRow,
    int MaxRow,
    double MinMercatorX,
    double MinMercatorY,
    double MaxMercatorX,
    double MaxMercatorY)
{
    public int Columns => MaxCol - MinCol + 1;
    public int Rows => MaxRow - MinRow + 1;
    public int TileCount => Columns * Rows;
}

/// <summary>
/// Pure-C# inverse-projection raster resampler for custom projected map canvases
/// (Albers Equal-Area, Lambert Conformal Conic, UTM, Gauss-Kruger, etc.).
/// Eliminates wedge-shaped inter-tile cracks caused by per-tile 3-corner affine approximations by evaluating
/// exact ellipsoidal inverse projection on a coarse screen grid (default 16×16 px), interpolating linearly
/// within each cell, and bilinearly sampling across seamless tile-pyramid or static-image pixel buffers.
/// </summary>
public static class ProjectedBasemapResampler
{
    public const int TilePxShift = 8;
    public const int TilePx = 1 << TilePxShift;
    private const int TilePxMask = TilePx - 1;
    public const int DefaultGridStepPx = 16;
    private const double HalfWorldMeters = Math.PI * 6378137.0;
    private const double FullWorldMeters = 2.0 * HalfWorldMeters;

    static ProjectedBasemapResampler()
    {
        if (TilePx != 256 || TilePx != (1 << TilePxShift) || TilePxMask != TilePx - 1)
        {
            throw new InvalidOperationException(
                $"ProjectedBasemapResampler invariant violated: TilePx={TilePx}, TilePxShift={TilePxShift}, TilePxMask={TilePxMask}.");
        }
    }

    /// <summary>
    /// Computes the Web Mercator tile pyramid zoom level and tile column/row bounds that fully cover
    /// a projected viewport using a 17×17 inverse-projection sample grid (capturing conic parallel curvature).
    /// </summary>
    public static ProjectedTilePlan? ComputeProjectedTilePlan(
        SpatialEnvelope frameExtent,
        string targetCrs,
        double frameWidth,
        double frameHeight,
        int maxTilesPerFrame,
        int maxZoom,
        int minZoom = 1)
    {
        if (!frameExtent.IsValid ||
            string.IsNullOrWhiteSpace(targetCrs) ||
            frameWidth < 4.0 ||
            frameHeight < 4.0 ||
            !ProjectionFallback.CanProject(targetCrs))
        {
            return null;
        }

        const int probeSteps = 16;
        double spanX = frameExtent.MaxX - frameExtent.MinX;
        double spanY = frameExtent.MaxY - frameExtent.MinY;
        if (spanX <= 0.0 || spanY <= 0.0)
        {
            return null;
        }

        double minMx = double.PositiveInfinity;
        double minMy = double.PositiveInfinity;
        double maxMx = double.NegativeInfinity;
        double maxMy = double.NegativeInfinity;
        int validCount = 0;

        for (int gy = 0; gy <= probeSteps; gy++)
        {
            double v = gy / (double)probeSteps;
            double mapY = frameExtent.MaxY - v * spanY;
            for (int gx = 0; gx <= probeSteps; gx++)
            {
                double u = gx / (double)probeSteps;
                double mapX = frameExtent.MinX + u * spanX;
                if (!ProjectionFallback.TryInverseProjectPoint(targetCrs, mapX, mapY, out double lon, out double lat))
                {
                    continue;
                }

                if (!double.IsFinite(lon) || !double.IsFinite(lat) ||
                    lon < -180.0 || lon > 180.0 || lat < -90.0 || lat > 90.0)
                {
                    continue;
                }

                double clampedLat = Math.Clamp(lat, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude);
                (double mx, double my) = RoiResolver.LonLatToWebMercator(lon, clampedLat);
                if (!double.IsFinite(mx) || !double.IsFinite(my))
                {
                    continue;
                }

                if (mx < minMx) minMx = mx;
                if (mx > maxMx) maxMx = mx;
                if (my < minMy) minMy = my;
                if (my > maxMy) maxMy = my;
                validCount++;
            }
        }

        if (validCount < 4 || minMx >= maxMx || minMy >= maxMy)
        {
            return null;
        }

        // Estimate local Web Mercator meters-per-pixel near viewport center so conic rotation does not under-zoom.
        double targetRes = EstimateCenterMercatorResolution(frameExtent, targetCrs, frameWidth, frameHeight, minMx, minMy, maxMx, maxMy);
        int clampedMinZoom = Math.Clamp(minZoom, 1, 20);
        int clampedMaxZoom = Math.Clamp(maxZoom, clampedMinZoom, 20);
        int idealZoom = (int)Math.Round(Math.Log2(FullWorldMeters / (TilePx * Math.Max(0.1, targetRes))));
        idealZoom = Math.Clamp(idealZoom, clampedMinZoom, clampedMaxZoom);

        // Pad bounds slightly by 0.25% so curved arc extrema between probe samples never clip a border tile.
        double padMx = (maxMx - minMx) * 0.0025;
        double padMy = (maxMy - minMy) * 0.0025;
        double queryMinMx = Math.Clamp(minMx - padMx, -HalfWorldMeters, HalfWorldMeters);
        double queryMaxMx = Math.Clamp(maxMx + padMx, -HalfWorldMeters, HalfWorldMeters);
        double queryMinMy = Math.Clamp(minMy - padMy, -HalfWorldMeters, HalfWorldMeters);
        double queryMaxMy = Math.Clamp(maxMy + padMy, -HalfWorldMeters, HalfWorldMeters);

        int safeMaxTiles = Math.Max(1, maxTilesPerFrame);
        int z = idealZoom;
        int minCol = 0, maxCol = 0, minRow = 0, maxRow = 0;

        for (; z >= clampedMinZoom; z--)
        {
            long n = 1L << z;
            double tileMeters = FullWorldMeters / n;
            minCol = (int)Math.Clamp((long)Math.Floor((queryMinMx + HalfWorldMeters) / tileMeters), 0, n - 1);
            maxCol = (int)Math.Clamp((long)Math.Floor((queryMaxMx + HalfWorldMeters) / tileMeters), 0, n - 1);
            minRow = (int)Math.Clamp((long)Math.Floor((HalfWorldMeters - queryMaxMy) / tileMeters), 0, n - 1);
            maxRow = (int)Math.Clamp((long)Math.Floor((HalfWorldMeters - queryMinMy) / tileMeters), 0, n - 1);

            long count = (long)(maxCol - minCol + 1) * (maxRow - minRow + 1);
            if (count <= safeMaxTiles)
            {
                return new ProjectedTilePlan(z, minCol, maxCol, minRow, maxRow, minMx, minMy, maxMx, maxMy);
            }

            if (z == clampedMinZoom)
            {
                if (clampedMinZoom > 1)
                {
                    return null;
                }

                break;
            }
        }

        return new ProjectedTilePlan(z, minCol, maxCol, minRow, maxRow, minMx, minMy, maxMx, maxMy);
    }

    /// <summary>
    /// Resamples Web Mercator 256×256 RGB24 tiles seamlessly onto a projected viewport bitmap
    /// using coarse-grid ellipsoidal inverse projection + cross-tile bilinear interpolation.
    /// </summary>
    public static ResampledBgraImage ResampleWebMercatorTilesToProjected(
        SpatialEnvelope frameExtent,
        string targetCrs,
        int outWidth,
        int outHeight,
        ProjectedTilePlan plan,
        Func<int, int, DecodedRgbImage?> tileLookup,
        int gridStepPx = DefaultGridStepPx,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tileLookup);
        if (outWidth <= 0 || outHeight <= 0 || !frameExtent.IsValid || string.IsNullOrWhiteSpace(targetCrs))
        {
            return new ResampledBgraImage(Math.Max(1, outWidth), Math.Max(1, outHeight), new byte[Math.Max(1, outWidth) * Math.Max(1, outHeight) * 4], 0);
        }

        cancellationToken.ThrowIfCancellationRequested();

        int step = Math.Clamp(gridStepPx, 4, 64);
        int[] colX = BuildGridAxis(outWidth, step);
        int[] rowY = BuildGridAxis(outHeight, step);
        int gCols = colX.Length;
        int gRows = rowY.Length;

        long nTiles = 1L << plan.Zoom;
        double worldPx = nTiles * (double)TilePx;
        double invFullWorld = 1.0 / FullWorldMeters;
        double spanX = frameExtent.MaxX - frameExtent.MinX;
        double spanY = frameExtent.MaxY - frameExtent.MinY;

        double[] gridGpx = new double[gCols * gRows];
        double[] gridGpy = new double[gCols * gRows];
        bool[] gridValid = new bool[gCols * gRows];

        int obsMinCol = plan.MinCol;
        int obsMaxCol = plan.MaxCol;
        int obsMinRow = plan.MinRow;
        int obsMaxRow = plan.MaxRow;

        for (int gy = 0; gy < gRows; gy++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double v = (rowY[gy] + 0.5) / outHeight;
            double mapY = frameExtent.MaxY - v * spanY;
            int rowBase = gy * gCols;

            for (int gx = 0; gx < gCols; gx++)
            {
                double u = (colX[gx] + 0.5) / outWidth;
                double mapX = frameExtent.MinX + u * spanX;
                int idx = rowBase + gx;

                if (TryProjectMapPointToGlobalMercatorPx(targetCrs, mapX, mapY, worldPx, invFullWorld, out double gpx, out double gpy))
                {
                    gridGpx[idx] = gpx;
                    gridGpy[idx] = gpy;
                    gridValid[idx] = true;

                    int tc = (int)Math.Clamp((long)Math.Floor(gpx / TilePx), 0, nTiles - 1);
                    int tr = (int)Math.Clamp((long)Math.Floor(gpy / TilePx), 0, nTiles - 1);
                    if (tc < obsMinCol) obsMinCol = tc;
                    if (tc > obsMaxCol) obsMaxCol = tc;
                    if (tr < obsMinRow) obsMinRow = tr;
                    if (tr > obsMaxRow) obsMaxRow = tr;
                }
            }
        }

        // Materialize lookup table for all relevant tiles (including any border tile touched by coarse grid).
        int lookupMinCol = Math.Max(0, Math.Min(plan.MinCol, obsMinCol));
        int lookupMaxCol = (int)Math.Min(nTiles - 1, Math.Max(plan.MaxCol, obsMaxCol));
        int lookupMinRow = Math.Max(0, Math.Min(plan.MinRow, obsMinRow));
        int lookupMaxRow = (int)Math.Min(nTiles - 1, Math.Max(plan.MaxRow, obsMaxRow));

        int lookupCols = lookupMaxCol - lookupMinCol + 1;
        int lookupRows = lookupMaxRow - lookupMinRow + 1;
        if (lookupCols <= 0 || lookupRows <= 0 || (long)lookupCols * lookupRows > 4096)
        {
            lookupMinCol = plan.MinCol;
            lookupMaxCol = plan.MaxCol;
            lookupMinRow = plan.MinRow;
            lookupMaxRow = plan.MaxRow;
            lookupCols = Math.Max(1, lookupMaxCol - lookupMinCol + 1);
            lookupRows = Math.Max(1, lookupMaxRow - lookupMinRow + 1);
        }

        byte[]?[] tileRgbTable = new byte[]?[lookupCols * lookupRows];
        int availableTiles = 0;
        for (int r = lookupMinRow; r <= lookupMaxRow; r++)
        {
            int rOff = (r - lookupMinRow) * lookupCols;
            for (int c = lookupMinCol; c <= lookupMaxCol; c++)
            {
                DecodedRgbImage? img = tileLookup(c, r);
                if (img is { Width: TilePx, Height: TilePx } validImg &&
                    validImg.Rgb24Pixels.Length >= TilePx * TilePx * 3)
                {
                    tileRgbTable[rOff + (c - lookupMinCol)] = validImg.Rgb24Pixels;
                    availableTiles++;
                }
            }
        }

        byte[] bgra = new byte[checked(outWidth * outHeight * 4)];
        if (availableTiles == 0)
        {
            return new ResampledBgraImage(outWidth, outHeight, bgra, 0);
        }

        int totalCovered = 0;
        double antimeridianJumpThreshold = worldPx * 0.5;
        long worldPxLimit = nTiles * TilePx;

        void ProcessBand(int gy)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int localCovered = 0;
            int y0 = rowY[gy];
            int y1 = rowY[gy + 1];
            int yEnd = (gy == gRows - 2) ? outHeight : y1;
            double invDy = y1 > y0 ? 1.0 / (y1 - y0) : 0.0;

            int topRowIdx = gy * gCols;
            int botRowIdx = (gy + 1) * gCols;

            for (int gx = 0; gx < gCols - 1; gx++)
            {
                int x0 = colX[gx];
                int x1 = colX[gx + 1];
                int xEnd = (gx == gCols - 2) ? outWidth : x1;
                double invDx = x1 > x0 ? 1.0 / (x1 - x0) : 0.0;

                int iTl = topRowIdx + gx;
                int iTr = iTl + 1;
                int iBl = botRowIdx + gx;
                int iBr = iBl + 1;

                bool cellValid = gridValid[iTl] && gridValid[iTr] && gridValid[iBl] && gridValid[iBr];
                if (cellValid)
                {
                    double tlX = gridGpx[iTl], tlY = gridGpy[iTl];
                    double trX = gridGpx[iTr], trY = gridGpy[iTr];
                    double blX = gridGpx[iBl], blY = gridGpy[iBl];
                    double brX = gridGpx[iBr], brY = gridGpy[iBr];

                    bool wrapsAntimeridian =
                        Math.Abs(trX - tlX) > antimeridianJumpThreshold ||
                        Math.Abs(brX - blX) > antimeridianJumpThreshold ||
                        Math.Abs(blX - tlX) > antimeridianJumpThreshold ||
                        Math.Abs(brX - trX) > antimeridianJumpThreshold;

                    if (!wrapsAntimeridian)
                    {
                        for (int py = y0; py < yEnd; py++)
                        {
                            double ty = (py - y0) * invDy;
                            double leftX = tlX + (blX - tlX) * ty;
                            double leftY = tlY + (blY - tlY) * ty;
                            double rightX = trX + (brX - trX) * ty;
                            double rightY = trY + (brY - trY) * ty;

                            double stepX = (rightX - leftX) * invDx;
                            double stepY = (rightY - leftY) * invDx;
                            double gpx = leftX;
                            double gpy = leftY;

                            int dstOffset = (py * outWidth + x0) * 4;
                            for (int px = x0; px < xEnd; px++)
                            {
                                if (SampleTilePyramidBilinear(
                                        gpx, gpy, worldPxLimit,
                                        tileRgbTable, lookupMinCol, lookupMaxCol, lookupMinRow, lookupMaxRow, lookupCols,
                                        out byte r, out byte g, out byte b))
                                {
                                    bgra[dstOffset] = b;
                                    bgra[dstOffset + 1] = g;
                                    bgra[dstOffset + 2] = r;
                                    bgra[dstOffset + 3] = 255;
                                    localCovered++;
                                }

                                dstOffset += 4;
                                gpx += stepX;
                                gpy += stepY;
                            }
                        }

                        continue;
                    }
                }

                // Exact per-pixel inverse projection fallback for cells straddling domain borders or antimeridian.
                for (int py = y0; py < yEnd; py++)
                {
                    double v = (py + 0.5) / outHeight;
                    double mapY = frameExtent.MaxY - v * spanY;
                    int dstOffset = (py * outWidth + x0) * 4;

                    for (int px = x0; px < xEnd; px++)
                    {
                        double u = (px + 0.5) / outWidth;
                        double mapX = frameExtent.MinX + u * spanX;
                        if (TryProjectMapPointToGlobalMercatorPx(targetCrs, mapX, mapY, worldPx, invFullWorld, out double gpx, out double gpy) &&
                            SampleTilePyramidBilinear(
                                gpx, gpy, worldPxLimit,
                                tileRgbTable, lookupMinCol, lookupMaxCol, lookupMinRow, lookupMaxRow, lookupCols,
                                out byte r, out byte g, out byte b))
                        {
                            bgra[dstOffset] = b;
                            bgra[dstOffset + 1] = g;
                            bgra[dstOffset + 2] = r;
                            bgra[dstOffset + 3] = 255;
                            localCovered++;
                        }

                        dstOffset += 4;
                    }
                }
            }

            if (localCovered > 0)
            {
                Interlocked.Add(ref totalCovered, localCovered);
            }
        }

        if (gRows - 1 >= 4 && outWidth * outHeight >= 16384)
        {
            Parallel.For(0, gRows - 1, new ParallelOptions { CancellationToken = cancellationToken }, ProcessBand);
        }
        else if (gRows >= 2 && gCols >= 2)
        {
            for (int gy = 0; gy < gRows - 1; gy++)
            {
                ProcessBand(gy);
            }
        }
        else
        {
            // Degenerate 1-pixel width or height fallback.
            for (int py = 0; py < outHeight; py++)
            {
                double v = (py + 0.5) / outHeight;
                double mapY = frameExtent.MaxY - v * spanY;
                for (int px = 0; px < outWidth; px++)
                {
                    double u = (px + 0.5) / outWidth;
                    double mapX = frameExtent.MinX + u * spanX;
                    if (TryProjectMapPointToGlobalMercatorPx(targetCrs, mapX, mapY, worldPx, invFullWorld, out double gpx, out double gpy) &&
                        SampleTilePyramidBilinear(
                            gpx, gpy, worldPxLimit,
                            tileRgbTable, lookupMinCol, lookupMaxCol, lookupMinRow, lookupMaxRow, lookupCols,
                            out byte r, out byte g, out byte b))
                    {
                        int dst = (py * outWidth + px) * 4;
                        bgra[dst] = b;
                        bgra[dst + 1] = g;
                        bgra[dst + 2] = r;
                        bgra[dst + 3] = 255;
                        totalCovered++;
                    }
                }
            }
        }

        return new ResampledBgraImage(outWidth, outHeight, bgra, totalCovered);
    }

    /// <summary>
    /// Resamples a georeferenced Sentinel-2 / Landsat / Wayback static RGB24 snapshot (EPSG:4326 or EPSG:3857)
    /// seamlessly onto a projected viewport bitmap via coarse-grid inverse projection + bilinear sampling.
    /// Pixels outside the snapshot footprint remain transparent (alpha = 0).
    /// </summary>
    public static ResampledBgraImage ResampleStaticSnapshotToProjected(
        SpatialEnvelope frameExtent,
        string targetCrs,
        int outWidth,
        int outHeight,
        DecodedRgbImage sourceImage,
        GeoBoundingBox sourceWgsBbox,
        bool sourceIsWebMercator,
        int gridStepPx = DefaultGridStepPx,
        CancellationToken cancellationToken = default)
    {
        if (outWidth <= 0 || outHeight <= 0 ||
            !frameExtent.IsValid ||
            !sourceWgsBbox.IsValid ||
            string.IsNullOrWhiteSpace(targetCrs) ||
            sourceImage.Width <= 0 ||
            sourceImage.Height <= 0 ||
            sourceImage.Rgb24Pixels.Length < sourceImage.Width * sourceImage.Height * 3 ||
            !ProjectionFallback.CanProject(targetCrs))
        {
            return new ResampledBgraImage(Math.Max(1, outWidth), Math.Max(1, outHeight), new byte[Math.Max(1, outWidth) * Math.Max(1, outHeight) * 4], 0);
        }

        cancellationToken.ThrowIfCancellationRequested();

        int srcW = sourceImage.Width;
        int srcH = sourceImage.Height;
        byte[] srcRgb = sourceImage.Rgb24Pixels;

        double srcMinX, srcMinY, srcMaxX, srcMaxY;
        if (sourceIsWebMercator)
        {
            double clampedMinLat = Math.Clamp(sourceWgsBbox.MinLat, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude);
            double clampedMaxLat = Math.Clamp(sourceWgsBbox.MaxLat, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude);
            (srcMinX, srcMinY) = RoiResolver.LonLatToWebMercator(sourceWgsBbox.MinLon, clampedMinLat);
            (srcMaxX, srcMaxY) = RoiResolver.LonLatToWebMercator(sourceWgsBbox.MaxLon, clampedMaxLat);
        }
        else
        {
            srcMinX = sourceWgsBbox.MinLon;
            srcMinY = sourceWgsBbox.MinLat;
            srcMaxX = sourceWgsBbox.MaxLon;
            srcMaxY = sourceWgsBbox.MaxLat;
        }

        double srcSpanX = srcMaxX - srcMinX;
        double srcSpanY = srcMaxY - srcMinY;
        if (srcSpanX <= 1e-12 || srcSpanY <= 1e-12)
        {
            return new ResampledBgraImage(outWidth, outHeight, new byte[checked(outWidth * outHeight * 4)], 0);
        }

        double invSrcSpanX = srcW / srcSpanX;
        double invSrcSpanY = srcH / srcSpanY;

        int step = Math.Clamp(gridStepPx, 4, 64);
        int[] colX = BuildGridAxis(outWidth, step);
        int[] rowY = BuildGridAxis(outHeight, step);
        int gCols = colX.Length;
        int gRows = rowY.Length;

        double spanX = frameExtent.MaxX - frameExtent.MinX;
        double spanY = frameExtent.MaxY - frameExtent.MinY;

        double[] gridSx = new double[gCols * gRows];
        double[] gridSy = new double[gCols * gRows];
        bool[] gridValid = new bool[gCols * gRows];

        bool TryMapToSnapshotPixel(double mapX, double mapY, out double spx, out double spy)
        {
            spx = 0;
            spy = 0;
            if (!ProjectionFallback.TryInverseProjectPoint(targetCrs, mapX, mapY, out double lon, out double lat) ||
                !double.IsFinite(lon) || !double.IsFinite(lat) ||
                lon < -180.0 || lon > 180.0 || lat < -90.0 || lat > 90.0)
            {
                return false;
            }

            if (sourceIsWebMercator)
            {
                if (Math.Abs(lat) > GeoBoundingBox.MaxMercatorLatitude)
                {
                    return false;
                }

                (double mx, double my) = RoiResolver.LonLatToWebMercator(lon, lat);
                spx = (mx - srcMinX) * invSrcSpanX;
                spy = (srcMaxY - my) * invSrcSpanY;
            }
            else
            {
                spx = (lon - srcMinX) * invSrcSpanX;
                spy = (srcMaxY - lat) * invSrcSpanY;
            }

            return double.IsFinite(spx) && double.IsFinite(spy);
        }

        for (int gy = 0; gy < gRows; gy++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double v = (rowY[gy] + 0.5) / outHeight;
            double mapY = frameExtent.MaxY - v * spanY;
            int rowBase = gy * gCols;

            for (int gx = 0; gx < gCols; gx++)
            {
                double u = (colX[gx] + 0.5) / outWidth;
                double mapX = frameExtent.MinX + u * spanX;
                int idx = rowBase + gx;
                if (TryMapToSnapshotPixel(mapX, mapY, out double spx, out double spy))
                {
                    gridSx[idx] = spx;
                    gridSy[idx] = spy;
                    gridValid[idx] = true;
                }
            }
        }

        byte[] bgra = new byte[checked(outWidth * outHeight * 4)];
        int totalCovered = 0;
        double wrapJumpThreshold = sourceIsWebMercator ? HalfWorldMeters * invSrcSpanX : 180.0 * invSrcSpanX;

        void ProcessBand(int gy)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int localCovered = 0;
            int y0 = rowY[gy];
            int y1 = rowY[gy + 1];
            int yEnd = (gy == gRows - 2) ? outHeight : y1;
            double invDy = y1 > y0 ? 1.0 / (y1 - y0) : 0.0;

            int topRowIdx = gy * gCols;
            int botRowIdx = (gy + 1) * gCols;

            for (int gx = 0; gx < gCols - 1; gx++)
            {
                int x0 = colX[gx];
                int x1 = colX[gx + 1];
                int xEnd = (gx == gCols - 2) ? outWidth : x1;
                double invDx = x1 > x0 ? 1.0 / (x1 - x0) : 0.0;

                int iTl = topRowIdx + gx;
                int iTr = iTl + 1;
                int iBl = botRowIdx + gx;
                int iBr = iBl + 1;

                bool cellValid = gridValid[iTl] && gridValid[iTr] && gridValid[iBl] && gridValid[iBr];
                if (cellValid)
                {
                    double tlX = gridSx[iTl], tlY = gridSy[iTl];
                    double trX = gridSx[iTr], trY = gridSy[iTr];
                    double blX = gridSx[iBl], blY = gridSy[iBl];
                    double brX = gridSx[iBr], brY = gridSy[iBr];

                    bool wraps =
                        Math.Abs(trX - tlX) > wrapJumpThreshold ||
                        Math.Abs(brX - blX) > wrapJumpThreshold ||
                        Math.Abs(blX - tlX) > wrapJumpThreshold ||
                        Math.Abs(brX - trX) > wrapJumpThreshold;

                    if (!wraps)
                    {
                        // Quick cell-level reject if all 4 corners lie cleanly outside the same side of the snapshot.
                        if ((tlX < 0 && trX < 0 && blX < 0 && brX < 0) ||
                            (tlX > srcW && trX > srcW && blX > srcW && brX > srcW) ||
                            (tlY < 0 && trY < 0 && blY < 0 && brY < 0) ||
                            (tlY > srcH && trY > srcH && blY > srcH && brY > srcH))
                        {
                            continue;
                        }

                        for (int py = y0; py < yEnd; py++)
                        {
                            double ty = (py - y0) * invDy;
                            double leftX = tlX + (blX - tlX) * ty;
                            double leftY = tlY + (blY - tlY) * ty;
                            double rightX = trX + (brX - trX) * ty;
                            double rightY = trY + (brY - trY) * ty;

                            double stepX = (rightX - leftX) * invDx;
                            double stepY = (rightY - leftY) * invDx;
                            double spx = leftX;
                            double spy = leftY;

                            int dstOffset = (py * outWidth + x0) * 4;
                            for (int px = x0; px < xEnd; px++)
                            {
                                if (SampleSingleImageBilinear(srcRgb, srcW, srcH, spx, spy, out byte r, out byte g, out byte b))
                                {
                                    bgra[dstOffset] = b;
                                    bgra[dstOffset + 1] = g;
                                    bgra[dstOffset + 2] = r;
                                    bgra[dstOffset + 3] = 255;
                                    localCovered++;
                                }

                                dstOffset += 4;
                                spx += stepX;
                                spy += stepY;
                            }
                        }

                        continue;
                    }
                }

                for (int py = y0; py < yEnd; py++)
                {
                    double v = (py + 0.5) / outHeight;
                    double mapY = frameExtent.MaxY - v * spanY;
                    int dstOffset = (py * outWidth + x0) * 4;

                    for (int px = x0; px < xEnd; px++)
                    {
                        double u = (px + 0.5) / outWidth;
                        double mapX = frameExtent.MinX + u * spanX;
                        if (TryMapToSnapshotPixel(mapX, mapY, out double spx, out double spy) &&
                            SampleSingleImageBilinear(srcRgb, srcW, srcH, spx, spy, out byte r, out byte g, out byte b))
                        {
                            bgra[dstOffset] = b;
                            bgra[dstOffset + 1] = g;
                            bgra[dstOffset + 2] = r;
                            bgra[dstOffset + 3] = 255;
                            localCovered++;
                        }

                        dstOffset += 4;
                    }
                }
            }

            if (localCovered > 0)
            {
                Interlocked.Add(ref totalCovered, localCovered);
            }
        }

        if (gRows - 1 >= 4 && outWidth * outHeight >= 16384)
        {
            Parallel.For(0, gRows - 1, new ParallelOptions { CancellationToken = cancellationToken }, ProcessBand);
        }
        else if (gRows >= 2 && gCols >= 2)
        {
            for (int gy = 0; gy < gRows - 1; gy++)
            {
                ProcessBand(gy);
            }
        }
        else
        {
            for (int py = 0; py < outHeight; py++)
            {
                double v = (py + 0.5) / outHeight;
                double mapY = frameExtent.MaxY - v * spanY;
                for (int px = 0; px < outWidth; px++)
                {
                    double u = (px + 0.5) / outWidth;
                    double mapX = frameExtent.MinX + u * spanX;
                    if (TryMapToSnapshotPixel(mapX, mapY, out double spx, out double spy) &&
                        SampleSingleImageBilinear(srcRgb, srcW, srcH, spx, spy, out byte r, out byte g, out byte b))
                    {
                        int dst = (py * outWidth + px) * 4;
                        bgra[dst] = b;
                        bgra[dst + 1] = g;
                        bgra[dst + 2] = r;
                        bgra[dst + 3] = 255;
                        totalCovered++;
                    }
                }
            }
        }

        return new ResampledBgraImage(outWidth, outHeight, bgra, totalCovered);
    }

    private static double EstimateCenterMercatorResolution(
        SpatialEnvelope extent,
        string targetCrs,
        double frameWidth,
        double frameHeight,
        double minMx,
        double minMy,
        double maxMx,
        double maxMy)
    {
        double fallback = Math.Min(
            Math.Max(1.0, maxMx - minMx) / Math.Max(1.0, frameWidth),
            Math.Max(1.0, maxMy - minMy) / Math.Max(1.0, frameHeight));

        double cx = (extent.MinX + extent.MaxX) * 0.5;
        double cy = (extent.MinY + extent.MaxY) * 0.5;
        double dx = (extent.MaxX - extent.MinX) * 0.05;
        double dy = (extent.MaxY - extent.MinY) * 0.05;

        if (!ProjectionFallback.TryInverseProjectPoint(targetCrs, cx - dx, cy, out double lonL, out double latL) ||
            !ProjectionFallback.TryInverseProjectPoint(targetCrs, cx + dx, cy, out double lonR, out double latR) ||
            !ProjectionFallback.TryInverseProjectPoint(targetCrs, cx, cy - dy, out double lonB, out double latB) ||
            !ProjectionFallback.TryInverseProjectPoint(targetCrs, cx, cy + dy, out double lonT, out double latT))
        {
            return fallback;
        }

        (double mxL, double myL) = RoiResolver.LonLatToWebMercator(lonL, Math.Clamp(latL, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude));
        (double mxR, double myR) = RoiResolver.LonLatToWebMercator(lonR, Math.Clamp(latR, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude));
        (double mxB, double myB) = RoiResolver.LonLatToWebMercator(lonB, Math.Clamp(latB, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude));
        (double mxT, double myT) = RoiResolver.LonLatToWebMercator(lonT, Math.Clamp(latT, -GeoBoundingBox.MaxMercatorLatitude, GeoBoundingBox.MaxMercatorLatitude));

        double distX = double.Hypot(mxR - mxL, myR - myL);
        double distY = double.Hypot(mxT - mxB, myT - myB);
        double pxSpanX = frameWidth * 0.10;
        double pxSpanY = frameHeight * 0.10;

        if (distX > 0 && distY > 0 && pxSpanX > 0 && pxSpanY > 0 &&
            double.IsFinite(distX) && double.IsFinite(distY))
        {
            double localRes = Math.Min(distX / pxSpanX, distY / pxSpanY);
            if (double.IsFinite(localRes) && localRes > 0.01)
            {
                return localRes;
            }
        }

        return fallback;
    }

    private static bool TryProjectMapPointToGlobalMercatorPx(
        string targetCrs,
        double mapX,
        double mapY,
        double worldPx,
        double invFullWorld,
        out double gpx,
        out double gpy)
    {
        gpx = 0;
        gpy = 0;
        if (!ProjectionFallback.TryInverseProjectPoint(targetCrs, mapX, mapY, out double lon, out double lat) ||
            !double.IsFinite(lon) || !double.IsFinite(lat) ||
            lon < -180.0 || lon > 180.0 ||
            Math.Abs(lat) > GeoBoundingBox.MaxMercatorLatitude)
        {
            return false;
        }

        (double mx, double my) = RoiResolver.LonLatToWebMercator(lon, lat);
        gpx = (mx + HalfWorldMeters) * invFullWorld * worldPx;
        gpy = (HalfWorldMeters - my) * invFullWorld * worldPx;
        return double.IsFinite(gpx) && double.IsFinite(gpy);
    }

    private static bool SampleTilePyramidBilinear(
        double gpx,
        double gpy,
        long worldPxLimit,
        byte[]?[] tileRgbTable,
        int minCol,
        int maxCol,
        int minRow,
        int maxRow,
        int lookupCols,
        out byte r,
        out byte g,
        out byte b)
    {
        r = g = b = 0;
        if (gpx < 0.0 || gpx > worldPxLimit || gpy < 0.0 || gpy > worldPxLimit)
        {
            return false;
        }

        double sx = gpx - 0.5;
        double sy = gpy - 0.5;
        long ix0 = (long)Math.Floor(sx);
        long iy0 = (long)Math.Floor(sy);
        double fx = sx - ix0;
        double fy = sy - iy0;

        // Fast interior path: all 4 bilinear corners reside inside a single TilePx×TilePx tile.
        if (ix0 >= 0 && iy0 >= 0)
        {
            int lx0 = (int)(ix0 & TilePxMask);
            int ly0 = (int)(iy0 & TilePxMask);
            if (lx0 < TilePxMask && ly0 < TilePxMask)
            {
                int col0 = (int)(ix0 >> TilePxShift);
                int row0 = (int)(iy0 >> TilePxShift);
                if (col0 >= minCol && col0 <= maxCol && row0 >= minRow && row0 <= maxRow)
                {
                    byte[]? tile = tileRgbTable[(row0 - minRow) * lookupCols + (col0 - minCol)];
                    if (tile is not null)
                    {
                        double omx = 1.0 - fx;
                        double omy = 1.0 - fy;
                        double w00 = omx * omy;
                        double w10 = fx * omy;
                        double w01 = omx * fy;
                        double w11 = fx * fy;

                        int i00 = (ly0 * TilePx + lx0) * 3;
                        int i10 = i00 + 3;
                        int i01 = i00 + (TilePx * 3);
                        int i11 = i01 + 3;

                        r = ClampByte(tile[i00] * w00 + tile[i10] * w10 + tile[i01] * w01 + tile[i11] * w11);
                        g = ClampByte(tile[i00 + 1] * w00 + tile[i10 + 1] * w10 + tile[i01 + 1] * w01 + tile[i11 + 1] * w11);
                        b = ClampByte(tile[i00 + 2] * w00 + tile[i10 + 2] * w10 + tile[i01 + 2] * w01 + tile[i11 + 2] * w11);
                        return true;
                    }
                }

                return false;
            }
        }

        // Cross-tile / border bilinear path with graceful weight renormalization if a neighbor tile is absent.
        double omxB = 1.0 - fx;
        double omyB = 1.0 - fy;
        double rSum = 0.0, gSum = 0.0, bSum = 0.0, wSum = 0.0;

        AccumulateTileSample(ix0, iy0, omxB * omyB, worldPxLimit, tileRgbTable, minCol, maxCol, minRow, maxRow, lookupCols, ref rSum, ref gSum, ref bSum, ref wSum);
        AccumulateTileSample(ix0 + 1, iy0, fx * omyB, worldPxLimit, tileRgbTable, minCol, maxCol, minRow, maxRow, lookupCols, ref rSum, ref gSum, ref bSum, ref wSum);
        AccumulateTileSample(ix0, iy0 + 1, omxB * fy, worldPxLimit, tileRgbTable, minCol, maxCol, minRow, maxRow, lookupCols, ref rSum, ref gSum, ref bSum, ref wSum);
        AccumulateTileSample(ix0 + 1, iy0 + 1, fx * fy, worldPxLimit, tileRgbTable, minCol, maxCol, minRow, maxRow, lookupCols, ref rSum, ref gSum, ref bSum, ref wSum);

        if (wSum <= 1e-6)
        {
            return false;
        }

        double invW = 1.0 / wSum;
        r = ClampByte(rSum * invW);
        g = ClampByte(gSum * invW);
        b = ClampByte(bSum * invW);
        return true;
    }

    private static void AccumulateTileSample(
        long ix,
        long iy,
        double weight,
        long worldPxLimit,
        byte[]?[] tileRgbTable,
        int minCol,
        int maxCol,
        int minRow,
        int maxRow,
        int lookupCols,
        ref double rSum,
        ref double gSum,
        ref double bSum,
        ref double wSum)
    {
        if (weight <= 0.0 || iy < 0 || iy >= worldPxLimit)
        {
            return;
        }

        // Wrap X modulo world width so tile boundaries at +-180 deg remain continuous.
        long wrappedX = ix;
        if (wrappedX < 0) wrappedX += worldPxLimit;
        else if (wrappedX >= worldPxLimit) wrappedX -= worldPxLimit;
        if (wrappedX < 0 || wrappedX >= worldPxLimit)
        {
            return;
        }

        int col = (int)(wrappedX >> TilePxShift);
        int row = (int)(iy >> TilePxShift);
        if (col < minCol || col > maxCol || row < minRow || row > maxRow)
        {
            return;
        }

        byte[]? tile = tileRgbTable[(row - minRow) * lookupCols + (col - minCol)];
        if (tile is null)
        {
            return;
        }

        int lx = (int)(wrappedX & TilePxMask);
        int ly = (int)(iy & TilePxMask);
        int idx = (ly * TilePx + lx) * 3;
        rSum += tile[idx] * weight;
        gSum += tile[idx + 1] * weight;
        bSum += tile[idx + 2] * weight;
        wSum += weight;
    }

    private static bool SampleSingleImageBilinear(
        byte[] srcRgb,
        int srcW,
        int srcH,
        double spx,
        double spy,
        out byte r,
        out byte g,
        out byte b)
    {
        r = g = b = 0;
        if (spx < 0.0 || spx > srcW || spy < 0.0 || spy > srcH)
        {
            return false;
        }

        double sx = Math.Clamp(spx - 0.5, 0.0, srcW - 1.0);
        double sy = Math.Clamp(spy - 0.5, 0.0, srcH - 1.0);
        int ix0 = (int)Math.Floor(sx);
        int iy0 = (int)Math.Floor(sy);
        int ix1 = Math.Min(ix0 + 1, srcW - 1);
        int iy1 = Math.Min(iy0 + 1, srcH - 1);

        double fx = sx - ix0;
        double fy = sy - iy0;
        double omx = 1.0 - fx;
        double omy = 1.0 - fy;

        double w00 = omx * omy;
        double w10 = fx * omy;
        double w01 = omx * fy;
        double w11 = fx * fy;

        int row0 = iy0 * srcW;
        int row1 = iy1 * srcW;
        int i00 = (row0 + ix0) * 3;
        int i10 = (row0 + ix1) * 3;
        int i01 = (row1 + ix0) * 3;
        int i11 = (row1 + ix1) * 3;

        r = ClampByte(srcRgb[i00] * w00 + srcRgb[i10] * w10 + srcRgb[i01] * w01 + srcRgb[i11] * w11);
        g = ClampByte(srcRgb[i00 + 1] * w00 + srcRgb[i10 + 1] * w10 + srcRgb[i01 + 1] * w01 + srcRgb[i11 + 1] * w11);
        b = ClampByte(srcRgb[i00 + 2] * w00 + srcRgb[i10 + 2] * w10 + srcRgb[i01 + 2] * w01 + srcRgb[i11 + 2] * w11);
        return true;
    }

    private static int[] BuildGridAxis(int size, int step)
    {
        if (size <= 1)
        {
            return [0];
        }

        int last = size - 1;
        int count = (last + step - 1) / step + 1;
        int[] axis = new int[count];
        for (int i = 0; i < count - 1; i++)
        {
            axis[i] = i * step;
        }

        axis[count - 1] = last;
        return axis;
    }

    private static byte ClampByte(double value)
    {
        int v = (int)(value + 0.5);
        if (v <= 0) return 0;
        if (v >= 255) return 255;
        return (byte)v;
    }
}
