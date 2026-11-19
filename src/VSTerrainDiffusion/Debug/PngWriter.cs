using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace VSTerrainDiffusion.Debug;

/// <summary>
/// Writes 8-bit RGB and RGBA images as PNG, with nothing but the framework: one IHDR, one zlib IDAT holding
/// every row unfiltered, and IEND. Enough for diagnostic renders, which are read by people and tools, not
/// streamed.
/// </summary>
public static class PngWriter
{
    /// <summary>The eight bytes every PNG file starts with.</summary>
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    /// <summary>CRC-32 (IEEE) table for chunk checksums.</summary>
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>Writes an RGB image to a file.</summary>
    /// <param name="path">The file to write (replaced if present).</param>
    /// <param name="rgb">Pixels, row-major, three bytes each (red, green, blue).</param>
    /// <param name="width">Pixels per row.</param>
    /// <param name="height">Rows.</param>
    /// <exception cref="ArgumentException">The pixel buffer does not hold width · height · 3 bytes.</exception>
    public static void WriteRgb(string path, byte[] rgb, int width, int height)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        Write(file, rgb, width, height, 3);
    }

    /// <summary>Encodes an image with alpha as PNG bytes.</summary>
    /// <param name="rgba">Pixels, row-major, four bytes each (red, green, blue, alpha).</param>
    /// <param name="width">Pixels per row.</param>
    /// <param name="height">Rows.</param>
    /// <returns>The PNG file's bytes.</returns>
    /// <exception cref="ArgumentException">The pixel buffer does not hold width · height · 4 bytes.</exception>
    public static byte[] EncodeRgba(byte[] rgba, int width, int height)
    {
        using var buffer = new MemoryStream();
        Write(buffer, rgba, width, height, 4);
        return buffer.ToArray();
    }

    /// <summary>Encodes an 8-bit truecolour image, with or without alpha, onto a stream.</summary>
    /// <param name="output">Where the PNG goes.</param>
    /// <param name="pixels">Pixels, row-major, <paramref name="channels"/> bytes each.</param>
    /// <param name="width">Pixels per row.</param>
    /// <param name="height">Rows.</param>
    /// <param name="channels">3 for RGB, 4 for RGBA.</param>
    /// <exception cref="ArgumentException">The sizes do not match, or channels is not 3 or 4.</exception>
    public static void Write(Stream output, byte[] pixels, int width, int height, int channels)
    {
        if (channels is not (3 or 4))
            throw new ArgumentException("PNG truecolour takes 3 (RGB) or 4 (RGBA) channels.", nameof(channels));
        if (width <= 0 || height <= 0 || pixels.Length != (long)width * height * channels)
            throw new ArgumentException($"Expected {(long)width * height * channels} bytes for {width} x {height} x {channels}.");

        output.Write(Signature);

        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;                              // bit depth
        header[9] = (byte)(channels == 4 ? 6 : 2);  // colour type: truecolour, with alpha for 4 channels
        header[10] = 0;                             // deflate
        header[11] = 0;                             // adaptive filtering (every row uses filter 0)
        header[12] = 0;                             // no interlace
        WriteChunk(output, "IHDR", header);

        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                int stride = width * channels;
                for (int row = 0; row < height; row++)
                {
                    zlib.WriteByte(0);      // filter: none
                    zlib.Write(pixels, row * stride, stride);
                }
            }
            WriteChunk(output, "IDAT", compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        }
        WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
    }

    /// <summary>Writes one chunk: length, type, data, and the CRC of type and data.</summary>
    private static void WriteChunk(Stream output, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        output.Write(word);

        Span<byte> typeBytes = stackalloc byte[4];
        for (int i = 0; i < 4; i++) typeBytes[i] = (byte)type[i];
        output.Write(typeBytes);
        output.Write(data);

        uint crc = Crc(Crc(0xFFFFFFFFu, typeBytes), data) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(word, crc);
        output.Write(word);
    }

    /// <summary>Continues a CRC-32 over more bytes (pre- and post-conditioning are the caller's).</summary>
    private static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>The CRC-32 table for the reflected polynomial 0xEDB88320.</summary>
    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
