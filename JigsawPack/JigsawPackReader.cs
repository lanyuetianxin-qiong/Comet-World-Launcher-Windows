using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace CometWorld.JigsawPack;

/// <summary>.jigpack 读取：头部解析、校验、解密、解包</summary>
public static class JigsawPackReader
{
    /// <summary>只读头部（不解密，启动器据此做平台拦截）</summary>
    public static JigsawPackHeader ReadHeader(string path)
    {
        using var stream = File.OpenRead(path);
        return ReadHeader(stream);
    }

    public static JigsawPackHeader ReadHeader(Stream stream)
    {
        Span<byte> magic = stackalloc byte[JigsawPackFormat.MagicLength];
        stream.ReadExactly(magic);

        if (!magic.SequenceEqual(JigsawPackFormat.Magic))
            throw new InvalidDataException("不是 Jigsaw 插件包：文件头不匹配。");

        Span<byte> lengthBytes = stackalloc byte[4];
        stream.ReadExactly(lengthBytes);
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);

        if (headerLength <= 0 || headerLength > JigsawPackFormat.MaxHeaderBytes)
            throw new InvalidDataException("插件包头长度异常，文件可能已损坏。");

        var buffer = new byte[headerLength];
        stream.ReadExactly(buffer);

        var header = JsonSerializer.Deserialize<JigsawPackHeader>(buffer, JigsawPackFormat.Json)
                     ?? throw new InvalidDataException("插件包头解析失败。");

        if (header.Format <= 0)
            throw new InvalidDataException("插件包格式版本无效。");

        if (header.Format > JigsawPackFormat.CurrentVersion)
            throw new InvalidDataException(
                $"插件包格式版本 {header.Format} 高于本程序支持的 {JigsawPackFormat.CurrentVersion}，请更新后再打开。");

        return header;
    }

    /// <summary>读取并校验载荷，返回明文 zip 字节（必要时解密）</summary>
    public static byte[] ReadPayload(string path, string? password = null, JigsawPackHeader? knownHeader = null)
    {
        using var stream = File.OpenRead(path);

        // 必须始终在流上读一遍头部，把游标推到载荷起点。
        // 直接用外部传进来的头部而不跳字节，CopyTo 会把 magic + 头部 JSON 当成载荷，
        // 长度与头部记录的 PayloadLength 必然对不上（以前 Extract / ListEntries / ReadEntry 都因此报「插件包不完整」）。
        var header = ReadHeader(stream);

        if (knownHeader != null
            && !string.IsNullOrEmpty(knownHeader.PayloadSha256)
            && !string.Equals(knownHeader.PayloadSha256, header.PayloadSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件包在读取过程中发生了变化，请重新选择文件。");

        using var payload = new MemoryStream();
        stream.CopyTo(payload);
        var bytes = payload.ToArray();

        if (header.PayloadLength > 0 && bytes.LongLength != header.PayloadLength)
            throw new InvalidDataException("插件包不完整（长度与头部记录不一致）。");

        if (!string.IsNullOrEmpty(header.PayloadSha256))
        {
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actual, header.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("插件包校验失败：内容被修改或已损坏。");
        }

        return header.Encrypted ? Decrypt(header, bytes, password) : bytes;
    }

    private static byte[] Decrypt(JigsawPackHeader header, byte[] cipherEnvelope, string? password)
    {
        if (string.IsNullOrEmpty(password))
            throw new InvalidOperationException("该插件包已加密，需要输入密码。");

        var kdf = header.Kdf ?? throw new InvalidDataException("插件包缺少密钥派生参数。");

        if (!string.Equals(kdf.Alg, "PBKDF2-SHA256", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("不支持的密钥派生算法：" + kdf.Alg);

        var salt = Convert.FromBase64String(kdf.Salt);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            password, salt, Math.Max(kdf.Iterations, 1000), HashAlgorithmName.SHA256, 32);

        // 布局：nonce(12) | tag(16) | ciphertext
        if (cipherEnvelope.Length < 28)
            throw new InvalidDataException("插件包密文长度异常。");

        var nonce = cipherEnvelope.AsSpan(0, 12);
        var tag = cipherEnvelope.AsSpan(12, 16);
        var cipher = cipherEnvelope.AsSpan(28);
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(key, 16);
        try
        {
            aes.Decrypt(nonce, cipher, tag, plain);
        }
        catch (CryptographicException)
        {
            throw new InvalidDataException("密码错误，或插件包已损坏。");
        }

        return plain;
    }

    /// <summary>解包到目录；Development 用途会检查 AllowUnpack</summary>
    public static void Extract(
        string path,
        string targetDirectory,
        string? password = null,
        JigsawPackPurpose purpose = JigsawPackPurpose.Install)
    {
        var header = ReadHeader(path);

        if (purpose == JigsawPackPurpose.Development && !header.AllowUnpack)
            throw new InvalidOperationException("该插件包禁止解包（发布者在打包时已关闭）。");

        var zipBytes = ReadPayload(path, password, header);
        ExtractZip(zipBytes, targetDirectory);
    }

    /// <summary>列出包内文件（供"只读查看 dll / 资源"使用）</summary>
    public static IReadOnlyList<string> ListEntries(string path, string? password = null)
    {
        var zipBytes = ReadPayload(path, password);
        using var stream = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
    }

    /// <summary>从包里取出单个文件到内存（不解整包）</summary>
    public static byte[]? ReadEntry(string path, string entryPath, string? password = null)
    {
        var zipBytes = ReadPayload(path, password);
        using var stream = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        var entry = archive.Entries.FirstOrDefault(
            e => string.Equals(e.FullName.Replace('\\', '/'), entryPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));

        if (entry == null) return null;

        using var entryStream = entry.Open();
        using var buffer = new MemoryStream();
        entryStream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>平台标识是否与本机一致</summary>
    public static bool MatchesPlatform(JigsawPackHeader header, string currentPlatform) =>
        string.Equals(header.Platform, currentPlatform, StringComparison.OrdinalIgnoreCase);

    private static void ExtractZip(byte[] zipBytes, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var root = Path.GetFullPath(targetDirectory);
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        using var stream = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        foreach (var entry in archive.Entries)
        {
            var relative = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (relative.Length == 0) continue;

            var destination = Path.GetFullPath(Path.Combine(root, relative));

            // 防目录穿越（zip slip）
            if (!destination.StartsWith(rootWithSeparator, StringComparison.Ordinal)
                && !string.Equals(destination, root, StringComparison.Ordinal))
                throw new InvalidDataException("插件包内包含非法路径：" + entry.FullName);

            if (relative.EndsWith('/') || entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var source = entry.Open();
            using var target = File.Create(destination);
            source.CopyTo(target);
        }
    }
}
