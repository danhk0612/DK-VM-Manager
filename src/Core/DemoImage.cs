using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace DK.Vm;

// A small non-photographic calibration frame. The color order changes per test run.
internal static class DemoImage
{
    const int Width = 480, Height = 270;
    public static byte[] Build(string run)
    {
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Height);
        header[8] = 8;
        header[9] = 2;
        Chunk(png, "IHDR", header);

        int[] colors = [0xD52727, 0x228B37, 0x185DCD, 0xF5D338];
        var id = Guid.ParseExact(run, "N").ToByteArray();
        for (int i = 3; i > 0; i--)
        {
            int j = id[i] % (i + 1);
            (colors[i], colors[j]) = (colors[j], colors[i]);
        }
        int[] letters = [
            0b11110_0_11111_0_10001_0_01110, // D E M O
            0b10001_0_10000_0_11011_0_10001,
            0b10001_0_11110_0_10101_0_10001,
            0b10001_0_10000_0_10001_0_10001,
            0b11110_0_11111_0_10001_0_01110
        ];
        using var data = new MemoryStream();
        using (var compressed = new ZLibStream(data, CompressionLevel.Fastest, true))
        {
            for (int y = 0; y < Height; y++)
            {
                byte[] row = new byte[1 + Width * 3];
                for (int x = 0; x < Width; x++)
                {
                    int c = y < 180 ? colors[x / 120] : 0x20252D;
                    if (y >= 200 && y < 250 && x >= 125 && x < 355)
                    {
                        int column = (x - 125) / 10;
                        if ((letters[(y - 200) / 10] & (1 << (22 - column))) != 0) c = 0xFFFFFF;
                    }
                    row[1 + x * 3] = (byte)(c >> 16);
                    row[2 + x * 3] = (byte)(c >> 8);
                    row[3 + x * 3] = (byte)c;
                }
                compressed.Write(row);
            }
        }
        Chunk(png, "IDAT", data.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    static void Chunk(Stream stream, string name, byte[] data)
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, data.Length);
        stream.Write(size);
        uint crc = uint.MaxValue;
        foreach (var buffer in new[] { Encoding.ASCII.GetBytes(name), data })
        {
            stream.Write(buffer);
            foreach (byte value in buffer)
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320u;
            }
        }
        BinaryPrimitives.WriteUInt32BigEndian(size, ~crc);
        stream.Write(size);
    }
}
