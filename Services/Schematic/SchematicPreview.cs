using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace CometLauncher.Services.Schematic;

/// <summary>把原理图渲染成俯视投影 PNG（每列取最高非空气方块的颜色）</summary>
public static class SchematicPreview
{
    public static void RenderToPng(SchematicInfo info, string outputPath, int maxSize = 320, int scale = 1)
    {
        var root = info.Root ?? throw new InvalidOperationException("原理图未解析");
        var (sampleW, sampleD, top, palette) = BuildTopMap(root, maxSize);

        if (scale < 1) scale = 1;
        var pngW = sampleW * scale;
        var pngH = sampleD * scale;
        var rgba = new byte[pngW * pngH * 4];

        for (var y = 0; y < pngH; y++)
        {
            var srcRow = (y / scale) * sampleW;
            for (var x = 0; x < pngW; x++)
            {
                var index = top[srcRow + x / scale];
                var o = (y * pngW + x) * 4;

                if (index < 0)
                {
                    rgba[o] = 0x1A;
                    rgba[o + 1] = 0x1A;
                    rgba[o + 2] = 0x1A;
                    rgba[o + 3] = 0xFF;
                    continue;
                }

                var color = BlockChineseNames.ColorOf(palette[index]);
                rgba[o] = (byte)((color >> 16) & 0xFF);
                rgba[o + 1] = (byte)((color >> 8) & 0xFF);
                rgba[o + 2] = (byte)(color & 0xFF);
                rgba[o + 3] = 0xFF;
            }
        }

        WritePng(outputPath, pngW, pngH, rgba);
    }

    /// <summary>等轴测 3D 预览：每个方块画顶/左/右三个面，远先近后绘制</summary>
    public static void RenderIsoToPng(SchematicInfo info, string outputPath, int maxDim = 400)
    {
        var root = info.Root ?? throw new InvalidOperationException("原理图未解析");
        var blocks = CollectBlocks(root, 60000);
        if (blocks.Count == 0) throw new InvalidOperationException("没有可渲染的方块");

        const double tw = 20, th = 10;

        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (var b in blocks)
        {
            var sx = (b.X - b.Z) * tw / 2.0;
            var sy = (b.X + b.Z) * th / 2.0 - b.Y * th;
            minX = Math.Min(minX, sx - tw / 2.0);
            maxX = Math.Max(maxX, sx + tw / 2.0);
            minY = Math.Min(minY, sy - th / 2.0);
            maxY = Math.Max(maxY, sy + th / 2.0 + th);
        }

        var scale = Math.Min(1.0, Math.Min(maxDim / (maxX - minX), maxDim / (maxY - minY)));
        if (scale <= 0) scale = 1;

        var imgW = Math.Max(1, (int)Math.Ceiling((maxX - minX) * scale));
        var imgH = Math.Max(1, (int)Math.Ceiling((maxY - minY) * scale));
        var rgba = new byte[imgW * imgH * 4];
        for (var i = 0; i < imgW * imgH; i++)
        {
            rgba[i * 4] = 0x1A;
            rgba[i * 4 + 1] = 0x1A;
            rgba[i * 4 + 2] = 0x1A;
            rgba[i * 4 + 3] = 0xFF;
        }

        // 远（x+z 大）先画，同深度低的先画
        blocks.Sort((a, b) =>
        {
            var depth = (b.X + b.Z).CompareTo(a.X + a.Z);
            return depth != 0 ? depth : a.Y.CompareTo(b.Y);
        });

        var pts = new (double X, double Y)[4];
        foreach (var b in blocks)
        {
            var color = BlockChineseNames.ColorOf(b.Id);
            var r = (byte)((color >> 16) & 0xFF);
            var g = (byte)((color >> 8) & 0xFF);
            var bl = (byte)(color & 0xFF);

            var cx = ((b.X - b.Z) * tw / 2.0 - minX) * scale;
            var cy = ((b.X + b.Z) * th / 2.0 - b.Y * th - minY) * scale;
            var w2 = tw * scale / 2;
            var h2 = th * scale / 2;
            var side = th * scale;

            pts[0] = (cx - w2, cy);
            pts[1] = (cx, cy + h2);
            pts[2] = (cx, cy + h2 + side);
            pts[3] = (cx - w2, cy + side);
            FillPolygon(rgba, imgW, imgH, pts, (byte)(r * 0.72), (byte)(g * 0.72), (byte)(bl * 0.72));

            pts[0] = (cx + w2, cy);
            pts[1] = (cx, cy + h2);
            pts[2] = (cx, cy + h2 + side);
            pts[3] = (cx + w2, cy + side);
            FillPolygon(rgba, imgW, imgH, pts, (byte)(r * 0.52), (byte)(g * 0.52), (byte)(bl * 0.52));

            pts[0] = (cx, cy - h2);
            pts[1] = (cx + w2, cy);
            pts[2] = (cx, cy + h2);
            pts[3] = (cx - w2, cy);
            FillPolygon(rgba, imgW, imgH, pts, r, g, bl);
        }

        WritePng(outputPath, imgW, imgH, rgba);
    }

    private static void FillPolygon(byte[] buf, int w, int h, (double X, double Y)[] pts, byte r, byte g, byte b)
    {
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (var p in pts)
        {
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        var y0 = Math.Max(0, (int)Math.Floor(minY));
        var y1 = Math.Min(h - 1, (int)Math.Ceiling(maxY));
        Span<double> xs = stackalloc double[4];

        for (var y = y0; y <= y1; y++)
        {
            var sample = y + 0.5;
            var n = 0;
            for (var i = 0; i < 4; i++)
            {
                var a = pts[i];
                var c = pts[(i + 1) % 4];
                if ((a.Y <= sample && c.Y > sample) || (c.Y <= sample && a.Y > sample))
                {
                    var t = (sample - a.Y) / (c.Y - a.Y);
                    xs[n++] = a.X + t * (c.X - a.X);
                }
            }

            if (n < 2) continue;

            var lo = Math.Min(xs[0], xs[1]);
            var hi = Math.Max(xs[0], xs[1]);
            var x0 = Math.Max(0, (int)Math.Ceiling(lo));
            var x1 = Math.Min(w - 1, (int)Math.Floor(hi));

            for (var x = x0; x <= x1; x++)
            {
                var o = (y * w + x) * 4;
                buf[o] = r;
                buf[o + 1] = g;
                buf[o + 2] = b;
                buf[o + 3] = 0xFF;
            }
        }
    }

    private static List<(int X, int Y, int Z, string Id)> CollectBlocks(NbtTag root, int maxBlocks)
    {
        var blocks = new List<(int, int, int, string)>();

        if (root["Regions"]?.AsCompound() is { } regions)
        {
            foreach (var region in regions.Values)
            {
                var pos = region["Position"];
                var size = region["Size"];
                var palette = region["BlockStatePalette"]?.AsList();
                var states = region["BlockStates"]?.AsLongArray();
                if (pos == null || size == null || palette == null || states == null) continue;

                int px = pos.GetInt("x"), py = pos.GetInt("y"), pz = pos.GetInt("z");
                int sx = size.GetInt("x"), sy = size.GetInt("y"), sz = size.GetInt("z");
                int ax = Math.Abs(sx), ay = Math.Abs(sy), az = Math.Abs(sz);
                if (ax == 0 || ay == 0 || az == 0) continue;

                var names = new string[palette.Count];
                for (var i = 0; i < names.Length; i++) names[i] = palette[i].GetString("Name");
                if (names.Length == 0) continue;

                var bits = Math.Max(2, (int)Math.Ceiling(Math.Log2(names.Length)));
                var mask = (1UL << bits) - 1;
                long volume = (long)ax * ay * az;

                for (long i = 0; i < volume; i++)
                {
                    if (blocks.Count >= maxBlocks) break;

                    var bitIndex = i * bits;
                    var li = (int)(bitIndex >> 6);
                    var offset = (int)(bitIndex & 63);
                    if (li >= states.Length) break;

                    ulong value;
                    if (offset + bits <= 64)
                    {
                        value = ((ulong)states[li] >> offset) & mask;
                    }
                    else
                    {
                        if (li + 1 >= states.Length) break;
                        value = (((ulong)states[li] >> offset) | ((ulong)states[li + 1] << (64 - offset))) & mask;
                    }

                    var index = (int)value;
                    if (index < 0 || index >= names.Length) continue;
                    var id = names[index];
                    if (string.IsNullOrWhiteSpace(id) || SchematicReader.IsAir(id)) continue;

                    int lx = (int)(i % ax);
                    int lz = (int)((i / ax) % az);
                    int ly = (int)(i / ((long)ax * az));

                    int wx = sx < 0 ? px - lx : px + lx;
                    int wy = sy < 0 ? py - ly : py + ly;
                    int wz = sz < 0 ? pz - lz : pz + lz;

                    blocks.Add((wx, wy, wz, id));
                }
            }

            return blocks;
        }

        var c = root["Schematic"] ?? root;
        int w = Math.Abs(c.GetInt("Width"));
        if (w == 0) w = Math.Abs(c.GetInt("width"));
        int h = Math.Abs(c.GetInt("Height"));
        if (h == 0) h = Math.Abs(c.GetInt("height"));
        int l = Math.Abs(c.GetInt("Length"));
        if (l == 0) l = Math.Abs(c.GetInt("length"));
        var paletteDict = c["Palette"]?.AsCompound() ?? c["palette"]?.AsCompound();
        var blockData = c["BlockData"]?.AsByteArray() ?? c["blockdata"]?.AsByteArray();
        if (w <= 0 || h <= 0 || l <= 0 || paletteDict == null || blockData == null || blockData.Length == 0)
            return blocks;

        var pnames = new string[paletteDict.Count];
        foreach (var pair in paletteDict)
        {
            var index = pair.Value.AsInt();
            if (index >= 0 && index < pnames.Length) pnames[index] = pair.Key;
        }

        long vol = (long)w * h * l;
        var direct = blockData.Length >= vol;
        long cursor = 0;

        for (long i = 0; i < vol; i++)
        {
            if (blocks.Count >= maxBlocks) break;

            int index;
            if (direct)
            {
                index = blockData[i] & 0xFF;
            }
            else
            {
                index = 0;
                var shift = 0;
                while (cursor < blockData.Length)
                {
                    var bb = blockData[cursor++];
                    index |= (bb & 0x7F) << shift;
                    if ((bb & 0x80) == 0) break;
                    shift += 7;
                    if (shift > 28) break;
                }
            }

            if (index < 0 || index >= pnames.Length) continue;
            var id = pnames[index];
            if (string.IsNullOrWhiteSpace(id) || SchematicReader.IsAir(id)) continue;

            int x = (int)(i % w);
            int z = (int)((i / w) % l);
            int y = (int)(i / ((long)w * l));
            blocks.Add((x, y, z, id));
        }

        return blocks;
    }

    private static (int width, int depth, int[] top, List<string> palette) BuildTopMap(NbtTag root, int maxSize)
    {
        var palette = new List<string>();
        var paletteIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int PaletteOf(string id)
        {
            if (!paletteIndex.TryGetValue(id, out var i))
            {
                i = palette.Count;
                palette.Add(id);
                paletteIndex[id] = i;
            }
            return i;
        }

        if (root["Regions"]?.AsCompound() is { Count: > 0 } regions)
            return BuildLitematicTop(regions, maxSize, PaletteOf, palette);

        return BuildSchematicTop(root, maxSize, PaletteOf, palette);
    }

    private static (int, int, int[], List<string>) BuildLitematicTop(
        Dictionary<string, NbtTag> regions, int maxSize, Func<string, int> paletteOf, List<string> palette)
    {
        int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;

        foreach (var region in regions.Values)
        {
            var position = region["Position"];
            var size = region["Size"];
            if (position == null || size == null) continue;

            int px = position.GetInt("x"), pz = position.GetInt("z");
            int sx = size.GetInt("x"), sz = size.GetInt("z");

            minX = Math.Min(minX, Math.Min(px, px + sx));
            maxX = Math.Max(maxX, Math.Max(px, px + sx));
            minZ = Math.Min(minZ, Math.Min(pz, pz + sz));
            maxZ = Math.Max(maxZ, Math.Max(pz, pz + sz));
        }

        if (minX == int.MaxValue) return (1, 1, new[] { -1 }, palette);

        int worldW = Math.Max(1, maxX - minX);
        int worldD = Math.Max(1, maxZ - minZ);
        int sampleW = Math.Min(maxSize, worldW);
        int sampleD = Math.Min(maxSize, worldD);

        var topY = new int[sampleW * sampleD];
        var top = new int[sampleW * sampleD];
        Array.Fill(topY, int.MinValue);
        Array.Fill(top, -1);

        foreach (var region in regions.Values)
        {
            var position = region["Position"];
            var size = region["Size"];
            var paletteList = region["BlockStatePalette"]?.AsList();
            var blockStates = region["BlockStates"]?.AsLongArray();
            if (position == null || size == null || paletteList == null || blockStates == null) continue;

            int px = position.GetInt("x"), py = position.GetInt("y"), pz = position.GetInt("z");
            int sx = size.GetInt("x"), sy = size.GetInt("y"), sz = size.GetInt("z");
            int ax = Math.Abs(sx), ay = Math.Abs(sy), az = Math.Abs(sz);
            if (ax == 0 || ay == 0 || az == 0) continue;

            var names = new string[paletteList.Count];
            for (var i = 0; i < names.Length; i++) names[i] = paletteList[i].GetString("Name");
            if (names.Length == 0) continue;

            var bits = Math.Max(2, (int)Math.Ceiling(Math.Log2(names.Length)));
            var mask = (1UL << bits) - 1;

            long volume = (long)ax * ay * az;
            for (long i = 0; i < volume; i++)
            {
                var bitIndex = i * bits;
                var li = (int)(bitIndex >> 6);
                var offset = (int)(bitIndex & 63);
                if (li >= blockStates.Length) break;

                ulong value;
                if (offset + bits <= 64)
                {
                    value = ((ulong)blockStates[li] >> offset) & mask;
                }
                else
                {
                    if (li + 1 >= blockStates.Length) break;
                    value = (((ulong)blockStates[li] >> offset)
                             | ((ulong)blockStates[li + 1] << (64 - offset))) & mask;
                }

                var index = (int)value;
                if (index < 0 || index >= names.Length) continue;

                var id = names[index];
                if (string.IsNullOrWhiteSpace(id) || SchematicReader.IsAir(id)) continue;

                // litematic 存储顺序：index = y * (ax*az) + z * ax + x
                int lx = (int)(i % ax);
                int lz = (int)((i / ax) % az);
                int ly = (int)(i / ((long)ax * az));

                int wx = sx < 0 ? px - lx : px + lx;
                int wy = sy < 0 ? py - ly : py + ly;
                int wz = sz < 0 ? pz - lz : pz + lz;

                int gx = Math.Clamp((wx - minX) * sampleW / worldW, 0, sampleW - 1);
                int gz = Math.Clamp((wz - minZ) * sampleD / worldD, 0, sampleD - 1);
                int cell = gz * sampleW + gx;

                if (wy > topY[cell])
                {
                    topY[cell] = wy;
                    top[cell] = paletteOf(id);
                }
            }
        }

        return (sampleW, sampleD, top, palette);
    }

    private static (int, int, int[], List<string>) BuildSchematicTop(
        NbtTag root, int maxSize, Func<string, int> paletteOf, List<string> palette)
    {
        var c = root["Schematic"] ?? root;

        int w = Math.Abs(c.GetInt("Width"));
        if (w == 0) w = Math.Abs(c.GetInt("width"));
        int h = Math.Abs(c.GetInt("Height"));
        if (h == 0) h = Math.Abs(c.GetInt("height"));
        int l = Math.Abs(c.GetInt("Length"));
        if (l == 0) l = Math.Abs(c.GetInt("length"));
        if (w <= 0 || h <= 0 || l <= 0) return (1, 1, new[] { -1 }, palette);

        var paletteDict = c["Palette"]?.AsCompound() ?? c["palette"]?.AsCompound();
        var blockData = c["BlockData"]?.AsByteArray() ?? c["blockdata"]?.AsByteArray();
        if (paletteDict == null || blockData == null || blockData.Length == 0)
            return (1, 1, new[] { -1 }, palette);

        var names = new string[paletteDict.Count];
        foreach (var pair in paletteDict)
        {
            var index = pair.Value.AsInt();
            if (index >= 0 && index < names.Length) names[index] = pair.Key;
        }

        int sampleW = Math.Min(maxSize, w);
        int sampleD = Math.Min(maxSize, l);

        var topY = new int[sampleW * sampleD];
        var top = new int[sampleW * sampleD];
        Array.Fill(topY, int.MinValue);
        Array.Fill(top, -1);

        long volume = (long)w * h * l;
        var direct = blockData.Length >= volume;
        long pos = 0;

        for (long i = 0; i < volume; i++)
        {
            int index;
            if (direct)
            {
                index = blockData[i] & 0xFF;
            }
            else
            {
                index = 0;
                var shift = 0;
                while (pos < blockData.Length)
                {
                    var b = blockData[pos++];
                    index |= (b & 0x7F) << shift;
                    if ((b & 0x80) == 0) break;
                    shift += 7;
                    if (shift > 28) break;
                }
            }

            if (index < 0 || index >= names.Length) continue;
            var id = names[index];
            if (string.IsNullOrWhiteSpace(id) || SchematicReader.IsAir(id)) continue;

            // schematic 存储顺序：index = y * (w*l) + z * w + x
            int x = (int)(i % w);
            int z = (int)((i / w) % l);
            int y = (int)(i / ((long)w * l));

            int gx = Math.Clamp(x * sampleW / w, 0, sampleW - 1);
            int gz = Math.Clamp(z * sampleD / l, 0, sampleD - 1);
            int cell = gz * sampleW + gx;

            if (y > topY[cell])
            {
                topY[cell] = y;
                top[cell] = paletteOf(id);
            }
        }

        return (sampleW, sampleD, top, palette);
    }

    // ---- 最小 PNG 编码器（RGBA8，无外部依赖） ----

    private static void WritePng(string path, int width, int height, byte[] rgba)
    {
        using var fs = File.Create(path);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var ihdr = new byte[13];
        WriteInt32BE(ihdr, 0, width);
        WriteInt32BE(ihdr, 4, height);
        ihdr[8] = 8;      // 位深
        ihdr[9] = 6;      // RGBA
        ihdr[10] = 0;     // 压缩
        ihdr[11] = 0;     // 过滤
        ihdr[12] = 0;     // 隔行
        WriteChunk(fs, "IHDR", ihdr);

        var stride = width * 4;
        var raw = new byte[height * (1 + stride)];
        for (var y = 0; y < height; y++)
        {
            raw[y * (1 + stride)] = 0;   // 过滤器 None
            Buffer.BlockCopy(rgba, y * stride, raw, y * (1 + stride) + 1, stride);
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            compressed = ms.ToArray();
        }

        WriteChunk(fs, "IDAT", compressed);
        WriteChunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var length = new byte[4];
        WriteInt32BE(length, 0, data.Length);
        s.Write(length);

        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);

        var crc = Crc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteUInt32BE(crcBytes, 0, crc);
        s.Write(crcBytes);
    }

    private static void WriteInt32BE(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static void WriteUInt32BE(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var x in a) crc = CrcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
        foreach (var x in b) crc = CrcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
