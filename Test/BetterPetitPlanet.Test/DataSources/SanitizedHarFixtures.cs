namespace BetterPetitPlanet.Test.DataSources;

/// <summary>
/// 基于 har_sanitized/ 脱敏抓包结构提取的离线测试样本（不含任何真实 Cookie、UID 或个人隐私）。
/// </summary>
internal static class SanitizedHarFixtures
{
    public const string MihoyoLoginInfoOk = """
    {
      "retcode": 0,
      "message": "OK",
      "data": {
        "game": "hyg",
        "region": "prod_gf_cn",
        "game_uid": "DEMO_UID_001",
        "game_biz": "",
        "level": 14,
        "nickname": "星友测试号",
        "region_name": "prod_gf_cn",
        "type": 0,
        "account_id": "DEMO_ACC_001"
      }
    }
    """;

    public const string MihoyoAuthExpired = """
    {
      "retcode": -100,
      "message": "尚未登录",
      "data": null
    }
    """;

    public const string MihoyoShopHomeOk = """
    {
      "retcode": 0,
      "message": "OK",
      "data": {
        "player": {
          "uid": "DEMO_UID_001",
          "nickname": "星友测试号",
          "avatar_id": 32,
          "avatar_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/d0301f12394939d17cfbead0027ca1d8.png",
          "region_name": "prod_gf_cn"
        },
        "crop_countdown": {
          "server_time": "1796630414",
          "refresh_end_time": "1796644800",
          "remain_seconds": "14386",
          "refresh_start_time": "1796616000",
          "logged_in_current_slot": true
        },
        "seed_countdown": {
          "server_time": "1796630414",
          "refresh_end_time": "1796680800",
          "remain_seconds": "50386",
          "refresh_start_time": "1796594400",
          "logged_in_current_slot": true
        },
        "visit_code": "DEMO_VISIT_01"
      }
    }
    """;

    public const string MihoyoFilterOptionsCropPage1 = """
    {
      "retcode": 0,
      "message": "OK",
      "data": {
        "items": [
          { "id": 30215, "value": "小麦" },
          { "id": 120027, "value": "水稻" },
          { "id": 120082, "value": "辣椒" }
        ],
        "has_more": true,
        "offset": 3
      }
    }
    """;

    public const string MihoyoFilterOptionsCropPage2 = """
    {
      "retcode": 0,
      "message": "OK",
      "data": {
        "items": [
          { "id": 120082, "value": "辣椒" },
          { "id": 120099, "value": "草莓" }
        ],
        "has_more": false,
        "offset": 5
      }
    }
    """;

    public const string MihoyoMarketListSeedEmpty = """
    {
      "retcode": 0,
      "message": "OK",
      "data": {
        "entries": [],
        "page_size": 10,
        "cur_batch_id": 537360872,
        "prev_batch_id": 537359432,
        "cur_refresh_end_time": "1796680800"
      }
    }
    """;

    public const string MihoyoMarketListCropBatch1 = """
    {
      "retcode": 0,
      "message": "OK",
      "data": {
        "entries": [
          {
            "publisher": {
              "uid": "DEMO_PUB_101",
              "nickname": "星友甲",
              "avatar_id": 5,
              "avatar_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/ca3fb49b0e68804e9cc14962faaba755.png",
              "region_name": "prod_gf_cn"
            },
            "item": {
              "item_id": 120082,
              "name": "辣椒",
              "icon_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/993306e378f21275f56b8502e129ecc6.png",
              "price": 18
            },
            "visit_code": "",
            "stale_period": false,
            "batch_id": 268925776,
            "publish_id": "PUB_001"
          },
          {
            "publisher": {
              "uid": "DEMO_PUB_102",
              "nickname": "星友乙",
              "avatar_id": 15,
              "avatar_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/97b14627c9f33e4eab665c90c054c4f3.png",
              "region_name": "prod_gf_cn"
            },
            "item": {
              "item_id": 120082,
              "name": "辣椒",
              "icon_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/993306e378f21275f56b8502e129ecc6.png",
              "price": 30
            },
            "visit_code": "STALE_CODE",
            "stale_period": true,
            "batch_id": 268925776,
            "publish_id": "PUB_STALE"
          }
        ],
        "page_size": 10,
        "cur_batch_id": 268925776,
        "prev_batch_id": 268925000,
        "cur_refresh_end_time": "1796644800"
      }
    }
    """;

    public const string MihoyoMarketListCropBatch2 = """
    {
      "retcode": 0,
      "message": "OK",
      "data": {
        "entries": [
          {
            "publisher": {
              "uid": "DEMO_PUB_101",
              "nickname": "星友甲",
              "avatar_id": 5,
              "avatar_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/ca3fb49b0e68804e9cc14962faaba755.png",
              "region_name": "prod_gf_cn"
            },
            "item": {
              "item_id": 120082,
              "name": "辣椒",
              "icon_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/993306e378f21275f56b8502e129ecc6.png",
              "price": 18
            },
            "visit_code": "CODE_DUP_18",
            "stale_period": false,
            "batch_id": 268925777,
            "publish_id": "PUB_001"
          },
          {
            "publisher": {
              "uid": "DEMO_PUB_103",
              "nickname": "星友丙",
              "avatar_id": 24,
              "avatar_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/0c327c66e8789ce30e612588f3298d0e.png",
              "region_name": "prod_gf_cn"
            },
            "item": {
              "item_id": 120082,
              "name": "辣椒",
              "icon_url": "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/993306e378f21275f56b8502e129ecc6.png",
              "price": 25
            },
            "visit_code": "CODE_TOP_25",
            "stale_period": false,
            "batch_id": 268925777,
            "publish_id": "PUB_002"
          }
        ],
        "page_size": 10,
        "cur_batch_id": 268925777,
        "prev_batch_id": 268925776,
        "cur_refresh_end_time": "1796644800"
      }
    }
    """;

    public const string GametaMessagesZhHans = """
    {
      "zh-hans": {
        "nav": {
          "home": "首页",
          "neighbors": "友邻",
          "recipes": "菜谱",
          "creatures": "生物",
          "plants": "植物"
        },
        "foot": {
          "neighbors": "友邻列表",
          "recipes": "菜谱列表",
          "fish": "鱼类列表",
          "bugs": "虫类列表",
          "shore": "海滨生物列表",
          "crops": "作物列表",
          "flowers": "鲜花列表",
          "materials": "材料列表"
        }
      }
    }
    """;

    public const string GametaEmptyCategoryPayload = """
    [{"data":1,"prerenderedAt":3},["ShallowReactive",2],{},1796659882490]
    """;

    public const string GametaNeighborsListHtml = """
    <!doctype html>
    <html lang="zh-Hans">
    <body>
      <section class="panel">
        <h2 class="sec">禾夏的友邻</h2>
        <div class="g5">
          <a href="/petit-planet/zh-hans/neighbors/yunguo/" class="cb">
            <img width="260" class="art" alt="星布谷地 云果" src="/petit-planet/_ipx/w_260&amp;q_80/pp/b045458ac1323eb4.webp">
            <span class="chip-b">9月19日</span>
            <span class="cb-text">
              <span class="cb-name">云果</span>
              <span class="cb-nick">“闷果儿”</span>
            </span>
          </a>
          <a href="/petit-planet/zh-hans/neighbors/medowlyn/" class="cb">
            <img width="260" class="art" alt="星布谷地 绵朵莉" src="/petit-planet/_ipx/w_260&amp;q_80/pp/04b0818e08a4bcd7.webp">
            <span class="chip-b">5月12日</span>
            <span class="cb-text">
              <span class="cb-name">绵朵莉</span>
              <span class="cb-nick">“朵莉”</span>
            </span>
          </a>
        </div>
      </section>
      <script type="application/json" id="__NUXT_DATA__">[{"state":1,"serverRendered":4,"path":5},["Reactive",2],{"$si18n:resolved-locale":3},"zh-hans",true,"/zh-hans/neighbors/"]</script>
    </body>
    </html>
    """;

    public const string GametaNeighborYunguoPayload = """
    [
      {"data":1,"prerenderedAt":28},
      ["ShallowReactive",2],
      {"n-zh-hans-yunguo":3},
      {"id":4,"slug":5,"name":6,"nick":7,"planet":8,"galaxy":9,"head":10,"bday":11,"schedule":15,"traits":16,"loves":19,"likes":23,"dislikes":25,"lead":27},
      1010,
      "yunguo",
      "云果",
      "闷果儿",
      "一叶小星球",
      "禾夏",
      "/pp/32ee83a8930b88a5.webp",
      {"m":12,"d":13,"short":14,"long":14},
      9,
      19,
      "9月19日",
      "7:00–8:00出门，22:00–23:00回家",
      [17],
      {"name":18},
      "捕虫爱好者",
      [20,21],
      {"name":22},
      {"name":24},
      "外婆菜饭",
      [21],
      "竹香苹果冰",
      [26],
      {"name":29},
      "云果，昵称闷果儿，是来自禾夏一叶小星球的星布谷地友邻，生日是9月19日。",
      1796659882490,
      "黑色"
    ]
    """;

    public const string GametaRecipeTeaPayload = """
    [
      {"data":1,"prerenderedAt":26},
      ["ShallowReactive",2],
      {"r-en-blissful-floral-and-fruit-tea":3},
      {"slug":4,"name":5,"groupName":6,"type":7,"kind":8,"cookware":9,"pic":10,"ings":11,"facts":17,"line":22,"lead":23,"ways":24},
      "blissful-floral-and-fruit-tea",
      "Blissful Floral & Fruit Tea",
      "Simple Dishes",
      "Drink",
      "Simple Dish",
      "Cooking Pot",
      "/pp/aab8c8ee135c5aab.webp",
      [12,15],
      {"name":13,"n":14},
      "Fruit or Flower",
      1,
      {"name":16,"n":14},
      "Flower",
      {"chef":14,"seconds":18,"taste":19,"energy":20,"sell":21},
      10,
      "Sweet",
      30,
      10,
      "A tea brewed by Mobai using local ingredients.",
      "Blissful Floral & Fruit Tea is a simple dish in Petit Planet, cooked from Fruit or Flower and Flower in the Cooking Pot.",
      [25],
      {"head":27},
      1796659885540,
      "Catch a Shooting Star"
    ]
    """;
}
