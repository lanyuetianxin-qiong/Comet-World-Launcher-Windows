using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace CometWorld.JigsawPack;

/// <summary>打包参数</summary>
public sealed class JigsawPackOptions
{
    /// <summary>输出 .jigpack 路径</summary>
    public required string OutputPath { get; init; }

    /// <summary>待打包目录（必须包含 plugin.json）</summary>
    public required string SourceDirectory { get; init; }

    /// <summary>目标平台标识，如 windows-x64</summary>
    public required string Platform { get; init; }

    public string Tool { get; init; } = "JigsawWorkbench";

    /// <summary>是否加密（需要 Password）</summary>
    public bool Encrypt { get; init; }

    public string? Password { get; init; }

    /// <summary>是否允许解包回项目</summary>
    public bool AllowUnpack { get; init; } = true;

    /// <summary>相对路径白名单；null 表示全部打包</summary>
    public IReadOnlyList<string>? IncludeFiles { get; init; }

    /// <summary>自定义过滤（相对路径，正斜杠）</summary>
    public Func<string, bool>? Filter { get; init; }
}

/// <summary>.jigpack 打包：zip 载荷 + 明文头部 + 可选 AES-GCM 加密</summary>
public static class JigsawPackWriter
{
    private const string ManifestFileName = "plugin.json";

    public static JigsawPackHeader Write(JigsawPackOptions options)
    {
        var sourceDir = Path.GetFullPath(options.SourceDirectory);
        if (!Directory.Exists(sourceDir))
            throw new DirectoryNotFoundException("插件目录不存在：" + sourceDir);

        if (string.IsNullOrWhiteSpace(options.Platform))
            throw new InvalidOperationException("必须指定目标平台（如 windows-x64）。");

        if (options.Encrypt && string.IsNullOrEmpty(options.Password))
            throw new InvalidOperationException("已选择加密，但没有提供密码。");

        var manifest = ReadPluginManifest(sourceDir);

        var zipBytes = BuildZip(sourceDir, options);

        var header = new JigsawPackHeader
        {
            Format = JigsawPackFormat.CurrentVersion,
            Platform = options.Platform,
            ApiLevel = manifest.ApiLevel,
            ApiVersion = string.IsNullOrEmpty(manifest.ApiVersion) ? "1.0.0.0" : manifest.ApiVersion,
            PluginId = manifest.Id,
            PluginName = manifest.Name,
            PluginVersion = manifest.Version,
            Author = manifest.Author,
            Description = manifest.Description,
            Entry = manifest.Entry,
            EntryType = manifest.Type,
            AllowUnpack = options.AllowUnpack,
            CreatedUtc = DateTime.UtcNow.ToString("O"),
            Tool = options.Tool,
        };

        byte[] payload;
        if (options.Encrypt)
        {
            payload = Encrypt(header, zipBytes, options.Password!);
            header.Encrypted = true;
        }
        else
        {
            payload = zipBytes;
        }

        header.PayloadLength = payload.LongLength;
        header.PayloadSha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        WriteContainer(options.OutputPath, header, payload);
        return header;
    }

    private static byte[] BuildZip(string sourceDir, JigsawPackOptions options)
    {
        using var output = new MemoryStream();

        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');

                if (!IsIncluded(relative, options)) continue;

                var entry = archive.CreateEntry(relative, CompressionLevel.Optimal);

                using var entryStream = entry.Open();
                using var fileStream = File.OpenRead(file);
                fileStream.CopyTo(entryStream);
            }
        }

        return output.ToArray();
    }

    private static bool IsIncluded(string relative, JigsawPackOptions options)
    {
        if (options.Filter != null && !options.Filter(relative)) return false;

        if (options.IncludeFiles == null) return true;

        return options.IncludeFiles.Any(
            p => string.Equals(p.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] Encrypt(JigsawPackHeader header, byte[] plainZip, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        const int iterations = 200_000;

        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plainZip.Length];
        var tag = new byte[16];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plainZip, cipher, tag);
        }

        header.Kdf = new JigsawPackKdf
        {
            Alg = "PBKDF2-SHA256",
            Iterations = iterations,
            Salt = Convert.ToBase64String(salt),
        };

        // 布局：nonce(12) | tag(16) | ciphertext
        var envelope = new byte[12 + 16 + cipher.Length];
        nonce.CopyTo(envelope, 0);
        tag.CopyTo(envelope, 12);
        cipher.CopyTo(envelope, 28);
        return envelope;
    }

    private static void WriteContainer(string outputPath, JigsawPackHeader header, byte[] payload)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var headerJson = JsonSerializer.SerializeToUtf8Bytes(header, JigsawPackFormat.Json);

        using var stream = File.Create(outputPath);
        stream.Write(JigsawPackFormat.Magic);

        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, headerJson.Length);
        stream.Write(lengthBytes);

        stream.Write(headerJson);
        stream.Write(payload);
        stream.Flush();
    }

    private static PackManifest ReadPluginManifest(string sourceDir)
    {
        var path = Path.Combine(sourceDir, ManifestFileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("打包目录里缺少 plugin.json。", path);

        var manifest = JsonSerializer.Deserialize<PackManifest>(
            File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("plugin.json 内容为空。");

        if (string.IsNullOrWhiteSpace(manifest.Id))
            throw new InvalidDataException("plugin.json 缺少 id。");

        if (string.IsNullOrWhiteSpace(manifest.Entry))
            throw new InvalidDataException("plugin.json 缺少 entry（入口程序集文件名）。");

        if (string.IsNullOrWhiteSpace(manifest.Type))
            throw new InvalidDataException("plugin.json 缺少 type（入口类型全名）。");

        // 入口文件必须真的在目录里，否则打出来的包一定加载失败
        if (!File.Exists(Path.Combine(sourceDir, manifest.Entry)))
            throw new FileNotFoundException("plugin.json 里的 entry 指向的文件不存在：" + manifest.Entry);

        return manifest;
    }

    /// <summary>plugin.json 的子集（与启动器 JigsawPluginManifest 字段对齐）</summary>
    private sealed class PackManifest
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Version { get; set; } = "1.0.0";
        public string Author { get; set; } = "";
        public string Description { get; set; } = "";
        public string Entry { get; set; } = "";
        public string Type { get; set; } = "";
        public int ApiLevel { get; set; } = 1;
        public string ApiVersion { get; set; } = "1.0.0.0";
    }
}
