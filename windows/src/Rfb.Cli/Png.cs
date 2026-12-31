using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Rfb.Core.Desktop;

namespace Rfb.Cli;

/// <summary>Nejmenší možný zápis PNG: RGB po osmi bitech, řádky jako rozdíl proti předchozímu.</summary>
internal static class Png
{
    private static readonly uint[] Table = [.. Enumerable.Range(0, 256).Select(index =>
    {
        var value = (uint)index;
        for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
        return value;
    })];

    /// <param name="pixels">BGRX, řádky po <paramref name="stride"/> bajtech.</param>
    public static byte[] Encode(ReadOnlySpan<byte> pixels, int stride, PixelSize size)
    {
        using var output = new MemoryStream();
        output.Write([0x89, .. "PNG\r\n"u8, 0x1a, (byte)'\n']);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, size.Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], size.Height);
        (header[8], header[9]) = (8, 2);
        header[10..].Clear();
        Chunk(output, "IHDR", header);

        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
        {
            var line = new byte[1 + size.Width * 3];
            byte[] current = new byte[size.Width * 3], above = new byte[size.Width * 3];
            line[0] = 2; // filtr Up
            for (var y = 0; y < size.Height; y++)
            {
                var row = pixels.Slice(y * stride, size.Width * 4);
                for (var x = 0; x < size.Width; x++) (current[x * 3], current[x * 3 + 1], current[x * 3 + 2]) = (row[x * 4 + 2], row[x * 4 + 1], row[x * 4]);
                for (var index = 0; index < current.Length; index++) line[index + 1] = (byte)(current[index] - above[index]);
                zlib.Write(line);
                (current, above) = (above, current);
            }
        }
        Chunk(output, "IDAT", data.ToArray());
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void Chunk(Stream output, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        output.Write(number);
        var name = Encoding.ASCII.GetBytes(type);
        output.Write(name);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(uint.MaxValue, name), data));
        output.Write(number);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data) crc = Table[(byte)(crc ^ value)] ^ (crc >> 8);
        return crc;
    }
}
