using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace CometLauncher.Services;

/// <summary>
/// 图片 / 音效 / 视频 / 皮肤都打进输出目录的 Assets\Assets.pak（Tools/pack-assets.ps1 生成），
/// 软件目录里不再有这些原始文件。图片直接从内存解码；媒体播放、窗口图标这类非要文件路径的，
/// 首次用到时解到 %TEMP%\CometWorld\pack，软件目录里依旧看不到。
/// 字体不走这里（XAML 的 FontFamily 只能吃 ms-appx 路径），仍留在 Assets\Fonts。
/// </summary>
public static class AssetPack
{
    private static ZipArchive? _zip;
    private static bool _tried;
    private static string? _tempRoot;
    private static readonly Dictionary<string, string> Extracted = new(StringComparer.OrdinalIgnoreCase);

    private static string PakPath => Path.Combine(AppContext.BaseDirectory, "Assets", "Assets.pak");

    private static ZipArchive? Zip
    {
        get
        {
            if (_tried) return _zip;
            _tried = true;

            try
            {
                if (File.Exists(PakPath)) _zip = ZipFile.OpenRead(PakPath);
            }
            catch
            {
                _zip = null;
            }

            return _zip;
        }
    }

    private static ZipArchiveEntry? Entry(string name)
    {
        try
        {
            return Zip?.GetEntry(name.Replace('\\', '/'));
        }
        catch
        {
            return null;
        }
    }

    public static bool Exists(string name) => Entry(name) != null;

    /// <summary>取原始字节，包里没有就返回 null</summary>
    public static byte[]? Bytes(string name)
    {
        var entry = Entry(name);
        if (entry == null) return null;

        try
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>解到 %TEMP%\CometWorld\assets 并返回磁盘路径（媒体播放 / SetIcon 需要路径）</summary>
    public static string? FilePath(string name)
    {
        if (Extracted.TryGetValue(name, out var cached) && File.Exists(cached)) return cached;

        var data = Bytes(name);
        if (data == null) return null;

        try
        {
            _tempRoot ??= Path.Combine(Path.GetTempPath(), "CometWorld", "pack");

            var path = Path.Combine(_tempRoot, name.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar));
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // 大小不一致就重写：换了资源包之后不会拿到旧的临时文件
            if (!File.Exists(path) || new FileInfo(path).Length != data.Length)
                File.WriteAllBytes(path, data);

            Extracted[name] = path;
            return path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>图片：内存解码，不落盘</summary>
    public static async Task<ImageSource?> ImageAsync(string name)
    {
        var data = Bytes(name);
        if (data == null) return null;

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(data);
                await writer.StoreAsync();
                writer.DetachStream();   // 别让 DataWriter 把流一起关掉
            }

            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
