using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace CometLauncher.Jigsaw;

/// <summary>
/// 插件安全检查：算入口文件的 SHA256，并静态扫出它可能用到的敏感能力。
/// 全程只读文件、不加载也不执行插件代码，所以对正常插件没有任何影响。
/// </summary>
internal static class PluginRiskScan
{
    /// <summary>按出现顺序输出的能力标签（同一条标签只出现一次）</summary>
    private static readonly string[] TagOrder =
    {
        "联网", "读写文件", "启动进程", "注册表", "键盘监听", "剪贴板", "截屏", "加密", "系统信息"
    };

    /// <summary>引用程序集 / 元数据字符串里出现这些关键字就归到对应能力</summary>
    private static readonly (string Marker, string Tag)[] Markers =
    {
        ("System.Net.Http", "联网"),
        ("System.Net.Sockets", "联网"),
        ("System.Net.WebClient", "联网"),
        ("System.Net.Requests", "联网"),
        ("HttpClient", "联网"),
        ("WebSocket", "联网"),

        ("System.IO.FileSystem", "读写文件"),
        ("System.IO.Compression", "读写文件"),
        ("System.IO.Directory", "读写文件"),
        ("FileStream", "读写文件"),

        ("System.Diagnostics.Process", "启动进程"),
        ("ProcessStartInfo", "启动进程"),
        ("cmd.exe", "启动进程"),
        ("powershell", "启动进程"),

        ("Microsoft.Win32.Registry", "注册表"),
        ("RegistryKey", "注册表"),

        ("SetWindowsHookEx", "键盘监听"),
        ("GetAsyncKeyState", "键盘监听"),
        ("keybd_event", "键盘监听"),
        ("RegisterHotKey", "键盘监听"),

        ("DataTransfer", "剪贴板"),
        ("Clipboard", "剪贴板"),

        ("CopyFromScreen", "截屏"),
        ("System.Drawing", "截屏"),

        ("System.Security.Cryptography", "加密"),
        ("Rfc2898", "加密"),

        ("System.Management", "系统信息"),
        ("SystemInfo", "系统信息")
    };

    /// <summary>文件 SHA256（十六进制大写）；读不到返回空串</summary>
    public static string Hash(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return "";
        }
    }

    /// <summary>静态扫出可能用到的敏感能力；扫不出来就返回空列表（表示没发现常见危险调用）</summary>
    public static IReadOnlyList<string> Tags(string dllPath)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        var refs = new List<string>();
        var text = "";

        try
        {
            using (var stream = File.OpenRead(dllPath))
            using (var pe = new PEReader(stream))
            {
                if (pe.HasMetadata)
                {
                    var reader = pe.GetMetadataReader();
                    foreach (var handle in reader.AssemblyReferences)
                    {
                        var reference = reader.GetAssemblyReference(handle);
                        refs.Add(reader.GetString(reference.Name));
                    }
                }
            }
        }
        catch
        {
            // 内存里没有元数据也无所谓，下面的字符串扫描照跑
        }

        try
        {
            // 元数据里的类型 / 方法名是 UTF-8，直接按 UTF-8 扫一遍就能覆盖绝大多数线索
            var bytes = File.ReadAllBytes(dllPath);
            text = Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            text = "";
        }

        var haystack = string.Join('\n', refs) + "\n" + text;
        foreach (var (marker, tag) in Markers)
        {
            if (haystack.Contains(marker, StringComparison.OrdinalIgnoreCase)) tags.Add(tag);
        }

        return TagOrder.Where(tags.Contains).ToList();
    }
}
