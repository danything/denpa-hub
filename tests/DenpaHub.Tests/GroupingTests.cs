using System.Text.Json;
using DenpaHub.Features.Ranking;

namespace DenpaHub.Tests;

/// <summary>地上波の地域をまたぐまとめ (docs/ranking.md の「地上波の地域をまたぐもの」)</summary>
[TestClass]
public sealed class GroupingTests
{
    internal const int Kanto = 0x7FE0;
    internal const int Kinki = 0x7FD0;
    const int Chukyo = 0x7FC0;
    const int Prefecture = 0x7F00;

    // 系列の表にある局 (service_id)
    internal const int TbsKanto = 1048; // 関東広域 TBS
    internal const int MbsKinki = 2064; // 近畿広域 MBS毎日放送
    const int CbcChukyo = 3096; // 中京広域 CBC
    const int NtvKanto = 1040; // 関東広域 日テレ
    const int TokyoMx = 23608; // 東京 TOKYO MX1 (独立局)
    const int SunTv = 43056; // 兵庫 サンテレビ (独立局)

    static readonly long Start = DateTimeOffset.Parse("2026-11-22T21:00:00+09:00").ToUnixTimeSeconds();

    static int nextEvent = 1;

    static Candidate Airing(int networkId, int serviceId, string name, long? start = null, int manual = 1, int rule = 0) =>
        new(new AiringId(networkId, serviceId, Interlocked.Increment(ref nextEvent)), new Counts(manual + rule, manual + rule, 0, 0, 0), name, "局", [3], start ?? Start, 1800, (start ?? Start) + 1800);

    /// <summary>まとまった放送の組を、event_id の並びで返す (比べやすいように)</summary>
    static List<int[]> Groups(params Candidate[] airings) =>
        [.. Grouping.Group(airings).Select(g => g.Select(c => c.Id.EventId).Order().ToArray()).OrderBy(g => g[0])];

    static int[] Ids(params Candidate[] airings) => [.. airings.Select(a => a.Id.EventId).Order()];

    [TestMethod]
    public async Task 同時ネットの番組は地域をまたいで_1_つにまとめる()
    {
        var tbs = Airing(Kanto, TbsKanto, "[字]例のバラエティ　拡大ＳＰ");
        var mbs = Airing(Kinki, MbsKinki, "例のバラエティ 拡大SP[字][デ]");
        var cbc = Airing(Chukyo, CbcChukyo, "🈑例のバラエティ　拡大ＳＰ");
        var groups = Groups(tbs, mbs, cbc);
        Assert.HasCount(1, groups);
        Assert.AreSequenceEqual(Ids(tbs, mbs, cbc), groups[0], SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task 地方局が付ける前置きを落としてまとめる()
    {
        Assert.AreEqual("日曜劇場例のドラマ第3話", TitleKey.Of("[字]ＴＢＳ日曜劇場「例のドラマ」　第３話").Name);
        Assert.AreEqual("日曜劇場例のドラマ第3話", TitleKey.Of("日曜劇場 例のドラマ 第3話[字][デ]").Name);
        Assert.AreEqual("例のアニメ#5", TitleKey.Of("【アニメ】ＭＢＳ例のアニメ　＃５").Name);
        Assert.AreEqual("ローカルの例の番組", TitleKey.Of("「大阪」ローカルの例の番組").Name);
        // 名前の全部が括弧の中なら、括弧を外すだけで中身は残す
        Assert.AreEqual("例の特番", TitleKey.Of("「例の特番」").Name);
        // 括弧の後ろが話数と副題だけなら、括弧の中が番組名なので落とさない
        Assert.AreEqual("例のドラマ#5副題", TitleKey.Of("「例のドラマ」＃５「副題」").Name);
        Assert.AreEqual("例のドラマ第12話", TitleKey.Of("「例のドラマ」第１２話").Name);
        Assert.AreEqual("例のアニメ", TitleKey.Of("メ〜テレ例のアニメ").Name);
        Assert.AreEqual("例のアニメ", TitleKey.Of("<アニメギルド>例のアニメ🈟").Name);
        // 英字の略称は、続きが英数字なら別の語の先頭なので落とさない
        Assert.AreEqual("toshiba例の劇場", TitleKey.Of("ＴＯＳＨＩＢＡ例の劇場").Name);
        Assert.AreEqual("例の劇場", TitleKey.Of("ＴＯＳ例の劇場").Name);

        var tbs = Airing(Kanto, TbsKanto, "[字]ＴＢＳ日曜劇場「例のドラマ」　第３話");
        var mbs = Airing(Kinki, MbsKinki, "日曜劇場 例のドラマ 第3話[字][デ]");
        Assert.HasCount(1, Groups(tbs, mbs));
    }

    [TestMethod]
    public async Task 片方がもう片方を含むときは_8_文字以上で_6_割以上ならまとめる()
    {
        // 「例のドラマ第3話」(8 文字) は「日曜劇場例のドラマ第3話」(12 文字) の 6 割以上
        var longer = Airing(Kanto, TbsKanto, "日曜劇場 例のドラマ 第3話");
        var shorter = Airing(Kinki, MbsKinki, "例のドラマ 第3話");
        Assert.HasCount(1, Groups(longer, shorter));

        // 8 文字と 13 文字 (6 割は 7.8 文字) はまとめ、8 文字と 14 文字 (8.4 文字) はまとめない
        Assert.HasCount(1, Groups(Airing(Kanto, TbsKanto, "あいうえか例のドラマ第3話"), Airing(Kinki, MbsKinki, "例のドラマ第3話")));
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, "あいうえかき例のドラマ第3話"), Airing(Kinki, MbsKinki, "例のドラマ第3話")));

        // 短いほうが 8 文字に満たなければ、6 割以上でもまとめない (「例のドラマ第3」は 7 文字)
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, "例のドラマ第3回"), Airing(Kinki, MbsKinki, "例のドラマ第3")));
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, "ニュース7"), Airing(Kinki, MbsKinki, "ニュース")));

        // 話数が読めて違えば、含まれていてもまとめない
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, "例の長いドラマ #12"), Airing(Kinki, MbsKinki, "例の長いドラマ #1")));
    }

    [TestMethod]
    public async Task 整えた名前が_4_文字に満たなければ地域をまたいでまとめない()
    {
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, "ニュー"), Airing(Kinki, MbsKinki, "ニュー")));
        // 4 文字ならまとめる
        Assert.HasCount(1, Groups(Airing(Kanto, TbsKanto, "ニュース"), Airing(Kinki, MbsKinki, "ニュース")));
    }

    [TestMethod]
    public async Task 始まりが_10_分を超えて離れていればまとめない()
    {
        var name = "例のバラエティ拡大SP";
        Assert.HasCount(1, Groups(Airing(Kanto, TbsKanto, name), Airing(Kinki, MbsKinki, name, Start + 600)));
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, name), Airing(Kinki, MbsKinki, name, Start + 601)));
        // 隣の日の同じ名前の回ともまとめない
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, name), Airing(Kinki, MbsKinki, name, Start + 24 * 60 * 60)));
    }

    [TestMethod]
    public async Task 同じ局から_2_つの放送がまとまろうとしたらまとめない()
    {
        var name = "例のバラエティ拡大SP";
        var first = Airing(Kanto, TbsKanto, name);
        var second = Airing(Kanto, TbsKanto, name, Start + 300);
        var mbs = Airing(Kinki, MbsKinki, name);
        var groups = Groups(first, second, mbs);
        Assert.HasCount(3, groups);
    }

    [TestMethod]
    public async Task 同じ地域の同じ系列の別の局はまとめる()
    {
        // 福岡の地域には NHK総合が 2 局 (福岡と北九州) あり、全国の番組は両方で流れる
        var name = "例の全国の番組";
        var fukuoka = Airing(Prefecture, 56320, name);
        var kitakyushu = Airing(Prefecture, 56832, name);
        var kanto = Airing(Kanto, 1024, name);
        var groups = Groups(fukuoka, kitakyushu, kanto);
        Assert.HasCount(1, groups);
        Assert.AreSequenceEqual(Ids(fukuoka, kitakyushu, kanto), groups[0], SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task 独立局と系列の違う局とBSはまとめない()
    {
        var name = "例のバラエティ拡大SP";
        Assert.HasCount(2, Groups(Airing(Prefecture, TokyoMx, name), Airing(Prefecture, SunTv, name)));
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, name), Airing(Kanto, NtvKanto, name)));
        Assert.HasCount(2, Groups(Airing(Kanto, TbsKanto, name), Airing(4, 211, name)));
    }

    [TestMethod]
    public async Task 全国の地上波の_9_日分を_5_秒以内にまとめる()
    {
        // 系列の表の全部の局が、9 日のあいだ 1 時間ごとに放送する (5 万件ほど)。系列の番組は前置きや飾りを変えて全部の局で流し、5 局に 1 局は地域の番組にする
        string[] prefixes = ["", "[字]", "ＴＢＳ", "【ドラマ】", "<枠>"];
        var candidates = new List<Candidate>();
        var services = Terrestrial.Affiliations.Keys.Order().ToArray();
        for (var slot = 0; slot < 9 * 24; slot++)
        {
            for (var i = 0; i < services.Length; i++)
            {
                var affiliation = Terrestrial.Affiliations[services[i]];
                var name = (i + slot) % 5 == 0
                    ? $"地域の番組{services[i]}の{slot}"
                    : $"{prefixes[(i + slot) % prefixes.Length]}系列の番組{affiliation}の{slot}　第{slot % 12 + 1}話";
                candidates.Add(new(new AiringId(Prefecture, services[i], slot + 1), new Counts(1, 1, 0, 0, 0), name, "局", [3], Start + slot * 3600 + i % 3 * 60, 1800, Start + slot * 3600 + 1800));
            }
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var groups = Grouping.Group(candidates);
        watch.Stop();
        // 手元では、ほかのテストと並べて動かして 1 秒ほど。CI の遅さを見込んで 5 秒まで許す
        Assert.IsLessThan(TimeSpan.FromSeconds(5), watch.Elapsed);
        // 系列の番組は時間ごとに系列の数 (7) にまとまり、地域の番組は 1 つずつ残る
        var local = candidates.Count(c => c.Name.StartsWith("地域", StringComparison.Ordinal));
        Assert.HasCount(9 * 24 * 7 + local, groups);
    }

    [TestMethod]
    public async Task 系列と地域の表()
    {
        Assert.HasCount(241, Terrestrial.Affiliations);
        Assert.HasCount(59, Terrestrial.Regions);
        Assert.AreEqual("関東広域", Terrestrial.RegionName(new AiringId(Kanto, TbsKanto, 1)));
        Assert.AreEqual("沖縄", Terrestrial.RegionName(new AiringId(Prefecture, 63504, 1)));
        Assert.IsNull(Terrestrial.RegionName(new AiringId(4, 211, 1)));
        Assert.AreEqual(6, Terrestrial.AffiliationOf(new AiringId(Kinki, MbsKinki, 1)));
        Assert.IsNull(Terrestrial.AffiliationOf(new AiringId(Prefecture, TokyoMx, 1)));
        // 系列の表の局は、どれも地域の表に地域がある
        foreach (var service in Terrestrial.Affiliations.Keys)
            Assert.IsTrue(Terrestrial.Regions.ContainsKey(service >> 10));
    }

    [TestMethod]
    public async Task 地域をまたいでまとめた番組は合わせて_5_トークンで順位に出る()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        var tbs = RankingHarness.Airing(10, start, name: "[字]ＴＢＳ日曜劇場「例のドラマ」　第３話", networkId: Kanto, serviceId: TbsKanto, serviceName: "TBS");
        var mbs = RankingHarness.Airing(20, start.AddMinutes(5), name: "日曜劇場 例のドラマ 第3話[字][デ]", networkId: Kinki, serviceId: MbsKinki, serviceName: "MBS毎日放送");
        var tokens = await h.VoteManyAsync(3, tbs);
        tokens.AddRange(await h.VoteManyAsync(2, mbs));

        var entries = (await h.RankingAsync(tokens[0])).GetProperty("entries").EnumerateArray().ToArray();
        Assert.HasCount(1, entries);
        var entry = entries[0];
        Assert.AreEqual(5, entry.GetProperty("votes").GetInt32());
        // 名前は票を入れたトークンの多い放送のもの
        Assert.AreEqual("[字]ＴＢＳ日曜劇場「例のドラマ」　第３話", entry.GetProperty("name").GetString());
        Assert.AreEqual("TBS 系", entry.GetProperty("affiliation").GetString());
        var airings = entry.GetProperty("airings").EnumerateArray().ToArray();
        Assert.HasCount(2, airings);
        Assert.AreEqual(10, airings[0].GetProperty("event_id").GetInt32());
        Assert.AreEqual("関東広域", airings[0].GetProperty("region").GetString());
        Assert.AreEqual("TBS", airings[0].GetProperty("service_name").GetString());
        Assert.AreEqual(20, airings[1].GetProperty("event_id").GetInt32());
        Assert.AreEqual("近畿広域", airings[1].GetProperty("region").GetString());
        Assert.AreEqual(start.AddMinutes(5).ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-dd'T'HH:mm:sszzz"), airings[1].GetProperty("start_at").GetString());

        // 独立局の放送は、系列なしで地域だけを返す
        var mx = RankingHarness.Airing(30, start.AddHours(2), name: "例の独立局の番組", networkId: Prefecture, serviceId: TokyoMx, serviceName: "TOKYO MX1");
        await h.VoteManyAsync(5, mx);
        var independent = (await h.RankingAsync(tokens[0])).GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("airings")[0].GetProperty("event_id").GetInt32() == 30);
        Assert.AreEqual(JsonValueKind.Null, independent.GetProperty("affiliation").ValueKind);
        Assert.AreEqual("東京", independent.GetProperty("airings")[0].GetProperty("region").GetString());
    }
}
