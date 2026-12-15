using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace RemoteImageryPreview.Imaging;

public readonly record struct DecodedRgbImage(int Width, int Height, byte[] Rgb24Pixels);

/// <summary>
/// 100% managed image decoder with ZERO P/Invoke / native DLL imports (strictly compliant with
/// GeoPreviewer 5's PluginLoadContext which blocks unmanaged plugin DLL loads like ole32.dll).
/// Uses Avalonia's host-provided WriteableBitmap.Decode (handles JPEG/PNG/WebP inside GeoPreviewer)
/// and falls back to a pure-C# managed PNG decoder in headless console unit tests.
/// </summary>
public static class WicImageDecoder
{
    public static DecodedRgbImage DecodeToRgb24(byte[] encodedBytes)
    {
        ArgumentNullException.ThrowIfNull(encodedBytes);
        if (encodedBytes.Length < 8)
        {
            throw new InvalidDataException("Encoded image payload is too short.");
        }

        // 1. Primary path inside GeoPreviewer 5 desktop: host Avalonia WriteableBitmap (supports JPEG + PNG + WebP, zero P/Invoke)
        if (TryDecodeWithAvalonia(encodedBytes, out DecodedRgbImage avaloniaDecoded))
        {
            return avaloniaDecoded;
        }

        // 2. Headless fallback (e.g. console unit tests without Avalonia platform initialized): pure-C# PNG decoder
        if (PurePngEncoder.HasPngSignature(encodedBytes))
        {
            return DecodePngManaged(encodedBytes);
        }

        throw new InvalidDataException("无法解码影像字节流（非 PNG 格式且 Avalonia 图形解码上下文未初始化）。");
    }

    private static bool TryDecodeWithAvalonia(byte[] encodedBytes, out DecodedRgbImage result)
    {
        result = default;
        try
        {
            using var ms = new MemoryStream(encodedBytes, writable: false);
            using WriteableBitmap wb = WriteableBitmap.Decode(ms);
            using ILockedFramebuffer fb = wb.Lock();

            int width = fb.Size.Width;
            int height = fb.Size.Height;
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
            {
                return false;
            }

            int rowBytes = fb.RowBytes;
            byte[] raw = new byte[checked(rowBytes * height)];
            Marshal.Copy(fb.Address, raw, 0, raw.Length);

            byte[] rgb = new byte[checked(width * height * 3)];
            PixelFormat fmt = fb.Format;
            bool isRgba = fmt == PixelFormats.Rgba8888;
            bool isRgb24 = fmt == PixelFormats.Rgb24;
            bool isBgr24 = fmt == PixelFormats.Bgr24;

            for (int y = 0; y < height; y++)
            {
                int srcRow = y * rowBytes;
                int dstRow = y * width * 3;
                if (isRgb24)
                {
                    Buffer.BlockCopy(raw, srcRow, rgb, dstRow, width * 3);
                }
                else if (isBgr24)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int s = srcRow + x * 3;
                        int d = dstRow + x * 3;
                        rgb[d] = raw[s + 2];
                        rgb[d + 1] = raw[s + 1];
                        rgb[d + 2] = raw[s];
                    }
                }
                else if (isRgba)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int s = srcRow + x * 4;
                        int d = dstRow + x * 3;
                        rgb[d] = raw[s];
                        rgb[d + 1] = raw[s + 1];
                        rgb[d + 2] = raw[s + 2];
                    }
                }
                else
                {
                    // Default Avalonia/Skia Windows format: Bgra8888 / Bgr32
                    for (int x = 0; x < width; x++)
                    {
                        int s = srcRow + x * 4;
                        int d = dstRow + x * 3;
                        rgb[d] = raw[s + 2];
                        rgb[d + 1] = raw[s + 1];
                        rgb[d + 2] = raw[s];
                    }
                }
            }

            result = new DecodedRgbImage(width, height, rgb);
            return true;
        }
        catch
        {
            // Headless unit test environment without Avalonia platform backend; allow managed PNG fallback.
            return false;
        }
    }

    private static DecodedRgbImage DecodePngManaged(byte[] pngBytes)
    {
        if (!PurePngEncoder.HasPngSignature(pngBytes))
        {
            throw new InvalidDataException("Invalid PNG signature.");
        }

        int width = 0;
        int height = 0;
        byte bitDepth = 0;
        byte colorType = 0;
        byte[]? palette = null;
        using var idat = new MemoryStream();

        int pos = 8;
        while (pos + 12 <= pngBytes.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(pos, 4));
            if (len < 0 || pos + 12 + len > pngBytes.Length)
            {
                break;
            }

            ReadOnlySpan<byte> chunkType = pngBytes.AsSpan(pos + 4, 4);
            ReadOnlySpan<byte> chunkData = pngBytes.AsSpan(pos + 8, len);

            if (chunkType.SequenceEqual("IHDR"u8) && len >= 13)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(chunkData[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(chunkData.Slice(4, 4));
                bitDepth = chunkData[8];
                colorType = chunkData[9];
                byte interlace = chunkData[12];
                if (bitDepth != 8 || interlace != 0)
                {
                    throw new InvalidDataException($"Unsupported managed PNG format: bitDepth={bitDepth}, interlace={interlace}.");
                }
            }
            else if (chunkType.SequenceEqual("PLTE"u8))
            {
                palette = chunkData.ToArray();
            }
            else if (chunkType.SequenceEqual("IDAT"u8))
            {
                idat.Write(chunkData);
            }
            else if (chunkType.SequenceEqual("IEND"u8))
            {
                break;
            }

            pos += 12 + len;
        }

        if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
        {
            throw new InvalidDataException($"Invalid PNG dimensions: {width}x{height}.");
        }

        int bpp = colorType switch
        {
            0 => 1, // Grayscale
            2 => 3, // RGB
            3 => 1, // Indexed palette
            4 => 2, // Grayscale + Alpha
            6 => 4, // RGBA
            _ => throw new InvalidDataException($"Unsupported PNG colorType={colorType}."),
        };

        int stride = checked(width * bpp);
        byte[] raw = new byte[checked((stride + 1) * height)];
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        {
            int readTotal = 0;
            while (readTotal < raw.Length)
            {
                int n = zlib.Read(raw, readTotal, raw.Length - readTotal);
                if (n == 0)
                {
                    break;
                }

                readTotal += n;
            }
        }

        byte[] prevLine = new byte[stride];
        byte[] curLine = new byte[stride];
        byte[] rgb = new byte[checked(width * height * 3)];

        for (int y = 0; y < height; y++)
        {
            int srcOff = y * (stride + 1);
            byte filter = raw[srcOff];
            for (int x = 0; x < stride; x++)
            {
                byte rawByte = raw[srcOff + 1 + x];
                byte a = x >= bpp ? curLine[x - bpp] : (byte)0;
                byte b = prevLine[x];
                byte c = x >= bpp ? prevLine[x - bpp] : (byte)0;

                curLine[x] = filter switch
                {
                    0 => rawByte,
                    1 => unchecked((byte)(rawByte + a)),
                    2 => unchecked((byte)(rawByte + b)),
                    3 => unchecked((byte)(rawByte + ((a + b) >> 1))),
                    4 => unchecked((byte)(rawByte + PaethPredictor(a, b, c))),
                    _ => throw new InvalidDataException($"Unknown PNG scanline filter {filter}."),
                };
            }

            int dstRow = y * width * 3;
            switch (colorType)
            {
                case 2:
                    Buffer.BlockCopy(curLine, 0, rgb, dstRow, width * 3);
                    break;
                case 6:
                    for (int x = 0; x < width; x++)
                    {
                        rgb[dstRow + x * 3] = curLine[x * 4];
                        rgb[dstRow + x * 3 + 1] = curLine[x * 4 + 1];
                        rgb[dstRow + x * 3 + 2] = curLine[x * 4 + 2];
                    }
                    break;
                case 0:
                    for (int x = 0; x < width; x++)
                    {
                        byte g = curLine[x];
                        rgb[dstRow + x * 3] = g;
                        rgb[dstRow + x * 3 + 1] = g;
                        rgb[dstRow + x * 3 + 2] = g;
                    }
                    break;
                case 4:
                    for (int x = 0; x < width; x++)
                    {
                        byte g = curLine[x * 2];
                        rgb[dstRow + x * 3] = g;
                        rgb[dstRow + x * 3 + 1] = g;
                        rgb[dstRow + x * 3 + 2] = g;
                    }
                    break;
                case 3:
                    if (palette is null)
                    {
                        throw new InvalidDataException("Indexed PNG missing PLTE chunk.");
                    }
                    for (int x = 0; x < width; x++)
                    {
                        int pi = curLine[x] * 3;
                        if (pi + 2 < palette.Length)
                        {
                            rgb[dstRow + x * 3] = palette[pi];
                            rgb[dstRow + x * 3 + 1] = palette[pi + 1];
                            rgb[dstRow + x * 3 + 2] = palette[pi + 2];
                        }
                    }
                    break;
            }

            (prevLine, curLine) = (curLine, prevLine);
        }

        return new DecodedRgbImage(width, height, rgb);
    }

    private static byte PaethPredictor(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}
