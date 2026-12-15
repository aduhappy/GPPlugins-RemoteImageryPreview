using System.Buffers.Binary;
using System.Text;

namespace RemoteImageryPreview.Imaging;

/// <summary>
/// Minimal zero-dependency Baseline RGB GeoTIFF encoder (uncompressed 8-bit RGB, little-endian)
/// embedding standard GeoTIFF 1.1 ModelPixelScaleTag (33550), ModelTiepointTag (33922),
/// and GeoKeyDirectoryTag (34735) so exported rasters open natively in GeoPreviewer 5,
/// QGIS, ArcGIS Pro, and GDAL/rasterio without sidecar files.
/// </summary>
public static class PureGeoTiffEncoder
{
    private const ushort TypeAscii = 2;
    private const ushort TypeShort = 3;
    private const ushort TypeLong = 4;
    private const ushort TypeDouble = 12;

    /// <summary>
    /// Encodes tightly packed RGB24 pixels (width * height * 3 bytes, top-to-bottom)
    /// into a single-strip GeoTIFF with an EPSG projected CRS (e.g., 3857) or geographic CRS (e.g., 4326).
    /// </summary>
    public static byte[] EncodeRgb24Projected(
        ReadOnlySpan<byte> rgb24,
        int width,
        int height,
        double minX,
        double maxY,
        double pixelSizeX,
        double pixelSizeY,
        int projectedEpsgCode = 3857)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "GeoTIFF dimensions must be positive.");
        }

        int expectedBytes = checked(width * height * 3);
        if (rgb24.Length < expectedBytes)
        {
            throw new ArgumentException($"RGB24 buffer too small: {rgb24.Length} < {expectedBytes}.", nameof(rgb24));
        }

        if (!double.IsFinite(minX) || !double.IsFinite(maxY) ||
            !double.IsFinite(pixelSizeX) || pixelSizeX <= 0 ||
            !double.IsFinite(pixelSizeY) || pixelSizeY <= 0)
        {
            throw new ArgumentException("Invalid GeoTIFF geotransform parameters.");
        }

        byte[] softwareBytes = Encoding.ASCII.GetBytes("GeoPreviewer-RemoteImageryPreview\0");
        ushort[] bitsPerSample = [8, 8, 8];
        double[] pixelScale = [pixelSizeX, pixelSizeY, 0.0];
        double[] tiepoint = [0.0, 0.0, 0.0, minX, maxY, 0.0];
        ushort[] geoKeys =
        [
            // KeyDirectoryVersion=1, KeyRevision=1, MinorRevision=0, NumberOfKeys=3
            1, 1, 0, 3,
            // GTModelTypeGeoKey (1024) = ModelTypeProjected (1)
            1024, 0, 1, 1,
            // GTRasterTypeGeoKey (1025) = RasterPixelIsArea (1)
            1025, 0, 1, 1,
            // ProjectedCSTypeGeoKey (3072) = projectedEpsgCode (e.g. 3857)
            3072, 0, 1, checked((ushort)projectedEpsgCode),
        ];

        // Layout:
        // [0..8)        TIFF Header (II, 42, ifdOffset=8)
        // [8..ifdEnd)   IFD (2 + 14*12 + 4 = 174 bytes)
        // [extraData]   External tag values (aligned to 8 bytes for doubles)
        // [pixelData]   Uncompressed RGB24 bytes
        const int entryCount = 14;
        const int ifdOffset = 8;
        const int ifdSize = 2 + entryCount * 12 + 4;
        int cursor = AlignUp(ifdOffset + ifdSize, 8);

        int bitsPerSampleOffset = cursor;
        cursor = AlignUp(cursor + bitsPerSample.Length * 2, 8);

        int softwareOffset = cursor;
        cursor = AlignUp(cursor + softwareBytes.Length, 8);

        int pixelScaleOffset = cursor;
        cursor = AlignUp(cursor + pixelScale.Length * 8, 8);

        int tiepointOffset = cursor;
        cursor = AlignUp(cursor + tiepoint.Length * 8, 8);

        int geoKeysOffset = cursor;
        cursor = AlignUp(cursor + geoKeys.Length * 2, 8);

        int stripOffset = cursor;
        int totalLength = checked(stripOffset + expectedBytes);

        byte[] output = new byte[totalLength];
        Span<byte> span = output;

        // TIFF Header (Little-endian)
        span[0] = (byte)'I';
        span[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2, 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), ifdOffset);

        // IFD Entries (strictly ascending tag order per TIFF 6.0 spec)
        int pos = ifdOffset;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(pos, 2), entryCount);
        pos += 2;

        WriteIfdEntry(span, ref pos, 256, TypeLong, 1, (uint)width);                          // ImageWidth
        WriteIfdEntry(span, ref pos, 257, TypeLong, 1, (uint)height);                         // ImageLength
        WriteIfdEntry(span, ref pos, 258, TypeShort, 3, (uint)bitsPerSampleOffset);           // BitsPerSample
        WriteIfdEntry(span, ref pos, 259, TypeShort, 1, 1);                                   // Compression = None
        WriteIfdEntry(span, ref pos, 262, TypeShort, 1, 2);                                   // Photometric = RGB
        WriteIfdEntry(span, ref pos, 273, TypeLong, 1, (uint)stripOffset);                    // StripOffsets
        WriteIfdEntry(span, ref pos, 277, TypeShort, 1, 3);                                   // SamplesPerPixel = 3
        WriteIfdEntry(span, ref pos, 278, TypeLong, 1, (uint)height);                         // RowsPerStrip
        WriteIfdEntry(span, ref pos, 279, TypeLong, 1, (uint)expectedBytes);                  // StripByteCounts
        WriteIfdEntry(span, ref pos, 284, TypeShort, 1, 1);                                   // PlanarConfiguration = Chunky
        WriteIfdEntry(span, ref pos, 305, TypeAscii, (uint)softwareBytes.Length, (uint)softwareOffset); // Software
        WriteIfdEntry(span, ref pos, 33550, TypeDouble, (uint)pixelScale.Length, (uint)pixelScaleOffset); // ModelPixelScaleTag
        WriteIfdEntry(span, ref pos, 33922, TypeDouble, (uint)tiepoint.Length, (uint)tiepointOffset);     // ModelTiepointTag
        WriteIfdEntry(span, ref pos, 34735, TypeShort, (uint)geoKeys.Length, (uint)geoKeysOffset);        // GeoKeyDirectoryTag

        // Next IFD offset = 0
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), 0);

        // External tag values
        WriteUInt16Array(span.Slice(bitsPerSampleOffset), bitsPerSample);
        softwareBytes.CopyTo(span.Slice(softwareOffset));
        WriteDoubleArray(span.Slice(pixelScaleOffset), pixelScale);
        WriteDoubleArray(span.Slice(tiepointOffset), tiepoint);
        WriteUInt16Array(span.Slice(geoKeysOffset), geoKeys);

        // Pixel strip
        rgb24[..expectedBytes].CopyTo(span.Slice(stripOffset));

        return output;
    }

    private static void WriteIfdEntry(Span<byte> buffer, ref int pos, ushort tag, ushort type, uint count, uint valueOrOffset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(pos, 2), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(pos + 2, 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(pos + 4, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(pos + 8, 4), valueOrOffset);
        pos += 12;
    }

    private static void WriteUInt16Array(Span<byte> dest, ReadOnlySpan<ushort> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(i * 2, 2), values[i]);
        }
    }

    private static void WriteDoubleArray(Span<byte> dest, ReadOnlySpan<double> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(dest.Slice(i * 8, 8), values[i]);
        }
    }

    private static int AlignUp(int value, int alignment) =>
        (value + alignment - 1) & ~(alignment - 1);
}
