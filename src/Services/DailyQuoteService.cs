using System.Text.Json;

namespace AetherMC.Services;

public sealed record DailyQuote(string Text, string Author, string Tag);

/// <summary>
/// Curated offline collection of timeless quotes, Minecraft End Poem lines, and playful trivia
/// with optional non-blocking Hitokoto online enrichment.
/// </summary>
public static class DailyQuoteService
{
    private static readonly DailyQuote[] BuiltInQuotes =
    [
        // 名人名言
        new("我们皆是星尘，也是宇宙认识自身的方式。", "卡尔·萨根", "名言"),
        new("在隆冬，我终于知道，我身上有一个不可战胜的夏天。", "阿尔贝·加缪", "名言"),
        new("想象力比知识更重要，因为知识是有限的，而想象力概括着世界的一切。", "爱因斯坦", "名言"),
        new("既然选择了远方，便只顾风雨兼程。", "汪国真", "名言"),
        new("一个人只拥有此生此世是不够的，他还应该拥有诗意的世界。", "王小波", "名言"),
        new("世上本没有路，走的人多了，也便成了路。", "鲁迅", "名言"),
        new("竹杖芒鞋轻胜马，谁怕？一蓑烟雨任平生。", "苏轼", "名言"),
        new("凡是过往，皆为序章。", "莎士比亚", "名言"),
        new("世界上只有一种真正的英雄主义，那就是认清生活的真相后依然热爱生活。", "罗曼·罗兰", "名言"),
        new("每一个不曾起舞的日子，都是对生命的辜负。", "尼采", "名言"),
        new("无论世界多么喧嚣，总要给自己留一方可以喘息的角落。", "宫崎骏", "名言"),
        new("心有所期，全力以赴，定有所成。", "佚名", "名言"),
        new("不要温顺地走进那个良夜。", "狄兰·托马斯", "名言"),
        new("真正的发现之旅不在于寻找新风景，而在于拥有新的眼光。", "普鲁斯特", "名言"),
        new("简单是复杂的终极形态。", "达·芬奇", "名言"),
        new("Talk is cheap. Show me the code.", "Linus Torvalds", "名言"),
        new("我们只能看到前方很短的距离，但那里已有太多值得去做的事。", "艾伦·图灵", "名言"),
        new("如果你无法简单地解释它，说明你还没有真正理解它。", "理查德·费曼", "名言"),
        new("山河远阔，人间烟火，无一是你，无一不是你。", "木心", "名言"),
        new("人可以被毁灭，但不能被打败。", "海明威", "名言"),
        new("知足且上进，温柔而坚定。", "史铁生", "名言"),
        new("所有命运赠送的礼物，早已在暗中标好了价格。", "茨威格", "名言"),
        new("愿你出走半生，归来仍是少年。", "苏轼", "名言"),
        new("生活明朗，万物可爱。", "季羡林", "名言"),

        // 方块与终末之诗
        new("而宇宙说，你就是这宇宙中，正在感知自己的光。", "《终末之诗》", "方块"),
        new("宇宙说，你所需要的一切，早已在你心中。", "《终末之诗》", "方块"),
        new("醒来吧，玩家。去创造属于你的世界。", "《终末之诗》", "方块"),
        new("第一晚点起的火把，照亮的是整片未知大陆。", "方块笔记", "方块"),
        new("每一座宏伟城堡，都是从第一块圆石开始的。", "方块笔记", "方块"),
        new("像素虽小，却能搭出整片银河。", "AetherMC", "方块"),
        new("只要床还在家里面，走得再远也不算迷路。", "方块笔记", "方块"),

        // 轻松彩蛋 & 冷知识
        new("方块世界第一定律：永远不要垂直向下挖。", "生存法则", "彩蛋"),
        new("苦力怕最初其实是 Notch 做猪时把长和高写反的意外产物。", "MC 冷知识", "彩蛋"),
        new("早睡是不可能早睡的，就再挖最后一组钻石……", "深夜矿工", "彩蛋"),
        new("红石工程终极奥义：能跑起来，就千万别再动它。", "红石哲学", "彩蛋"),
        new("如果你觉得今天有点卡，不妨试着调低一下现实渲染距离。", "轻松一刻", "彩蛋"),
        new("在岩浆旁边请抓紧 Shift，别问我是怎么知道的。", "生存法则", "彩蛋"),
        new("末影人讨厌你盯着它看，其实只是社恐罢了。", "MC 观察", "彩蛋"),
        new("带上一桶水，你就能从任何高度优雅落地。", "落地水大师", "彩蛋"),
        new("村民：嗯？（32 个绿宝石换一块面包，爱要不要。）", "村庄经济", "彩蛋"),
        new("建好火柴盒的那一刻，冒险才真正开始。", "建筑大师", "彩蛋"),
        new("最好的模组列表，永远是「再加最后一个就开档」。", "整合包玩家", "彩蛋")
    ];

    private static readonly object LockObj = new();
    private static readonly Queue<int> ShuffleBag = new();
    private static readonly Queue<DailyQuote> PrefetchedOnlineQuotes = new();
    private static readonly HashSet<string> RecentOnlineTexts = new(StringComparer.Ordinal);
    private static int _lastIndex = -1;
    private static int _isPrefetching = 0;

    public static int BuiltInCount => BuiltInQuotes.Length;

    public static DailyQuote GetNextLocalQuote()
    {
        lock (LockObj)
        {
            if (ShuffleBag.Count == 0)
            {
                var indices = Enumerable.Range(0, BuiltInQuotes.Length).ToList();
                var rng = Random.Shared;
                for (int i = indices.Count - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    (indices[i], indices[j]) = (indices[j], indices[i]);
                }
                // Avoid back-to-back repeat across shuffle cycles
                if (indices.Count > 1 && indices[0] == _lastIndex)
                {
                    (indices[0], indices[^1]) = (indices[^1], indices[0]);
                }
                foreach (var idx in indices)
                    ShuffleBag.Enqueue(idx);
            }

            _lastIndex = ShuffleBag.Dequeue();
            return BuiltInQuotes[_lastIndex];
        }
    }

    /// <summary>
    /// Silently prefetches up to 3 fresh Chinese Hitokoto quotes in background so clicking "next quote"
    /// feels instant while drawing from tens of thousands of online literary/philosophical quotes.
    /// </summary>
    public static void PrefetchOnlineQuotesInBackground()
    {
        if (Interlocked.CompareExchange(ref _isPrefetching, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    int buffered;
                    lock (LockObj) buffered = PrefetchedOnlineQuotes.Count;
                    if (buffered >= 4) break;

                    var q = await TryFetchOnlineHitokotoAsync();
                    if (q != null)
                    {
                        lock (LockObj)
                        {
                            if (RecentOnlineTexts.Add(q.Text))
                            {
                                if (RecentOnlineTexts.Count > 120)
                                    RecentOnlineTexts.Clear();
                                PrefetchedOnlineQuotes.Enqueue(q);
                            }
                        }
                    }
                    await Task.Delay(250);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _isPrefetching, 0);
            }
        });
    }

    public static bool TryDequeuePrefetchedOnlineQuote(out DailyQuote? quote)
    {
        lock (LockObj)
        {
            if (PrefetchedOnlineQuotes.Count > 0)
            {
                quote = PrefetchedOnlineQuotes.Dequeue();
                if (PrefetchedOnlineQuotes.Count <= 1)
                    PrefetchOnlineQuotesInBackground();
                return true;
            }
        }
        quote = null;
        return false;
    }

    public static async Task<DailyQuote?> TryFetchOnlineHitokotoAsync(CancellationToken ct = default)
    {
        try
        {
            var json = await HttpClientFactory.GetStringWithFallbackAsync(
                ["https://v1.hitokoto.cn/?c=d&c=i&c=k&encode=json"],
                ct,
                perUrlTimeoutSec: 3);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var text = root.TryGetProperty("hitokoto", out var h) ? h.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 48)
                return null;

            var fromWho = root.TryGetProperty("from_who", out var fw) && fw.ValueKind == JsonValueKind.String ? fw.GetString()?.Trim() : null;
            var from = root.TryGetProperty("from", out var fr) && fr.ValueKind == JsonValueKind.String ? fr.GetString()?.Trim() : null;
            string author = !string.IsNullOrWhiteSpace(fromWho)
                ? fromWho
                : (!string.IsNullOrWhiteSpace(from) ? $"《{from}》" : "一言");

            return new DailyQuote(text, author, "一言");
        }
        catch
        {
            return null;
        }
    }
}
