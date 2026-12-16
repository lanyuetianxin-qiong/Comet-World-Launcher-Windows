using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CometLauncher.Services;

/// <summary>本地 mods 目录里一个模组的元数据（尽量从 jar 内的描述文件读，读不到用文件名兜底）。</summary>
public sealed class ModMetaInfo
{
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public bool Enabled { get; set; }

    public string ModId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Authors { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>jar 内图标解出来的临时文件路径（没有则为空）</summary>
    public string? IconPath { get; set; }

    public string Homepage { get; set; } = "";
    public string Sources { get; set; } = "";
    public string Issues { get; set; } = "";

    /// <summary>检查更新结果：空 / 可更新 x.y.z / 已是最新 / 未找到</summary>
    public string UpdateStatus { get; set; } = "";
    public bool UpdateAvailable { get; set; }
}

/// <summary>
/// 读 jar 内的 fabric.mod.json / META-INF/mods.toml / mcmod.info / MANIFEST.MF，
/// 拿到模组名称、版本、作者、描述、图标与站点链接。
/// </summary>
public static class ModMetaReader
{
    public static ModMetaInfo Read(string path)
    {
        var enabled = !path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
        var fullName = Path.GetFileName(path);
        var fileName = enabled ? fullName : fullName[..^".disabled".Length];

        var fallbackName = Path.GetFileNameWithoutExtension(fileName);
        var meta = new ModMetaInfo
        {
            FilePath = path,
            FileName = fileName,
            Enabled = enabled,
            Name = fallbackName
        };

        try
        {
            using var zip = ZipFile.OpenRead(path);

            var parsed = TryFabric(zip, meta) || TryModsToml(zip, meta) || TryMcmodInfo(zip, meta);
            if (!parsed) TryManifest(zip, meta);

            if (string.IsNullOrWhiteSpace(meta.Name)) meta.Name = fallbackName;
            if (string.IsNullOrWhiteSpace(meta.Version) || meta.Version.StartsWith("${", StringComparison.Ordinal))
                meta.Version = GuessVersion(fileName);
        }
        catch
        {
            // 不是 zip / 损坏：保留文件名兜底
        }

        return meta;
    }

    // ===== Fabric =====

    private static bool TryFabric(ZipArchive zip, ModMetaInfo meta)
    {
        var entry = FindEntry(zip, "fabric.mod.json");
        if (entry == null) return false;

        using var doc = JsonDocument.Parse(ReadEntry(entry));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        meta.ModId = Str(root, "id");
        meta.Name = Str(root, "name");
        meta.Version = Str(root, "version");
        meta.Description = Clean(Str(root, "description"));

        if (root.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var a in authors.EnumerateArray())
            {
                if (a.ValueKind == JsonValueKind.String) names.Add(a.GetString() ?? "");
                else if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var n))
                    names.Add(n.GetString() ?? "");
            }
            meta.Authors = string.Join(", ", names.Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        if (root.TryGetProperty("contact", out var contact) && contact.ValueKind == JsonValueKind.Object)
        {
            meta.Homepage = Str(contact, "homepage");
            meta.Sources = Str(contact, "sources");
            meta.Issues = Str(contact, "issues");
        }

        var iconRel = "";
        if (root.TryGetProperty("icon", out var icon))
        {
            if (icon.ValueKind == JsonValueKind.String)
                iconRel = icon.GetString() ?? "";
            else if (icon.ValueKind == JsonValueKind.Object)
                iconRel = icon.EnumerateObject()
                    .OrderByDescending(p => IconSize(p.Name))
                    .Select(p => p.Value.GetString() ?? "")
                    .FirstOrDefault() ?? "";
        }

        if (iconRel.Length > 0) meta.IconPath = ExtractIcon(zip, iconRel, meta.FileName);
        return true;
    }

    // ===== Forge / NeoForge =====

    private static bool TryModsToml(ZipArchive zip, ModMetaInfo meta)
    {
        var entry = FindEntry(zip, "META-INF/mods.toml")
                    ?? FindEntry(zip, "META-INF/neoforge.mods.toml");
        if (entry == null) return false;

        string logo = "";
        var inMods = false;

        foreach (var raw in ReadEntry(entry).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            if (line.StartsWith("[["))
            {
                inMods = line.Equals("[[mods]]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim();
            var value = Unquote(line[(eq + 1)..]);

            // 只有 [[mods]] 段里的字段属于模组本身；顶层 description 只作兜底
            if (!inMods && key != "description") continue;

            switch (key)
            {
                case "modId" when meta.ModId.Length == 0:
                    meta.ModId = value;
                    break;
                case "displayName" when meta.Name.Length == 0 || meta.Name == Path.GetFileNameWithoutExtension(meta.FileName):
                    meta.Name = value;
                    break;
                case "version" when meta.Version.Length == 0 || meta.Version.StartsWith("${", StringComparison.Ordinal):
                    meta.Version = value;
                    break;
                case "authors" when meta.Authors.Length == 0:
                    meta.Authors = value;
                    break;
                case "description" when meta.Description.Length == 0:
                    meta.Description = Clean(value);
                    break;
                case "logoFile" when logo.Length == 0:
                    logo = value;
                    break;
            }
        }

        if (logo.Length > 0) meta.IconPath = ExtractIcon(zip, logo, meta.FileName);
        return true;
    }

    // ===== 旧版 Forge =====

    private static bool TryMcmodInfo(ZipArchive zip, ModMetaInfo meta)
    {
        var entry = FindEntry(zip, "mcmod.info");
        if (entry == null) return false;

        using var doc = JsonDocument.Parse(ReadEntry(entry));
        var root = doc.RootElement;

        var item = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 ? root[0] : root;
        if (item.ValueKind != JsonValueKind.Object) return false;

        meta.ModId = Str(item, "modid");
        meta.Name = Str(item, "name");
        meta.Version = Str(item, "version");
        meta.Description = Clean(Str(item, "description"));

        if (item.TryGetProperty("authorList", out var al) && al.ValueKind == JsonValueKind.Array)
            meta.Authors = string.Join(", ", al.EnumerateArray()
                .Select(x => x.GetString())
                .Where(x => !string.IsNullOrWhiteSpace(x)));

        var logo = Str(item, "logoFile");
        if (logo.Length > 0) meta.IconPath = ExtractIcon(zip, logo, meta.FileName);

        return true;
    }

    private static void TryManifest(ZipArchive zip, ModMetaInfo meta)
    {
        var entry = FindEntry(zip, "META-INF/MANIFEST.MF");
        if (entry == null) return;

        foreach (var raw in ReadEntry(entry).Split('\n'))
        {
            var idx = raw.IndexOf(':');
            if (idx <= 0) continue;

            var key = raw[..idx].Trim();
            var val = raw[(idx + 1)..].Trim();

            if (meta.Name == Path.GetFileNameWithoutExtension(meta.FileName)
                && key.Equals("Implementation-Title", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                meta.Name = val;
            if ((meta.Version.Length == 0 || meta.Version.StartsWith("${", StringComparison.Ordinal))
                && key.Equals("Implementation-Version", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                meta.Version = val;
        }
    }

    // ===== 工具 =====

    private static ZipArchiveEntry? FindEntry(ZipArchive zip, string name)
    {
        var normalized = name.Replace('\\', '/').TrimStart('/');
        var entry = zip.GetEntry(normalized);
        if (entry != null) return entry;

        return zip.Entries.FirstOrDefault(e =>
            e.FullName.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static string ReadEntry(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    /// <summary>把 jar 内图标解到临时目录（按 文件名+entry 哈希 缓存），返回本地路径</summary>
    private static string? ExtractIcon(ZipArchive zip, string rel, string key)
    {
        try
        {
            var entry = FindEntry(zip, rel);
            if (entry == null || entry.Length == 0 || entry.Length > 4 * 1024 * 1024) return null;

            var dir = Path.Combine(Path.GetTempPath(), "CometWorld", "modicons");
            Directory.CreateDirectory(dir);

            var ext = Path.GetExtension(entry.Name);
            if (string.IsNullOrEmpty(ext)) ext = ".png";

            var hash = System.Security.Cryptography.SHA1.HashData(
                System.Text.Encoding.UTF8.GetBytes(key + "|" + entry.FullName));
            var path = Path.Combine(dir, Convert.ToHexString(hash)[..16] + ext);

            if (!File.Exists(path))
            {
                using var src = entry.Open();
                using var dst = File.Create(path);
                src.CopyTo(dst);
            }

            return path;
        }
        catch
        {
            return null;
        }
    }

    private static int IconSize(string key) => int.TryParse(key, out var n) ? n : 0;

    private static string Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Trim()
            : "";

    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length == 0) return "";

        // 带引号：取第一对引号里的内容，忽略后面的行尾注释（如 "sodium-icon.png" #optional）
        if (value[0] == '"')
        {
            var end = value.IndexOf('"', 1);
            if (end > 0) return value[1..end];
        }
        if (value[0] == '\'')
        {
            var end = value.IndexOf('\'', 1);
            if (end > 0) return value[1..end];
        }

        // 裸值：截掉 # 注释
        var hash = value.IndexOf('#');
        if (hash >= 0) value = value[..hash].Trim();

        return value;
    }

    private static string Clean(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        text = text.Replace("\r", " ").Replace("\n", " ").Trim();
        while (text.Contains("  ")) text = text.Replace("  ", " ");
        return text.Length > 500 ? text[..500] : text;
    }

    /// <summary>文件名里最后一段版本号（1.20.1-0.5.3 → 0.5.3）</summary>
    private static string GuessVersion(string fileName)
    {
        var matches = Regex.Matches(fileName, @"\d+(?:\.\d+)+[A-Za-z0-9_\.\-]*");
        if (matches.Count == 0) return "";

        return matches[^1].Value.TrimEnd('.', '-');
    }
}
