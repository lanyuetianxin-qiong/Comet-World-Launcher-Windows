using System;
using System.Collections.Generic;

namespace CometLauncher.Services.Schematic;

/// <summary>常见方块的中文名与代表色（原理图材料清单 / 预览用）</summary>
public static class BlockChineseNames
{
    // key 不带 minecraft: 前缀
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        // 石质
        ["stone"] = "石头",
        ["cobblestone"] = "圆石",
        ["mossy_cobblestone"] = "苔石",
        ["granite"] = "花岗岩",
        ["polished_granite"] = "磨制花岗岩",
        ["diorite"] = "闪长岩",
        ["polished_diorite"] = "磨制闪长岩",
        ["andesite"] = "安山岩",
        ["polished_andesite"] = "磨制安山岩",
        ["deepslate"] = "深板岩",
        ["cobbled_deepslate"] = "深板岩圆石",
        ["polished_deepslate"] = "磨制深板岩",
        ["deepslate_tiles"] = "深板岩瓦",
        ["tuff"] = "凝灰岩",
        ["calcite"] = "方解石",
        ["dripstone_block"] = "滴水石块",
        ["stone_bricks"] = "石砖",
        ["mossy_stone_bricks"] = "苔石砖",
        ["cracked_stone_bricks"] = "裂纹石砖",
        ["chiseled_stone_bricks"] = "雕纹石砖",
        ["smooth_stone"] = "平滑石头",
        ["bedrock"] = "基岩",
        ["obsidian"] = "黑曜石",
        ["crying_obsidian"] = "哭泣的黑曜石",
        ["netherrack"] = "下界岩",
        ["end_stone"] = "末地石",
        ["end_stone_bricks"] = "末地石砖",

        // 泥土 / 自然
        ["dirt"] = "泥土",
        ["coarse_dirt"] = "砂土",
        ["rooted_dirt"] = "缠根泥土",
        ["grass_block"] = "草方块",
        ["podzol"] = "灰化土",
        ["mycelium"] = "菌丝体",
        ["farmland"] = "耕地",
        ["mud"] = "泥巴",
        ["clay"] = "黏土",
        ["sand"] = "沙子",
        ["red_sand"] = "红沙",
        ["gravel"] = "沙砾",
        ["moss_block"] = "苔藓块",
        ["snow_block"] = "雪块",
        ["ice"] = "冰",
        ["packed_ice"] = "浮冰",
        ["blue_ice"] = "蓝冰",
        ["water"] = "水",
        ["lava"] = "岩浆",

        // 木材（原木 / 木板 / 树叶）
        ["oak_log"] = "橡木原木",
        ["oak_planks"] = "橡木木板",
        ["oak_leaves"] = "橡木树叶",
        ["spruce_log"] = "云杉原木",
        ["spruce_planks"] = "云杉木板",
        ["spruce_leaves"] = "云杉树叶",
        ["birch_log"] = "白桦原木",
        ["birch_planks"] = "白桦木板",
        ["birch_leaves"] = "白桦树叶",
        ["jungle_log"] = "丛林原木",
        ["jungle_planks"] = "丛林木板",
        ["jungle_leaves"] = "丛林树叶",
        ["acacia_log"] = "金合欢原木",
        ["acacia_planks"] = "金合欢木板",
        ["acacia_leaves"] = "金合欢树叶",
        ["dark_oak_log"] = "深色橡木原木",
        ["dark_oak_planks"] = "深色橡木木板",
        ["dark_oak_leaves"] = "深色橡木树叶",
        ["mangrove_log"] = "红树原木",
        ["mangrove_planks"] = "红树木板",
        ["cherry_log"] = "樱花原木",
        ["cherry_planks"] = "樱花木板",
        ["bamboo_planks"] = "竹板",
        ["crimson_planks"] = "绯红木板",
        ["warped_planks"] = "诡异木板",

        // 砖 / 石英 / 其他建材
        ["bricks"] = "砖块",
        ["mud_bricks"] = "泥砖",
        ["nether_bricks"] = "下界砖块",
        ["red_nether_bricks"] = "红色下界砖块",
        ["quartz_block"] = "石英块",
        ["smooth_quartz"] = "平滑石英块",
        ["quartz_bricks"] = "石英砖",
        ["purpur_block"] = "紫珀块",
        ["prismarine"] = "海晶石",
        ["prismarine_bricks"] = "海晶石砖",
        ["dark_prismarine"] = "暗海晶石",
        ["sea_lantern"] = "海晶灯",
        ["glowstone"] = "荧石",
        ["shroomlight"] = "菌光体",
        ["magma_block"] = "岩浆块",
        ["soul_sand"] = "灵魂沙",
        ["soul_soil"] = "灵魂土",
        ["sponge"] = "海绵",
        ["hay_block"] = "干草捆",
        ["melon"] = "西瓜",
        ["pumpkin"] = "南瓜",
        ["bookshelf"] = "书架",
        ["crafting_table"] = "工作台",
        ["furnace"] = "熔炉",
        ["chest"] = "箱子",
        ["barrel"] = "木桶",
        ["hopper"] = "漏斗",
        ["iron_bars"] = "铁栏杆",
        ["ladder"] = "梯子",
        ["torch"] = "火把",
        ["lantern"] = "灯笼",
        ["glass"] = "玻璃",
        ["glass_pane"] = "玻璃板",
        ["scaffolding"] = "脚手架",
        ["redstone_lamp"] = "红石灯",
        ["note_block"] = "音符盒",
        ["jukebox"] = "唱片机",
        ["tnt"] = "TNT",
        ["target"] = "标靶",
        ["slime_block"] = "黏液块",
        ["honey_block"] = "蜂蜜块",
        ["amethyst_block"] = "紫水晶块",
        ["copper_block"] = "铜块",
        ["exposed_copper"] = "斑驳的铜块",
        ["weathered_copper"] = "锈蚀的铜块",
        ["oxidized_copper"] = "氧化的铜块",

        // 矿物块
        ["coal_block"] = "煤炭块",
        ["iron_block"] = "铁块",
        ["gold_block"] = "金块",
        ["diamond_block"] = "钻石块",
        ["emerald_block"] = "绿宝石块",
        ["lapis_block"] = "青金石块",
        ["redstone_block"] = "红石块",
        ["netherite_block"] = "下界合金块",
        ["ancient_debris"] = "远古残骸",

        // 羊毛 16 色
        ["white_wool"] = "白色羊毛",
        ["orange_wool"] = "橙色羊毛",
        ["magenta_wool"] = "品红色羊毛",
        ["light_blue_wool"] = "淡蓝色羊毛",
        ["yellow_wool"] = "黄色羊毛",
        ["lime_wool"] = "黄绿色羊毛",
        ["pink_wool"] = "粉红色羊毛",
        ["gray_wool"] = "灰色羊毛",
        ["light_gray_wool"] = "淡灰色羊毛",
        ["cyan_wool"] = "青色羊毛",
        ["purple_wool"] = "紫色羊毛",
        ["blue_wool"] = "蓝色羊毛",
        ["brown_wool"] = "棕色羊毛",
        ["green_wool"] = "绿色羊毛",
        ["red_wool"] = "红色羊毛",
        ["black_wool"] = "黑色羊毛",

        // 混凝土 16 色
        ["white_concrete"] = "白色混凝土",
        ["orange_concrete"] = "橙色混凝土",
        ["magenta_concrete"] = "品红色混凝土",
        ["light_blue_concrete"] = "淡蓝色混凝土",
        ["yellow_concrete"] = "黄色混凝土",
        ["lime_concrete"] = "黄绿色混凝土",
        ["pink_concrete"] = "粉红色混凝土",
        ["gray_concrete"] = "灰色混凝土",
        ["light_gray_concrete"] = "淡灰色混凝土",
        ["cyan_concrete"] = "青色混凝土",
        ["purple_concrete"] = "紫色混凝土",
        ["blue_concrete"] = "蓝色混凝土",
        ["brown_concrete"] = "棕色混凝土",
        ["green_concrete"] = "绿色混凝土",
        ["red_concrete"] = "红色混凝土",
        ["black_concrete"] = "黑色混凝土",

        // 陶瓦
        ["terracotta"] = "陶瓦",
        ["white_terracotta"] = "白色陶瓦",
        ["orange_terracotta"] = "橙色陶瓦",
        ["yellow_terracotta"] = "黄色陶瓦",
        ["brown_terracotta"] = "棕色陶瓦",
        ["red_terracotta"] = "红色陶瓦",
        ["blue_terracotta"] = "蓝色陶瓦",
        ["cyan_terracotta"] = "青色陶瓦",
        ["black_terracotta"] = "黑色陶瓦",
        ["light_gray_terracotta"] = "淡灰色陶瓦"
    };

    // 代表色（0xRRGGBB），没收录的用灰
    private static readonly Dictionary<string, uint> Colors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["stone"] = 0x7F7F7F, ["cobblestone"] = 0x7A7A7A, ["mossy_cobblestone"] = 0x5E6B4A,
        ["granite"] = 0x9A6B5A, ["diorite"] = 0xC9C9C9, ["andesite"] = 0x8A8A8A,
        ["deepslate"] = 0x4A4A4A, ["cobbled_deepslate"] = 0x3D3D3D, ["tuff"] = 0x6B6B63,
        ["calcite"] = 0xDFDFDA, ["stone_bricks"] = 0x7A7A7A, ["smooth_stone"] = 0x9E9E9E,
        ["bedrock"] = 0x2D2D2D, ["obsidian"] = 0x14101D, ["netherrack"] = 0x6B2B2B,
        ["end_stone"] = 0xDDE0A0, ["end_stone_bricks"] = 0xD8DBA0,

        ["dirt"] = 0x8B6240, ["coarse_dirt"] = 0x77533A, ["grass_block"] = 0x6A9B3F,
        ["podzol"] = 0x6B4A2A, ["mycelium"] = 0x8A7A8A, ["farmland"] = 0x6B4A2A,
        ["sand"] = 0xDBD3A0, ["red_sand"] = 0xA9581E, ["gravel"] = 0x8A8683,
        ["clay"] = 0xA0A5B3, ["snow_block"] = 0xF2F5F7, ["ice"] = 0x9BC4EA,
        ["packed_ice"] = 0x8FB6E0, ["blue_ice"] = 0x74A8F0, ["water"] = 0x3A5BC8,
        ["lava"] = 0xE05A10, ["moss_block"] = 0x5A8A3A,

        ["oak_log"] = 0x6B5230, ["oak_planks"] = 0xB08B4F, ["oak_leaves"] = 0x4A7A2A,
        ["spruce_log"] = 0x4A3520, ["spruce_planks"] = 0x77513A, ["spruce_leaves"] = 0x3A5A3A,
        ["birch_log"] = 0xD7C68A, ["birch_planks"] = 0xD7C68A, ["birch_leaves"] = 0x6A8A4A,
        ["jungle_log"] = 0x6B5030, ["jungle_planks"] = 0xA97A5A, ["jungle_leaves"] = 0x4A8A2A,
        ["acacia_log"] = 0x6B4A2A, ["acacia_planks"] = 0xB8653A, ["acacia_leaves"] = 0x5A8A3A,
        ["dark_oak_log"] = 0x3A2A18, ["dark_oak_planks"] = 0x4A3520, ["dark_oak_leaves"] = 0x3A6A2A,
        ["cherry_log"] = 0x8A5A5A, ["cherry_planks"] = 0xE6B8B8,
        ["bamboo_planks"] = 0xC9B96A, ["crimson_planks"] = 0x8A4A5A, ["warped_planks"] = 0x3A6A6A,

        ["bricks"] = 0x9A5B4A, ["mud_bricks"] = 0x8A6A5A, ["nether_bricks"] = 0x3A2020,
        ["red_nether_bricks"] = 0x6A1A1A, ["quartz_block"] = 0xE8E2D8, ["smooth_quartz"] = 0xE8E2D8,
        ["purpur_block"] = 0xB08AB8, ["prismarine"] = 0x63A69A, ["prismarine_bricks"] = 0x6AA89A,
        ["dark_prismarine"] = 0x3A6B5A, ["sea_lantern"] = 0xC8E0D8, ["glowstone"] = 0xE8D08A,
        ["shroomlight"] = 0xE8A86A, ["magma_block"] = 0x8A3A1A, ["soul_sand"] = 0x5A4A3A,
        ["soul_soil"] = 0x4A3A2A, ["sponge"] = 0xC8C84A, ["hay_block"] = 0xD0B04A,
        ["melon"] = 0x6AA84A, ["pumpkin"] = 0xD88A2A, ["bookshelf"] = 0x8A6A3A,
        ["crafting_table"] = 0x9A6B3A, ["furnace"] = 0x6A6A6A, ["chest"] = 0x8A5A2A,
        ["barrel"] = 0x8A5A2A, ["hopper"] = 0x4A4A4A, ["iron_bars"] = 0x5A5A5A,
        ["ladder"] = 0x8A6A3A, ["lantern"] = 0xE8C86A, ["glass"] = 0xC8E8F0,
        ["glass_pane"] = 0xC8E8F0, ["scaffolding"] = 0xC8B06A, ["redstone_lamp"] = 0x8A5A2A,
        ["note_block"] = 0x8A6A3A, ["jukebox"] = 0x8A6A3A, ["tnt"] = 0xC04A3A,
        ["target"] = 0xE0D0C0, ["slime_block"] = 0x8AD07A, ["honey_block"] = 0xE8B84A,
        ["amethyst_block"] = 0x9A7AC8, ["copper_block"] = 0xC87A4A,
        ["exposed_copper"] = 0xA87A4A, ["weathered_copper"] = 0x8A8A5A, ["oxidized_copper"] = 0x5A9A7A,

        ["coal_block"] = 0x1A1A1A, ["iron_block"] = 0xD8D8D8, ["gold_block"] = 0xF0D84A,
        ["diamond_block"] = 0x6AD8D0, ["emerald_block"] = 0x3AD86A, ["lapis_block"] = 0x2A4A9A,
        ["redstone_block"] = 0xA81A1A, ["netherite_block"] = 0x4A3A3A, ["ancient_debris"] = 0x5A3A3A,

        ["white_wool"] = 0xE9ECEC, ["orange_wool"] = 0xF07613, ["magenta_wool"] = 0xBD44B3,
        ["light_blue_wool"] = 0x3AAFD9, ["yellow_wool"] = 0xF8C627, ["lime_wool"] = 0x70B919,
        ["pink_wool"] = 0xED8DAC, ["gray_wool"] = 0x3E4447, ["light_gray_wool"] = 0x8E8E86,
        ["cyan_wool"] = 0x158991, ["purple_wool"] = 0x792AAC, ["blue_wool"] = 0x35399D,
        ["brown_wool"] = 0x724728, ["green_wool"] = 0x546D1B, ["red_wool"] = 0xA12722,
        ["black_wool"] = 0x141519,

        ["white_concrete"] = 0xCFD5D6, ["orange_concrete"] = 0xE07020, ["magenta_concrete"] = 0xA840A0,
        ["light_blue_concrete"] = 0x3A9BC8, ["yellow_concrete"] = 0xF0C020, ["lime_concrete"] = 0x62B830,
        ["pink_concrete"] = 0xE690A0, ["gray_concrete"] = 0x3A3F42, ["light_gray_concrete"] = 0x8E8E86,
        ["cyan_concrete"] = 0x15808C, ["purple_concrete"] = 0x64209C, ["blue_concrete"] = 0x2C3A8C,
        ["brown_concrete"] = 0x6B4A28, ["green_concrete"] = 0x4A5A28, ["red_concrete"] = 0x8C2A22,
        ["black_concrete"] = 0x1A1A1A, ["terracotta"] = 0x9A6B4A
    };

    /// <summary>方块 ID 去掉命名空间与状态参数（minecraft:oak_log[axis=y] → oak_log）</summary>
    public static string Normalize(string blockId)
    {
        var id = blockId ?? "";
        var bracket = id.IndexOf('[');
        if (bracket >= 0) id = id[..bracket];
        id = id.Trim();
        if (id.StartsWith("minecraft:", StringComparison.OrdinalIgnoreCase))
            id = id["minecraft:".Length..];
        return id;
    }

    /// <summary>中文名；没有收录时用去掉命名空间的 ID</summary>
    public static string DisplayName(string blockId)
    {
        var key = Normalize(blockId);
        return Names.TryGetValue(key, out var name) ? name : key;
    }

    /// <summary>代表色 0xRRGGBB；没有收录时用灰</summary>
    public static uint ColorOf(string blockId) =>
        Colors.TryGetValue(Normalize(blockId), out var color) ? color : 0x808080;

    /// <summary>数量按「潜影盒 / 组 / 个」折算</summary>
    public static string FormatCount(long count)
    {
        if (count <= 0) return "0 个";

        var parts = new List<string>();
        var boxes = count / 1728;
        count %= 1728;
        var stacks = count / 64;
        count %= 64;

        if (boxes > 0) parts.Add(boxes + " 潜影盒");
        if (stacks > 0) parts.Add(stacks + " 组");
        if (count > 0) parts.Add(count + " 个");
        return string.Join(" + ", parts);
    }
}
