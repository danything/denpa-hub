using System.Net;
using System.Text.Json;
using DenpaHub.Features.Jikkyo;
using Microsoft.Extensions.DependencyInjection;

namespace DenpaHub.Tests;

/// <summary>
/// 実況のコメントの中継 (docs/jikkyo.md)。上流は偽の NX-Jikkyo と偽の過去ログ API (JikkyoHarness)。本物には繋がない
/// </summary>
[TestClass]
public sealed class JikkyoTests
{
    public TestContext TestContext { get; set; } = null!;

    static async Task<string?> ErrorOf(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetString();
    }

    async Task WaitAsync(Func<bool> done, string what)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(50, TestContext.CancellationToken);
        if (!done()) throw new TimeoutException(what);
    }

    [TestMethod]
    public async Task トークンが無ければどれも_401()
    {
        await using var h = await JikkyoHarness.StartAsync();
        foreach (var path in new[] { "/jikkyo/channels/jk1/live", "/jikkyo/channels/jk1/kakolog?from=1&to=2" })
        {
            using var response = await h.Server.GetAsync(path, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using var post = await h.PostAsync("A".PadRight(43, 'A'), "こんにちは");
        Assert.AreEqual(HttpStatusCode.Unauthorized, post.StatusCode);
    }

    [TestMethod]
    public async Task 方針の一覧に無い局は購読も書き込みも断る()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        using var live = await h.GetAsync(token, "/jikkyo/channels/jk404/live");
        Assert.AreEqual(HttpStatusCode.BadRequest, live.StatusCode);
        Assert.AreEqual("unknown_channel", await ErrorOf(live));
        using var post = await h.PostAsync(token, "こんにちは", channel: "jk404");
        Assert.AreEqual("unknown_channel", await ErrorOf(post));
        using var shape = await h.GetAsync(token, "/jikkyo/channels/nx1/live");
        Assert.AreEqual("invalid_request", await ErrorOf(shape));
        Assert.IsEmpty(h.Nx.Watches);
    }

    [TestMethod]
    public async Task NX_Jikkyo_のコメントを局ごとに_1_本で受けて配る()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var first = await h.IssueAsync();
        var second = await h.IssueAsync();
        using var a = await h.SubscribeAsync(first);
        using var b = await h.SubscribeAsync(second);
        var (name, state, _) = await a.NextAsync();
        Assert.AreEqual("state", name);
        Assert.Contains("\"nx\":\"up\"", state);
        await WaitAsync(() => h.Nx.CommentSockets == 1, "comment ws");

        var now = DateTimeOffset.UtcNow;
        await h.Nx.EmitAsync(FakeNx.Chat("ふつうのコメント", now, mail: "184 red"));
        await h.Nx.EmitAsync(FakeNx.Chat("公式のコメント", now.AddMilliseconds(1), user: "nicolive:123"));
        await h.Nx.EmitAsync(FakeNx.Chat("あとのコメント", now.AddMilliseconds(2)));
        await h.Nx.EmitAsync(FakeNx.Chat("/nicoad {}", now));
        await h.Nx.EmitAsync(FakeNx.Chat("ねたばれ注意", now));
        var got = (await a.CommentsAsync()).ToList();
        if (got.Count < 2) got.AddRange(await a.CommentsAsync());
        Assert.AreSequenceEqual(new[] { "ふつうのコメント", "あとのコメント" }, got.Select(c => c.GetProperty("text").GetString()!), SequenceOrder.InAnyOrder);
        Assert.AreEqual("nx", got[0].GetProperty("src").GetString());
        Assert.AreEqual("184 red", got[0].GetProperty("mail").GetString());
        // 利用者の ID は配らない
        Assert.IsFalse(got[0].TryGetProperty("user_id", out _));
        Assert.IsGreaterThanOrEqualTo(1, (await b.CommentsAsync()).Length);
        // 2 つの家が観ていても、NX-Jikkyo に繋ぐのは 1 本
        Assert.ContainsSingle(w => w.Cookie is null, h.Nx.Watches);
    }

    [TestMethod]
    public async Task 繋ぎ直したときは通し番号の続きから送る()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        string epoch;
        string id;
        using (var a = await h.SubscribeAsync(token))
        {
            var (_, state, _) = await a.NextAsync();
            epoch = JsonDocument.Parse(state).RootElement.GetProperty("epoch").GetString()!;
            await WaitAsync(() => h.Nx.CommentSockets == 1, "comment ws");
            await h.Nx.EmitAsync(FakeNx.Chat("1 つめ", DateTimeOffset.UtcNow));
            string? got = null;
            while (got is null) (_, _, got) = await a.NextAsync();
            id = got;
        }
        await h.Nx.EmitAsync(FakeNx.Chat("2 つめ", DateTimeOffset.UtcNow.AddMilliseconds(5)));
        await Task.Delay(200, TestContext.CancellationToken);
        using var b = await h.SubscribeAsync(token, query: $"?after={id}&epoch={epoch}");
        var resumed = await b.CommentsAsync();
        Assert.AreSequenceEqual(new[] { "2 つめ" }, resumed.Select(c => c.GetProperty("text").GetString()!), SequenceOrder.InAnyOrder);
        // epoch が違えば控えの全部
        using var c = await h.SubscribeAsync(token, query: $"?after={id}&epoch=other");
        var all = await c.CommentsAsync();
        Assert.AreSequenceEqual(new[] { "1 つめ", "2 つめ" }, all.Select(x => x.GetProperty("text").GetString()!), SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task 遡りで古いものが後から来ても_受けた番号のものは送り直さず_同じものは_1_つにする()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        // 局を開く前の独自コメントは、開いたときに控えに入る (通し番号 1)
        using (var post = await h.PostAsync(token, "独自のコメント")) Assert.AreEqual(HttpStatusCode.OK, post.StatusCode);
        // 繋いだときの遡りは、独自コメントより古いものが、新しいものから順に来る (控えの先頭に大きい番号が入る)
        var now = h.Hub.Time.Now;
        h.Nx.Backlog.AddRange([FakeNx.Chat("遡り 2", now.AddSeconds(-10)), FakeNx.Chat("遡り 1", now.AddSeconds(-20))]);
        using var a = await h.SubscribeAsync(token);
        var (_, state, _) = await a.NextAsync();
        var epoch = JsonDocument.Parse(state).RootElement.GetProperty("epoch").GetString()!;
        var (_, first, seen) = await a.NextAsync();
        Assert.Contains("独自のコメント", first);
        var backlog = new List<string>();
        while (backlog.Count < 2) backlog.AddRange((await a.CommentsAsync()).Select(c => c.GetProperty("text").GetString()!));

        // 独自コメントまで受けた denpa が繋ぎ直すと、遡りの 2 件だけを受ける
        using var b = await h.SubscribeAsync(token, query: $"?after={seen}&epoch={epoch}");
        var resumed = await b.CommentsAsync();
        Assert.AreSequenceEqual(new[] { "遡り 1", "遡り 2" }, resumed.Select(c => c.GetProperty("text").GetString()!), SequenceOrder.InAnyOrder);

        // 繋ぎ直しで同じ時刻・同じ本文のものがまた来ても配らない
        await h.Nx.EmitAsync(FakeNx.Chat("遡り 2", now.AddSeconds(-10)));
        await h.Nx.EmitAsync(FakeNx.Chat("新しいコメント", now));
        var next = await a.CommentsAsync();
        Assert.AreSequenceEqual(new[] { "新しいコメント" }, next.Select(c => c.GetProperty("text").GetString()!), SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task レート制限の記録に局を書かない()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        HttpStatusCode last = default;
        for (var i = 0; i < 31; i++)
        {
            using var response = await h.GetAsync(token, "/jikkyo/channels/jk404/live");
            last = response.StatusCode;
        }
        Assert.AreEqual(HttpStatusCode.TooManyRequests, last);
        var all = string.Join("\n", h.Hub.Logs.Lines);
        Assert.Contains("rate limited: /jikkyo/channels/{channel}/live", all);
        Assert.DoesNotContain("jk404", all);
    }

    [TestMethod]
    public async Task 書き込みは保存して配り_利用者ごとの_Cookie_で_NX_Jikkyo_にも書く_戻ってきた写しは配らない()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        using var live = await h.SubscribeAsync(token);
        await live.NextAsync();
        await WaitAsync(() => h.Nx.CommentSockets == 1, "comment ws");

        using var response = await h.PostAsync(token, "  自分の書き込み ", extra: ""","color":"red","position":"shita","size":"big" """);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        var id = body.RootElement.GetProperty("id").GetString()!;
        var got = await live.CommentsAsync();
        Assert.HasCount(1, got);
        Assert.AreEqual("hub", got[0].GetProperty("src").GetString());
        Assert.AreEqual(id, got[0].GetProperty("id").GetString());
        Assert.AreEqual("自分の書き込み", got[0].GetProperty("text").GetString()!);
        Assert.AreEqual("184 red shita big", got[0].GetProperty("mail").GetString());

        await WaitAsync(() => !h.Nx.Posts.IsEmpty, "relay");
        var (cookie, data) = h.Nx.Posts.Single();
        Assert.IsNotNull(cookie);
        Assert.IsTrue(data.GetProperty("isAnonymous").GetBoolean());
        Assert.AreEqual("red", data.GetProperty("color").GetString());
        Assert.IsGreaterThan(0, data.GetProperty("vpos").GetInt64());
        // NX-Jikkyo から戻ってきた写し (user_id が Cookie の SHA-1) は配らない
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await live.CommentsAsync(TimeSpan.FromSeconds(1)));
        // 中継できたことを覚える
        var store = h.Hub.App.Services.GetRequiredService<JikkyoStore>();
        await WaitAsync(() => store.Comments("jk1", 0, long.MaxValue).Single().Relayed, "relayed");

        // 同じ利用者は同じ Cookie、ほかの利用者は別の Cookie (全員が 1 人に見えない)
        h.Hub.Time.Now += TimeSpan.FromSeconds(5);
        using var again = await h.PostAsync(token, "もう一度");
        using var other = await h.PostAsync(token, "ほかの人", author: "BBBBBBBBBBBBBBBBBBBBBB");
        await WaitAsync(() => h.Nx.Posts.Count == 3, "relay x3");
        var cookies = h.Nx.Posts.Select(p => p.Cookie).ToList();
        Assert.AreEqual(cookies[0], cookies[1]);
        Assert.AreNotEqual(cookies[0], cookies[2]);
        // 1 人に 1 本の接続
        Assert.AreEqual(2, h.Nx.Watches.Count(w => w.Cookie is not null));
    }

    [TestMethod]
    public async Task 公式にも書いたものは保存するだけで_購読にも_NX_Jikkyo_にも流さず_過去ログで印を付けて返す()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        using var live = await h.SubscribeAsync(token);
        await live.NextAsync();
        await WaitAsync(() => h.Nx.CommentSockets == 1, "comment ws");
        using var wrong = await h.PostAsync(token, "形が違う", extra: ""","official":"yes" """);
        Assert.AreEqual("invalid_request", await ErrorOf(wrong));
        using var response = await h.PostAsync(token, "公式に書いたもの", extra: ""","color":"red","official":true """);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await live.CommentsAsync(TimeSpan.FromSeconds(1)));
        Assert.IsEmpty(h.Nx.Posts);
        // あとから開いた局の控えにも入れない
        using var post = await h.PostAsync(token, "ほかの局", channel: "jk9", author: "BBBBBBBBBBBBBBBBBBBBBB", extra: ""","official":true """);
        Assert.AreEqual(HttpStatusCode.OK, post.StatusCode);
        using var late = await h.SubscribeAsync(token, channel: "jk9");
        await late.NextAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await late.CommentsAsync(TimeSpan.FromSeconds(1)));

        var now = h.Hub.Time.Now;
        using var past = await h.GetAsync(token, $"/jikkyo/channels/jk1/kakolog?from={now.AddMinutes(-5).ToUnixTimeMilliseconds()}&to={now.ToUnixTimeMilliseconds() + 1}");
        using var json = JsonDocument.Parse(await past.Content.ReadAsStringAsync(TestContext.CancellationToken));
        var got = json.RootElement.GetProperty("comments").EnumerateArray().Single();
        Assert.AreEqual("公式に書いたもの", got.GetProperty("text").GetString());
        Assert.AreEqual("hub", got.GetProperty("src").GetString());
        Assert.AreEqual("184 red", got.GetProperty("mail").GetString());
        Assert.IsTrue(got.GetProperty("official").GetBoolean());
    }

    [TestMethod]
    public void 前の形の_DB_を開くと列を足し_前の書き込みはそのまま読める()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jikkyo-{Guid.NewGuid():N}.db");
        try
        {
            using (var old = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                old.Open();
                using var command = old.CreateCommand();
                command.CommandText = """
                    CREATE TABLE comments (id TEXT PRIMARY KEY, channel TEXT NOT NULL, at INTEGER NOT NULL, text TEXT NOT NULL, mail TEXT,
                        home TEXT NOT NULL, author TEXT NOT NULL, relayed INTEGER NOT NULL, removed INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;
                    INSERT INTO comments VALUES ('a', 'jk1', 1, '前のもの', NULL, 'h', 'u', 1, 0);
                    PRAGMA user_version = 1;
                    """;
                command.ExecuteNonQuery();
            }
            var settings = new JikkyoSettings(path, new byte[32], "", JikkyoSettings.DefaultNxOrigin, JikkyoSettings.DefaultKakologOrigin);
            for (var i = 0; i < 2; i++)
            {
                using var store = new JikkyoStore(settings);
                var kept = store.Comments("jk1", 0, 10).Single();
                Assert.AreEqual("前のもの", kept.Text);
                Assert.IsFalse(kept.Official);
            }
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" }) File.Delete(file);
        }
    }

    [TestMethod]
    public async Task NX_Jikkyo_が落ちていても独自コメントは受けて配る()
    {
        await using var h = await JikkyoHarness.StartAsync();
        h.Nx.Refuse = true;
        var token = await h.IssueAsync();
        using var live = await h.SubscribeAsync(token);
        await live.NextAsync();
        await WaitAsync(() => !h.Nx.Watches.IsEmpty, "watch tried");
        using var response = await h.PostAsync(token, "落ちていても");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var got = await live.CommentsAsync();
        Assert.AreEqual("落ちていても", got[0].GetProperty("text").GetString()!);
    }

    [TestMethod]
    public async Task 本文の決まり_間隔_止めた利用者_利用者の数で断る()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        foreach (var text in new[] { "", "   ", "改行\nあり", "/nicoad 運営", new string('あ', 61), "ねたばれ注意", "ﾈﾀﾊﾞﾚ じゃなくてネタバレ" })
        {
            using var refused = await h.PostAsync(token, text);
            Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.AreEqual("rejected", await ErrorOf(refused));
        }
        using var color = await h.PostAsync(token, "色", extra: ""","color":"rainbow" """);
        Assert.AreEqual("invalid_request", await ErrorOf(color));
        using var badAuthor = await h.PostAsync(token, "だれ", author: "short");
        Assert.AreEqual("invalid_request", await ErrorOf(badAuthor));

        using var ok = await h.PostAsync(token, "1 件め");
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        using var fast = await h.PostAsync(token, "すぐ 2 件め");
        Assert.AreEqual(HttpStatusCode.TooManyRequests, fast.StatusCode);
        Assert.AreEqual("wait", await ErrorOf(fast));

        // 家ごとの利用者の ID の数 (方針は 3)
        foreach (var author in new[] { "BBBBBBBBBBBBBBBBBBBBBB", "CCCCCCCCCCCCCCCCCCCCCC" })
        {
            using var r = await h.PostAsync(token, "べつの人", author: author);
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
        }
        using var fourth = await h.PostAsync(token, "4 人め", author: "DDDDDDDDDDDDDDDDDDDDDD");
        Assert.AreEqual(HttpStatusCode.Forbidden, fourth.StatusCode);
        Assert.AreEqual("blocked", await ErrorOf(fourth));

        // 方針で止めた利用者
        var stored = h.Hub.App.Services.GetRequiredService<JikkyoStore>().Comments("jk1", 0, long.MaxValue).First(c => c.Text == "1 件め").Author;
        await h.SetPolicyAsync(JikkyoHarness.PolicyJson().Replace("\"blockedAuthors\": []", $"\"blockedAuthors\": [\"{stored}\"]"));
        h.Hub.Time.Now += TimeSpan.FromSeconds(10);
        using var blocked = await h.PostAsync(token, "止められた");
        Assert.AreEqual("blocked", await ErrorOf(blocked));
    }

    [TestMethod]
    public async Task 過去ログは塊でキャッシュし_独自コメントを合わせ_中継した写しを外す()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        var now = h.Hub.Time.Now;
        using (var post = await h.PostAsync(token, "独自のコメント"))
            Assert.AreEqual(HttpStatusCode.OK, post.StatusCode);
        var store = h.Hub.App.Services.GetRequiredService<JikkyoStore>();
        var own = store.Comments("jk1", 0, long.MaxValue).Single();
        var copy = FakeNx.UserIdOf(h.Hub.App.Services.GetRequiredService<Identity>().NxCookie(own.Author));
        h.Nx.Kakolog = _ => "[" + string.Join(",", new[]
        {
            FakeNx.Chat("過去のコメント", now.AddMinutes(-30)),
            FakeNx.Chat("独自のコメント", now, user: copy),
            FakeNx.Chat("ねたばれ", now.AddMinutes(-20)),
        }.Select(c => $$"""{"chat":{{c}}}""")) + "]";

        var from = now.AddHours(-1).ToUnixTimeMilliseconds();
        var to = now.AddMinutes(1).ToUnixTimeMilliseconds();
        using var response = await h.GetAsync(token, $"/jikkyo/channels/jk1/kakolog?from={from}&to={to}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.IsTrue(json.RootElement.GetProperty("complete").GetBoolean());
        var comments = json.RootElement.GetProperty("comments").EnumerateArray().ToList();
        Assert.AreSequenceEqual(new[] { ("過去のコメント", "nx"), ("独自のコメント", "hub") }, comments.Select(c => (c.GetProperty("text").GetString()!, c.GetProperty("src").GetString()!)), SequenceOrder.InAnyOrder);
        var asked = h.Nx.KakologQueries.Count;
        // 今より後は取りに行かない
        Assert.Contains($"endtime={now.ToUnixTimeSeconds()}", h.Nx.KakologQueries.First());

        // 2 度目はキャッシュから
        using var again = await h.GetAsync(token, $"/jikkyo/channels/jk1/kakolog?from={from}&to={to}");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.HasCount(asked, h.Nx.KakologQueries);
    }

    [TestMethod]
    [DataRow("nicolive:123")]
    [DataRow("a:abcdefghijklmnop")]
    [DataRow("12345678")]
    [DataRow("abcdefghijklmnopqrstuvwxy_-")]
    [DataRow("0123456789ABCDEF0123456789ABCDEF01234567")]
    [DataRow("0123456789abcdef0123456789abcdef0123456")]
    [DataRow("")]
    public async Task 過去ログの公式のコメントは返さない(string user)
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        var now = h.Hub.Time.Now;
        h.Nx.Kakolog = _ => "[" + string.Join(",", new[]
        {
            FakeNx.Chat("公式のコメント", now.AddMinutes(-3), user: user),
            FakeNx.Chat("NX-Jikkyo のコメント", now.AddMinutes(-2)),
        }.Select(c => $$"""{"chat":{{c}}}""")) + "]";
        using var response = await h.GetAsync(token, $"/jikkyo/channels/jk1/kakolog?from={now.AddMinutes(-5).ToUnixTimeMilliseconds()}&to={now.ToUnixTimeMilliseconds()}");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.IsTrue(json.RootElement.GetProperty("complete").GetBoolean());
        Assert.AreSequenceEqual(new[] { "NX-Jikkyo のコメント" }, json.RootElement.GetProperty("comments").EnumerateArray().Select(c => c.GetProperty("text").GetString()!));
    }

    [TestMethod]
    public async Task まだ入りきっていない塊を取り直しても_持っている件数は増え続けない()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        var now = h.Hub.Time.Now;
        h.Nx.Kakolog = _ => "[" + string.Join(",", Enumerable.Range(0, 5).Select(i => $$"""{"chat":{{FakeNx.Chat($"c{i}", now.AddSeconds(-i - 1))}}}""")) + "]";
        var path = $"/jikkyo/channels/jk1/kakolog?from={now.AddMinutes(-5).ToUnixTimeMilliseconds()}&to={now.ToUnixTimeMilliseconds()}";
        var kakolog = h.Hub.App.Services.GetRequiredService<Kakolog>();
        using (var first = await h.GetAsync(token, path)) Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var cached = kakolog.Cached;
        Assert.AreEqual(5, cached);
        // 5 分たつと取り直す (期限の切れた塊を置き換える)
        h.Hub.Time.Now += TimeSpan.FromMinutes(6);
        using (var again = await h.GetAsync(token, path)) Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.HasCount(2, h.Nx.KakologQueries);
        Assert.AreEqual(cached, kakolog.Cached);
    }

    [TestMethod]
    public async Task 過去ログ_API_が失敗したら独自コメントだけを返して_complete_を_false_にする()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        h.Nx.Kakolog = _ => null;
        using (var post = await h.PostAsync(token, "独自のコメント")) { }
        var now = h.Hub.Time.Now;
        using var response = await h.GetAsync(token, $"/jikkyo/channels/jk1/kakolog?from={now.AddHours(-2).ToUnixTimeMilliseconds()}&to={now.ToUnixTimeMilliseconds() + 1}");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.IsFalse(json.RootElement.GetProperty("complete").GetBoolean());
        Assert.AreEqual(1, json.RootElement.GetProperty("comments").GetArrayLength());
    }

    [TestMethod]
    [DataRow("from=10&to=5")]
    [DataRow("from=0&to=300000000")]
    [DataRow("from=abc&to=5")]
    public async Task 過去ログの区間が違えば_400(string query)
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        using var response = await h.GetAsync(token, $"/jikkyo/channels/jk1/kakolog?{query}");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task 方針で消したものは配らず_過去ログにも出さない()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        using var post = await h.PostAsync(token, "消されるコメント");
        var id = JsonDocument.Parse(await post.Content.ReadAsStringAsync(TestContext.CancellationToken)).RootElement.GetProperty("id").GetString();
        await h.SetPolicyAsync(JikkyoHarness.PolicyJson().Replace("\"removedComments\": []", $"\"removedComments\": [\"{id}\"]"));
        var stored = h.Hub.App.Services.GetRequiredService<JikkyoStore>().Comments("jk1", 0, long.MaxValue).Single();
        Assert.IsTrue(stored.Removed);
        Assert.AreEqual("", stored.Text);
        var now = h.Hub.Time.Now;
        using var response = await h.GetAsync(token, $"/jikkyo/channels/jk1/kakolog?from={now.AddMinutes(-5).ToUnixTimeMilliseconds()}&to={now.ToUnixTimeMilliseconds() + 1}");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.AreEqual(0, json.RootElement.GetProperty("comments").GetArrayLength());
        using var live = await h.SubscribeAsync(token);
        await live.NextAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await live.CommentsAsync(TimeSpan.FromMilliseconds(500)));
    }

    [TestMethod]
    public async Task 方針の形が違えば起動しない_動いている間は前のものを使い続ける()
    {
        Assert.Throws<PolicyException>(() => Policy.Parse("""{"retentionDays":30}"""u8));
        await using var h = await JikkyoHarness.StartAsync();
        await h.SetPolicyAsync("{ broken");
        Assert.AreEqual(60, h.Hub.App.Services.GetRequiredService<PolicyHolder>().Current.MaxLength);
    }

    [TestMethod]
    public async Task 記録にトークンや本文や利用者を書かない()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var token = await h.IssueAsync();
        using (var live = await h.SubscribeAsync(token)) await live.NextAsync();
        using (await h.PostAsync(token, "秘密の本文")) { }
        await WaitAsync(() => !h.Nx.Posts.IsEmpty || h.Nx.Watches.Count >= 2, "relay tried");
        var all = string.Join("\n", h.Hub.Logs.Lines);
        Assert.DoesNotContain(token, all);
        Assert.DoesNotContain("秘密の本文", all);
        Assert.DoesNotContain(JikkyoHarness.Author, all);
        Assert.Contains("jikkyo post accepted", all);
    }

    [TestMethod]
    public async Task 正規化は全角と半角_大小_ひらがなとカタカナを区別しない()
    {
        Assert.AreEqual("abc", Policy.Fold("ＡＢＣ"));
        Assert.AreEqual("ねたばれ", Policy.Fold("ネタバレ"));
    }

    [TestMethod]
    public async Task 使われ方の数のコマンドは実況の件数だけを書く()
    {
        await using var h = await JikkyoHarness.StartAsync();
        var first = await h.IssueAsync();
        var second = await h.IssueAsync();
        await h.IssueAsync();
        using (var a = await h.PostAsync(first, "ひとつめ")) Assert.AreEqual(HttpStatusCode.OK, a.StatusCode);
        using (var b = await h.PostAsync(second, "ふたつめ", author: "BBBBBBBBBBBBBBBBBBBBBB")) Assert.AreEqual(HttpStatusCode.OK, b.StatusCode);
        h.Hub.Time.Now += TimeSpan.FromSeconds(5);
        using (var c = await h.PostAsync(first, "みっつめ")) Assert.AreEqual(HttpStatusCode.OK, c.StatusCode);

        var settings = h.Hub.App.Services.GetRequiredService<JikkyoSettings>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        // 2 日あとに読む。24 時間より前の書き込みは 24 時間の数に入らない
        Assert.AreEqual(0, Stats.Run(["stats"], null, settings, h.Hub.Time.Now.AddDays(2), output, error));
        Assert.AreEqual("""
            jikkyo_tokens	3
            jikkyo_tokens_used_7d	3
            jikkyo_comments_24h	0
            jikkyo_comments_7d	3
            jikkyo_homes_7d	2
            jikkyo_authors_7d	2

            """, output.ToString().ReplaceLineEndings("\n"));
    }
}
