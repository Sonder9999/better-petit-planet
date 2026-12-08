using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;

namespace BetterPetitPlanet.Core.DataSources.Mocks;

/// <summary>
/// 星布谷地百科图鉴本地 Mock 数据源，严格实现 IWikiDataService 契约，支持全 8 个分类离线浏览与搜索。
/// </summary>
public sealed class MockWikiDataService : IWikiDataService
{
    private readonly Dictionary<WikiCategory, List<WikiItemDetail>> _catalog;
    private readonly Dictionary<WikiCategory, DateTimeOffset> _syncedAt = new();

    public MockWikiDataService()
    {
        _catalog = BuildCatalog();
        var now = DateTimeOffset.Now;
        foreach (var category in Enum.GetValues<WikiCategory>())
        {
            _syncedAt[category] = now;
        }
    }

    public Task<IReadOnlyList<WikiItemSummary>> GetItemsAsync(
        WikiCategory category,
        string? search = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_catalog.TryGetValue(category, out var details))
        {
            return Task.FromResult<IReadOnlyList<WikiItemSummary>>(Array.Empty<WikiItemSummary>());
        }

        IEnumerable<WikiItemSummary> query = details.Select(d => d.Summary);
        if (!string.IsNullOrWhiteSpace(search))
        {
            string kw = search.Trim();
            query = query.Where(item =>
                item.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || item.Slug.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || item.SubCategory.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || item.RarityOrTag.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || item.ShortNote.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        return Task.FromResult<IReadOnlyList<WikiItemSummary>>(query.ToList());
    }

    public Task<WikiItemDetail?> GetItemDetailAsync(
        WikiCategory category,
        string slug,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(slug) || !_catalog.TryGetValue(category, out var details))
        {
            return Task.FromResult<WikiItemDetail?>(null);
        }

        var match = details.FirstOrDefault(d =>
            string.Equals(d.Summary.Slug, slug.Trim(), StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(match);
    }

    public async Task<WikiSyncResult> SyncCategoryAsync(
        WikiCategory category,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (forceRefresh)
        {
            await Task.Delay(120, ct).ConfigureAwait(false);
            _syncedAt[category] = DateTimeOffset.Now;
        }

        int count = _catalog.TryGetValue(category, out var list) ? list.Count : 0;
        var updatedAt = _syncedAt.TryGetValue(category, out var ts) ? ts : DateTimeOffset.Now;
        return new WikiSyncResult(category, count, updatedAt, FromCache: !forceRefresh);
    }

    private static Dictionary<WikiCategory, List<WikiItemDetail>> BuildCatalog()
    {
        return new Dictionary<WikiCategory, List<WikiItemDetail>>
        {
            [WikiCategory.Recipes] =
            [
                Detail("001", "stir-fried-greens", WikiCategory.Recipes, "炒鲜蔬", "炒菜", "简单", 120, "清脆爽口的田园时蔬",
                    new() { ["星系风味"] = "通行风味", ["厨具"] = "炒锅", ["食用效果"] = "恢复 30 力气", ["售价"] = "120 星币" },
                    ["任意时蔬 x2"],
                    "用新鲜采摘的嫩绿蔬菜旺火快炒而成，保留了最纯粹的清甜口感。"),
                Detail("002", "stir-fried-crab-shellfish", WikiCategory.Recipes, "炒蟹贝", "炒菜", "简单", 320, "鲜香弹嫩的海滨风味",
                    new() { ["星系风味"] = "通行风味", ["厨具"] = "煮锅", ["食用效果"] = "恢复 45 力气", ["售价"] = "320 星币" },
                    ["蟹类 x1", "贝类 x1"],
                    "用蟹和贝类蒸成的蒸汽海鲜，仿佛螃蟹吞吐着潮水。"),
                Detail("003", "urchin-steamed-egg", WikiCategory.Recipes, "刺锅海胆蒸蛋", "炒菜", "招牌", 560, "嫩滑绵密的海胆炖蛋",
                    new() { ["星系风味"] = "海风特调", ["厨具"] = "蒸锅", ["食用效果"] = "恢复 70 力气", ["售价"] = "560 星币" },
                    ["海胆 x1", "鸡蛋 x2", "高汤 x1"],
                    "以海胆壳为盏慢火蒸制，入口即化，海鲜甜味层层绽放。"),
                Detail("004", "hearty-braised-pot", WikiCategory.Recipes, "满满大烩菜", "炖菜", "招牌", 480, "暖胃管饱的农家大锅菜",
                    new() { ["星系风味"] = "禾夏风味", ["厨具"] = "炖锅", ["食用效果"] = "恢复 80 力气", ["售价"] = "480 星币" },
                    ["玉米 x1", "土豆 x1", "胡萝卜 x1", "鲜肉 x1"],
                    "将丰收季的各色根茎蔬菜与肉类同炖，香气浓郁。"),
                Detail("005", "tomato-fish-soup", WikiCategory.Recipes, "汤汁番茄鱼", "炖菜", "简单", 260, "酸甜开胃的番茄鱼汤",
                    new() { ["星系风味"] = "通行风味", ["厨具"] = "煮锅", ["食用效果"] = "恢复 50 力气", ["售价"] = "260 星币" },
                    ["任意鱼类 x1", "番茄 x2"],
                    "熟透的番茄熬出浓厚红汤，鱼肉吸满汤汁后格外鲜嫩。"),
                Detail("006", "fresh-fruit-laksa", WikiCategory.Recipes, "鲜果叻沙海鲜", "炖菜", "简单", 390, "微辣椰香的热带海鲜汤",
                    new() { ["星系风味"] = "南洋风味", ["厨具"] = "煮锅", ["食用效果"] = "恢复 60 力气", ["售价"] = "390 星币" },
                    ["鲜虾 x1", "热带鲜果 x1", "香料 x1"],
                    "椰浆与果香中和了辛辣，是夏日海风吹拂时的绝佳主菜。"),
                Detail("007", "dreamy-veggie-feast", WikiCategory.Recipes, "梦幻锦绣香蔬宴", "宴席", "招牌", 820, "色彩缤纷的节庆蔬菜拼盘",
                    new() { ["星系风味"] = "星谷盛宴", ["厨具"] = "料理台", ["食用效果"] = "恢复 110 力气", ["售价"] = "820 星币" },
                    ["紫色品质蔬菜 x2", "食用花卉 x1", "特级橄榄油 x1"],
                    "精选星谷当季珍稀蔬果摆盘，兼具观赏价值与极高饱腹感。"),
                Detail("008", "floral-fruit-tea", WikiCategory.Recipes, "花果茶", "饮品", "简单", 110, "清香解腻的午后茶饮",
                    new() { ["星系风味"] = "通行风味", ["厨具"] = "煮锅", ["食用效果"] = "恢复 30 力气", ["售价"] = "110 星币" },
                    ["水果 x1", "鲜花 x1"],
                    "由当地新鲜花瓣与果肉冲泡，适合在农忙间隙小憩品尝。")
            ],

            [WikiCategory.Flowers] =
            [
                Detail("F01", "red-sunflower", WikiCategory.Flowers, "红向日葵", "向日葵", "杂交", 95, "热烈明艳的赤红花盘",
                    new() { ["花种"] = "向日葵", ["培育方式"] = "红白杂交", ["生长周期"] = "2 天", ["售价"] = "95 星币" },
                    ["普通向日葵杂交培育"],
                    "沐浴阳光盛开的赤红色向日葵，常用于庭院主景装饰。"),
                Detail("F02", "yellow-sunflower", WikiCategory.Flowers, "黄向日葵", "向日葵", "基础", 45, "经典温暖的金色花朵",
                    new() { ["花种"] = "向日葵", ["培育方式"] = "种子直种", ["生长周期"] = "1 天", ["售价"] = "45 星币" },
                    ["商店种子购买"],
                    "星谷最常见的阳光花卉，花盘始终朝向温暖的光源。"),
                Detail("F03", "white-daisy", WikiCategory.Flowers, "白雏菊", "雏菊", "基础", 35, "清新素雅的白色小花",
                    new() { ["花种"] = "雏菊", ["培育方式"] = "种子直种", ["生长周期"] = "1 天", ["售价"] = "35 星币" },
                    ["商店种子购买", "交错 2x10 灌溉推荐"],
                    "生命力顽强的纯白雏菊，也是杂交培育珍稀花色的基础亲本。"),
                Detail("F04", "yellow-daisy", WikiCategory.Flowers, "黄雏菊", "雏菊", "基础", 35, "明快活泼的鹅黄花瓣",
                    new() { ["花种"] = "雏菊", ["培育方式"] = "种子直种", ["生长周期"] = "1 天", ["售价"] = "35 星币" },
                    ["商店种子购买"],
                    "与白雏菊交错种植可高效触发 3x2 浇水范围并培育新花色。"),
                Detail("F05", "cyan-daisy", WikiCategory.Flowers, "青雏菊", "雏菊", "稀有", 160, "清透如湖水的青色雏菊",
                    new() { ["花种"] = "雏菊", ["培育方式"] = "进阶杂交", ["生长周期"] = "2 天", ["售价"] = "160 星币" },
                    ["白雏菊 + 黄雏菊 概率产出"],
                    "晨露沾染花瓣时泛出柔和青光，深受友邻喜爱。"),
                Detail("F06", "pale-pink-daisy", WikiCategory.Flowers, "淡粉雏菊", "雏菊", "稀有", 180, "柔和温婉的樱粉色雏菊",
                    new() { ["花种"] = "雏菊", ["培育方式"] = "进阶杂交", ["生长周期"] = "2 天", ["售价"] = "180 星币" },
                    ["多代雏菊杂交培育"],
                    "花瓣边缘带有淡淡渐变粉色，适合制作花束礼赠。")
            ],

            [WikiCategory.Fish] =
            [
                Detail("FI01", "golden-carp", WikiCategory.Fish, "金鳞锦鲤", "淡水鱼", "稀有", 680, "池塘深处的金色鱼影",
                    new() { ["水域"] = "内陆池塘", ["时段"] = "全天", ["天气"] = "晴朗", ["鱼影"] = "大" },
                    ["垂钓获取（建议直接出售）"],
                    "鳞片在日光下熠熠生辉的珍稀锦鲤，高价鱼建议直接出售。"),
                Detail("FI02", "sea-bream", WikiCategory.Fish, "银海鲷", "海鱼", "普通", 180, "近海常见的银白鱼群",
                    new() { ["水域"] = "海岸浅滩", ["时段"] = "白天", ["天气"] = "不限", ["鱼影"] = "中" },
                    ["垂钓获取", "适合烹饪星速订单"],
                    "肉质紧实鲜甜，既可直接售卖也能作为多道海鲜菜谱的主料。"),
                Detail("FI03", "starlight-jelly", WikiCategory.Fish, "星辉水母", "海鱼", "珍稀", 920, "夜海漂浮的微光水母",
                    new() { ["水域"] = "深海礁石", ["时段"] = "夜晚 (19:00-04:00)", ["天气"] = "晴夜", ["鱼影"] = "中" },
                    ["夜间海岸垂钓"],
                    "伞盖下闪烁着细碎星芒，仅在静谧的晴朗夜晚现身。")
            ],

            [WikiCategory.Crops] =
            [
                Detail("C01", "chili", WikiCategory.Crops, "辣椒", "常规作物", "高价热卖", 18, "市集热门高倍率作物",
                    new() { ["成熟周期"] = "2 天", ["推荐地块"] = "35 格分区种植", ["市集参考价"] = "15-21 星币" },
                    ["辣椒种子种植"],
                    "好星友市集常驻高价目标，建议关注刷新倒计时择高出手。"),
                Detail("C02", "rice", WikiCategory.Crops, "水稻", "常规作物", "稳定收益", 16, "料理刚需基础谷物",
                    new() { ["成熟周期"] = "2 天", ["推荐地块"] = "丰硕纯种块", ["市集参考价"] = "14-21 星币" },
                    ["水稻种子种植"],
                    "丰收时稻穗金黄饱满，既是主食原料也是市集常见收购品。"),
                Detail("C03", "wheat", WikiCategory.Crops, "小麦", "常规作物", "基础谷物", 10, "烘焙与面点核心原料",
                    new() { ["成熟周期"] = "1 天", ["推荐地块"] = "连片农田", ["市集参考价"] = "6-14 星币" },
                    ["小麦种子种植"],
                    "生长迅速、易于量产，适合快速周转农田轮作。")
            ],

            [WikiCategory.Bugs] =
            [
                Detail("B01", "jade-butterfly", WikiCategory.Bugs, "翠翼粉蝶", "蝶类", "普通", 120, "花丛间翩跹起舞的绿蝶",
                    new() { ["栖息地"] = "花田 / 草坡", ["时段"] = "06:00-18:00", ["天气"] = "晴天" },
                    ["捕虫网捕捉"],
                    "常停驻在向日葵与雏菊花瓣上，靠近时需放轻脚步。"),
                Detail("B02", "amber-beetle", WikiCategory.Bugs, "琥珀独角仙", "甲虫", "稀有", 540, "树干上栖息的琥珀甲虫",
                    new() { ["栖息地"] = "阔叶树干", ["时段"] = "19:00-05:00", ["天气"] = "不限" },
                    ["夜间树干捕捉"],
                    "甲壳呈现出温润的琥珀光泽，受惊后会迅速飞离。")
            ],

            [WikiCategory.ShoreCreatures] =
            [
                Detail("S01", "coral-crab", WikiCategory.ShoreCreatures, "珊瑚招潮蟹", "甲壳类", "普通", 150, "退潮沙滩上横行的小蟹",
                    new() { ["区域"] = "金色沙滩", ["时段"] = "全天", ["用途"] = "炒蟹贝主料" },
                    ["赶海拾取"],
                    "挥舞着一只橙红色大螯，是制作炒蟹贝的优质新鲜食材。"),
                Detail("S02", "pearl-clam", WikiCategory.ShoreCreatures, "星珠文蛤", "贝类", "稀有", 360, "藏于湿沙中的微光贝壳",
                    new() { ["区域"] = "潮间带浅滩", ["时段"] = "退潮时段", ["用途"] = "图鉴收藏 / 料理" },
                    ["赶海挖掘"],
                    "壳面带有星纹光泽，偶尔能在其中发现细腻的星辉珍珠。")
            ],

            [WikiCategory.Neighbors] =
            [
                Detail("1010", "yunguo", WikiCategory.Neighbors, "云果", "禾夏的友邻", "9月19日", null, "闷果儿 · 一叶小星球",
                    new() { ["昵称"] = "闷果儿", ["星系"] = "禾夏", ["星球"] = "一叶小星球", ["生日"] = "9月19日", ["作息"] = "7:00 出门 / 22:00 回家", ["特质"] = "捕虫爱好者" },
                    ["外婆菜饭", "竹香苹果冰"],
                    "来自禾夏一叶小星球的星布谷地友邻，性格温润恬静，偏爱家常米饭与清甜冰饮。"),
                Detail("1011", "medowlyn", WikiCategory.Neighbors, "绵朵莉", "禾夏的友邻", "5月12日", null, "朵莉 · 绒云牧场",
                    new() { ["昵称"] = "朵莉", ["星系"] = "禾夏", ["星球"] = "绒云牧场", ["生日"] = "5月12日", ["作息"] = "8:00 出门 / 21:30 回家", ["特质"] = "园艺达人" },
                    ["花果茶", "淡粉雏菊花束"],
                    "热爱照料花田与编织毛绒手作的温柔友邻，午后常在花架旁小憩。")
            ],

            [WikiCategory.Materials] =
            [
                Detail("M01", "warm-oak-wood", WikiCategory.Materials, "暖橡木", "木材", "基础", 25, "建筑与家具通用原木",
                    new() { ["来源"] = "砍伐橡树", ["用途"] = "家具制作 / 设施升级" },
                    ["自动砍树采集"],
                    "纹理细腻温润的优质木材，星谷扩建阶段需求量极大。"),
                Detail("M02", "starlight-ore", WikiCategory.Materials, "星辉矿石", "矿产", "稀有", 140, "蕴含微光的蓝金矿石",
                    new() { ["来源"] = "矿脉敲击", ["用途"] = "高级工具打造" },
                    ["高地矿点采集"],
                    "在矿脉深处开采出的闪烁原矿，可锻造耐用度更高的农具与鱼竿。")
            ]
        };
    }

    private static WikiItemDetail Detail(
        string id,
        string slug,
        WikiCategory category,
        string name,
        string subCategory,
        string tag,
        int? sellPrice,
        string shortNote,
        Dictionary<string, string> attributes,
        List<string> sources,
        string description)
    {
        var summary = new WikiItemSummary(id, slug, category, name, subCategory, tag, string.Empty, sellPrice, shortNote);
        return new WikiItemDetail(summary, attributes, sources, description);
    }
}
