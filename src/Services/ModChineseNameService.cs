namespace AetherMC.Services;

/// <summary>
/// Curated lightweight Chinese-English dictionary for popular Minecraft mods, shaders,
/// resource packs, and modpacks. Translates Chinese search queries into English keywords
/// and displays localized Chinese names alongside original titles.
/// </summary>
public static class ModChineseNameService
{
    private static readonly Dictionary<string, string> SlugToChinese = new(StringComparer.OrdinalIgnoreCase)
    {
        // Performance & Core Libraries
        ["fabric-api"] = "Fabric API 前置库",
        ["qsl"] = "Quilt 标准库",
        ["sodium"] = "钠 · 渲染优化",
        ["lithium"] = "锂 · 逻辑优化",
        ["iris"] = "Iris 光影核心",
        ["embeddium"] = "Embeddium 渲染优化",
        ["oculus"] = "Oculus 光影核心",
        ["rubidium"] = "铷 · 渲染优化",
        ["ferrite-core"] = "铁氧体 · 内存优化",
        ["ferritecore"] = "铁氧体 · 内存优化",
        ["entityculling"] = "实体剔除优化",
        ["immediatelyfast"] = "即时渲染优化",
        ["modernfix"] = "现代修复与加速",
        ["starlight"] = "星光 · 光照引擎",
        ["indium"] = "铟 · 钠渲染兼容",
        ["reeses-sodium-options"] = "钠设置界面增强",
        ["sodium-extra"] = "钠扩展选项",
        ["dynamic-fps"] = "后台动态降帧",
        ["spark"] = "Spark 性能分析器",
        ["c2me-fabric"] = "多线程区块生成 (C2ME)",
        ["noisium"] = "区块噪声优化",
        ["krypton"] = "氪 · 网络栈优化",
        ["memoryleakfix"] = "内存泄漏修复",
        ["clumps"] = "经验球合并",
        ["ai-improvements"] = "生物 AI 优化",
        ["cloth-config"] = "Cloth Config 配置库",
        ["architectury-api"] = "Architectury 跨端库",
        ["architectury"] = "Architectury 跨端库",
        ["geckolib"] = "GeckoLib 动画引擎",
        ["curios"] = "饰品栏 (Curios)",
        ["trinkets"] = "饰品栏 (Trinkets)",
        ["bookshelf"] = "书架前置库",
        ["balm"] = "Balm 前置库",
        ["patchouli"] = "帕秋莉手册",
        ["kotlin-for-forge"] = "Kotlin for Forge",
        ["fabric-language-kotlin"] = "Fabric Kotlin 语言库",
        ["yet_another_config_lib_v3"] = "YACL 配置库",
        ["cit-resewn"] = "自定义物品纹理 (CIT)",
        ["continuity"] = "连接纹理 (Continuity)",
        ["entity-model-features"] = "自定义实体模型 (EMF)",
        ["entitytexturefeatures"] = "自定义实体纹理 (ETF)",

        // Utility & HUD
        ["modmenu"] = "模组菜单",
        ["jei"] = "JEI 物品管理器",
        ["rei"] = "REI 物品管理器",
        ["emi"] = "EMI 配方管理器",
        ["jade"] = "玉 · 方块信息显示",
        ["wthit"] = "这是什么 · 信息显示",
        ["appleskin"] = "苹果皮 · 饱食度显示",
        ["journeymap"] = "旅行地图",
        ["xaeros-minimap"] = "Xaero 的小地图",
        ["xaeros-world-map"] = "Xaero 的世界地图",
        ["mouse-tweaks"] = "鼠标手势",
        ["inventory-profiles-next"] = "一键整理背包",
        ["shulkerboxtooltip"] = "潜影盒预览",
        ["litematica"] = "投影 (Litematica)",
        ["malilib"] = "MaLiLib 投影前置",
        ["tweakeroo"] = "Tweakeroo 实用微调",
        ["minihud"] = "MiniHUD 迷你信息栏",
        ["freecam"] = "灵魂出窍视角",
        ["zoomify"] = "平滑缩放望远镜",
        ["ok-zoomer"] = "缩放望远镜",
        ["sound-physics-remastered"] = "真实声学混响",
        ["presence-footsteps"] = "沉浸脚步声",
        ["ambient-sounds"] = "自然环境音效",
        ["simple-voice-chat"] = "游戏内语音聊天",
        ["e4mc"] = "局域网一键公网联机",
        ["essential"] = "Essential 社交联机",
        ["skin-layers-3d"] = "3D 立体皮肤层",
        ["first-person-model"] = "真实第一人称模型",
        ["not-enough-animations"] = "更多角色动画",
        ["betterf3"] = "F3 调试信息美化",
        ["controlling"] = "按键搜索与冲突管理",
        ["searchables"] = "搜索框增强",
        ["jade-addons"] = "玉 · 扩展兼容",

        // Gameplay, Tech, Magic, Adventure & Worldgen
        ["create"] = "机械动力",
        ["create-fabric"] = "机械动力 (Fabric)",
        ["applied-energistics-2"] = "应用能源 2 (AE2)",
        ["mekanism"] = "通用机械",
        ["botania"] = "植物魔法",
        ["the-twilight-forest"] = "暮色森林",
        ["twilightforest"] = "暮色森林",
        ["farmers-delight"] = "农夫乐事",
        ["farmers-delight-refabricated"] = "农夫乐事 (Fabric)",
        ["waystones"] = "传送石碑",
        ["biomes-o-plenty"] = "超多生物群系",
        ["terralith"] = "Terralith 地形重塑",
        ["tectonic"] = "Tectonic 宏伟地形",
        ["incendium"] = "炽焰下界重塑",
        ["nullscape"] = "空灵末地重塑",
        ["yungs-api"] = "YUNG 结构前置",
        ["yungs-better-dungeons"] = "YUNG 更好的地牢",
        ["yungs-better-mineshafts"] = "YUNG 更好的废弃矿井",
        ["yungs-better-strongholds"] = "YUNG 更好的要塞",
        ["alexs-mobs"] = "Alex 的生物",
        ["alexs-caves"] = "Alex 的洞穴",
        ["ice-and-fire-dragons"] = "冰与火之歌 · 龙",
        ["sophisticated-backpacks"] = "精妙背包",
        ["travelersbackpack"] = "旅行者背包",
        ["storagedrawers"] = "储物抽屉",
        ["tinkers-construct"] = "匠魂",
        ["iron-chests"] = "更多箱子",
        ["natures-compass"] = "自然罗盘",
        ["explorers-compass"] = "探险家指南针",
        ["carry-on"] = "搬箱子",
        ["corpse"] = "死亡尸体",
        ["gravestone-mod"] = "墓碑",
        ["fallingtree"] = "一键砍树",
        ["ftb-ultimine"] = "FTB 连锁挖矿",
        ["veinminer"] = "连锁挖矿",
        ["cobblemon"] = "方块的宝可梦 (Cobblemon)",
        ["pixelmon"] = "宝可梦 (Pixelmon)",
        ["aether"] = "天境 (The Aether)",
        ["blue-skies"] = "蔚蓝浩空",
        ["cataclysm"] = "灾变 (L_Ender's Cataclysm)",
        ["irons-spells-n-spellbooks"] = "Iron 的法术与魔法书",
        ["ars-nouveau"] = "新生魔艺",
        ["blood-magic"] = "血魔法",
        ["thermal-expansion"] = "热力膨胀",
        ["immersive-engineering"] = "沉浸工程",
        ["refined-storage"] = "精致存储",
        ["distant-horizons"] = "遥远视界 (LOD 超远视距)",

        // Shaders
        ["complementary-reimagined"] = "互补重制光影",
        ["complementary-unbound"] = "互补无界光影",
        ["bsl-shaders"] = "BSL 光影",
        ["solas-shader"] = "Solas 光影",
        ["makeup-ultra-fast-shaders"] = "MakeUp 极速光影",
        ["rethinking-voxels"] = "Rethinking Voxels 体素光追",
        ["sildurs-vibrant-shaders"] = "Sildur 鲜艳光影",
        ["bliss-shader"] = "Bliss 氛围光影",
        ["photon-shader"] = "Photon 光影",
        ["miniature-shader"] = "微缩轻量化光影",
        ["kappa-shader"] = "Kappa 写实光影",
        ["iteration-t"] = "IterationT 光影",

        // Resource Packs & Modpacks
        ["faithful-32x"] = "Faithful 32x 原版高清",
        ["fresh-animations"] = "Fresh Animations 生物动画",
        ["stay-true"] = "Stay True 原版质感增强",
        ["bare-bones"] = "Bare Bones 宣传片材质",
        ["vanillatweaks"] = "原版微调资源包",
        ["fabulously-optimized"] = "Fabulously Optimized 极速优化整包",
        ["simply-optimized"] = "Simply Optimized 纯净帧率整包",
        ["prominence-2-rpg"] = "Prominence II 史诗 RPG",
        ["better-mc-fabric"] = "Better MC 更好的我的世界",
        ["all-the-mods-9"] = "All the Mods 9 (ATM9)",
        ["all-the-mods-10"] = "All the Mods 10 (ATM10)",
        ["rlcraft"] = "RLCraft 真实硬核生存",
        ["dawn-craft"] = "DawnCraft 黎明之境"
    };

    private static readonly (string ChineseKeyword, string EnglishQuery)[] ChineseSearchAliases =
    {
        ("机械动力", "create"),
        ("钠", "sodium"),
        ("锂", "lithium"),
        ("光影", "iris"),
        ("互补", "complementary"),
        ("暮色森林", "twilight forest"),
        ("农夫乐事", "farmers delight"),
        ("应用能源", "applied energistics"),
        ("通用机械", "mekanism"),
        ("植物魔法", "botania"),
        ("传送石碑", "waystones"),
        ("小地图", "minimap"),
        ("地图", "journeymap"),
        ("旅行地图", "journeymap"),
        ("物品管理", "jei"),
        ("整理背包", "inventory profiles"),
        ("背包", "backpack"),
        ("精妙背包", "sophisticated backpacks"),
        ("砍树", "fallingtree"),
        ("连锁", "ultimine"),
        ("连锁挖矿", "veinminer"),
        ("投影", "litematica"),
        ("匠魂", "tinkers construct"),
        ("冰与火", "ice and fire"),
        ("龙", "dragon"),
        ("宝可梦", "cobblemon"),
        ("天境", "aether"),
        ("灾变", "cataclysm"),
        ("遥远视界", "distant horizons"),
        ("远视距", "distant horizons"),
        ("语音", "voice chat"),
        ("联机", "e4mc"),
        ("皮肤", "skin layers"),
        ("动画", "animations"),
        ("苹果皮", "appleskin"),
        ("鼠标", "mouse tweaks"),
        ("箱子", "iron chests"),
        ("抽屉", "storage drawers"),
        ("地形", "terralith"),
        ("群系", "biomes"),
        ("地牢", "dungeons"),
        ("优化", "optimization"),
        ("帧率", "fps"),
        ("内存", "ferrite"),
        ("声音", "sound physics"),
        ("罗盘", "compass"),
        ("墓碑", "gravestone"),
        ("尸体", "corpse"),
        ("法术", "spells"),
        ("魔法", "magic"),
        ("科技", "tech"),
        ("新生魔艺", "ars nouveau"),
        ("沉浸工程", "immersive engineering"),
        ("高清", "faithful")
    };

    private static readonly Dictionary<string, string> SlugToChineseDesc = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fabric-api"] = "Fabric 模组生态的官方基础前置库，绝大多数 Fabric 模组必备",
        ["qsl"] = "Quilt 加载器标准基础前置库",
        ["sodium"] = "现代 OpenGL 渲染引擎重构，大幅提升帧率并显著消除画面卡顿",
        ["lithium"] = "在不改变原版机制的前提下深度优化游戏逻辑、AI 与区块刻性能",
        ["iris"] = "兼容 Sodium 的现代光影加载器，支持绝大多数 OptiFine 光影包",
        ["embeddium"] = "Forge / NeoForge 平台高性能渲染引擎，大幅提升帧率与兼容性",
        ["oculus"] = "Forge / NeoForge 平台光影加载核心，配合 Embeddium 流畅开启光影",
        ["ferrite-core"] = "大幅降低方块状态与模型内存占用，显著减轻大整合包内存压力",
        ["ferritecore"] = "大幅降低方块状态与模型内存占用，显著减轻大整合包内存压力",
        ["entityculling"] = "异步追踪并剔除视野外被遮挡的实体与方块实体，大幅提升复杂场景帧率",
        ["immediatelyfast"] = "优化即时模式渲染（实体、粒子、UI 与方块实体），显著提高渲染效率",
        ["modernfix"] = "全能性能优化与修复模组，缩短游戏启动时间并降低内存消耗",
        ["indium"] = "为 Sodium 提供 Fabric 渲染 API 兼容支持，修复部分模组方块透明或缺失",
        ["reeses-sodium-options"] = "重绘 Sodium 视频设置界面，更清晰直观、支持垂直滚动与搜索",
        ["sodium-extra"] = "为 Sodium 补充粒子、动画、迷雾、帧率显示等精细画面开关",
        ["dynamic-fps"] = "窗口失焦或最小化时自动降低帧率与渲染负载，显著省电降温",
        ["spark"] = "专业级服务端与客户端性能分析器，快速定位掉帧与卡顿根源",
        ["cloth-config"] = "众多模组通用的轻量图形化配置界面前置库",
        ["architectury-api"] = "跨 Fabric / Forge / NeoForge 平台开发所需的通用前置库",
        ["architectury"] = "跨 Fabric / Forge / NeoForge 平台开发所需的通用前置库",
        ["geckolib"] = "为生物、方块与武器提供精细 3D 骨骼动画的前置引擎",
        ["curios"] = "扩展角色饰品栏位（戒指、项链、披风、护符等）的前置框架",
        ["trinkets"] = "Fabric 平台饰品栏位扩展前置库",
        ["bookshelf"] = "众多内容与实用类模组通用的底层工具前置库",
        ["balm"] = "跨加载器通用基础设施前置库",
        ["patchouli"] = "为模组提供精美的游戏内图文百科指导手册",
        ["kotlin-for-forge"] = "为基于 Kotlin 编写的 Forge / NeoForge 模组提供运行库支持",
        ["fabric-language-kotlin"] = "为基于 Kotlin 编写的 Fabric 模组提供运行库支持",
        ["yet_another_config_lib_v3"] = "现代化模组图形配置界面前置库 (YACL)",
        ["modmenu"] = "在标题与暂停界面添加模组列表入口，方便查看与调整各模组配置",
        ["jei"] = "经典物品与合成配方查询器，支持搜索、书签与一键填充工作台",
        ["rei"] = "现代流畅的物品与合成表浏览器，内置折叠分组与快捷搜索",
        ["emi"] = "功能强大的配方树与材料统计浏览器，可自动规划多层合成路线",
        ["jade"] = "在屏幕上方简洁显示准星指向方块、生物血量与机器进度信息",
        ["appleskin"] = "在饥饿条上直观显示食物饱和度、恢复量与消耗预览",
        ["mouse-tweaks"] = "优化背包鼠标拖拽与滚轮存取手势，极大提升物品整理效率",
        ["xaeros-minimap"] = "轻量高颜值原版风小地图，支持路径点、洞穴模式与实体雷达",
        ["xaeros-world-map"] = "可无极缩放的全屏探索世界大地图，与 Xaero 小地图无缝联动",
        ["journeymap"] = "实时绘制世界地图与小地图，支持路径点与网页端同步查看",
        ["create"] = "机械动力：利用齿轮、传动轴与风车水车打造精美自动化机械工程",
        ["farmers-delight"] = "农夫乐事：新增丰富农作物、厨具与精美菜肴，拓展原版农业体验",
        ["waystones"] = "传送石碑：在世界各地放置石碑，随时随地消耗经验快速传送",
        ["twilight-forest"] = "暮色森林：经典大型奇幻维度冒险，含丰富 Boss、迷宫与专属装备",
        ["biomes-o-plenty"] = "超多生物群系：为游戏新增数十种极具氛围的自然与奇幻地貌",
        ["terralith"] = "仅用原版方块重构主世界地形，打造壮丽山脉、峡谷与奇景",
        ["alexs-mobs"] = "新增数十种生态逼真、机制独特的真实与奇幻野生动物",
        ["applied-energistics-2"] = "应用能源 2：以 ME 数字网络实现超大容量仓储与全自动合成",
        ["mekanism"] = "通用机械：完整现代科技线，涵盖五倍矿、聚变发电与机甲装备",
        ["botania"] = "植物魔法：以自然魔力与花朵构建高自由度的自动化魔法工程",
        ["complementary-reimagined"] = "兼顾原版方块韵味与细腻光影水反的高人气全能光影包",
        ["complementary-unbound"] = "偏向写实云层、清澈水体与梦幻光效的 Complementary 分支光影",
        ["bsl-shaders"] = "柔和温暖、高自定义度且帧率表现优秀的经典光影包",
        ["make-up-ultra-fast"] = "主打极高帧率与低配友好，轻薄本也能流畅运行的清透光影",
        ["photon-shader"] = "极具大气感体积云、真实雾效与柔和色调的新一代光影包",
        ["solas-shader"] = "奇幻极光、星云与灵动水体光效突出的轻量氛围光影",
        ["sildurs-vibrant-shaders"] = "色彩鲜艳明快、提供多档画质选择的经典光影系列",
        ["faithful-32x"] = "忠实还原原版风格的高清 32x 精细重绘材质包"
    };

    public static string? GetChineseDescription(string? slug, string? title = null)
    {
        if (!string.IsNullOrWhiteSpace(slug) && SlugToChineseDesc.TryGetValue(slug.Trim(), out var d))
            return d;
        if (!string.IsNullOrWhiteSpace(title))
        {
            var normalized = title.Trim().ToLowerInvariant().Replace(' ', '-').Replace("'", "");
            if (SlugToChineseDesc.TryGetValue(normalized, out var d2))
                return d2;
        }
        return null;
    }

    public static string? GetChineseName(string? slug, string? title = null)
    {
        if (!string.IsNullOrWhiteSpace(slug) && SlugToChinese.TryGetValue(slug.Trim(), out var zh))
            return zh;

        if (!string.IsNullOrWhiteSpace(title))
        {
            var normalized = title.Trim().ToLowerInvariant().Replace(' ', '-').Replace("'", "");
            if (SlugToChinese.TryGetValue(normalized, out var zh2))
                return zh2;
        }
        return null;
    }

    /// <summary>
    /// Translates Chinese user queries to effective English search terms for Modrinth / CurseForge.
    /// </summary>
    public static string TranslateSearchQuery(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return string.Empty;

        var trimmed = rawQuery.Trim();
        // Exact or substring match against Chinese aliases (longest match first)
        foreach (var (zh, en) in ChineseSearchAliases.OrderByDescending(x => x.ChineseKeyword.Length))
        {
            if (trimmed.Contains(zh, StringComparison.OrdinalIgnoreCase))
                return en;
        }

        // Also check direct match in SlugToChinese values
        foreach (var kv in SlugToChinese)
        {
            if (kv.Value.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                return kv.Key.Replace('-', ' ');
        }

        return trimmed;
    }
}
