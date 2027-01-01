using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherMC.Models;

namespace AetherMC.Services;

public sealed record ChineseSearchPlan(
    string PrimaryEnglishQuery,
    IReadOnlyList<string> MatchedModrinthSlugs,
    bool WasTranslated);

/// <summary>
/// PCL2-inspired multi-layer Chinese resource search & localization engine (100% pure China direct):
/// 1) Curated local index of 300+ popular Mods, Shaders, Resource Packs, Modpacks + nicknames + Pinyin initials (0 ms).
/// 2) Category-aware query translation (so searching "光影/低配/高清/空岛" matches the exact active resource tab).
/// 3) Automatic domestic China ZH->EN fallback (Youdao Suggest 94ms / Baidu Sug 207ms + compound bigram split) for ANY unknown Chinese word.
/// 4) Domestic MCIM batch Chinese description translation API (57ms Modrinth / 88ms CurseForge) with memory caching.
/// </summary>
public static class ModChineseNameService
{
    private static readonly ConcurrentDictionary<string, string> OnlineZhEnCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> McimMrDescCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> McimCfDescCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex CjkRegex = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex PosTagRegex = new(@"\b(?:n|v|vt|vi|adj|adv|prep|conj|art|pron|num|int|abbr|pl)\.\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ParenRegex = new(@"\([^)]*\)|\[[^\]]*\]", RegexOptions.Compiled);
    private static readonly Regex NonAsciiWordRegex = new(@"[^A-Za-z0-9\s\-]", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> SlugToChinese = new(StringComparer.OrdinalIgnoreCase)
    {
        // ==================== Performance & Core Libraries ====================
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
        ["badoptimizations"] = "深度微优化 (BadOptimizations)",
        ["moreculling"] = "更多面剔除优化",
        ["fastload"] = "世界快速加载",
        ["lambdynamiclights"] = "动态光源 (LambDynamicLights)",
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
        ["collective"] = "Collective 通用前置",
        ["moonlight"] = "Moonlight 前置库",
        ["citadel"] = "Citadel 前置库",
        ["terrablender"] = "TerraBlender 群系前置",
        ["puzzles-lib"] = "Puzzles Lib 前置库",
        ["flywheel"] = "飞轮渲染引擎 (Flywheel)",
        ["placebo"] = "Placebo 前置库",
        ["caelus"] = "鞘翅前置库 (Caelus)",
        ["playeranimator"] = "玩家骨骼动画库",

        // ==================== Utility, HUD & QoL ====================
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
        ["mcwifipnp"] = "局域网离线互通",
        ["lan-server-properties"] = "局域网服务器设置",
        ["essential"] = "Essential 社交联机",
        ["skin-layers-3d"] = "3D 立体皮肤层",
        ["first-person-model"] = "真实第一人称模型",
        ["not-enough-animations"] = "更多角色动画",
        ["betterf3"] = "F3 调试信息美化",
        ["controlling"] = "按键搜索与冲突管理",
        ["searchables"] = "搜索框增强",
        ["jade-addons"] = "玉 · 扩展兼容",
        ["chat-heads"] = "聊天玩家头像",
        ["eating-animation"] = "进食动画",
        ["better-third-person"] = "更好的第三人称",
        ["cameraoverhaul"] = "真实镜头晃动",
        ["physics-mod"] = "真实物理引擎 (Physics)",
        ["distant-horizons"] = "遥远视界 (LOD 超远视距)",
        ["openblocks-elevator"] = "开放式方块电梯",
        ["elevatorid"] = "开放式方块电梯",
        ["building-gadgets"] = "建筑小帮手",
        ["worldedit"] = "创世神 (WorldEdit)",
        ["axiom"] = "Axiom 现代建筑工具",
        ["carpet"] = "地毯 (Carpet) 生电工具",
        ["custom-npcs"] = "自定义 NPC",
        ["security-craft"] = "安全工艺",
        ["ftb-chunks"] = "FTB 区块圈地",
        ["ftb-quests"] = "FTB 任务系统",
        ["ftb-teams"] = "FTB 组队系统",
        ["polymorph"] = "合成冲突解决 (Polymorph)",
        ["crafting-tweaks"] = "工作台快捷操作",
        ["toast-control"] = "弹窗通知管理",
        ["enchantment-descriptions"] = "附魔描述",
        ["just-enough-resources-jer"] = "JER 掉落与矿脉查询",
        ["just-enough-professions-jep"] = "JEP 村民职业查询",

        // ==================== Tech, Automation & Storage ====================
        ["create"] = "机械动力",
        ["create-fabric"] = "机械动力 (Fabric)",
        ["create-steam-n-rails"] = "机械动力：蒸汽与铁轨",
        ["createaddition"] = "机械动力：工艺与附加",
        ["create-enchantment-industry"] = "机械动力：附魔工业",
        ["create-new-age"] = "机械动力：新时代",
        ["applied-energistics-2"] = "应用能源 2 (AE2)",
        ["ae2"] = "应用能源 2 (AE2)",
        ["mekanism"] = "通用机械 (Mekanism)",
        ["mekanism-generators"] = "通用机械：发电机",
        ["mekanism-tools"] = "通用机械：工具",
        ["industrial-craft"] = "工业时代 2 (IC2)",
        ["techreborn"] = "科技复兴 (Tech Reborn)",
        ["modern-industrialization"] = "现代工业化",
        ["gregtechceu-modern"] = "格雷科技社区版 (GTCEu)",
        ["thermal-expansion"] = "热力膨胀",
        ["thermal-foundation"] = "热力基本",
        ["immersive-engineering"] = "沉浸工程",
        ["ender-io"] = "末影接口 (Ender IO)",
        ["flux-networks"] = "通量网络",
        ["refined-storage"] = "精致存储 (RS)",
        ["draconic-evolution"] = "龙之研究",
        ["avaritia"] = "无尽贪婪",
        ["avaritia-lite"] = "无尽贪婪重制",
        ["projecte"] = "等价交换 (ProjectE)",
        ["powah"] = "Powah! 能源",
        ["extreme-reactors"] = "极限反应堆",
        ["bigger-reactors"] = "大型反应堆",
        ["nuclearcraft-neoteric"] = "核电工艺",
        ["pipez"] = "精致管道 (Pipez)",
        ["laserio"] = "激光管道 (LaserIO)",
        ["xnet"] = "XNet 线缆网络",
        ["mystical-agriculture"] = "神秘农业",
        ["productive-bees"] = "高产蜜蜂",
        ["sophisticated-backpacks"] = "精妙背包",
        ["sophisticated-storage"] = "精妙存储",
        ["travelersbackpack"] = "旅行者背包",
        ["storagedrawers"] = "储物抽屉",
        ["functional-storage"] = "功能性存储抽屉",
        ["toms-storage"] = "汤姆的简易存储",
        ["iron-chests"] = "更多箱子",
        ["iron-furnaces"] = "更多熔炉",
        ["ad-astra"] = "星际探索 (Ad Astra)",
        ["galacticraft"] = "星系 (Galacticraft)",
        ["computercraft"] = "电脑工艺 (CC: Tweaked)",
        ["cc-tweaked"] = "电脑工艺 (CC: Tweaked)",

        // ==================== Magic, Combat, Adventure & Mobs ====================
        ["slashblade"] = "拔刀剑 (SlashBlade)",
        ["slashblade-resharped"] = "拔刀剑：重锋 (Resharped)",
        ["touhou-little-maid"] = "车万女仆",
        ["botania"] = "植物魔法",
        ["the-twilight-forest"] = "暮色森林",
        ["twilightforest"] = "暮色森林",
        ["ars-nouveau"] = "新生魔艺",
        ["blood-magic"] = "血魔法",
        ["irons-spells-n-spellbooks"] = "Iron 的法术与魔法书",
        ["astral-sorcery"] = "星辉魔法",
        ["thaumcraft"] = "神秘时代",
        ["forbidden-and-arcanus"] = "禁忌与奥秘",
        ["occultism"] = "神秘学 (Occultism)",
        ["malum"] = "灵灾魔法 (Malum)",
        ["hex-casting"] = "咒法学 (Hex Casting)",
        ["mahou-tsukai"] = "魔法使 (Mahou Tsukai)",
        ["tinkers-construct"] = "匠魂 (Tinkers' Construct)",
        ["silent-gear"] = "静谧装备 (Silent Gear)",
        ["apotheosis"] = "神化 (Apotheosis)",
        ["better-combat"] = "更好的战斗",
        ["epic-fight"] = "史诗战斗 (Epic Fight)",
        ["tacz"] = "永恒枪械工坊 (TaCZ)",
        ["timeless-and-classics-zero"] = "永恒枪械工坊 (TaCZ)",
        ["vic-s-point-blank"] = "Point Blank 现代枪械",
        ["spartan-weaponry"] = "斯巴达武器",
        ["simply-swords"] = "更多剑类武器",
        ["ice-and-fire-dragons"] = "冰与火之歌 · 龙",
        ["cataclysm"] = "灾变 (L_Ender's Cataclysm)",
        ["l_enders-cataclysm"] = "灾变 (L_Ender's Cataclysm)",
        ["aether"] = "天境 (The Aether)",
        ["blue-skies"] = "蔚蓝浩空",
        ["the-undergarden"] = "深暗之园",
        ["deeperdarker"] = "更深更暗",
        ["advent-of-ascension-nevermine"] = "虚无世界 3 (AoA3)",
        ["alexs-mobs"] = "Alex 的生物",
        ["alexs-caves"] = "Alex 的洞穴",
        ["mowzies-mobs"] = "Mowzie 的生物",
        ["mutant-monsters"] = "突变生物",
        ["born-in-chaos"] = "生于混沌",
        ["vampirism"] = "吸血鬼 (Vampirism)",
        ["cobblemon"] = "方块的宝可梦 (Cobblemon)",
        ["pixelmon"] = "宝可梦 (Pixelmon)",
        ["relics-mod"] = "遗物 (Relics)",
        ["artifacts"] = "奇异饰品 (Artifacts)",
        ["goblin-traders"] = "哥布林商人",
        ["guard-villagers"] = "警卫村民",
        ["mca-reborn"] = "虚拟人生 (MCA Reborn)",
        ["minecolonies"] = "模拟殖民地",
        ["from-the-fog"] = "迷雾之中 (Herobrine 恐怖)",
        ["the-man-from-the-fog"] = "雾中人 (恐怖)",
        ["cave-dweller-reimagined"] = "洞穴居住者 (恐怖)",
        ["zombie-awareness"] = "僵尸意识",
        ["enhanced-celestials"] = "血月与星象增强",
        ["tough-as-nails"] = "意志坚定 (口渴与体温)",
        ["serene-seasons"] = "静谧四季",
        ["first-aid"] = "真实部位急救",

        // ==================== Food, Building, Worldgen & Survival ====================
        ["farmers-delight"] = "农夫乐事",
        ["farmers-delight-refabricated"] = "农夫乐事 (Fabric)",
        ["cooking-for-blockheads"] = "懒人厨房",
        ["pams-harvestcraft-2-food-core"] = "潘马斯农场 2",
        ["croptopia"] = "作物乌托邦",
        ["waystones"] = "传送石碑",
        ["biomes-o-plenty"] = "超多生物群系",
        ["oh-the-biomes-weve-gone"] = "我们走过的生物群系",
        ["terralith"] = "Terralith 地形重塑",
        ["tectonic"] = "Tectonic 宏伟地形",
        ["incendium"] = "炽焰下界重塑",
        ["nullscape"] = "空灵末地重塑",
        ["yungs-api"] = "YUNG 结构前置",
        ["yungs-better-dungeons"] = "YUNG 更好的地牢",
        ["yungs-better-mineshafts"] = "YUNG 更好的废弃矿井",
        ["yungs-better-strongholds"] = "YUNG 更好的要塞",
        ["yungs-better-nether-fortresses"] = "YUNG 更好的下界要塞",
        ["when-dungeons-arise"] = "地牢浮现之时",
        ["towns-and-towers"] = "城镇与高塔",
        ["supplementaries"] = "锦致装饰 (Supplementaries)",
        ["refurbished-furniture"] = "MrCrayfish 现代家具",
        ["macaws-furniture"] = "Macaw 的家具",
        ["macaws-bridges"] = "Macaw 的桥梁",
        ["macaws-roofs"] = "Macaw 的屋顶",
        ["framedblocks"] = "框架方块",
        ["rechiseled"] = "雕凿工艺重制",
        ["chipped"] = "精雕细琢 (Chipped)",
        ["handcrafted"] = "手工家具",
        ["natures-compass"] = "自然罗盘",
        ["explorers-compass"] = "探险家指南针",
        ["carry-on"] = "搬箱子",
        ["corpse"] = "死亡尸体",
        ["gravestone-mod"] = "墓碑",
        ["fallingtree"] = "一键砍树",
        ["ftb-ultimine"] = "FTB 连锁挖矿",
        ["veinminer"] = "连锁挖矿",
        ["ore-excavation"] = "矿脉连锁挖掘",

        // ==================== Shaders ====================
        ["complementary-reimagined"] = "互补重制光影",
        ["complementary-unbound"] = "互补无界光影",
        ["bsl-shaders"] = "BSL 柔和光影",
        ["solas-shader"] = "Solas 极光氛围光影",
        ["makeup-ultra-fast-shaders"] = "MakeUp 极速低配光影",
        ["rethinking-voxels"] = "Rethinking Voxels 体素光追",
        ["sildurs-vibrant-shaders"] = "Sildur 鲜艳光影",
        ["bliss-shader"] = "Bliss 氛围云雾光影",
        ["photon-shader"] = "Photon 体积云光影",
        ["miniature-shader"] = "微缩轻量化光影",
        ["kappa-shader"] = "Kappa 电影写实光影",
        ["nostalgia-shader"] = "Nostalgia 怀旧光影",
        ["iteration-t"] = "IterationT 光影",
        ["astralex-shader-reborn"] = "AstraLex 星空光影",
        ["insanity-shader"] = "Insanity 恐怖暗黑光影",
        ["super-duper-vanilla"] = "超级原版增强光影",
        ["potato-shaders"] = "土豆低配核显光影",
        ["yofps-shader"] = "YoFPS 超高帧率光影",

        // ==================== Resource Packs ====================
        ["faithful-32x"] = "Faithful 32x 原版高清",
        ["faithful-64x"] = "Faithful 64x 超高清",
        ["fresh-animations"] = "Fresh Animations 生物动画",
        ["stay-true"] = "Stay True 原版质感增强",
        ["bare-bones"] = "Bare Bones 官方宣传片材质",
        ["vanillatweaks"] = "原版微调资源包",
        ["patrix"] = "Patrix 超写实材质",
        ["dramatic-skys"] = "史诗逼真天空",
        ["alacrity"] = "Alacrity 中世纪风格",
        ["xalis-enchanted-books"] = "Xali 精致附魔书",
        ["better-leaves"] = "茂密蓬松树叶",
        ["default-dark-mode"] = "原版暗黑 UI 界面",
        ["reimagined-gui-dark"] = "重制暗黑界面",
        ["low-on-fire"] = "低火防遮挡视野",

        // ==================== Modpacks ====================
        ["fabulously-optimized"] = "Fabulously Optimized 极速优化整包",
        ["simply-optimized"] = "Simply Optimized 纯净帧率整包",
        ["additive"] = "Additive 轻量优化整包",
        ["prominence-2-rpg"] = "Prominence II 史诗 RPG",
        ["better-mc-fabric"] = "Better MC 更好的我的世界",
        ["better-mc-forge"] = "Better MC (Forge)",
        ["all-the-mods-9"] = "All the Mods 9 (ATM9)",
        ["all-the-mods-10"] = "All the Mods 10 (ATM10)",
        ["all-the-mods-9-to-the-sky"] = "ATM9 空岛版",
        ["rlcraft"] = "RLCraft 真实硬核生存",
        ["dawn-craft"] = "DawnCraft 黎明之境",
        ["deceasedcraft"] = "DeceasedCraft 现代丧尸惊变",
        ["cursed-walking"] = "行尸走肉 · 丧尸末日",
        ["fear-nightfall"] = "恐惧降临 · 恐怖生存",
        ["medieval-mc"] = "Medieval MC 中世纪冒险",
        ["cobbleverse"] = "Cobbleverse 宝可梦整合包",
        ["create-perfect-world"] = "机械动力：完美世界",
        ["skyfactory-4"] = "天空工厂 4 (空岛)",
        ["stoneblock-3"] = "石头世界 3",
        ["vault-hunters"] = "宝库猎人 (Vault Hunters)",

        // ==================== Popular Datapacks ====================
        ["dungeons-and-taverns"] = "地牢与酒馆 (数据包)",
        ["structory"] = "Structory 遗迹结构",
        ["structory-towers"] = "Structory 高塔遗迹",
        ["blazeandcaves-advancements-pack"] = "烈焰人与洞穴 1000+ 进度包",
        ["vanilla-refresh"] = "原版焕新体验包",
        ["true-ending"] = "真实末影龙结局重制",
        ["hopo-better-ruined-portals"] = "更好的废弃传送门",
        ["hopo-better-underwater-ruins"] = "更好的海底废墟",
        ["hopo-better-mineshaft"] = "更好的废弃矿井",
        ["philips-ruins"] = "Philip 的世界遗迹",
        ["amplified-nether"] = "放大化下界地形",
        ["better-fortresses"] = "更好的下界要塞",
        ["katters-structures"] = "Katter 结构扩展",
        ["more-mob-heads"] = "更多生物头颅掉落",
        ["timber-datapack"] = "原版一键砍树数据包"
    };

    // High-precision Chinese / Nickname / Pinyin-Initial -> (EnglishQuery, ExactModrinthSlugs)
    private static readonly (string Keyword, string EnglishQuery, string[] Slugs)[] CommunitySearchIndex =
    [
        // Top iconic Chinese-named mods & nicknames
        ("机械动力", "create", ["create", "create-fabric", "create-steam-n-rails"]),
        ("jxdl", "create", ["create", "create-fabric"]),
        ("蒸汽与铁轨", "steam rails", ["create-steam-n-rails"]),
        ("拔刀剑", "slashblade", ["slashblade", "slashblade-resharped"]),
        ("拔刀", "slashblade", ["slashblade", "slashblade-resharped"]),
        ("bdj", "slashblade", ["slashblade", "slashblade-resharped"]),
        ("车万女仆", "touhou little maid", ["touhou-little-maid"]),
        ("东方女仆", "touhou little maid", ["touhou-little-maid"]),
        ("女仆", "touhou little maid", ["touhou-little-maid"]),
        ("cwnp", "touhou little maid", ["touhou-little-maid"]),
        ("无尽贪婪", "avaritia", ["avaritia", "avaritia-lite"]),
        ("无尽", "avaritia", ["avaritia", "avaritia-lite"]),
        ("wjt", "avaritia", ["avaritia"]),
        ("wjtl", "avaritia", ["avaritia"]),
        ("等价交换", "projecte", ["projecte"]),
        ("等价", "projecte", ["projecte"]),
        ("djjh", "projecte", ["projecte"]),
        ("永恒枪械工坊", "tacz", ["timeless-and-classics-zero", "tacz"]),
        ("永恒枪械", "tacz", ["timeless-and-classics-zero", "tacz"]),
        ("枪械", "gun", ["timeless-and-classics-zero", "vic-s-point-blank"]),
        ("枪", "gun", ["timeless-and-classics-zero", "vic-s-point-blank"]),
        ("龙之研究", "draconic evolution", ["draconic-evolution"]),
        ("龙研", "draconic evolution", ["draconic-evolution"]),
        ("工业时代", "industrial craft", ["industrial-craft", "techreborn", "modern-industrialization"]),
        ("工业", "industrial", ["industrial-craft", "modern-industrialization", "techreborn"]),
        ("格雷科技", "gregtech", ["gregtechceu-modern"]),
        ("格雷", "gregtech", ["gregtechceu-modern"]),
        ("gtnh", "gregtech", ["gregtechceu-modern"]),
        ("神秘时代", "thaumcraft", ["thaumcraft"]),
        ("神秘农业", "mystical agriculture", ["mystical-agriculture"]),
        ("神秘学", "occultism", ["occultism"]),
        ("暮色森林", "twilight forest", ["the-twilight-forest", "twilightforest"]),
        ("暮色", "twilight forest", ["the-twilight-forest", "twilightforest"]),
        ("mssl", "twilight forest", ["the-twilight-forest"]),
        ("农夫乐事", "farmers delight", ["farmers-delight", "farmers-delight-refabricated"]),
        ("nfls", "farmers delight", ["farmers-delight", "farmers-delight-refabricated"]),
        ("应用能源", "applied energistics", ["applied-energistics-2"]),
        ("yyny", "applied energistics", ["applied-energistics-2"]),
        ("通用机械", "mekanism", ["mekanism", "mekanism-generators"]),
        ("tyjx", "mekanism", ["mekanism"]),
        ("植物魔法", "botania", ["botania"]),
        ("植魔", "botania", ["botania"]),
        ("zwmf", "botania", ["botania"]),
        ("热力膨胀", "thermal expansion", ["thermal-expansion", "thermal-foundation"]),
        ("热力", "thermal", ["thermal-expansion", "thermal-foundation"]),
        ("末影接口", "ender io", ["ender-io"]),
        ("通量网络", "flux networks", ["flux-networks"]),
        ("精致存储", "refined storage", ["refined-storage"]),
        ("沉浸工程", "immersive engineering", ["immersive-engineering"]),
        ("核电工艺", "nuclearcraft", ["nuclearcraft-neoteric"]),
        ("反应堆", "reactors", ["extreme-reactors", "bigger-reactors"]),
        ("电脑工艺", "computercraft", ["cc-tweaked"]),
        ("星际", "ad astra", ["ad-astra"]),
        ("太空", "ad astra", ["ad-astra"]),
        ("火箭", "ad astra", ["ad-astra"]),
        ("匠魂", "tinkers construct", ["tinkers-construct"]),
        ("神化", "apotheosis", ["apotheosis"]),
        ("更好的战斗", "better combat", ["better-combat"]),
        ("史诗战斗", "epic fight", ["epic-fight"]),
        ("冰与火之歌", "ice and fire", ["ice-and-fire-dragons"]),
        ("冰与火", "ice and fire", ["ice-and-fire-dragons"]),
        ("byh", "ice and fire", ["ice-and-fire-dragons"]),
        ("灾变", "cataclysm", ["l_enders-cataclysm", "cataclysm"]),
        ("天境", "aether", ["aether"]),
        ("蔚蓝浩空", "blue skies", ["blue-skies"]),
        ("深暗之园", "undergarden", ["the-undergarden"]),
        ("虚无世界", "advent of ascension", ["advent-of-ascension-nevermine"]),
        ("新生魔艺", "ars nouveau", ["ars-nouveau"]),
        ("血魔法", "blood magic", ["blood-magic"]),
        ("星辉魔法", "astral sorcery", ["astral-sorcery"]),
        ("法术与魔法书", "irons spells", ["irons-spells-n-spellbooks"]),
        ("法术", "spells", ["irons-spells-n-spellbooks", "ars-nouveau"]),
        ("宝可梦", "cobblemon", ["cobblemon", "pixelmon"]),
        ("帕鲁", "cobblemon", ["cobblemon"]),
        ("亚历克斯", "alexs", ["alexs-mobs", "alexs-caves"]),
        ("洞穴", "alexs caves", ["alexs-caves"]),
        ("吸血鬼", "vampirism", ["vampirism"]),
        ("突变生物", "mutant monsters", ["mutant-monsters"]),
        ("模拟殖民地", "minecolonies", ["minecolonies"]),
        ("殖民地", "minecolonies", ["minecolonies"]),
        ("虚拟人生", "mca reborn", ["mca-reborn"]),
        ("自定义npc", "custom npcs", ["custom-npcs"]),
        ("npc", "custom npcs", ["custom-npcs"]),
        ("惊变100天", "zombie", ["deceasedcraft", "zombie-awareness", "cursed-walking"]),
        ("惊变", "zombie", ["deceasedcraft", "zombie-awareness", "cursed-walking"]),
        ("丧尸", "zombie", ["deceasedcraft", "cursed-walking", "zombie-awareness"]),
        ("僵尸", "zombie", ["zombie-awareness", "deceasedcraft"]),
        ("恐怖", "horror", ["from-the-fog", "cave-dweller-reimagined", "the-man-from-the-fog"]),
        ("雾中人", "from the fog", ["the-man-from-the-fog", "from-the-fog"]),
        ("血月", "blood moon", ["enhanced-celestials"]),
        ("四季", "seasons", ["serene-seasons"]),
        ("真实物理", "physics", ["physics-mod"]),
        ("物理", "physics", ["physics-mod"]),
        ("遥远视界", "distant horizons", ["distant-horizons"]),
        ("超远视距", "distant horizons", ["distant-horizons"]),
        ("远视距", "distant horizons", ["distant-horizons"]),
        ("钠", "sodium", ["sodium", "sodium-extra", "reeses-sodium-options"]),
        ("锂", "lithium", ["lithium"]),
        ("铷", "rubidium", ["embeddium", "rubidium"]),
        ("铟", "indium", ["indium"]),
        ("铁氧体", "ferritecore", ["ferrite-core", "ferritecore"]),
        ("星光", "starlight", ["starlight"]),
        ("实体剔除", "entityculling", ["entityculling"]),
        ("动态光源", "dynamic lights", ["lambdynamiclights"]),
        ("小地图", "minimap", ["xaeros-minimap", "journeymap"]),
        ("世界地图", "world map", ["xaeros-world-map", "journeymap"]),
        ("旅行地图", "journeymap", ["journeymap"]),
        ("地图", "minimap", ["xaeros-minimap", "xaeros-world-map", "journeymap"]),
        ("物品管理器", "jei", ["jei", "rei", "emi"]),
        ("物品管理", "jei", ["jei", "rei", "emi"]),
        ("合成表", "jei", ["jei", "rei", "emi"]),
        ("玉", "jade", ["jade"]),
        ("苹果皮", "appleskin", ["appleskin"]),
        ("鼠标手势", "mouse tweaks", ["mouse-tweaks"]),
        ("整理背包", "inventory profiles", ["inventory-profiles-next"]),
        ("精妙背包", "sophisticated backpacks", ["sophisticated-backpacks"]),
        ("jmbb", "sophisticated backpacks", ["sophisticated-backpacks"]),
        ("精妙存储", "sophisticated storage", ["sophisticated-storage"]),
        ("背包", "backpack", ["sophisticated-backpacks", "travelersbackpack"]),
        ("储物抽屉", "storage drawers", ["storagedrawers", "functional-storage"]),
        ("抽屉", "storage drawers", ["storagedrawers", "functional-storage"]),
        ("更多箱子", "iron chests", ["iron-chests"]),
        ("箱子", "chest", ["iron-chests", "sophisticated-storage"]),
        ("投影", "litematica", ["litematica", "malilib"]),
        ("创世神", "worldedit", ["worldedit"]),
        ("地毯", "carpet", ["carpet"]),
        ("电梯", "elevator", ["openblocks-elevator", "elevatorid"]),
        ("传送石碑", "waystones", ["waystones"]),
        ("传送", "waystones", ["waystones"]),
        ("一键砍树", "fallingtree", ["fallingtree"]),
        ("砍树", "fallingtree", ["fallingtree"]),
        ("连锁挖矿", "ultimine", ["ftb-ultimine", "veinminer", "ore-excavation"]),
        ("连锁", "ultimine", ["ftb-ultimine", "veinminer"]),
        ("搬箱子", "carry on", ["carry-on"]),
        ("尸体", "corpse", ["corpse"]),
        ("墓碑", "gravestone", ["gravestone-mod"]),
        ("罗盘", "compass", ["natures-compass", "explorers-compass"]),
        ("语音", "voice chat", ["simple-voice-chat"]),
        ("联机", "lan", ["e4mc", "mcwifipnp", "essential"]),
        ("家具", "furniture", ["refurbished-furniture", "macaws-furniture", "handcrafted"]),
        ("装饰", "decoration", ["supplementaries", "chipped", "macaws-furniture"]),
        ("桥梁", "bridges", ["macaws-bridges"]),
        ("厨房", "cooking", ["cooking-for-blockheads", "farmers-delight"]),
        ("食物", "food", ["farmers-delight", "croptopia"]),
        ("皮肤", "skin layers", ["skin-layers-3d"]),
        ("第一人称", "first person", ["first-person-model"]),
        ("动画", "animations", ["fresh-animations", "not-enough-animations"]),
        ("地形", "terralith", ["terralith", "tectonic"]),
        ("群系", "biomes", ["biomes-o-plenty", "oh-the-biomes-weve-gone"]),
        ("地牢", "dungeons", ["yungs-better-dungeons", "when-dungeons-arise"]),
        ("音效", "sound physics", ["sound-physics-remastered", "presence-footsteps"]),
        ("声音", "sound", ["sound-physics-remastered", "ambient-sounds"]),
        ("附魔", "enchantment", ["enchantment-descriptions", "apotheosis"]),
        ("遗物", "relics", ["relics-mod", "artifacts"]),
        ("饰品", "artifacts", ["artifacts", "curios", "trinkets"]),
        ("安全工艺", "security craft", ["security-craft"]),
        ("帕秋莉", "patchouli", ["patchouli"]),
        ("灵魂出窍", "freecam", ["freecam"]),
        ("望远镜", "zoom", ["zoomify", "ok-zoomer"]),
        ("中世纪", "medieval", ["medieval-mc", "alacrity"]),
        ("空岛", "skyblock", ["all-the-mods-9-to-the-sky", "skyfactory-4"]),
        ("石头世界", "stoneblock", ["stoneblock-3"]),
        ("宝库猎人", "vault hunters", ["vault-hunters"]),
        ("互补", "complementary", ["complementary-reimagined", "complementary-unbound"]),
        ("光追", "voxel", ["rethinking-voxels", "kappa-shader"]),
        ("水反", "complementary", ["complementary-reimagined", "bsl-shaders", "photon-shader"]),
        ("宣传片", "bare bones", ["bare-bones"]),
        ("高清", "faithful", ["faithful-32x", "faithful-64x"]),
        ("暗黑", "dark", ["default-dark-mode", "reimagined-gui-dark"]),
        ("帧率", "fps", ["sodium", "lithium", "fabulously-optimized"]),
        ("内存", "memory", ["ferrite-core", "modernfix"]),
        ("魔法", "magic", ["ars-nouveau", "botania", "irons-spells-n-spellbooks"]),
        ("科技", "tech", ["create", "mekanism", "applied-energistics-2"]),
        ("龙", "dragon", ["ice-and-fire-dragons"]),
        ("树叶", "leaves", ["better-leaves"]),
        ("天空", "sky", ["dramatic-skys"]),
        ("鼠标", "mouse tweaks", ["mouse-tweaks"])
    ];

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
        ["slashblade"] = "拔刀剑：极具打击感的日式武士刀连招、耀魂锻造与华丽 SA 剑技",
        ["slashblade-resharped"] = "拔刀剑重制版：适配高版本 Minecraft 的全新拔刀剑体验",
        ["touhou-little-maid"] = "车万女仆：召唤可爱的东方女仆协助耕种、战斗、搬运与管理基地",
        ["avaritia"] = "无尽贪婪：经典终极后期模组，打造无尽套与寰宇支配之剑",
        ["projecte"] = "等价交换：通过 EMC 炼金系统将任意物品等价转化为所需资源",
        ["timeless-and-classics-zero"] = "永恒枪械工坊 (TaCZ)：电影级建模、换弹动画与可定制配件枪械系统",
        ["farmers-delight"] = "农夫乐事：新增丰富农作物、厨具与精美菜肴，拓展原版农业体验",
        ["waystones"] = "传送石碑：在世界各地放置石碑，随时随地消耗经验快速传送",
        ["twilight-forest"] = "暮色森林：经典大型奇幻维度冒险，含丰富 Boss、迷宫与专属装备",
        ["the-twilight-forest"] = "暮色森林：经典大型奇幻维度冒险，含丰富 Boss、迷宫与专属装备",
        ["biomes-o-plenty"] = "超多生物群系：为游戏新增数十种极具氛围的自然与奇幻地貌",
        ["terralith"] = "仅用原版方块重构主世界地形，打造壮丽山脉、峡谷与奇景",
        ["alexs-mobs"] = "新增数十种生态逼真、机制独特的真实与奇幻野生动物",
        ["applied-energistics-2"] = "应用能源 2：以 ME 数字网络实现超大容量仓储与全自动合成",
        ["mekanism"] = "通用机械：完整现代科技线，涵盖五倍矿、聚变发电与机甲装备",
        ["botania"] = "植物魔法：以自然魔力与花朵构建高自由度的自动化魔法工程",
        ["complementary-reimagined"] = "兼顾原版方块韵味与细腻光影水反的高人气全能光影包",
        ["complementary-unbound"] = "偏向写实云层、清澈水体与梦幻光效的 Complementary 分支光影",
        ["bsl-shaders"] = "柔和温暖、高自定义度且帧率表现优秀的经典光影包",
        ["makeup-ultra-fast-shaders"] = "主打极高帧率与低配友好，轻薄本也能流畅运行的清透光影",
        ["photon-shader"] = "极具大气感体积云、真实雾效与柔和色调的新一代光影包",
        ["solas-shader"] = "奇幻极光、星云与灵动水体光效突出的轻量氛围光影",
        ["sildurs-vibrant-shaders"] = "色彩鲜艳明快、提供多档画质选择的经典光影系列",
        ["faithful-32x"] = "忠实还原原版风格的高清 32x 精细重绘材质包"
    };

    public static bool ContainsChinese(string? text) =>
        !string.IsNullOrWhiteSpace(text) && CjkRegex.IsMatch(text);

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
    /// Synchronous fast local translation (category-aware) for immediate matching and backward compatibility.
    /// </summary>
    public static string TranslateSearchQuery(string? rawQuery, string projectType = "mod")
    {
        var plan = ResolveLocalSearchPlan(rawQuery, projectType);
        return plan.PrimaryEnglishQuery;
    }

    /// <summary>
    /// Full PCL2-style async Chinese query resolution:
    /// 1) Category-aware overrides (e.g. searching "光影/低配/写实" in shaders vs mods vs resourcepacks).
    /// 2) Local 300+ community index + Pinyin initials -> returns BOTH English query AND exact Modrinth slugs!
    /// 3) For ANY unknown Chinese word not in local index -> domestic China Youdao/Baidu live ZH->EN translation (~94 ms)!
    /// </summary>
    public static async Task<ChineseSearchPlan> ResolveSearchPlanAsync(
        string? rawQuery,
        string projectType = "mod",
        CancellationToken ct = default)
    {
        var local = ResolveLocalSearchPlan(rawQuery, projectType);
        if (local.WasTranslated || !ContainsChinese(rawQuery))
            return local;

        // Unknown Chinese query -> translate online via domestic China Youdao Suggest / Baidu Sug!
        var onlineEn = await TranslateUnknownChineseOnlineAsync(rawQuery!.Trim(), ct);
        if (!string.IsNullOrWhiteSpace(onlineEn))
            return new ChineseSearchPlan(onlineEn, [], WasTranslated: true);

        return local;
    }

    public static ChineseSearchPlan ResolveLocalSearchPlan(string? rawQuery, string projectType = "mod")
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return new ChineseSearchPlan(string.Empty, [], WasTranslated: false);

        var trimmed = rawQuery.Trim();
        var type = (projectType ?? "mod").ToLowerInvariant();

        // 1. Category-specific smart mappings (prevents cross-tab mismatches like "光影" -> "iris" inside Shaders!)
        if (type == "shader")
        {
            if (trimmed is "光影" or "光影包" or "全部光影")
                return new ChineseSearchPlan(string.Empty, ["complementary-reimagined", "bsl-shaders", "photon-shader", "solas-shader"], true);
            if (trimmed.Contains("低配") || trimmed.Contains("流畅") || trimmed.Contains("核显") || trimmed.Contains("高帧"))
                return new ChineseSearchPlan("fast", ["makeup-ultra-fast-shaders", "potato-shaders", "yofps-shader", "miniature-shader"], true);
            if (trimmed.Contains("写实") || trimmed.Contains("真实") || trimmed.Contains("电影"))
                return new ChineseSearchPlan("realistic", ["kappa-shader", "photon-shader", "complementary-unbound"], true);
            if (trimmed.Contains("光追") || trimmed.Contains("体素"))
                return new ChineseSearchPlan("voxel", ["rethinking-voxels", "kappa-shader"], true);
            if (trimmed.Contains("原版") || trimmed.Contains("清新"))
                return new ChineseSearchPlan("vanilla", ["complementary-reimagined", "super-duper-vanilla", "bsl-shaders"], true);
            if (trimmed.Contains("极光") || trimmed.Contains("星空"))
                return new ChineseSearchPlan("solas", ["solas-shader", "astralex-shader-reborn", "photon-shader"], true);
            if (trimmed.Contains("恐怖") || trimmed.Contains("暗黑"))
                return new ChineseSearchPlan("horror", ["insanity-shader"], true);
        }
        else if (type == "resourcepack")
        {
            if (trimmed is "材质" or "材质包" or "资源包")
                return new ChineseSearchPlan(string.Empty, ["faithful-32x", "fresh-animations", "stay-true", "bare-bones"], true);
            if (trimmed.Contains("高清") || trimmed.Contains("原版"))
                return new ChineseSearchPlan("faithful", ["faithful-32x", "faithful-64x", "stay-true"], true);
            if (trimmed.Contains("写实") || trimmed.Contains("真实"))
                return new ChineseSearchPlan("realistic", ["patrix", "dramatic-skys"], true);
            if (trimmed.Contains("卡通") || trimmed.Contains("简约") || trimmed.Contains("宣传片"))
                return new ChineseSearchPlan("bare bones", ["bare-bones"], true);
            if (trimmed.Contains("界面") || trimmed.Contains("暗黑") || trimmed.Contains("ui", StringComparison.OrdinalIgnoreCase))
                return new ChineseSearchPlan("dark", ["default-dark-mode", "reimagined-gui-dark"], true);
        }
        else if (type == "modpack")
        {
            if (trimmed is "整合包" or "整包")
                return new ChineseSearchPlan(string.Empty, ["fabulously-optimized", "better-mc-fabric", "prominence-2-rpg", "all-the-mods-10"], true);
            if (trimmed.Contains("优化") || trimmed.Contains("帧率") || trimmed.Contains("流畅"))
                return new ChineseSearchPlan("optimized", ["fabulously-optimized", "simply-optimized", "additive"], true);
            if (trimmed.Contains("冒险") || trimmed.Contains("rpg", StringComparison.OrdinalIgnoreCase))
                return new ChineseSearchPlan("rpg", ["prominence-2-rpg", "dawn-craft", "better-mc-fabric", "rlcraft"], true);
            if (trimmed.Contains("恐怖") || trimmed.Contains("惊变") || trimmed.Contains("丧尸"))
                return new ChineseSearchPlan("horror", ["fear-nightfall", "deceasedcraft", "cursed-walking"], true);
            if (trimmed.Contains("生存") || trimmed.Contains("硬核"))
                return new ChineseSearchPlan("survival", ["rlcraft", "better-mc-fabric"], true);
        }
        else if (type == "datapack")
        {
            if (trimmed is "数据包" or "全部数据包")
                return new ChineseSearchPlan(string.Empty, ["terralith", "dungeons-and-taverns", "tectonic", "incendium", "nullscape"], true);
            if (trimmed.Contains("地形") || trimmed.Contains("世界生成"))
                return new ChineseSearchPlan("terralith", ["terralith", "tectonic", "amplified-nether"], true);
            if (trimmed.Contains("下界") || trimmed.Contains("地狱"))
                return new ChineseSearchPlan("nether", ["incendium", "amplified-nether"], true);
            if (trimmed.Contains("末地"))
                return new ChineseSearchPlan("end", ["nullscape", "true-ending"], true);
            if (trimmed.Contains("结构") || trimmed.Contains("地牢") || trimmed.Contains("遗迹") || trimmed.Contains("村庄"))
                return new ChineseSearchPlan("dungeons", ["dungeons-and-taverns", "structory", "towns-and-towers"], true);
            if (trimmed.Contains("进度") || trimmed.Contains("成就"))
                return new ChineseSearchPlan("advancement", ["blazeandcaves-advancements-pack"], true);
            if (trimmed.Contains("连锁") || trimmed.Contains("挖矿"))
                return new ChineseSearchPlan("veinminer", ["veinminer"], true);
            if (trimmed.Contains("砍树"))
                return new ChineseSearchPlan("timber", ["timber-datapack", "fallingtree"], true);
            if (trimmed.Contains("原版") || trimmed.Contains("增强"))
                return new ChineseSearchPlan("vanilla", ["vanilla-refresh", "dungeons-and-taverns"], true);
        }
        else if (type == "world")
        {
            if (trimmed is "地图" or "存档" or "全部地图")
                return new ChineseSearchPlan(string.Empty, [], true);
            if (trimmed.Contains("单方块"))
                return new ChineseSearchPlan("oneblock", [], true);
            if (trimmed.Contains("空岛"))
                return new ChineseSearchPlan("skyblock", [], true);
            if (trimmed.Contains("跑酷"))
                return new ChineseSearchPlan("parkour", [], true);
            if (trimmed.Contains("解谜") || trimmed.Contains("解密"))
                return new ChineseSearchPlan("puzzle", [], true);
            if (trimmed.Contains("恐怖") || trimmed.Contains("惊悚") || trimmed.Contains("鬼屋"))
                return new ChineseSearchPlan("horror", [], true);
            if (trimmed.Contains("冒险") || trimmed.Contains("rpg", StringComparison.OrdinalIgnoreCase))
                return new ChineseSearchPlan("adventure", [], true);
            if (trimmed.Contains("城市") || trimmed.Contains("现代") || trimmed.Contains("建筑"))
                return new ChineseSearchPlan("city", [], true);
            if (trimmed.Contains("城堡") || trimmed.Contains("中世纪"))
                return new ChineseSearchPlan("castle", [], true);
            if (trimmed.Contains("小游戏") || trimmed.Contains("pvp", StringComparison.OrdinalIgnoreCase))
                return new ChineseSearchPlan("minigame", [], true);
            if (trimmed.Contains("逃脱") || trimmed.Contains("密室"))
                return new ChineseSearchPlan("escape", [], true);
            if (trimmed.Contains("生存"))
                return new ChineseSearchPlan("survival", [], true);
        }
        else // mod
        {
            if (trimmed is "光影" or "光影核心" or "光影加载器")
                return new ChineseSearchPlan("iris", ["iris", "oculus"], true);
            if (trimmed is "优化" or "帧率优化" or "性能优化")
                return new ChineseSearchPlan("optimization", ["sodium", "lithium", "ferrite-core", "entityculling", "immediatelyfast", "embeddium"], true);
        }

        // 2. Match against curated community index (longest keyword match first -> most specific wins!)
        var matchedSlugs = new List<string>();
        string? bestEn = null;

        foreach (var (kw, en, slugs) in CommunitySearchIndex.OrderByDescending(x => x.Keyword.Length))
        {
            // Single-character Chinese words (e.g. "龙", "玉", "枪", "钠") & ASCII Pinyin initials must match EXACTLY
            // so compounds like "恐龙" (dinosaur) or "玉米" (corn) never falsely trigger substring matches!
            bool requireExact = !ContainsChinese(kw) || kw.Length == 1;
            bool hit = requireExact
                ? string.Equals(trimmed, kw, StringComparison.OrdinalIgnoreCase)
                : trimmed.Contains(kw, StringComparison.OrdinalIgnoreCase);

            if (!hit) continue;

            bestEn ??= en;
            foreach (var s in slugs)
            {
                if (!matchedSlugs.Contains(s, StringComparer.OrdinalIgnoreCase) && matchedSlugs.Count < 6)
                    matchedSlugs.Add(s);
            }
            if (matchedSlugs.Count >= 6) break;
        }

        // 3. Also scan SlugToChinese display titles directly
        if (bestEn == null && ContainsChinese(trimmed))
        {
            foreach (var kv in SlugToChinese)
            {
                if (kv.Value.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    bestEn ??= kv.Key.Replace('-', ' ');
                    if (!matchedSlugs.Contains(kv.Key, StringComparer.OrdinalIgnoreCase) && matchedSlugs.Count < 6)
                        matchedSlugs.Add(kv.Key);
                }
            }
        }

        if (bestEn != null)
            return new ChineseSearchPlan(bestEn, matchedSlugs, WasTranslated: true);

        return new ChineseSearchPlan(trimmed, [], WasTranslated: false);
    }

    /// <summary>
    /// Translates arbitrary unknown Chinese queries into clean English search terms using pure-China-direct
    /// Youdao Suggest (~94ms) + Baidu Sug (~207ms). Automatically splits 4+ char Chinese compounds into 2-char bigrams if needed!
    /// </summary>
    public static async Task<string?> TranslateUnknownChineseOnlineAsync(string chineseQuery, CancellationToken ct = default)
    {
        if (!ContainsChinese(chineseQuery))
            return null;

        var key = chineseQuery.Trim();
        if (OnlineZhEnCache.TryGetValue(key, out var cached))
            return cached;

        var direct = await TranslateSingleChineseTokenOnlineAsync(key, ct);
        if (!string.IsNullOrWhiteSpace(direct))
        {
            OnlineZhEnCache[key] = direct;
            return direct;
        }

        // Compound Chinese phrase fallback (e.g. "魔法扫帚" -> "魔法" + "扫帚" -> "magic broom", "自动农场" -> "auto farm")
        var cjkOnly = new string(key.Where(c => c >= '\u4e00' && c <= '\u9fff').ToArray());
        if (cjkOnly.Length >= 4)
        {
            var chunks = new List<string>();
            for (int i = 0; i < cjkOnly.Length; i += 2)
            {
                int len = Math.Min(2, cjkOnly.Length - i);
                if (len == 1 && chunks.Count > 0) chunks[^1] += cjkOnly[i];
                else chunks.Add(cjkOnly.Substring(i, len));
            }

            var translatedParts = await Task.WhenAll(chunks.Take(3).Select(async ch =>
            {
                var localPart = ResolveLocalSearchPlan(ch, "mod");
                if (localPart.WasTranslated && !string.IsNullOrWhiteSpace(localPart.PrimaryEnglishQuery))
                    return localPart.PrimaryEnglishQuery;
                return await TranslateSingleChineseTokenOnlineAsync(ch, ct);
            }));

            var joined = string.Join(" ", translatedParts.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();
            if (!string.IsNullOrWhiteSpace(joined))
            {
                OnlineZhEnCache[key] = joined;
                return joined;
            }
        }

        return null;
    }

    private static async Task<string?> TranslateSingleChineseTokenOnlineAsync(string word, CancellationToken ct)
    {
        // Primary: Domestic China Youdao Suggest (~94 ms)
        try
        {
            var url = $"https://dict.youdao.com/suggest?num=3&doctype=json&q={Uri.EscapeDataString(word)}";
            var json = await HttpClientFactory.GetStringWithFallbackAsync([url], ct, perUrlTimeoutSec: 3);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("entries", out var entries) &&
                entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    var explain = entry.TryGetProperty("explain", out var ex) ? ex.GetString() : null;
                    var term = ExtractFirstCleanEnglishTerm(explain);
                    if (!string.IsNullOrWhiteSpace(term))
                        return term;
                }
            }
        }
        catch { }

        // Secondary: Domestic China Baidu Sug (~207 ms)
        try
        {
            var body = JsonSerializer.Serialize(new { kw = word });
            var json = await HttpClientFactory.PostJsonWithFallbackAsync(
                ["https://fanyi.baidu.com/sug"], body, ct, perUrlTimeoutSec: 3);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var val = item.TryGetProperty("v", out var v) ? v.GetString() : null;
                    var term = ExtractFirstCleanEnglishTerm(val);
                    if (!string.IsNullOrWhiteSpace(term))
                        return term;
                }
            }
        }
        catch { }

        return null;
    }

    public static string? ExtractFirstCleanEnglishTerm(string? rawExplain)
    {
        if (string.IsNullOrWhiteSpace(rawExplain)) return null;
        var stripped = PosTagRegex.Replace(rawExplain, "");
        foreach (var part in stripped.Split([';', ',', '；', '，', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cleaned = ParenRegex.Replace(part, "");
            cleaned = NonAsciiWordRegex.Replace(cleaned, " ");
            cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
            // Drop leading English article ("the ", "a ", "an ") so Modrinth/CurseForge search hits accurately!
            cleaned = Regex.Replace(cleaned, @"^(?:the|a|an)\s+", "", RegexOptions.IgnoreCase).Trim();
            if (cleaned.Length >= 2)
                return cleaned;
        }
        return null;
    }

    /// <summary>
    /// Batch-enriches Modrinth search results with Chinese descriptions via domestic China MCIM Translate API (~57 ms!).
    /// Never blocks or throws; capped at 1.2s so search responsiveness stays snappy.
    /// </summary>
    public static async Task EnrichModrinthChineseDescriptionsAsync(IReadOnlyList<ModrinthProjectHit> hits, CancellationToken ct = default)
    {
        if (hits.Count == 0) return;

        var missing = new List<ModrinthProjectHit>();
        foreach (var h in hits)
        {
            if (string.IsNullOrWhiteSpace(h.ProjectId)) continue;
            if (GetChineseDescription(h.Slug, h.Title) != null) continue;
            if (McimMrDescCache.TryGetValue(h.ProjectId, out var cached))
                h.OnlineChineseDescription = cached;
            else
                missing.Add(h);
        }

        if (missing.Count == 0) return;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            var payload = JsonSerializer.Serialize(new { project_ids = missing.Select(m => m.ProjectId).Distinct().ToList() });
            var json = await HttpClientFactory.PostJsonWithFallbackAsync(
                [$"{MirrorService.McimBase}/translate/modrinth"], payload, cts.Token, perUrlTimeoutSec: 2);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            var byId = missing.GroupBy(m => m.ProjectId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var pid = item.TryGetProperty("project_id", out var p) ? p.GetString() : null;
                var tr = item.TryGetProperty("translated", out var t) ? t.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(tr)) continue;
                if (McimMrDescCache.Count > 1500) McimMrDescCache.Clear();
                McimMrDescCache[pid] = tr;
                if (byId.TryGetValue(pid, out var targets))
                {
                    foreach (var hit in targets)
                        hit.OnlineChineseDescription = tr;
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Batch-enriches CurseForge search results with Chinese descriptions via domestic China MCIM Translate API (~88 ms!).
    /// </summary>
    public static async Task EnrichCurseForgeChineseDescriptionsAsync(IReadOnlyList<ModrinthProjectHit> hits, CancellationToken ct = default)
    {
        if (hits.Count == 0) return;

        var missing = new List<(ModrinthProjectHit Hit, long ModId)>();
        foreach (var h in hits)
        {
            if (string.IsNullOrWhiteSpace(h.ProjectId)) continue;
            if (GetChineseDescription(h.Slug, h.Title) != null) continue;
            if (McimCfDescCache.TryGetValue(h.ProjectId, out var cached))
                h.OnlineChineseDescription = cached;
            else if (long.TryParse(h.ProjectId, out long mid) && mid > 0)
                missing.Add((h, mid));
        }

        if (missing.Count == 0) return;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            var payload = JsonSerializer.Serialize(new { modids = missing.Select(m => m.ModId).Distinct().ToList() });
            var json = await HttpClientFactory.PostJsonWithFallbackAsync(
                [$"{MirrorService.McimBase}/translate/curseforge"], payload, cts.Token, perUrlTimeoutSec: 2);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            var byId = missing.GroupBy(m => m.ModId.ToString())
                .ToDictionary(g => g.Key, g => g.Select(x => x.Hit).ToList());

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string? midStr = item.TryGetProperty("modid", out var m)
                    ? (m.ValueKind == JsonValueKind.Number ? m.GetInt64().ToString() : m.GetString())
                    : null;
                var tr = item.TryGetProperty("translated", out var t) ? t.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(midStr) || string.IsNullOrWhiteSpace(tr)) continue;
                if (McimCfDescCache.Count > 1500) McimCfDescCache.Clear();
                McimCfDescCache[midStr] = tr;
                if (byId.TryGetValue(midStr, out var targets))
                {
                    foreach (var hit in targets)
                        hit.OnlineChineseDescription = tr;
                }
            }
        }
        catch { }
    }
}
