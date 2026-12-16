using System.Diagnostics;
using Microsoft.Win32;
using CometLauncher.Models;

namespace CometLauncher.Services;

/// <summary>Java 运行时检测与解析</summary>
public static class JavaDetector
{
    public static List<JavaInfo> DetectAll()
    {
        var result = new List<JavaInfo>();
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. JAVA_HOME
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrEmpty(javaHome)) candidates.Add(javaHome);

        // 2. PATH 中的 java
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            if (File.Exists(Path.Combine(dir, "java.exe")) || File.Exists(Path.Combine(dir, "javaw.exe")))
                candidates.Add(Path.GetDirectoryName(dir) ?? dir);
        }

        // 3. 注册表
        AddFromRegistry(candidates, @"SOFTWARE\JavaSoft\Java Runtime Environment");
        AddFromRegistry(candidates, @"SOFTWARE\JavaSoft\Java Development Kit");
        AddFromRegistry(candidates, @"SOFTWARE\JavaSoft\JDK");
        AddFromRegistry(candidates, @"SOFTWARE\Eclipse Adoptium\JDK");
        AddFromRegistry(candidates, @"SOFTWARE\Microsoft\JDK");

        // 4. 常见安装目录
        foreach (var baseDir in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            if (string.IsNullOrEmpty(baseDir)) continue;
            ScanDir(candidates, Path.Combine(baseDir, "Java"));
            ScanDir(candidates, Path.Combine(baseDir, "Eclipse Adoptium"));
            ScanDir(candidates, Path.Combine(baseDir, "Microsoft"));
            ScanDir(candidates, Path.Combine(baseDir, "Zulu"));
            ScanDir(candidates, Path.Combine(baseDir, "Amazon Corretto"));
        }

        // 5. Minecraft 官方捆绑运行时
        var mcRuntime = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ".minecraft", "runtime");
        if (Directory.Exists(mcRuntime))
        {
            foreach (var d in Directory.GetDirectories(mcRuntime))
                foreach (var sub in Directory.GetDirectories(d))
                    candidates.Add(sub);
        }

        foreach (var c in candidates)
        {
            var info = ParseDirectory(c);
            if (info != null && !result.Any(x => x.Path.Equals(info.Path, StringComparison.OrdinalIgnoreCase)))
                result.Add(info);
        }

        // 按版本从新到旧排序
        return result.OrderByDescending(x => x.MajorVersion).ToList();
    }

    public static JavaInfo? GetDefault(List<JavaInfo> list, int targetMajor = 0)
    {
        if (list.Count == 0) return null;
        if (targetMajor > 0)
        {
            var match = list.Where(x => x.MajorVersion >= targetMajor)
                            .OrderBy(x => x.MajorVersion).FirstOrDefault();
            if (match != null) return match;
        }
        return list.First();
    }

    private static void AddFromRegistry(HashSet<string> set, string keyPath)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(keyPath)
                ?? Registry.CurrentUser.OpenSubKey(keyPath);
            if (key == null) return;

            void Read(RegistryKey k)
            {
                foreach (var name in k.GetSubKeyNames())
                {
                    using var sub = k.OpenSubKey(name);
                    var home = sub?.GetValue("JavaHome") as string;
                    if (!string.IsNullOrEmpty(home)) set.Add(home);
                }
            }

            Read(key);
            var current = key.OpenSubKey("CurrentVersion");
            var home2 = current?.GetValue("JavaHome") as string;
            if (!string.IsNullOrEmpty(home2)) set.Add(home2);
        }
        catch { /* 忽略注册表读取失败 */ }
    }

    private static void ScanDir(HashSet<string> set, string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var d in Directory.GetDirectories(dir))
        {
            set.Add(d);
            var bin = Path.Combine(d, "bin");
            if (Directory.Exists(bin))
                set.Add(d);
        }
    }

    private static JavaInfo? ParseDirectory(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

        // 定位 javaw.exe：优先 dir/bin，其次 dir
        var exe = Path.Combine(dir, "bin", "javaw.exe");
        if (!File.Exists(exe)) exe = Path.Combine(dir, "javaw.exe");
        if (!File.Exists(exe)) return null;

        var props = ReadReleaseProps(dir);

        // 版本：release 文件 → 目录名 → 执行 java -version
        var version = props.TryGetValue("JAVA_VERSION", out var v) && !string.IsNullOrEmpty(v)
            ? v
            : ReadVersionFromDirName(dir) ?? ReadJavaVersionByExec(exe);

        var major = ParseMajor(version);

        return new JavaInfo
        {
            Path = exe,
            Version = string.IsNullOrEmpty(version) ? "未知版本" : version,
            MajorVersion = major,
            Arch = DetectArch(props, exe),
            Vendor = DetectVendor(props, dir)
        };
    }

    /// <summary>把 JDK 的 release 文件解析成键值对（KEY="value"）</summary>
    private static Dictionary<string, string> ReadReleaseProps(string dir)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in new[]
        {
            Path.Combine(dir, "release"),
            Path.Combine(Path.GetDirectoryName(dir) ?? dir, "release"),
        })
        {
            if (!File.Exists(path)) continue;
            try
            {
                foreach (var line in File.ReadAllLines(path))
                {
                    var idx = line.IndexOf('=');
                    if (idx <= 0) continue;
                    var key = line.Substring(0, idx).Trim();
                    var val = line.Substring(idx + 1).Trim().Trim('"');
                    if (key.Length > 0 && val.Length > 0)
                        dict[key] = val;
                }
            }
            catch { }
            break;
        }
        return dict;
    }

    /// <summary>位数：优先 release 的 OS_ARCH，退化用 java -version 的 "64-Bit"/"32-Bit"</summary>
    private static string DetectArch(Dictionary<string, string> props, string exe)
    {
        if (props.TryGetValue("OS_ARCH", out var arch) && !string.IsNullOrEmpty(arch))
        {
            // Windows 上：x86_64 / amd64 / aarch64 含 "64" 为 64 位，其余（x86/i386/i686/arm）为 32 位
            return arch.ToLowerInvariant().Contains("64") ? "64" : "32";
        }

        var output = ExecJavaVersion(exe);
        if (output != null)
        {
            if (output.Contains("64-Bit")) return "64";
            if (output.Contains("32-Bit")) return "32";
        }
        return "64";
    }

    /// <summary>厂商识别：Azul Zulu / Oracle / Adoptium Temurin / Microsoft / Corretto 等</summary>
    private static string DetectVendor(Dictionary<string, string> props, string dir)
    {
        var implementor = props.GetValueOrDefault("IMPLEMENTOR") ?? "";
        var impVersion = props.GetValueOrDefault("IMPLEMENTOR_VERSION") ?? "";
        var text = (implementor + " " + impVersion).ToLowerInvariant();

        if (text.Contains("azul") || text.Contains("zulu")) return "Azul Zulu";
        if (text.Contains("temurin") || text.Contains("adoptium")) return "Adoptium Temurin";
        if (text.Contains("corretto") || text.Contains("amazon")) return "Amazon Corretto";
        if (text.Contains("microsoft")) return "Microsoft";
        if (text.Contains("liberica") || text.Contains("bellsoft")) return "Liberica";
        if (text.Contains("sapmachine") || text.Contains("sap")) return "SAP SapMachine";
        if (text.Contains("red hat") || text.Contains("redhat")) return "Red Hat";
        if (text.Contains("semeru") || text.Contains("ibm")) return "IBM Semeru";
        if (text.Contains("oracle")) return "Oracle";

        // 从目录名推断版本
        var dirName = new DirectoryInfo(dir).Name.ToLowerInvariant();
        if (dirName.Contains("zulu")) return "Azul Zulu";
        if (dirName.Contains("temurin") || dirName.Contains("adoptium")) return "Adoptium Temurin";
        if (dirName.Contains("corretto")) return "Amazon Corretto";
        if (dirName.Contains("liberica")) return "Liberica";

        return ""; // 未知厂商
    }

    /// <summary>从目录名解析版本，如 jdk-17.0.10、zulu-27、jre1.8.0_391</summary>
    private static string? ReadVersionFromDirName(string dir)
    {
        var name = new DirectoryInfo(dir).Name;
        var match = System.Text.RegularExpressions.Regex.Match(name, @"(?:jdk|jre|java|zulu)[-_]?(\d+)");
        if (match.Success)
        {
            var match2 = System.Text.RegularExpressions.Regex.Match(name, @"(?:jdk|zulu)-(\d+)\.(\d+)\.(\d+)");
            if (match2.Success)
                return $"{match2.Groups[1].Value}.{match2.Groups[2].Value}.{match2.Groups[3].Value}";
            var match3 = System.Text.RegularExpressions.Regex.Match(name, @"jre(\d+)\.(\d+)\.(\d+)_(\d+)");
            if (match3.Success)
                return $"{match3.Groups[1].Value}.{match3.Groups[2].Value}.{match3.Groups[3].Value}_{match3.Groups[4].Value}";
            return match.Groups[1].Value;
        }
        return null;
    }

    private static string? ReadJavaVersionByExec(string javawExe)
    {
        var output = ExecJavaVersion(javawExe);
        if (string.IsNullOrEmpty(output)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(output, @"version\s+""([^""]+)""");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? ExecJavaVersion(string javawExe)
    {
        var javaExe = Path.Combine(Path.GetDirectoryName(javawExe) ?? "", "java.exe");
        if (!File.Exists(javaExe)) javaExe = javawExe;
        try
        {
            var psi = new ProcessStartInfo(javaExe, "-version")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return null;
            var output = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return output;
        }
        catch { }
        return null;
    }

    private static int ParseMajor(string? version)
    {
        if (string.IsNullOrEmpty(version)) return 0;
        var m = System.Text.RegularExpressions.Regex.Match(version, @"^(\d+)(?:\.(\d+))?");
        if (!m.Success) return 0;
        var first = int.Parse(m.Groups[1].Value);
        // 1.8 → 8, 1.7 → 7
        if (first == 1 && m.Groups[2].Success)
            return int.Parse(m.Groups[2].Value);
        return first;
    }
}