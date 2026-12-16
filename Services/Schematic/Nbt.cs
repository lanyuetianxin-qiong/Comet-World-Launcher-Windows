using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace CometLauncher.Services.Schematic;

/// <summary>NBT 标签类型（Minecraft 二进制 NBT）</summary>
public enum NbtType : byte
{
    End = 0,
    Byte = 1,
    Short = 2,
    Int = 3,
    Long = 4,
    Float = 5,
    Double = 6,
    ByteArray = 7,
    String = 8,
    List = 9,
    Compound = 10,
    IntArray = 11,
    LongArray = 12
}

/// <summary>一个 NBT 标签：Type 决定 Value 的运行时类型</summary>
public sealed class NbtTag
{
    public NbtType Type { get; }
    public object? Value { get; }

    public NbtTag(NbtType type, object? value)
    {
        Type = type;
        Value = value;
    }

    public NbtTag? this[string key] =>
        Value is Dictionary<string, NbtTag> dict && dict.TryGetValue(key, out var v) ? v : null;

    public Dictionary<string, NbtTag>? AsCompound() => Value as Dictionary<string, NbtTag>;
    public List<NbtTag>? AsList() => Value as List<NbtTag>;
    public long[]? AsLongArray() => Value as long[];
    public int[]? AsIntArray() => Value as int[];
    public sbyte[]? AsByteArray() => Value as sbyte[];
    public string AsString() => Value as string ?? "";

    public long AsLong() => Value switch
    {
        sbyte b => b,
        short s => s,
        int i => i,
        long l => l,
        float f => (long)f,
        double d => (long)d,
        _ => 0
    };

    public int AsInt() => (int)AsLong();

    public NbtTag? Get(string key) => this[key];
    public long GetLong(string key) => this[key]?.AsLong() ?? 0;
    public int GetInt(string key) => this[key]?.AsInt() ?? 0;
    public string GetString(string key) => this[key]?.AsString() ?? "";
}

/// <summary>读取 gzip / 未压缩的二进制 NBT 文件</summary>
public static class NbtReader
{
    /// <summary>读一个 NBT 文件（自动识别 gzip），返回根 compound</summary>
    public static NbtTag ReadFile(string path)
    {
        using var fs = File.OpenRead(path);
        using var input = IsGzip(path) ? new GZipStream(fs, CompressionMode.Decompress) : (Stream)fs;
        return ReadRoot(input);
    }

    /// <summary>文件是否 gzip 压缩（魔数 1F 8B）</summary>
    public static bool IsGzip(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return fs.ReadByte() == 0x1F && fs.ReadByte() == 0x8B;
        }
        catch
        {
            return false;
        }
    }

    public static NbtTag ReadRoot(Stream s)
    {
        var type = (NbtType)ReadByte(s);
        if (type == NbtType.End) throw new InvalidDataException("空 NBT 文件");
        ReadString(s);                     // 根节点名字（通常为空）
        return ReadPayload(s, type);
    }

    public static NbtTag ReadPayload(Stream s, NbtType type)
    {
        switch (type)
        {
            case NbtType.Byte:
                return new NbtTag(type, unchecked((sbyte)ReadByte(s)));

            case NbtType.Short:
                return new NbtTag(type, ReadShort(s));

            case NbtType.Int:
                return new NbtTag(type, ReadInt(s));

            case NbtType.Long:
                return new NbtTag(type, ReadLong(s));

            case NbtType.Float:
                return new NbtTag(type, ReadFloat(s));

            case NbtType.Double:
                return new NbtTag(type, ReadDouble(s));

            case NbtType.ByteArray:
            {
                var len = ReadInt(s);
                var arr = new sbyte[Math.Max(0, len)];
                ReadFully(s, arr);
                return new NbtTag(type, arr);
            }

            case NbtType.String:
                return new NbtTag(type, ReadString(s));

            case NbtType.List:
            {
                var itemType = (NbtType)ReadByte(s);
                var len = ReadInt(s);
                var list = new List<NbtTag>(Math.Max(0, len));
                for (var i = 0; i < len; i++)
                    list.Add(ReadPayload(s, itemType));
                return new NbtTag(type, list);
            }

            case NbtType.Compound:
            {
                var dict = new Dictionary<string, NbtTag>(StringComparer.Ordinal);
                while (true)
                {
                    var childType = (NbtType)ReadByte(s);
                    if (childType == NbtType.End) break;
                    var name = ReadString(s);
                    dict[name] = ReadPayload(s, childType);
                }
                return new NbtTag(type, dict);
            }

            case NbtType.IntArray:
            {
                var len = ReadInt(s);
                var arr = new int[Math.Max(0, len)];
                for (var i = 0; i < arr.Length; i++) arr[i] = ReadInt(s);
                return new NbtTag(type, arr);
            }

            case NbtType.LongArray:
            {
                var len = ReadInt(s);
                var arr = new long[Math.Max(0, len)];
                for (var i = 0; i < arr.Length; i++) arr[i] = ReadLong(s);
                return new NbtTag(type, arr);
            }

            default:
                throw new InvalidDataException("未知 NBT 标签类型 " + (byte)type);
        }
    }

    // ---- 大端序基础读写 ----

    private static int ReadByte(Stream s)
    {
        var b = s.ReadByte();
        if (b < 0) throw new EndOfStreamException();
        return b;
    }

    private static void ReadFully(Stream s, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = s.Read(buffer[read..]);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
    }

    private static void ReadFully(Stream s, sbyte[] buffer)
    {
        var bytes = new byte[buffer.Length];
        ReadFully(s, bytes);
        for (var i = 0; i < buffer.Length; i++) buffer[i] = unchecked((sbyte)bytes[i]);
    }

    private static short ReadShort(Stream s)
    {
        Span<byte> b = stackalloc byte[2];
        ReadFully(s, b);
        return BinaryPrimitives.ReadInt16BigEndian(b);
    }

    private static int ReadInt(Stream s)
    {
        Span<byte> b = stackalloc byte[4];
        ReadFully(s, b);
        return BinaryPrimitives.ReadInt32BigEndian(b);
    }

    private static long ReadLong(Stream s)
    {
        Span<byte> b = stackalloc byte[8];
        ReadFully(s, b);
        return BinaryPrimitives.ReadInt64BigEndian(b);
    }

    private static float ReadFloat(Stream s)
    {
        Span<byte> b = stackalloc byte[4];
        ReadFully(s, b);
        return BinaryPrimitives.ReadSingleBigEndian(b);
    }

    private static double ReadDouble(Stream s)
    {
        Span<byte> b = stackalloc byte[8];
        ReadFully(s, b);
        return BinaryPrimitives.ReadDoubleBigEndian(b);
    }

    private static string ReadString(Stream s)
    {
        var len = (ushort)ReadShort(s);
        if (len == 0) return "";
        var bytes = new byte[len];
        ReadFully(s, bytes);
        return Encoding.UTF8.GetString(bytes);
    }
}

/// <summary>把 NBT 写回文件（可选 gzip）</summary>
public static class NbtWriter
{
    public static void WriteFile(string path, NbtTag root, bool gzip = true)
    {
        using var fs = File.Create(path);
        if (gzip)
        {
            using var gz = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: false);
            WriteRoot(gz, root);
        }
        else
        {
            WriteRoot(fs, root);
        }
    }

    private static void WriteRoot(Stream s, NbtTag root)
    {
        s.WriteByte((byte)root.Type);
        WriteString(s, "");
        WritePayload(s, root);
    }

    public static void WritePayload(Stream s, NbtTag tag)
    {
        switch (tag.Type)
        {
            case NbtType.Byte:
                s.WriteByte(unchecked((byte)(sbyte)tag.Value!));
                break;

            case NbtType.Short:
                WriteShort(s, (short)tag.Value!);
                break;

            case NbtType.Int:
                WriteInt(s, (int)tag.Value!);
                break;

            case NbtType.Long:
                WriteLong(s, (long)tag.Value!);
                break;

            case NbtType.Float:
                WriteFloat(s, (float)tag.Value!);
                break;

            case NbtType.Double:
                WriteDouble(s, (double)tag.Value!);
                break;

            case NbtType.ByteArray:
            {
                var arr = (sbyte[])tag.Value!;
                WriteInt(s, arr.Length);
                foreach (var b in arr) s.WriteByte(unchecked((byte)b));
                break;
            }

            case NbtType.String:
                WriteString(s, (string)(tag.Value ?? ""));
                break;

            case NbtType.List:
            {
                var list = (List<NbtTag>)tag.Value!;
                var itemType = list.Count > 0 ? list[0].Type : NbtType.End;
                s.WriteByte((byte)itemType);
                WriteInt(s, list.Count);
                foreach (var item in list) WritePayload(s, item);
                break;
            }

            case NbtType.Compound:
            {
                var dict = (Dictionary<string, NbtTag>)tag.Value!;
                foreach (var pair in dict)
                {
                    s.WriteByte((byte)pair.Value.Type);
                    WriteString(s, pair.Key);
                    WritePayload(s, pair.Value);
                }
                s.WriteByte((byte)NbtType.End);
                break;
            }

            case NbtType.IntArray:
            {
                var arr = (int[])tag.Value!;
                WriteInt(s, arr.Length);
                foreach (var v in arr) WriteInt(s, v);
                break;
            }

            case NbtType.LongArray:
            {
                var arr = (long[])tag.Value!;
                WriteInt(s, arr.Length);
                foreach (var v in arr) WriteLong(s, v);
                break;
            }

            default:
                throw new InvalidDataException("不支持的 NBT 标签类型 " + (byte)tag.Type);
        }
    }

    private static void WriteShort(Stream s, short v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteLong(Stream s, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteFloat(Stream s, float v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(b, v);
        s.Write(b);
    }

    private static void WriteDouble(Stream s, double v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(b, v);
        s.Write(b);
    }

    private static void WriteString(Stream s, string v)
    {
        var bytes = Encoding.UTF8.GetBytes(v);
        if (bytes.Length > ushort.MaxValue) throw new InvalidDataException("NBT 字符串过长");
        WriteShort(s, (short)bytes.Length);
        s.Write(bytes);
    }
}
