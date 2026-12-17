using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DenpaHub.Features.Ranking;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DenpaHub.Tests;

/// <summary>ランキングを入れた中継と、SQLite のファイル (テストごとに一時の場所)</summary>
sealed class RankingHarness : IAsyncDisposable
{
    public static readonly string MarkKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public required Harness Hub { get; init; }
    public required string DataPath { get; init; }
    public required string PolicyPath { get; init; }
    public HttpClient Server => Hub.Server;
    public ManualTime Time => Hub.Time;
    public RankingStore Store => Hub.App.Services.GetRequiredService<RankingStore>();
    public RankingSettings Settings => Hub.App.Services.GetRequiredService<RankingSettings>();
    int nextClient;

    /// <summary>方針の JSON。既定は本番 (deploy/ranking-policy.yaml) と同じ</summary>
    public static string PolicyJson(int minHomes = 2, string hiddenNames = "") => $$"""{"minHomes": {{minHomes}}, "hiddenNames": [{{hiddenNames}}]}""";

    public static async Task<RankingHarness> StartAsync(string? dataPath = null)
    {
        var path = dataPath ?? Path.Combine(Path.GetTempPath(), $"denpa-hub-ranking-{Guid.NewGuid():N}", "ranking.db");
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var policyPath = Path.Combine(directory, "policy.json");
        if (!File.Exists(policyPath)) await File.WriteAllTextAsync(policyPath, PolicyJson());
        var hub = await Harness.StartAsync(new() { ["RANKING_DATA"] = path, ["RANKING_MARK_KEY"] = MarkKey, ["RANKING_POLICY"] = policyPath });
        return new RankingHarness { Hub = hub, DataPath = path, PolicyPath = policyPath };
    }

    public RankingWorker Worker => Hub.App.Services.GetServices<IHostedService>().OfType<RankingWorker>().Single();

    /// <summary>方針を書き換えて、読み直しを 1 回動かす (毎時 0 分の前に。票は読み直さない)</summary>
    public async Task SetPolicyAsync(string json)
    {
        // 更新の時刻は戻す。ConfigMap のシンボリックリンクと同じく、時刻が変わらなくても中身で読み直すことを確かめる
        var stamp = File.GetLastWriteTimeUtc(PolicyPath);
        await File.WriteAllTextAsync(PolicyPath, json);
        File.SetLastWriteTimeUtc(PolicyPath, stamp);
        Worker.Run(DateTimeOffset.MaxValue);
    }

    /// <summary>
    /// トークンを発行する。発行のレート制限 (接続元ごとに 5 回/時) に当たらないよう、毎回違う接続元から送る
    /// </summary>
    public async Task<string> IssueAsync()
    {
        var client = Interlocked.Increment(ref nextClient);
        var context = await Hub.App.GetTestServer().SendAsync(c =>
        {
            c.Request.Method = "POST";
            c.Request.Path = "/ranking/tokens";
            c.Connection.RemoteIpAddress = IPAddress.Parse($"198.51.100.{client}");
        });
        if (context.Response.StatusCode != StatusCodes.Status201Created) throw new InvalidOperationException($"issue: {context.Response.StatusCode}");
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        return json.RootElement.GetProperty("token").GetString()!;
    }

    /// <summary>
    /// 送る放送 1 件。<paramref name="kinds"/> を省くと、今の denpa と同じ形 (<c>kind</c> だけ。予約として受ける) で送る
    /// </summary>
    public static JsonObject Airing(int eventId, DateTimeOffset start, string kind = "manual", string name = "例の番組 #7", int networkId = 4, int serviceId = 211,
        int duration = 1800, string serviceName = "BS11イレブン", int[]? genres = null, string[]? kinds = null)
    {
        var airing = new JsonObject
        {
            ["network_id"] = networkId,
            ["service_id"] = serviceId,
            ["event_id"] = eventId,
            ["start_at"] = start.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-dd'T'HH:mm:sszzz"),
            ["duration"] = duration,
            ["name"] = name,
            ["service_name"] = serviceName,
            ["genres"] = new JsonArray([.. (genres ?? [7]).Select(g => (JsonNode)g)]),
        };
        if (kinds is null) airing["kind"] = kind;
        else airing["kinds"] = new JsonArray([.. kinds.Select(k => (JsonNode)k)]);
        return airing;
    }

    /// <summary>集計の表に移す処理と順位を作り直す処理を、毎時 0 分と同じ順に動かす</summary>
    public void Tick()
    {
        Store.Cleanup(Time.Now);
        Hub.App.Services.GetRequiredService<RankingBoard>().Rebuild();
    }

    /// <summary>集計の表を、読み出す処理 (<c>denpa-hub tallies</c>) と同じ形で読む</summary>
    public JsonElement[] ReadTallies(DateOnly? from = null, DateOnly? to = null)
    {
        using var buffer = new MemoryStream();
        Tallies.Write(DataPath, from, to, buffer);
        using var json = JsonDocument.Parse(buffer.ToArray());
        return [.. json.RootElement.GetProperty("tallies").EnumerateArray().Select(e => e.Clone())];
    }

    public static JsonObject Id(int eventId, int networkId = 4, int serviceId = 211) => new()
    {
        ["network_id"] = networkId,
        ["service_id"] = serviceId,
        ["event_id"] = eventId,
    };

    public Task<HttpResponseMessage> SendAsync(string? token, JsonObject[]? add = null, JsonObject[]? remove = null) =>
        SendRawAsync(token, new JsonObject
        {
            ["v"] = 1,
            ["add"] = new JsonArray([.. (add ?? []).Select(a => (JsonNode)a.DeepClone())]),
            ["remove"] = new JsonArray([.. (remove ?? []).Select(r => (JsonNode)r.DeepClone())]),
        }.ToJsonString());

    public async Task<HttpResponseMessage> SendRawAsync(string? token, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ranking/votes")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await Server.SendAsync(request);
    }

    public async Task<HttpResponseMessage> ViewAsync(string? token, string query = "")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/ranking" + query);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await Server.SendAsync(request);
    }

    public async Task<HttpResponseMessage> RevokeAsync(string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/ranking/tokens/self");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await Server.SendAsync(request);
    }

    /// <summary>順位を作り直してから見る (ふだんは 10 分ごと)</summary>
    public async Task<JsonElement> RankingAsync(string token, string query = "")
    {
        Hub.App.Services.GetRequiredService<RankingBoard>().Rebuild();
        using var response = await ViewAsync(token, query);
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException($"view: {response.StatusCode}");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    /// <summary>同じ放送に、それぞれ新しいトークンで票を入れる。入れたトークンを返す</summary>
    public async Task<List<string>> VoteManyAsync(int count, JsonObject airing)
    {
        var tokens = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var token = await IssueAsync();
            using var response = await SendAsync(token, [airing]);
            if (response.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException($"send: {response.StatusCode}");
            tokens.Add(token);
        }
        return tokens;
    }

    public async ValueTask DisposeAsync()
    {
        await Hub.DisposeAsync();
        try
        {
            Directory.Delete(Path.GetDirectoryName(DataPath)!, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

[TestClass]
public sealed class RankingTests
{
    public TestContext TestContext { get; set; } = null!;

    static async Task<string?> ErrorOf(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetString();
    }

    static async Task<JsonElement> BodyOf(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    static JsonElement[] Entries(JsonElement ranking) => [.. ranking.GetProperty("entries").EnumerateArray()];

    [TestMethod]
    public async Task 発行したトークンは_43_文字で_送るまでは順位を見られない()
    {
        await using var h = await RankingHarness.StartAsync();
        using var response = await h.Server.PostAsync("/ranking/tokens", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl!.NoStore);
        var token = (await BodyOf(response)).GetProperty("token").GetString()!;
        Assert.AreEqual(43, token.Length);

        using var before = await h.ViewAsync(token);
        Assert.AreEqual(HttpStatusCode.Forbidden, before.StatusCode);
        Assert.AreEqual("inactive", await ErrorOf(before));

        // 予約が 0 件の家も、空の送信で見られるようになる
        using var sent = await h.SendAsync(token);
        Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);
        var ranking = await h.RankingAsync(token);
        Assert.AreEqual(1, ranking.GetProperty("v").GetInt32());
        Assert.IsEmpty(Entries(ranking));
    }

    [TestMethod]
    public async Task 最後に送ってから_7_日を過ぎたトークンは見られない()
    {
        await using var h = await RankingHarness.StartAsync();
        var token = await h.IssueAsync();
        using (var sent = await h.SendAsync(token)) Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);

        h.Time.Now += TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1);
        using (var inside = await h.ViewAsync(token)) Assert.AreEqual(HttpStatusCode.OK, inside.StatusCode);

        h.Time.Now += TimeSpan.FromMinutes(2);
        using (var outside = await h.ViewAsync(token))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, outside.StatusCode);
            Assert.AreEqual("inactive", await ErrorOf(outside));
        }

        // 送り直せば、また見られる
        using (var again = await h.SendAsync(token)) Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        using (var back = await h.ViewAsync(token)) Assert.AreEqual(HttpStatusCode.OK, back.StatusCode);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("short")]
    [DataRow("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task 知らないトークンは_401(string? token)
    {
        await using var h = await RankingHarness.StartAsync();
        using (var view = await h.ViewAsync(token))
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, view.StatusCode);
            Assert.AreEqual("invalid_token", await ErrorOf(view));
        }
        using (var send = await h.SendAsync(token)) Assert.AreEqual(HttpStatusCode.Unauthorized, send.StatusCode);
        using (var revoke = await h.RevokeAsync(token)) Assert.AreEqual(HttpStatusCode.Unauthorized, revoke.StatusCode);
    }

    [TestMethod]
    public async Task 一覧の数が方針の_minHomes_に届かない番組は出さない()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        var airing = RankingHarness.Airing(100, start);
        // 1 つのトークンだけでは、好きな番組名を一覧に出せない
        var tokens = await h.VoteManyAsync(1, airing);
        Assert.IsEmpty(Entries(await h.RankingAsync(tokens[0])));

        tokens.AddRange(await h.VoteManyAsync(1, airing));
        var entries = Entries(await h.RankingAsync(tokens[0]));
        Assert.HasCount(1, entries);
        var entry = entries[0];
        Assert.AreEqual(1, entry.GetProperty("rank").GetInt32());
        Assert.AreEqual(2, entry.GetProperty("votes").GetInt32());
        Assert.AreEqual("例の番組 #7", entry.GetProperty("name").GetString());
        Assert.AreEqual(JsonValueKind.Null, entry.GetProperty("affiliation").ValueKind);
        var airings = entry.GetProperty("airings").EnumerateArray().ToArray();
        Assert.HasCount(1, airings);
        Assert.AreEqual(100, airings[0].GetProperty("event_id").GetInt32());
        Assert.AreEqual("BS11イレブン", airings[0].GetProperty("service_name").GetString());
        Assert.AreEqual(start.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-dd'T'HH:mm:sszzz"), airings[0].GetProperty("start_at").GetString());
        Assert.AreEqual(JsonValueKind.Null, airings[0].GetProperty("region").ValueKind);
    }

    [TestMethod]
    public async Task 同じトークンから同じ放送を何度送っても_1_票()
    {
        await using var h = await RankingHarness.StartAsync();
        var airing = RankingHarness.Airing(100, h.Time.Now.AddDays(1));
        var tokens = await h.VoteManyAsync(4, airing);
        // 1 回の送信の中で重ねても、送信を分けても数は増えない
        using (var twice = await h.SendAsync(tokens[0], [airing, airing])) Assert.AreEqual(HttpStatusCode.OK, twice.StatusCode);
        using (var again = await h.SendAsync(tokens[0], [airing])) Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(4, Entries(await h.RankingAsync(tokens[0]))[0].GetProperty("votes").GetInt32());
        Assert.AreEqual(4, h.Store.Count("marks"));
    }

    [TestMethod]
    public async Task remove_で票を取り消せる()
    {
        await using var h = await RankingHarness.StartAsync();
        var airing = RankingHarness.Airing(100, h.Time.Now.AddDays(1));
        var tokens = await h.VoteManyAsync(5, airing);
        Assert.AreEqual(5, Entries(await h.RankingAsync(tokens[0]))[0].GetProperty("votes").GetInt32());

        using (var removed = await h.SendAsync(tokens[4], remove: [RankingHarness.Id(100)]))
        {
            Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode);
            Assert.AreEqual(1, (await BodyOf(removed)).GetProperty("accepted").GetInt32());
        }
        Assert.AreEqual(4, Entries(await h.RankingAsync(tokens[0]))[0].GetProperty("votes").GetInt32());
        // 票を入れていない放送の remove は何もしない。ほかのトークンの票は消えない
        var fresh = await h.IssueAsync();
        using (var none = await h.SendAsync(fresh, remove: [RankingHarness.Id(100), RankingHarness.Id(101)])) Assert.AreEqual(HttpStatusCode.OK, none.StatusCode);
        Assert.AreEqual(4, h.Store.Count("marks"));

        // 取り消したトークンが入れ直せば、また数える
        using (var back = await h.SendAsync(tokens[4], [airing])) Assert.AreEqual(HttpStatusCode.OK, back.StatusCode);
        Assert.AreEqual(5, Entries(await h.RankingAsync(tokens[0]))[0].GetProperty("votes").GetInt32());

        // 全員が取り消すと、放送ごと消える
        foreach (var token in tokens)
        {
            using var response = await h.SendAsync(token, remove: [RankingHarness.Id(100)]);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.AreEqual(0, h.Store.Count("airings"));
        Assert.AreEqual(0, h.Store.Count("labels"));
        Assert.AreEqual(0, h.Store.Count("marks"));
    }

    [TestMethod]
    public async Task 予約した家とライブで観た家を_1_家_1_で数え_votes_は切り下げずに返す()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        // 予約 7 (手動もルールも同じ 1)
        await h.VoteManyAsync(4, RankingHarness.Airing(1, start, kind: "manual"));
        await h.VoteManyAsync(3, RankingHarness.Airing(1, start, kind: "rule"));
        // 予約 10
        var tokens = await h.VoteManyAsync(10, RankingHarness.Airing(2, start, kinds: ["reserved"]));
        await h.VoteManyAsync(4, RankingHarness.Airing(3, start));
        // 1 は下限 (2) に届かないので出さない
        await h.VoteManyAsync(1, RankingHarness.Airing(4, start));

        var entries = Entries(await h.RankingAsync(tokens[0]));
        Assert.AreEqual("1:10:2 2:7:1 3:4:3", string.Join(" ", entries.Select(e => $"{e.GetProperty("rank")}:{e.GetProperty("votes")}:{e.GetProperty("airings")[0].GetProperty("event_id")}")));
    }

    [TestMethod]
    public async Task 終わった番組は予約とライブの和集合で数え_録画とタイムシフトは一覧に入れない()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddHours(-3);
        // 予約して観た家 3、観ただけの家 2 = 5。録っただけ・録画で観ただけの家 (6) は一覧の数に入らない
        await h.VoteManyAsync(3, RankingHarness.Airing(1, start, kinds: ["reserved", "live", "recorded"]));
        await h.VoteManyAsync(2, RankingHarness.Airing(1, start, kinds: ["live"]));
        await h.VoteManyAsync(6, RankingHarness.Airing(2, start, kinds: ["recorded", "timeshift"]));
        var tokens = await h.VoteManyAsync(1, RankingHarness.Airing(3, start, kinds: ["timeshift"]));
        var entries = Entries(await h.RankingAsync(tokens[0]));
        Assert.HasCount(1, entries);
        Assert.AreEqual(5, entries[0].GetProperty("votes").GetInt32());
        var airing = entries[0].GetProperty("airings")[0];
        Assert.AreEqual(RankingBoard.Iso(start.AddMinutes(30)), airing.GetProperty("end_at").GetString());

        // 種類の組を送り直すと置き換える。観ただけの家がタイムシフトだけにすると、一覧から外れる
        var live = await h.VoteManyAsync(1, RankingHarness.Airing(4, start, kinds: ["live"]));
        await h.VoteManyAsync(1, RankingHarness.Airing(4, start, kinds: ["live"]));
        Assert.HasCount(2, Entries(await h.RankingAsync(tokens[0])));
        using (var changed = await h.SendAsync(live[0], [RankingHarness.Airing(4, start, kinds: ["timeshift"])])) Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode);
        Assert.HasCount(1, Entries(await h.RankingAsync(tokens[0])));
    }

    [TestMethod]
    public async Task 録った_観たは放送が終わるまで受けない()
    {
        await using var h = await RankingHarness.StartAsync();
        var token = await h.IssueAsync();
        var onAir = h.Time.Now.AddMinutes(-10);
        using var response = await h.SendAsync(token,
        [
            RankingHarness.Airing(1, onAir, kinds: ["reserved"]),
            RankingHarness.Airing(2, onAir, kinds: ["live"]),
            RankingHarness.Airing(3, onAir, kinds: ["reserved", "recorded"]),
            RankingHarness.Airing(4, onAir, kinds: ["timeshift"]),
            // 終わったあとなら受ける
            RankingHarness.Airing(5, onAir.AddHours(-1), kinds: ["live", "recorded", "timeshift"]),
        ]);
        var body = await BodyOf(response);
        Assert.AreEqual(2, body.GetProperty("accepted").GetInt32());
        Assert.AreEqual(3, body.GetProperty("rejected").GetInt32());
    }

    [TestMethod]
    public async Task 数の多い順に並べ_同じ数の中は放送の順に並べる()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        await h.VoteManyAsync(5, RankingHarness.Airing(1, start.AddHours(2)));
        var tokens = await h.VoteManyAsync(6, RankingHarness.Airing(2, start.AddHours(3)));
        await h.VoteManyAsync(5, RankingHarness.Airing(3, start.AddHours(1)));
        var entries = Entries(await h.RankingAsync(tokens[0]));
        Assert.AreEqual("1:2 2:3 3:1", string.Join(" ", entries.Select(e => $"{e.GetProperty("rank")}:{e.GetProperty("airings")[0].GetProperty("event_id")}")));

        var limited = Entries(await h.RankingAsync(tokens[0], "?limit=2"));
        Assert.HasCount(2, limited);
        using (var bad = await h.ViewAsync(tokens[0], "?limit=301")) Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        using (var zero = await h.ViewAsync(tokens[0], "?limit=0")) Assert.AreEqual(HttpStatusCode.BadRequest, zero.StatusCode);
    }

    [TestMethod]
    public async Task 番組名は票を入れたトークンの多いものを出し_書き換えると前の名前の票を外す()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        var tokens = await h.VoteManyAsync(3, RankingHarness.Airing(1, start, name: "本当の名前"));
        var others = await h.VoteManyAsync(2, RankingHarness.Airing(1, start, name: "書き換えた名前"));
        Assert.AreEqual("本当の名前", Entries(await h.RankingAsync(tokens[0]))[0].GetProperty("name").GetString());

        // 1 つのトークンが名前を変えて送り直すと、前の名前から 1 つ外して新しい名前に足す (2 対 3 で入れ替わる)
        using (var renamed = await h.SendAsync(tokens[0], [RankingHarness.Airing(1, start, name: "書き換えた名前")])) Assert.AreEqual(HttpStatusCode.OK, renamed.StatusCode);
        var entry = Entries(await h.RankingAsync(tokens[0]))[0];
        Assert.AreEqual("書き換えた名前", entry.GetProperty("name").GetString());
        Assert.AreEqual(5, entry.GetProperty("votes").GetInt32());

        // 時刻の書き換え (延長など) も同じ。多いほうの時刻を出す
        var later = start.AddMinutes(30);
        foreach (var token in tokens.Concat(others).Take(3))
        {
            using var response = await h.SendAsync(token, [RankingHarness.Airing(1, later, name: "書き換えた名前")]);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }
        var moved = Entries(await h.RankingAsync(tokens[0]))[0];
        Assert.AreEqual(later.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-dd'T'HH:mm:sszzz"), moved.GetProperty("airings")[0].GetProperty("start_at").GetString());
        Assert.AreEqual(5, h.Store.Count("labels"));
    }

    [TestMethod]
    public async Task 一覧には終わって_24_時間までを出し_終わって_8_日たったら数を決めて集計の表に移す()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddHours(1);
        var end = start.AddHours(1);
        var tokens = await h.VoteManyAsync(5, RankingHarness.Airing(1, start, duration: 3600, kinds: ["reserved"]));
        Assert.HasCount(1, Entries(await h.RankingAsync(tokens[0])));

        // 放送中も、終わって 24 時間までも出す
        h.Time.Now = start.AddMinutes(1);
        using (var sent = await h.SendAsync(tokens[0])) Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);
        Assert.HasCount(1, Entries(await h.RankingAsync(tokens[0])));
        h.Time.Now = end.AddHours(1);
        // 終わったあとに、録った・録画で観たを足す (3 家)。ほかに観ただけの家が 7
        foreach (var token in tokens.Take(3))
        {
            using var response = await h.SendAsync(token, [RankingHarness.Airing(1, start, duration: 3600, kinds: ["reserved", "recorded", "timeshift"])]);
            Assert.AreEqual(1, (await BodyOf(response)).GetProperty("accepted").GetInt32());
        }
        await h.VoteManyAsync(7, RankingHarness.Airing(1, start, duration: 3600, kinds: ["live"]));
        Assert.AreEqual(12, Entries(await h.RankingAsync(tokens[0]))[0].GetProperty("votes").GetInt32());
        h.Time.Now = end.AddHours(24).AddMinutes(1);
        Assert.IsEmpty(Entries(await h.RankingAsync(tokens[0])));

        // 8 日たつまでは票を受け、数は決めない
        h.Time.Now = end.AddDays(8).AddMinutes(-1);
        h.Tick();
        Assert.AreEqual(1, h.Store.Count("airings"));
        Assert.IsEmpty(h.ReadTallies());

        h.Time.Now = end.AddDays(8).AddMinutes(1);
        h.Tick();
        Assert.AreEqual(0, h.Store.Count("airings"));
        Assert.AreEqual(0, h.Store.Count("labels"));
        // 8 日を過ぎた放送の add はもう受けない
        using (var late = await h.SendAsync(tokens[4], [RankingHarness.Airing(1, start, duration: 3600, kinds: ["timeshift"])]))
            Assert.AreEqual(1, (await BodyOf(late)).GetProperty("rejected").GetInt32());

        var tallies = h.ReadTallies();
        Assert.HasCount(1, tallies);
        var tally = tallies[0];
        Assert.AreEqual("例の番組 #7", tally.GetProperty("name").GetString());
        // 一覧の数 12 → 10、録った家 3 → 0、ライブで観た家 7 → 5、タイムシフト 3 → 0
        Assert.AreEqual("10 0 5 0", $"{tally.GetProperty("homes")} {tally.GetProperty("recorded")} {tally.GetProperty("live")} {tally.GetProperty("timeshift")}");
        Assert.AreEqual(RankingBoard.Iso(start), tally.GetProperty("start_at").GetString());
        Assert.AreEqual(1, tally.GetProperty("airings")[0].GetProperty("event_id").GetInt32());
        // 集計の表には、トークンにつながるもの (印・トークンの数) を持たない
        Assert.IsFalse(tally.TryGetProperty("tokens", out _));

        // 日付で絞れる (日本時間の放送の始まり)
        var day = DateOnly.FromDateTime(start.ToOffset(TimeSpan.FromHours(9)).DateTime);
        Assert.HasCount(1, h.ReadTallies(day, day));
        Assert.IsEmpty(h.ReadTallies(day.AddDays(1)));

        // 印は、票を受けなくなった日の翌日の日付を過ぎたら消す。集計は 400 日で消す
        h.Time.Now = end.AddDays(10);
        h.Tick();
        Assert.AreEqual(0, h.Store.Count("marks"));
        Assert.AreEqual(1, h.Store.Count("tallies"));
        h.Time.Now = start + RankingStore.TallyLifetime + TimeSpan.FromMinutes(1);
        h.Tick();
        Assert.AreEqual(0, h.Store.Count("tallies"));
    }

    [TestMethod]
    public async Task 地上波の同時ネットは地域をまたいでまとめて集計し_4_つとも_5_未満の番組は持たない()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddHours(-3);
        // TBS 系の関東広域と、近畿広域の MBS (同じ時刻・同じ名前)。どちらも 3 家だが、まとめると 6
        await h.VoteManyAsync(3, RankingHarness.Airing(1, start, networkId: GroupingTests.Kanto, serviceId: GroupingTests.TbsKanto, serviceName: "TBS", name: "日曜劇場 例のドラマ 第3話", kinds: ["live"]));
        await h.VoteManyAsync(3, RankingHarness.Airing(2, start, networkId: GroupingTests.Kinki, serviceId: GroupingTests.MbsKinki, serviceName: "MBS", name: "日曜劇場 例のドラマ 第3話", duration: 150 * 60, kinds: ["live"]));
        // BS の 4 家だけの番組は 4 つとも 0 になるので持たない
        await h.VoteManyAsync(4, RankingHarness.Airing(3, start, kinds: ["live", "recorded", "timeshift"]));
        // 関東の放送が 8 日を過ぎても、まとめる相手 (長く延びた近畿の放送) がまだ票を受けている間は待つ
        h.Time.Now = start.AddDays(8).AddHours(1);
        h.Tick();
        Assert.IsEmpty(h.ReadTallies());
        Assert.AreEqual(2, h.Store.Count("airings"));
        h.Time.Now = start.AddDays(9);
        h.Tick();
        var tallies = h.ReadTallies();
        Assert.HasCount(1, tallies);
        Assert.AreEqual("TBS 系", tallies[0].GetProperty("affiliation").GetString());
        Assert.AreEqual(5, tallies[0].GetProperty("live").GetInt32());
        Assert.AreEqual(2, tallies[0].GetProperty("airings").GetArrayLength());
        Assert.AreEqual(0, h.Store.Count("airings"));
    }

    [TestMethod]
    public async Task 集計を読み出すコマンドは引数を確かめて_JSON_を標準出力に書く()
    {
        await using var h = await RankingHarness.StartAsync();
        var settings = h.Settings;
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            Assert.AreEqual(0, Tallies.Run(["tallies", "--from", "2026-11-01", "--to", "2026-11-30"], settings, output, error));
            using var json = JsonDocument.Parse(output.ToString());
            Assert.AreEqual(0, json.RootElement.GetProperty("tallies").GetArrayLength());
        }
        foreach (string[] args in new[] { new[] { "tallies", "--from" }, ["tallies", "--from", "2026/11/01"], ["tallies", "--since", "2026-11-01"] })
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.AreEqual(2, Tallies.Run(args, settings, output, error));
            Assert.Contains("使い方", error.ToString());
        }
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            Assert.AreEqual(2, Tallies.Run(["tallies", "--from", "2026-11-30", "--to", "2026-11-01"], settings, output, error));
            Assert.Contains("--from", error.ToString());
        }
        using (var output = new StringWriter())
        using (var error = new StringWriter())
            Assert.AreEqual(2, Tallies.Run(["tallies"], null, output, error));
    }

    [TestMethod]
    public async Task 順位は毎時_0_分に作り直す()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(30), RankingWorker.UntilNext(DateTimeOffset.Parse("2026-11-21T09:59:30Z")));
        Assert.AreEqual(TimeSpan.FromHours(1), RankingWorker.UntilNext(DateTimeOffset.Parse("2026-11-21T10:00:00Z")));
        Assert.AreEqual(TimeSpan.FromMinutes(45), RankingWorker.UntilNext(DateTimeOffset.Parse("2026-11-21T23:15:00Z")));
    }

    [TestMethod]
    public async Task 取り消したトークンでは見られず送れない()
    {
        await using var h = await RankingHarness.StartAsync();
        var token = await h.IssueAsync();
        using (var sent = await h.SendAsync(token)) Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);
        using (var revoked = await h.RevokeAsync(token)) Assert.AreEqual(HttpStatusCode.NoContent, revoked.StatusCode);
        using (var view = await h.ViewAsync(token)) Assert.AreEqual(HttpStatusCode.Unauthorized, view.StatusCode);
        using (var send = await h.SendAsync(token)) Assert.AreEqual(HttpStatusCode.Unauthorized, send.StatusCode);
        using (var twice = await h.RevokeAsync(token)) Assert.AreEqual(HttpStatusCode.Unauthorized, twice.StatusCode);
    }

    [TestMethod]
    public async Task 認証のあとに取り消されたトークンの票は書かない()
    {
        await using var h = await RankingHarness.StartAsync();
        var token = await h.IssueAsync();
        h.Store.DeleteToken(token);
        var vote = new AddVote(new AiringId(4, 211, 1), h.Time.Now.AddDays(1).ToUnixTimeSeconds(), 1800, "例の番組", "BS11イレブン", [7], Kinds.Reserved);
        Assert.IsFalse(h.Store.ApplyVotes(token, [vote], [], h.Time.Now));
        Assert.AreEqual(0, h.Store.Count("marks"));
        Assert.AreEqual(0, h.Store.Count("airings"));
    }

    [TestMethod]
    public async Task 送らないまま_30_日たったトークンは消す()
    {
        await using var h = await RankingHarness.StartAsync();
        var quiet = await h.IssueAsync();
        var active = await h.IssueAsync();
        h.Time.Now += TimeSpan.FromDays(20);
        using (var sent = await h.SendAsync(active)) Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);
        h.Time.Now += TimeSpan.FromDays(12);
        h.Store.Cleanup(h.Time.Now);
        Assert.IsNull(h.Store.FindToken(quiet));
        Assert.IsNotNull(h.Store.FindToken(active));
    }

    [TestMethod]
    public async Task 中身の通らない予約は数えずに_rejected_に数える()
    {
        await using var h = await RankingHarness.StartAsync();
        var token = await h.IssueAsync();
        var start = h.Time.Now.AddDays(1);
        JsonObject Bad(Action<JsonObject> change)
        {
            var airing = RankingHarness.Airing(1, start);
            change(airing);
            return airing;
        }
        JsonObject[] add =
        [
            RankingHarness.Airing(1, start),
            // ケーブルの自主放送・スカパー！プレミアムの network_id
            RankingHarness.Airing(2, start, networkId: 0xFFFE),
            RankingHarness.Airing(3, start, networkId: 1),
            // 終わって 8 日を過ぎた番組
            RankingHarness.Airing(4, h.Time.Now.AddDays(-8).AddMinutes(-30)),
            RankingHarness.Airing(5, h.Time.Now.AddDays(9).AddMinutes(1)),
            RankingHarness.Airing(6, start, duration: 24 * 60 * 60 + 1),
            RankingHarness.Airing(7, start, name: new string('あ', 121)),
            RankingHarness.Airing(8, start, name: "  "),
            RankingHarness.Airing(9, start, name: "改行\nを含む"),
            RankingHarness.Airing(10, start, serviceName: new string('あ', 41)),
            RankingHarness.Airing(11, start, genres: [16]),
            // 知っている種類が 1 つも無いもの・放送が終わる前の「観た」
            RankingHarness.Airing(12, start, kinds: ["other"]),
            RankingHarness.Airing(14, start, kinds: ["live"]),
            Bad(a => a["start_at"] = "2026-11-20T21:00:00"),
            Bad(a => a.Remove("genres")),
            // 地上波の範囲の端
            RankingHarness.Airing(13, start, networkId: 0x7880, serviceId: 1024, serviceName: "NHK総合1・東京"),
        ];
        using var response = await h.SendAsync(token, add, [RankingHarness.Id(1, networkId: 0xFFFE)]);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyOf(response);
        Assert.AreEqual(2, body.GetProperty("accepted").GetInt32());
        Assert.AreEqual(15, body.GetProperty("rejected").GetInt32());
        Assert.AreEqual(2, h.Store.Count("airings"));
    }

    [TestMethod]
    [DataRow("not json")]
    [DataRow("[]")]
    [DataRow("""{"v":1,"add":{}}""")]
    public async Task 全体の形が違う送信は_400(string body)
    {
        await using var h = await RankingHarness.StartAsync();
        var token = await h.IssueAsync();
        using var response = await h.SendRawAsync(token, body);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("invalid_request", await ErrorOf(response));
        // 断った送信では、最後に送った時刻を書き換えない
        using var view = await h.ViewAsync(token);
        Assert.AreEqual(HttpStatusCode.Forbidden, view.StatusCode);
    }

    [TestMethod]
    public async Task バージョンの違う送信と多すぎる送信は断る()
    {
        await using var h = await RankingHarness.StartAsync();
        var token = await h.IssueAsync();
        using (var version = await h.SendRawAsync(token, """{"v":2}"""))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, version.StatusCode);
            Assert.AreEqual("unsupported_version", await ErrorOf(version));
        }
        var start = h.Time.Now.AddDays(1);
        var add = Enumerable.Range(1, VoteRequest.MaxAdd + 1).Select(i => RankingHarness.Airing(i, start)).ToArray();
        using (var many = await h.SendAsync(token, add))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, many.StatusCode);
            Assert.AreEqual("too_many_items", await ErrorOf(many));
        }
        // 上限ちょうどは受ける
        using (var full = await h.SendAsync(token, add[..VoteRequest.MaxAdd]))
        {
            Assert.AreEqual(HttpStatusCode.OK, full.StatusCode);
            Assert.AreEqual(VoteRequest.MaxAdd, (await BodyOf(full)).GetProperty("accepted").GetInt32());
        }
    }

    [TestMethod]
    public async Task 発行は接続元ごとに_1_時間_5_回まで()
    {
        await using var h = await RankingHarness.StartAsync();
        for (var i = 0; i < 5; i++)
        {
            using var ok = await h.Server.PostAsync("/ranking/tokens", null, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.Created, ok.StatusCode);
        }
        using var limited = await h.Server.PostAsync("/ranking/tokens", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.AreEqual("時間をおいてやり直してください。", await limited.Content.ReadAsStringAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task 送信はトークンごとに_1_分_4_回まで()
    {
        await using var h = await RankingHarness.StartAsync();
        var token = await h.IssueAsync();
        var other = await h.IssueAsync();
        for (var i = 0; i < 4; i++)
        {
            using var ok = await h.SendAsync(token);
            Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        }
        using (var limited = await h.SendAsync(token)) Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        // 取り消しも同じ枠
        using (var revoke = await h.RevokeAsync(token)) Assert.AreEqual(HttpStatusCode.TooManyRequests, revoke.StatusCode);
        // ほかのトークンは別に数える
        using (var fine = await h.SendAsync(other)) Assert.AreEqual(HttpStatusCode.OK, fine.StatusCode);
    }

    [TestMethod]
    public async Task 再起動してもトークンと票は残る()
    {
        var path = Path.Combine(Path.GetTempPath(), $"denpa-hub-ranking-{Guid.NewGuid():N}", "ranking.db");
        var first = await RankingHarness.StartAsync(path);
        var tokens = await first.VoteManyAsync(5, RankingHarness.Airing(1, first.Time.Now.AddDays(1)));
        var now = first.Time.Now;
        // ファイルは消さずに、中継だけを閉じる (RankingHarness の DisposeAsync はファイルも消す)
        await first.Hub.DisposeAsync();

        await using var second = await RankingHarness.StartAsync(path);
        second.Time.Now = now;
        Assert.HasCount(1, Entries(await second.RankingAsync(tokens[0])));
    }

    [TestMethod]
    public async Task ログにトークンと番組を書かない()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        var tokens = await h.VoteManyAsync(5, RankingHarness.Airing(1, start, name: "ログに出ない番組"));
        await h.RankingAsync(tokens[0]);
        using (var revoked = await h.RevokeAsync(tokens[1])) Assert.AreEqual(HttpStatusCode.NoContent, revoked.StatusCode);
        var lines = string.Join('\n', h.Hub.Logs.Lines);
        Assert.Contains("ranking votes: add=1 remove=0 rejected=0", lines);
        foreach (var token in tokens) Assert.DoesNotContain(token, lines);
        Assert.DoesNotContain("ログに出ない番組", lines);
        Assert.DoesNotContain("198.51.100.", lines);
    }

    [TestMethod]
    public async Task RANKING_DATA_が無ければ_ranking_は_404()
    {
        await using var h = await Harness.StartAsync();
        using var response = await h.Server.PostAsync("/ranking/tokens", null, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    [DataRow(null, "RANKING_MARK_KEY")]
    [DataRow("short", "RANKING_MARK_KEY")]
    public async Task RANKING_DATA_があれば鍵が要る(string? key, string expected)
    {
        var env = new DenpaHub.Env(name => name switch
        {
            "RANKING_DATA" => "/data/ranking.db",
            "RANKING_MARK_KEY" => key,
            _ => null,
        });
        var error = Assert.Throws<SettingsException>(() => RankingSettings.Load(env));
        Assert.Contains(expected, error!.Message);
    }

    [TestMethod]
    public async Task RANKING_DATA_は絶対パス()
    {
        var env = new DenpaHub.Env(name => name switch
        {
            "RANKING_DATA" => "ranking.db",
            "RANKING_MARK_KEY" => RankingHarness.MarkKey,
            _ => null,
        });
        var error = Assert.Throws<SettingsException>(() => RankingSettings.Load(env));
        Assert.Contains("RANKING_DATA", error!.Message);
    }

    [TestMethod]
    [DataRow(null, "RANKING_POLICY が要ります")]
    [DataRow("policy.json", "RANKING_POLICY は /config/ranking-policy.json のような絶対パス")]
    public async Task RANKING_DATA_があれば方針のファイルが要る(string? policy, string expected)
    {
        var env = new DenpaHub.Env(name => name switch
        {
            "RANKING_DATA" => "/data/ranking.db",
            "RANKING_MARK_KEY" => RankingHarness.MarkKey,
            "RANKING_POLICY" => policy,
            _ => null,
        });
        var error = Assert.Throws<SettingsException>(() => RankingSettings.Load(env));
        Assert.Contains(expected, error!.Message);
    }

    [TestMethod]
    [DataRow("{ broken", "JSON として読めません")]
    [DataRow("[]", "オブジェクト")]
    [DataRow("""{"hiddenNames": []}""", "minHomes は 1〜100 の整数")]
    [DataRow("""{"minHomes": 0, "hiddenNames": []}""", "minHomes は 1〜100 の整数")]
    [DataRow("""{"minHomes": 101, "hiddenNames": []}""", "minHomes は 1〜100 の整数")]
    [DataRow("""{"minHomes": 2.5, "hiddenNames": []}""", "minHomes は 1〜100 の整数")]
    [DataRow("""{"minHomes": 2}""", "hiddenNames は文字列の配列")]
    [DataRow("""{"minHomes": 2, "hiddenNames": [1]}""", "hiddenNames は文字列の配列")]
    public async Task 方針の形が違えば読まない(string json, string expected)
    {
        var error = Assert.Throws<PolicyException>(() => RankingPolicy.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Contains(expected, error!.Message);
    }

    [TestMethod]
    public async Task 方針は知らない欄を無視し_名前は前後の空白を除いて比べる()
    {
        var policy = RankingPolicy.Parse("""{"minHomes": 3, "hiddenNames": [" 偽の名前 ", ""], "note": "x"}"""u8);
        Assert.AreEqual(3, policy.MinHomes);
        Assert.HasCount(1, policy.HiddenNames);
        Assert.IsTrue(policy.Hides("偽の名前"));
        Assert.IsTrue(policy.Hides("  偽の名前"));
        // 文字が違えば当てない (全角と半角・前置きや話数の違いも)
        Assert.IsFalse(policy.Hides("偽の名前 #2"));
        Assert.IsFalse(policy.Hides("偽ノ名前"));
    }

    [TestMethod]
    public async Task 起動のときに方針のファイルを読めなければ設定の誤り()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"denpa-hub-ranking-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "policy.json");
            var settings = new RankingSettings(Path.Combine(directory, "ranking.db"), Convert.FromBase64String(RankingHarness.MarkKey), path);
            var missing = Assert.Throws<SettingsException>(() => new RankingPolicyHolder(settings));
            Assert.Contains("RANKING_POLICY のファイルを読めません", missing!.Message);
            await File.WriteAllTextAsync(path, """{"minHomes": 0, "hiddenNames": []}""", TestContext.CancellationToken);
            var bad = Assert.Throws<SettingsException>(() => new RankingPolicyHolder(settings));
            Assert.Contains("RANKING_POLICY の中身が違います (minHomes", bad!.Message);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task 方針の_hiddenNames_の番組は出さず_読み直したら毎時_0_分を待たずに外す()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        await h.VoteManyAsync(3, RankingHarness.Airing(1, start, name: "偽の名前"));
        var tokens = await h.VoteManyAsync(2, RankingHarness.Airing(2, start.AddHours(1), name: "本当の番組"));
        var before = await h.RankingAsync(tokens[0]);
        Assert.AreEqual("1:偽の名前 2:本当の番組", string.Join(" ", Entries(before).Select(e => $"{e.GetProperty("rank")}:{e.GetProperty("name").GetString()}")));

        // 0 分のあとに入った票は、方針を読み直しても順位に出ない (読み直すのは方針だけ)
        await h.VoteManyAsync(5, RankingHarness.Airing(3, start, name: "あとから入った番組"));
        await h.SetPolicyAsync(RankingHarness.PolicyJson(hiddenNames: "\" 偽の名前\""));
        using var response = await h.ViewAsync(tokens[0]);
        var after = await BodyOf(response);
        Assert.AreEqual("1:本当の番組", string.Join(" ", Entries(after).Select(e => $"{e.GetProperty("rank")}:{e.GetProperty("name").GetString()}")));
        Assert.AreEqual(before.GetProperty("generated_at").GetString(), after.GetProperty("generated_at").GetString());
        Assert.Contains("ranking policy reloaded", string.Join('\n', h.Hub.Logs.Lines));

        // 毎時 0 分に作り直しても出さない
        var rebuilt = Entries(await h.RankingAsync(tokens[0]));
        Assert.AreEqual("あとから入った番組 本当の番組", string.Join(" ", rebuilt.Select(e => e.GetProperty("name").GetString())));
    }

    [TestMethod]
    public async Task minHomes_を上げたら読み直したときに外し_下げたら次の毎時_0_分に入れる()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        await h.VoteManyAsync(3, RankingHarness.Airing(1, start));
        var tokens = await h.VoteManyAsync(2, RankingHarness.Airing(2, start.AddHours(1)));
        Assert.HasCount(2, Entries(await h.RankingAsync(tokens[0])));

        await h.SetPolicyAsync(RankingHarness.PolicyJson(minHomes: 3));
        using (var raised = await h.ViewAsync(tokens[0]))
            Assert.AreEqual(3, Entries(await BodyOf(raised)).Single().GetProperty("votes").GetInt32());

        // 毎時 0 分に 3 で読んだあとに下げても、0 分に読んでいない番組 (読んだときの下限より少ない番組) はまだ出ない
        h.Time.Now = h.Time.Now.AddHours(1);
        h.Worker.Run(h.Time.Now);
        await h.SetPolicyAsync(RankingHarness.PolicyJson(minHomes: 2));
        using (var lowered = await h.ViewAsync(tokens[0])) Assert.HasCount(1, Entries(await BodyOf(lowered)));
        h.Time.Now = h.Time.Now.AddHours(1);
        h.Worker.Run(h.Time.Now);
        using (var next = await h.ViewAsync(tokens[0])) Assert.HasCount(2, Entries(await BodyOf(next)));
    }

    [TestMethod]
    public async Task 動いている間に方針の形が違っても前のものを使い続け_警告は_1_回()
    {
        await using var h = await RankingHarness.StartAsync();
        await h.SetPolicyAsync("""{"minHomes": 0, "hiddenNames": []}""");
        await h.SetPolicyAsync("{ broken");
        var holder = h.Hub.App.Services.GetRequiredService<RankingPolicyHolder>();
        Assert.AreEqual(2, holder.Current.MinHomes);
        var warnings = h.Hub.Logs.Lines.Count(l => l.Contains("ranking policy not reloaded"));
        Assert.AreEqual(1, warnings);

        // 直れば読み直し、また形が違えば警告をもう 1 回出す
        await h.SetPolicyAsync(RankingHarness.PolicyJson(minHomes: 4));
        Assert.AreEqual(4, holder.Current.MinHomes);
        await h.SetPolicyAsync("[]");
        Assert.AreEqual(2, h.Hub.Logs.Lines.Count(l => l.Contains("ranking policy not reloaded")));
        Assert.AreEqual(4, holder.Current.MinHomes);
    }

    [TestMethod]
    public async Task 使われ方の数のコマンドは件数だけをタブ区切りで書く()
    {
        await using var h = await RankingHarness.StartAsync();
        var start = h.Time.Now.AddDays(1);
        // 2 つのトークンが同じ放送に、1 つが別の放送に入れる。1 つは発行しただけで送らない
        var tokens = await h.VoteManyAsync(2, RankingHarness.Airing(1, start, name: "数に出ない番組"));
        await h.VoteManyAsync(1, RankingHarness.Airing(2, start));
        await h.IssueAsync();
        // 1 つは 8 日前に送ったきり
        h.Time.Now = h.Time.Now.AddDays(8);
        using (var sent = await h.SendAsync(tokens[0])) Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.AreEqual(0, Stats.Run(["stats"], h.Settings, null, h.Time.Now, output, error));
        Assert.AreEqual("""
            ranking_tokens	4
            ranking_tokens_sent_24h	1
            ranking_tokens_sent_7d	1
            ranking_tokens_never_sent	1
            ranking_airings	2
            ranking_min_homes	2
            ranking_airings_min_homes	1
            ranking_tallies	0

            """, output.ToString().ReplaceLineEndings("\n"));
        Assert.DoesNotContain("数に出ない番組", output.ToString());

        using (var usage = new StringWriter())
            Assert.AreEqual(2, Stats.Run(["stats", "--all"], h.Settings, null, h.Time.Now, output, usage));
        using (var none = new StringWriter())
        {
            Assert.AreEqual(2, Stats.Run(["stats"], null, null, h.Time.Now, output, none));
            Assert.Contains("RANKING_DATA も JIKKYO_DATA も", none.ToString());
        }
    }
}
