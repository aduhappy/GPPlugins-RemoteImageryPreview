using RemoteImageryPreview.Models;

namespace RemoteImageryPreview.Imaging;

/// <summary>
/// Pure-C#, zero-dependency RGB24 raster overlay drawer that composites WGS84 vector polylines/polygons
/// and an optional metric center target box + crosshair directly onto rendered preview imagery.
/// Works identically for EPSG:4326 and EPSG:3857 preview rasters without modifying GeoTIFF export bytes.
/// </summary>
public static class VectorOverlayRenderer
{
    public sealed record OverlayRing(IReadOnlyList<(double Lon, double Lat)> Points, bool IsClosed);

    /// <summary>
    /// Draws vector geometries and/or a metric center target box onto an encoded PNG image
    /// and returns a new PNG byte array. Never mutates input bytes.
    /// </summary>
    public static byte[] RenderOverlayOnPng(
        byte[] sourcePngBytes,
        GeoBoundingBox imageBboxWgs84,
        bool isWebMercatorProjection,
        IReadOnlyList<OverlayRing>? rings,
        double centerTargetBoxMeters,
        bool drawCrosshair)
    {
        bool hasRings = rings is { Count: > 0 };
        bool hasTarget = centerTargetBoxMeters > 0.0;
        if (!hasRings && !hasTarget && !drawCrosshair)
        {
            return sourcePngBytes;
        }

        DecodedRgbImage decoded = WicImageDecoder.DecodeToRgb24(sourcePngBytes);
        byte[] rgb = decoded.Rgb24Pixels;
        int w = decoded.Width;
        int h = decoded.Height;
        if (w < 8 || h < 8)
        {
            return sourcePngBytes;
        }

        // Compute image coordinate mapping (either linear WGS84 or EPSG:3857 meters)
        double minX, minY, maxX, maxY;
        if (isWebMercatorProjection)
        {
            (minX, minY) = Services.RoiResolver.LonLatToWebMercator(imageBboxWgs84.MinLon, imageBboxWgs84.MinLat);
            (maxX, maxY) = Services.RoiResolver.LonLatToWebMercator(imageBboxWgs84.MaxLon, imageBboxWgs84.MaxLat);
        }
        else
        {
            minX = imageBboxWgs84.MinLon;
            minY = imageBboxWgs84.MinLat;
            maxX = imageBboxWgs84.MaxLon;
            maxY = imageBboxWgs84.MaxLat;
        }

        double spanX = maxX - minX;
        double spanY = maxY - minY;
        if (spanX <= 1e-12 || spanY <= 1e-12)
        {
            return sourcePngBytes;
        }

        (int Px, int Py) ProjectToPixel(double lon, double lat)
        {
            double x, y;
            if (isWebMercatorProjection)
            {
                (x, y) = Services.RoiResolver.LonLatToWebMercator(lon, lat);
            }
            else
            {
                x = lon;
                y = lat;
            }

            int px = (int)Math.Round(((x - minX) / spanX) * (w - 1));
            int py = (int)Math.Round(((maxY - y) / spanY) * (h - 1));
            return (px, py);
        }

        // 1. Draw selected feature outlines (bright cyan with dark halo for high contrast on terrain/snow)
        if (hasRings)
        {
            foreach (OverlayRing ring in rings!)
            {
                if (ring.Points.Count == 0)
                {
                    continue;
                }

                if (ring.Points.Count == 1)
                {
                    var (px, py) = ProjectToPixel(ring.Points[0].Lon, ring.Points[0].Lat);
                    DrawCircleOutline(rgb, w, h, px, py, radius: 7, r: 0, g: 0, b: 0, alpha: 0.75);
                    DrawCircleOutline(rgb, w, h, px, py, radius: 6, r: 0, g: 245, b: 255, alpha: 0.95);
                    continue;
                }

                int segCount = ring.IsClosed ? ring.Points.Count : ring.Points.Count - 1;
                for (int i = 0; i < segCount; i++)
                {
                    var p0 = ring.Points[i];
                    var p1 = ring.Points[(i + 1) % ring.Points.Count];
                    var (x0, y0) = ProjectToPixel(p0.Lon, p0.Lat);
                    var (x1, y1) = ProjectToPixel(p1.Lon, p1.Lat);
                    DrawThickLine(rgb, w, h, x0, y0, x1, y1, radius: 2, r: 0, g: 0, b: 0, alpha: 0.55);
                    DrawThickLine(rgb, w, h, x0, y0, x1, y1, radius: 1, r: 0, g: 245, b: 255, alpha: 0.92);
                }
            }
        }

        // 2. Draw metric center target box (e.g., 50m x 50m bright orange-red square) & optional crosshair
        int cx = w / 2;
        int cy = h / 2;

        if (hasTarget)
        {
            double centerLatRad = imageBboxWgs84.CenterLat * Math.PI / 180.0;
            double cosLat = Math.Max(0.1, Math.Cos(centerLatRad));
            double halfLatDeg = (centerTargetBoxMeters * 0.5) / 111320.0;
            double halfLonDeg = (centerTargetBoxMeters * 0.5) / (111320.0 * cosLat);

            var (left, top) = ProjectToPixel(imageBboxWgs84.CenterLon - halfLonDeg, imageBboxWgs84.CenterLat + halfLatDeg);
            var (right, bottom) = ProjectToPixel(imageBboxWgs84.CenterLon + halfLonDeg, imageBboxWgs84.CenterLat - halfLatDeg);

            if (right - left < 6)
            {
                left = cx - 3;
                right = cx + 3;
            }

            if (bottom - top < 6)
            {
                top = cy - 3;
                bottom = cy + 3;
            }

            // Dark halo + bright amber-red frame
            DrawRectOutline(rgb, w, h, left, top, right, bottom, radius: 2, r: 0, g: 0, b: 0, alpha: 0.6);
            DrawRectOutline(rgb, w, h, left, top, right, bottom, radius: 1, r: 255, g: 82, b: 48, alpha: 0.95);
        }

        if (drawCrosshair)
        {
            int arm = Math.Clamp(Math.Min(w, h) / 18, 10, 26);
            int gap = 4;
            DrawThickLine(rgb, w, h, cx - arm, cy, cx - gap, cy, 1, 255, 230, 60, 0.9);
            DrawThickLine(rgb, w, h, cx + gap, cy, cx + arm, cy, 1, 255, 230, 60, 0.9);
            DrawThickLine(rgb, w, h, cx, cy - arm, cx, cy - gap, 1, 255, 230, 60, 0.9);
            DrawThickLine(rgb, w, h, cx, cy + gap, cx, cy + arm, 1, 255, 230, 60, 0.9);
        }

        return PurePngEncoder.EncodeRgb24(rgb, w, h);
    }

    private static void DrawRectOutline(
        byte[] rgb, int w, int h, int left, int top, int right, int bottom,
        int radius, byte r, byte g, byte b, double alpha)
    {
        DrawThickLine(rgb, w, h, left, top, right, top, radius, r, g, b, alpha);
        DrawThickLine(rgb, w, h, right, top, right, bottom, radius, r, g, b, alpha);
        DrawThickLine(rgb, w, h, right, bottom, left, bottom, radius, r, g, b, alpha);
        DrawThickLine(rgb, w, h, left, bottom, left, top, radius, r, g, b, alpha);
    }

    private static void DrawCircleOutline(
        byte[] rgb, int w, int h, int cx, int cy, int radius,
        byte r, byte g, byte b, double alpha)
    {
        int steps = Math.Max(24, radius * 6);
        for (int i = 0; i < steps; i++)
        {
            double ang = (2.0 * Math.PI * i) / steps;
            int px = cx + (int)Math.Round(Math.Cos(ang) * radius);
            int py = cy + (int)Math.Round(Math.Sin(ang) * radius);
            BlendPixel(rgb, w, h, px, py, r, g, b, alpha);
        }
    }

    private static void DrawThickLine(
        byte[] rgb, int w, int h, int x0, int y0, int x1, int y1,
        int radius, byte r, byte g, byte b, double alpha)
    {
        // Quick reject when segment is far outside canvas
        int margin = radius + 4;
        if ((x0 < -margin && x1 < -margin) || (x0 >= w + margin && x1 >= w + margin) ||
            (y0 < -margin && y1 < -margin) || (y0 >= h + margin && y1 >= h + margin))
        {
            return;
        }

        int dx = Math.Abs(x1 - x0);
        int dy = Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1;
        int sy = y0 < y1 ? 1 : -1;
        int err = dx - dy;

        int maxSteps = Math.Min(dx + dy + 1, (w + h) * 4);
        for (int step = 0; step < maxSteps; step++)
        {
            if (x0 >= -radius && x0 < w + radius && y0 >= -radius && y0 < h + radius)
            {
                for (int oy = -radius; oy <= radius; oy++)
                {
                    for (int ox = -radius; ox <= radius; ox++)
                    {
                        BlendPixel(rgb, w, h, x0 + ox, y0 + oy, r, g, b, alpha);
                    }
                }
            }

            if (x0 == x1 && y0 == y1)
            {
                break;
            }

            int e2 = err * 2;
            if (e2 > -dy)
            {
                err -= dy;
                x0 += sx;
            }

            if (e2 < dx)
            {
                err += dx;
                y0 += sy;
            }
        }
    }

    private static void BlendPixel(byte[] rgb, int w, int h, int x, int y, byte r, byte g, byte b, double alpha)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h)
        {
            return;
        }

        int idx = (y * w + x) * 3;
        double inv = 1.0 - alpha;
        rgb[idx] = (byte)Math.Clamp((int)Math.Round(rgb[idx] * inv + r * alpha), 0, 255);
        rgb[idx + 1] = (byte)Math.Clamp((int)Math.Round(rgb[idx + 1] * inv + g * alpha), 0, 255);
        rgb[idx + 2] = (byte)Math.Clamp((int)Math.Round(rgb[idx + 2] * inv + b * alpha), 0, 255);
    }
}
