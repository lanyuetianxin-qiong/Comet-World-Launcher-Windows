using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CometLauncher.Services.Schematic;

/// <summary>材料清单里的一项：方块 ID + 用量</summary>
public sealed class SchematicMaterial
{
    public string BlockId { get; set; } = "";
    public long Count { get; set; }
}

/// <summary>解析出来的原理图信息（含原始 NBT，编辑时写回）</summary>
public sealed class SchematicInfo
{
    public string FilePath { get; set; } = "";
    public string Format { get; set; } = "";
    public bool Gzip { get; set; }
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public int SizeX { get; set; }
    public int SizeY { get; set; }
    public int SizeZ { get; set; }
    public long TotalBlocks { get; set; }
    public List<SchematicMaterial> Materials { get; set; } = new();
    public NbtTag? Root { get; set; }
}

/// <summary>读取 .litematic / .schematic / .schem</summary>
public static class SchematicReader
{
    private static readonly HashSet<string> AirBlocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "minecraft:air", "minecraft:cave_air", "minecraft:void_air", "air"
    };

    public static SchematicInfo Read(string path)
    {
        var info = new SchematicInfo
        {
            FilePath = path,
            Format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant()
        };

        var root = NbtReader.ReadFile(path);
        info.Gzip = NbtReader.IsGzip(path);
        info.Root = root;

        try
        {
            if (root["Regions"] != null)
                ReadLitematic(root, info);
            else
                ReadSchematic(root, info);
        }
        catch
        {
            // 解析失败时只保留文件级信息
        }

        info.Materials = info.Materials
            .Where(m => m.Count > 0 && !IsAir(m.BlockId))
            .OrderByDescending(m => m.Count)
            .ToList();

        if (info.TotalBlocks == 0)
            info.TotalBlocks = info.Materials.Sum(m => m.Count);

        return info;
    }

    public static bool IsAir(string blockId) => AirBlocks.Contains(blockId);

    // ---- litematic ----

    private static void ReadLitematic(NbtTag root, SchematicInfo info)
    {
        var meta = root["Metadata"];
        if (meta != null)
        {
            info.Name = meta.GetString("Name");
            info.Author = meta.GetString("Author");
            info.Description = meta.GetString("Description");

            var enclosing = meta["EnclosingSize"];
            if (enclosing != null)
            {
                info.SizeX = Math.Abs(enclosing.GetInt("x"));
                info.SizeY = Math.Abs(enclosing.GetInt("y"));
                info.SizeZ = Math.Abs(enclosing.GetInt("z"));
            }
        }

        var regions = root["Regions"]?.AsCompound();
        if (regions == null) return;

        // EnclosingSize 缺失时用第一个 region 的 Size 兜底
        if (info.SizeX == 0)
        {
            foreach (var region in regions.Values)
            {
                var size = region["Size"];
                if (size == null) continue;
                info.SizeX = Math.Abs(size.GetInt("x"));
                info.SizeY = Math.Abs(size.GetInt("y"));
                info.SizeZ = Math.Abs(size.GetInt("z"));
                break;
            }
        }

        var counts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        foreach (var region in regions.Values)
        {
            var palette = region["BlockStatePalette"]?.AsList();
            var blockStates = region["BlockStates"]?.AsLongArray();
            if (palette == null || blockStates == null || palette.Count == 0) continue;

            var names = new string[palette.Count];
            for (var i = 0; i < palette.Count; i++)
                names[i] = palette[i].GetString("Name");

            var size = region["Size"];
            if (size == null) continue;

            long volume = Math.Abs((long)size.GetInt("x") * size.GetInt("y") * size.GetInt("z"));
            if (volume <= 0) continue;

            // 位宽：max(2, ceil(log2(paletteCount)))
            var bits = Math.Max(2, (int)Math.Ceiling(Math.Log2(palette.Count)));
            var mask = (1UL << bits) - 1;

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
                    var hiBits = 64 - offset;
                    value = (((ulong)blockStates[li] >> offset)
                             | ((ulong)blockStates[li + 1] << hiBits)) & mask;
                }

                var index = (int)value;
                if (index < 0 || index >= names.Length) continue;

                var id = names[index];
                if (string.IsNullOrWhiteSpace(id) || IsAir(id)) continue;

                counts[id] = counts.GetValueOrDefault(id) + 1;
                total++;
            }
        }

        info.TotalBlocks = total;
        info.Materials = counts
            .Select(p => new SchematicMaterial { BlockId = p.Key, Count = p.Value })
            .ToList();
    }

    // ---- .schematic / .schem ----

    private static void ReadSchematic(NbtTag root, SchematicInfo info)
    {
        // Sponge v3 把内容放在 Schematic 子节点里
        var c = root["Schematic"] ?? root;

        info.Name = FirstNonEmpty(c.GetString("Name"), c.GetString("name"));
        info.Author = FirstNonEmpty(c.GetString("Author"), c.GetString("author"));
        info.Description = FirstNonEmpty(c.GetString("Description"), c.GetString("description"));

        var w = Math.Abs(c.GetInt("Width"));
        if (w == 0) w = Math.Abs(c.GetInt("width"));
        var h = Math.Abs(c.GetInt("Height"));
        if (h == 0) h = Math.Abs(c.GetInt("height"));
        var l = Math.Abs(c.GetInt("Length"));
        if (l == 0) l = Math.Abs(c.GetInt("length"));

        info.SizeX = w;
        info.SizeY = h;
        info.SizeZ = l;

        var palette = c["Palette"]?.AsCompound() ?? c["palette"]?.AsCompound();
        var blockData = c["BlockData"]?.AsByteArray() ?? c["blockdata"]?.AsByteArray();

        if (palette != null && blockData != null && blockData.Length > 0)
        {
            var names = new string[palette.Count];
            foreach (var pair in palette)
            {
                var index = pair.Value.AsInt();
                if (index >= 0 && index < names.Length) names[index] = pair.Key;
            }

            long volume = Math.Abs((long)w * h * l);
            if (volume <= 0) volume = blockData.Length;

            var counts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            long total = 0;

            // BlockData 长度等于体积：直接是索引；否则按 varint 解码
            if (blockData.Length >= volume)
            {
                for (long i = 0; i < volume && i < blockData.Length; i++)
                    Accumulate(counts, names, blockData[i], ref total);
            }
            else
            {
                var pos = 0;
                for (long i = 0; i < volume; i++)
                {
                    var value = 0;
                    var shift = 0;
                    while (pos < blockData.Length)
                    {
                        var b = blockData[pos++];
                        value |= (b & 0x7F) << shift;
                        if ((b & 0x80) == 0) break;
                        shift += 7;
                        if (shift > 28) break;
                    }
                    Accumulate(counts, names, value, ref total);
                }
            }

            info.TotalBlocks = total;
            info.Materials = counts
                .Select(p => new SchematicMaterial { BlockId = p.Key, Count = p.Value })
                .ToList();
            return;
        }

        // 旧版 .schematic：只有 Blocks（方块数字 ID），无法给出方块名
        var blocks = c["Blocks"]?.AsByteArray();
        if (blocks != null && blocks.Length > 0)
        {
            info.TotalBlocks = blocks.Length;
            info.Materials = new List<SchematicMaterial>
            {
                new() { BlockId = "旧版格式（Blocks 数字 ID）", Count = blocks.Length }
            };
        }
    }

    private static void Accumulate(Dictionary<string, long> counts, string[] names, int index, ref long total)
    {
        if (index < 0 || index >= names.Length) return;
        var id = names[index];
        if (string.IsNullOrWhiteSpace(id) || IsAir(id)) return;
        counts[id] = counts.GetValueOrDefault(id) + 1;
        total++;
    }

    private static string FirstNonEmpty(string a, string b) => !string.IsNullOrWhiteSpace(a) ? a : b;
}

/// <summary>改元数据 / 替换方块后写回文件</summary>
public static class SchematicWriter
{
    public static void SaveMetadata(SchematicInfo info, string name, string author, string description)
    {
        var root = info.Root ?? throw new InvalidOperationException("原理图未解析");
        var container = root["Metadata"] ?? root;

        var dict = container.AsCompound() ?? throw new InvalidOperationException("该格式不支持编辑元数据");
        SetString(dict, "Name", name);
        SetString(dict, "Author", author);
        SetString(dict, "Description", description);

        NbtWriter.WriteFile(info.FilePath, root, info.Gzip);
    }

    /// <summary>把 fromId 全部换成 toId（只改调色板，不动方块数据），返回改到的调色板项数</summary>
    public static int ReplaceBlock(SchematicInfo info, string fromId, string toId)
    {
        var root = info.Root ?? throw new InvalidOperationException("原理图未解析");
        var changed = 0;

        // litematic：每个 region 的 Palette 是 List&lt;Compound{ Name }&gt;
        if (root["Regions"]?.AsCompound() is { } regions)
        {
            foreach (var region in regions.Values)
            {
                var palette = region["BlockStatePalette"]?.AsList();
                if (palette == null) continue;

                foreach (var entry in palette)
                {
                    var compound = entry.AsCompound();
                    if (compound == null) continue;
                    if (!compound.TryGetValue("Name", out var nameTag)) continue;

                    if (string.Equals(nameTag.AsString(), fromId, StringComparison.OrdinalIgnoreCase))
                    {
                        compound["Name"] = new NbtTag(NbtType.String, toId);
                        changed++;
                    }
                }
            }
        }
        else
        {
            // .schematic / .schem：Palette 是 Compound{ blockId: index }
            var c = root["Schematic"] ?? root;
            var palette = c["Palette"]?.AsCompound() ?? c["palette"]?.AsCompound();
            if (palette != null)
            {
                var keys = palette.Keys
                    .Where(k => string.Equals(k, fromId, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var key in keys)
                {
                    var value = palette[key];
                    palette.Remove(key);
                    if (!palette.ContainsKey(toId)) palette[toId] = value;
                    changed++;
                }
            }
        }

        if (changed > 0)
            NbtWriter.WriteFile(info.FilePath, root, info.Gzip);

        return changed;
    }

    private static void SetString(Dictionary<string, NbtTag> dict, string key, string value)
    {
        if (dict.ContainsKey(key))
            dict[key] = new NbtTag(NbtType.String, value);
        else if (!string.IsNullOrWhiteSpace(value))
            dict[key] = new NbtTag(NbtType.String, value);
    }
}
