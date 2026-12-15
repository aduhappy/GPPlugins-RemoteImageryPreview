using System.Buffers.Binary;
using System.IO.Compression;

namespace RemoteImageryPreview.Imaging;

/// <summary>
/// Pure managed C# RGB24 PNG encoder with zero third-party dependencies.
/// </summary>
public static class PurePngEncoder
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] EncodeRgb24(byte[] rgbPixels, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(rgbPixels);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        }

        int stride = checked(width * 3);
        int expectedLength = checked(stride * height);
        if (rgbPixels.Length < expectedLength)
        {
            throw new ArgumentException(
                $"RGB buffer too small: expected at least {expectedLength} bytes, got {rgbPixels.Length}.",
                nameof(rgbPixels));
        }

        using var output = new MemoryStream(expectedLength / 2 + 128);
        output.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // Bit depth
        ihdr[9] = 2; // Color type: Truecolor RGB
        ihdr[10] = 0; // Compression: deflate
        ihdr[11] = 0; // Filter: adaptive
        ihdr[12] = 0; // Interlace: none
        WriteChunk(output, "IHDR"u8, ihdr);

        byte[] compressedData;
        using (var idatBuffer = new MemoryStream(expectedLength / 2 + 64))
        {
            using (var zlib = new ZLibStream(idatBuffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                byte[] scanline = new byte[stride + 1];
                scanline[0] = 0; // Filter type 0 (None)
                for (int y = 0; y < height; y++)
                {
                    Buffer.BlockCopy(rgbPixels, y * stride, scanline, 1, stride);
                    zlib.Write(scanline, 0, scanline.Length);
                }
            }

            compressedData = idatBuffer.ToArray();
        }

        WriteChunk(output, "IDAT"u8, compressedData);
        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    public static byte[] CropRgb24(
        byte[] sourceRgb,
        int sourceWidth,
        int sourceHeight,
        int cropX,
        int cropY,
        int cropWidth,
        int cropHeight)
    {
        ArgumentNullException.ThrowIfNull(sourceRgb);
        if (cropX < 0 || cropY < 0 || cropWidth <= 0 || cropHeight <= 0 ||
            cropX + cropWidth > sourceWidth || cropY + cropHeight > sourceHeight)
        {
            throw new ArgumentOutOfRangeException(nameof(cropWidth), "Crop rectangle is out of source image bounds.");
        }

        int srcStride = checked(sourceWidth * 3);
        int dstStride = checked(cropWidth * 3);
        byte[] cropped = new byte[checked(dstStride * cropHeight)];

        for (int row = 0; row < cropHeight; row++)
        {
            int srcOffset = (cropY + row) * srcStride + cropX * 3;
            int dstOffset = row * dstStride;
            Buffer.BlockCopy(sourceRgb, srcOffset, cropped, dstOffset, dstStride);
        }

        return cropped;
    }

    public static bool HasPngSignature(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && bytes[..8].SequenceEqual(PngSignature);

    public static bool HasTiffSignature(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 &&
        ((bytes[0] == 0x49 && bytes[1] == 0x49 && bytes[2] == 0x2A && bytes[3] == 0x00) ||
         (bytes[0] == 0x4D && bytes[1] == 0x4D && bytes[2] == 0x00 && bytes[3] == 0x2A));

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        stream.Write(lenBytes);
        stream.Write(chunkType);
        if (!data.IsEmpty)
        {
            stream.Write(data);
        }

        uint crc = ComputeCrc32(chunkType, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in chunkType)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            table[n] = c;
        }

        return table;
    }
}
