using System.Globalization;

namespace CometLauncher.Services;

/// <summary>系统语言 → Minecraft 语言代码（options.txt 里 lang 的取值）。</summary>
public static class GameLanguage
{
    /// <summary>当前系统的游戏语言代码：优先 Windows 显示语言，其次区域格式；没有对应语言返回 null</summary>
    public static string? SystemLocale =>
        FromCulture(CultureInfo.CurrentUICulture) ?? FromCulture(CultureInfo.CurrentCulture);

    /// <summary>把一个 .NET 区域设置翻成 Minecraft 语言代码，不支持的返回 null</summary>
    public static string? FromCulture(CultureInfo? culture)
    {
        if (culture == null || string.IsNullOrEmpty(culture.Name)) return null;

        var name = culture.Name.ToLowerInvariant();
        var lang = culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var region = RegionOf(name);

        // 这几种语言在游戏里按地区拆成多份，必须看地区
        switch (lang)
        {
            case "zh":
                // 繁体：zh-TW / zh-HK / zh-MO / zh-Hant
                if (region is "tw" or "hk" or "mo" || name.Contains("hant")) return "zh_tw";
                return "zh_cn";

            case "pt":
                return region == "pt" ? "pt_pt" : "pt_br";

            case "es":
                return region switch
                {
                    "mx" or "419" => "es_mx",
                    "ar" => "es_ar",
                    "cl" => "es_cl",
                    "ec" => "es_ec",
                    "uy" => "es_uy",
                    "ve" => "es_ve",
                    _ => "es_es"
                };

            case "en":
                return region switch
                {
                    "gb" => "en_gb",
                    "au" => "en_au",
                    "ca" => "en_ca",
                    "nz" => "en_nz",
                    _ => "en_us"
                };
        }

        return ByLanguage.TryGetValue(lang, out var locale) ? locale : null;
    }

    /// <summary>区域码：取区域设置名的最后一段（en-US → us，es-419 → 419，zh-Hans-CN → cn）</summary>
    private static string RegionOf(string lowerName)
    {
        var idx = lowerName.LastIndexOf('-');
        return idx >= 0 && idx < lowerName.Length - 1 ? lowerName[(idx + 1)..] : "";
    }

    /// <summary>不按地区细分的语言：取游戏里对应的主语言</summary>
    private static readonly Dictionary<string, string> ByLanguage = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ja"] = "ja_jp",
        ["ko"] = "ko_kr",
        ["fr"] = "fr_fr",
        ["de"] = "de_de",
        ["it"] = "it_it",
        ["ru"] = "ru_ru",
        ["pl"] = "pl_pl",
        ["nl"] = "nl_nl",
        ["tr"] = "tr_tr",
        ["uk"] = "uk_ua",
        ["cs"] = "cs_cz",
        ["hu"] = "hu_hu",
        ["sv"] = "sv_se",
        ["da"] = "da_dk",
        ["fi"] = "fi_fi",
        ["nb"] = "no_no",
        ["nn"] = "no_no",
        ["no"] = "no_no",
        ["el"] = "el_gr",
        ["he"] = "he_il",
        ["iw"] = "he_il",
        ["ar"] = "ar_sa",
        ["hi"] = "hi_in",
        ["th"] = "th_th",
        ["vi"] = "vi_vn",
        ["id"] = "id_id",
        ["in"] = "id_id",
        ["bg"] = "bg_bg",
        ["ro"] = "ro_ro",
        ["sk"] = "sk_sk",
        ["sl"] = "sl_si",
        ["hr"] = "hr_hr",
        ["sr"] = "sr_sp",
        ["lt"] = "lt_lt",
        ["lv"] = "lv_lv",
        ["et"] = "et_ee",
        ["ca"] = "ca_es",
        ["eu"] = "eu_es",
        ["gl"] = "gl_es",
        ["is"] = "is_is",
        ["ga"] = "ga_ie",
        ["mk"] = "mk_mk",
        ["sq"] = "sq_al",
        ["be"] = "be_by",
        ["bs"] = "bs_ba",
        ["fil"] = "fil_ph",
        ["tl"] = "fil_ph",
        ["ms"] = "ms_my",
        ["fa"] = "fa_ir",
        ["hy"] = "hy_am",
        ["ka"] = "ka_ge",
        ["kk"] = "kk_kz",
        ["ky"] = "ky_kg",
        ["uz"] = "uz_uz",
        ["az"] = "az_az",
    };
}
