using System;
using System.Collections.Generic;
using System.Linq;

namespace CometLauncher.Services;

/// <summary>模组中文名 / 类别标签的中英对照表。</summary>
public static class ModChineseNames
{
    // slug（小写）→ 中文名
    private static readonly Dictionary<string, string> BySlug = new(StringComparer.OrdinalIgnoreCase)
    {
        // ---- 优化类 ----
        ["sodium"] = "钠",
        ["sodium-extra"] = "钠 · 扩展",
        ["reeses-sodium-options"] = "Sodium 选项增强",
        ["lithium"] = "锂",
        ["phosphor"] = "磷光",
        ["krypton"] = "氪",
        ["ferritecore"] = "铁氧体核心",
        ["entityculling"] = "实体渲染机制优化",
        ["indium"] = "铟",
        ["continuity"] = "连续性",
        ["iris"] = "Iris 光影",
        ["oculus"] = "Oculus 光影",
        ["embeddium"] = "内嵌式优化",
        ["rubidium"] = "铷",
        ["modernfix"] = "现代修复",
        ["canary"] = "金丝雀",
        ["memoryleakfix"] = "内存泄漏修复",
        ["immediatelyfast"] = "即时渲染优化",
        ["moreculling"] = "更多剔除",
        ["badoptimizations"] = "极致优化",
        ["dynamic-fps"] = "动态帧率",
        ["c2me"] = "并发区块引擎",
        ["noisium"] = "噪声优化",
        ["threadtweak"] = "线程调优",
        ["particle-core"] = "粒子核心",
        ["optifine"] = "高清修复",
        ["distant-horizons"] = "遥远地平线",
        ["bobby"] = "鲍比（超远视距）",
        ["cuboid"] = "方块视距",
        ["sodium-shadowy-path-blocks"] = "Sodium 阴影路径",

        // ---- 基础库 / API ----
        ["fabric-api"] = "Fabric API",
        ["quilted-fabric-api"] = "Quilted Fabric API",
        ["architectury-api"] = "Architectury API",
        ["cloth-config"] = "布料配置 API",
        ["modmenu"] = "模组菜单",
        ["yacl"] = "YACL 配置库",
        ["owo-lib"] = "owo 库",
        ["geckolib"] = "GeckoLib 动画库",
        ["patchouli"] = "帕秋莉手册",
        ["playeranimator"] = "玩家动画库",
        ["cardinal-components-api"] = "Cardinal 组件 API",
        ["puzzles-lib"] = "Puzzles Lib",
        ["balm"] = "Balm 库",
        ["midnightlib"] = "MidnightLib",
        ["fabric-language-kotlin"] = "Fabric Kotlin 支持",
        ["forge-config-api-port"] = "Forge 配置 API 移植",
        ["trinkets"] = "饰品栏（Trinkets）",
        ["curios"] = "饰品栏（Curios）",
        ["pehkui"] = "体型缩放",

        // ---- 体验 / 界面 ----
        ["jei"] = "JEI 物品管理器",
        ["roughly-enough-items"] = "REI 物品管理器",
        ["emi"] = "EMI 物品管理器",
        ["appleskin"] = "苹果皮",
        ["jade"] = "Jade 信息显示",
        ["wthit"] = "WTHIT 信息显示",
        ["xaeros-minimap"] = "Xaero 的小地图",
        ["xaeros-world-map"] = "Xaero 的世界地图",
        ["journeymap"] = "旅行地图",
        ["betterf3"] = "更好的 F3",
        ["zoomify"] = "缩放",
        ["ok-zoomer"] = "OK 缩放",
        ["controlling"] = "按键冲突助手",
        ["better-advancements"] = "更好的进度",
        ["inventory-profiles-next"] = "背包配置",
        ["mouse-tweaks"] = "鼠标手势",
        ["inventory-sorter"] = "背包整理",
        ["shulkerboxtooltip"] = "潜影盒提示",
        ["toast-control"] = "提示控制",
        ["presence-footsteps"] = "脚步声",
        ["sound-physics-remastered"] = "声音物理重制",
        ["ambientsounds"] = "环境音效",
        ["dynamic-lights"] = "动态光源",
        ["lambdynamiclights"] = "Lamb 动态光源",
        ["replaymod"] = "回放模组",
        ["simple-voice-chat"] = "简单语音聊天",
        ["not-enough-animations"] = "更多动画",
        ["first-person-model"] = "第一人称模型",
        ["bettercombat"] = "更好的战斗",
        ["carry-on"] = "随身搬运",
        ["waystones"] = "传送石碑",
        ["comforts"] = "舒适睡袋",
        ["corpse"] = "尸体（死亡不掉落）",

        // ---- 内容类 ----
        ["create"] = "机械动力",
        ["farmers-delight"] = "农夫乐事",
        ["botania"] = "植物魔法",
        ["mekanism"] = "通用机械",
        ["thermal-foundation"] = "热力基础",
        ["immersive-engineering"] = "沉浸工程",
        ["tinkers-construct"] = "匠魂",
        ["applied-energistics-2"] = "应用能源 2",
        ["ae2"] = "应用能源 2",
        ["refined-storage"] = "精致存储",
        ["iron-chests"] = "铁箱子",
        ["sophisticated-backpacks"] = "精致背包",
        ["travellers-backpack"] = "旅行者背包",
        ["cobblemon"] = "方块宝可梦",
        ["pixelmon"] = "宝可梦",
        ["the-aether"] = "天境",
        ["twilight-forest"] = "暮色森林",
        ["blue-skies"] = "蓝色天空",
        ["biomes-o-plenty"] = "超多生物群系",
        ["byg"] = "你将去的生物群系",
        ["terralith"] = "泰拉利特地形",
        ["tectonic"] = "地质构造",
        ["immersive-portals"] = "沉浸式传送门",
        ["sereneseasons"] = "静谧四季",
        ["quark"] = "夸克",
        ["supplementaries"] = "附属功能",
        ["handcrafted"] = "手工艺家具",
        ["framedblocks"] = "镶框方块",
        ["worldedit"] = "创世神 WorldEdit",
        ["litematica"] = "投影 Litematica",
        ["minihud"] = "MiniHUD",
        ["tweakeroo"] = "Tweakeroo",
        ["axiom"] = "Axiom 建造",
        ["spell-engine"] = "法术引擎",
        ["origins"] = "起源",
        ["mca"] = "我的世界来世"
    };

    // 中文名 → 英文关键词（中文搜索时用）
    private static readonly Dictionary<string, string> PhraseToEnglish = new()
    {
        ["钠"] = "sodium",
        ["锂"] = "lithium",
        ["氪"] = "krypton",
        ["铟"] = "indium",
        ["铷"] = "rubidium",
        ["铁氧体"] = "ferritecore",
        ["实体渲染"] = "entityculling",
        ["优化"] = "optimization",
        ["光影"] = "shader",
        ["着色器"] = "shader",
        ["资源包"] = "resource pack",
        ["材质包"] = "resource pack",
        ["整合包"] = "modpack",
        ["地图"] = "map",
        ["机械动力"] = "create",
        ["农夫乐事"] = "farmers delight",
        ["植物魔法"] = "botania",
        ["通用机械"] = "mekanism",
        ["匠魂"] = "tinkers construct",
        ["应用能源"] = "applied energistics",
        ["物品管理器"] = "jei",
        ["小地图"] = "minimap",
        ["地图集"] = "map",
        ["语音"] = "voice chat",
        ["动态光源"] = "dynamic lights",
        ["暮色森林"] = "twilight forest",
        ["天境"] = "aether",
        ["宝可梦"] = "cobblemon",
        ["家具"] = "furniture",
        ["食物"] = "food",
        ["建筑"] = "building",
        ["魔法"] = "magic",
        ["科技"] = "technology",
        ["冒险"] = "adventure",
        ["装饰"] = "decoration",
        ["工具"] = "utility",
        ["载具"] = "transport",
        ["战斗"] = "combat",
        ["存储"] = "storage",
        ["背包"] = "backpack"
    };

    // 类别 / 加载器标签 → 中文
    private static readonly Dictionary<string, string> TagLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["optimization"] = "优化",
        ["decoration"] = "装饰",
        ["adventure"] = "冒险",
        ["utility"] = "工具",
        ["worldgen"] = "世界生成",
        ["technology"] = "科技",
        ["magic"] = "魔法",
        ["library"] = "支持库",
        ["storage"] = "存储",
        ["equipment"] = "装备",
        ["food"] = "食物",
        ["mobs"] = "生物",
        ["transportation"] = "交通",
        ["automation"] = "自动化",
        ["combat"] = "战斗",
        ["building"] = "建筑",
        ["management"] = "管理",
        ["redstone"] = "红石",
        ["social"] = "社交",
        ["economy"] = "经济",
        ["minigame"] = "小游戏",
        ["cursed"] = "恶搞",
        ["realism"] = "真实感",
        ["lightweight"] = "轻量",
        ["simplistic"] = "简约",
        ["themed"] = "主题",
        ["tweaks"] = "微调",
        ["qol"] = "体验优化",
        ["game-mechanics"] = "游戏机制",
        ["core-shaders"] = "核心光影",
        ["fantasy"] = "奇幻",
        ["realistic"] = "写实",
        ["semi-realistic"] = "半写实",
        ["cartoon"] = "卡通",
        ["vanilla-like"] = "原版风",
        ["blooms"] = "泛光",
        ["colored-lighting"] = "彩色光照",
        ["pbr"] = "PBR",
        ["high"] = "高配",
        ["low"] = "低配",
        ["medium"] = "中配",
        ["audio"] = "音效",
        ["blocks"] = "方块",
        ["entities"] = "实体",
        ["gui"] = "界面",
        ["fonts"] = "字体",
        ["modded"] = "模组整合",
        ["datapack"] = "数据包",
        ["challenging"] = "硬核",
        ["kitchen-sink"] = "大杂烩",
        ["multiplayer"] = "多人",
        ["fabric"] = "Fabric",
        ["quilt"] = "Quilt",
        ["forge"] = "Forge",
        ["neoforge"] = "NeoForge",
        ["liteloader"] = "LiteLoader",
        ["rift"] = "Rift"
    };

    /// <summary>按 slug / 英文标题找中文名；找不到返回空串</summary>
    public static string ChineseOf(string? slug, string? title)
    {
        // 标题本身就是中文的项目不用再翻译
        if (!string.IsNullOrWhiteSpace(title) && HasChinese(title)) return "";

        if (!string.IsNullOrWhiteSpace(slug) && BySlug.TryGetValue(slug.Trim(), out var bySlug))
            return bySlug;

        var key = Normalize(title);
        if (key.Length > 0 && BySlug.TryGetValue(key, out var byTitle))
            return byTitle;

        return "";
    }

    /// <summary>类别 / 加载器标签翻成中文，没有对照就原样返回</summary>
    public static string TagLabel(string raw) =>
        TagLabels.TryGetValue(raw, out var cn) ? cn : raw;

    /// <summary>把一句搜索词转成若干英文候选项：英文原样返回；</summary>
    public static IReadOnlyList<string> EnglishCandidates(string query)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return Array.Empty<string>();
        if (!HasChinese(q)) return new[] { q };

        var list = new List<string>();

        // 1) 整词命中中文名（如「钠」→ sodium、「机械动力」→ create）
        foreach (var (slug, cn) in BySlug)
            if (cn.Contains(q, StringComparison.Ordinal) || q.Contains(cn, StringComparison.Ordinal))
                Add(slug);

        // 2) 术语表
        foreach (var (cn, en) in PhraseToEnglish)
            if (cn.Contains(q, StringComparison.Ordinal) || q.Contains(cn, StringComparison.Ordinal))
                Add(en);

        return list;

        void Add(string term)
        {
            if (!list.Contains(term, StringComparer.OrdinalIgnoreCase)) list.Add(term);
        }
    }

    /// <summary>字符串里有没有汉字（判断要不要先做中英转换）</summary>
    public static bool HasChinese(string s) =>
        s.Any(c => c >= 0x4E00 && c <= 0x9FFF);

    private static string Normalize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var chars = s.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var joined = new string(chars);
        while (joined.Contains("--")) joined = joined.Replace("--", "-");
        return joined.Trim('-');
    }
}
