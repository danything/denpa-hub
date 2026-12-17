using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DenpaHub.Features.Niconico;
using Microsoft.AspNetCore.Http;

namespace DenpaHub.Tests;

/// <summary>
/// 実況の視聴の接続先の中継。上流は偽のニコニコ (Harness)。パスと応答の形はテストのための偽物で、設定から渡している
/// </summary>
[TestClass]
public sealed class LiveWatchTests
{
    public TestContext TestContext { get; set; } = null!;

    static async Task<HttpResponseMessage> WatchAsync(Harness h, string? token = "access-1", string channel = "jk1", string user = "12345")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, LiveFeature.WatchPath)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["channel"] = channel, ["user"] = user }),
        };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await h.Server.SendAsync(request);
    }

    static async Task<string?> ErrorOf(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetString();
    }

    [TestMethod]
    public async Task 局から番組を引いて視聴の接続先を返す()
    {
        await using var h = await Harness.StartAsync();
        using var response = await WatchAsync(h, channel: "jk211");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/json", response.Content.Headers.ContentType!.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.AreEqual(FakeProvider.WatchUrl, json.RootElement.GetProperty("url").GetString());
        // 対応表のチャンネルで番組を引き、その番組と利用者で接続先を引く
        Assert.AreSequenceEqual(new[] { "program ?ch=ch-211", "watch ?program=pg-ch-211&user=12345" }, h.Provider.LiveRequests, SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task 対応表に無い局は上流へ送らずに断る()
    {
        await using var h = await Harness.StartAsync();
        using var response = await WatchAsync(h, channel: "jk404");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("unknown_channel", await ErrorOf(response));
        Assert.IsEmpty(h.Provider.LiveRequests);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public async Task トークンが無ければ_401(string? token)
    {
        await using var h = await Harness.StartAsync();
        using var response = await WatchAsync(h, token: token);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual("invalid_token", await ErrorOf(response));
        Assert.IsEmpty(h.Provider.LiveRequests);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("12 345")]
    [DataRow("../admin")]
    public async Task 利用者の_ID_が読めなければ_400(string user)
    {
        await using var h = await Harness.StartAsync();
        using var response = await WatchAsync(h, user: user);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("invalid_request", await ErrorOf(response));
    }

    [TestMethod]
    public async Task 古いトークンは_invalid_token()
    {
        await using var h = await Harness.StartAsync();
        using var response = await WatchAsync(h, token: "expired");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual("invalid_token", await ErrorOf(response));
    }

    [TestMethod]
    public async Task スコープが足りなければ_insufficient_scope()
    {
        await using var h = await Harness.StartAsync();
        using var response = await WatchAsync(h, token: "noscope");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.AreEqual("insufficient_scope", await ErrorOf(response));
    }

    [TestMethod]
    public async Task 放送していなければ_not_on_air()
    {
        await using var h = await Harness.StartAsync();
        using var response = await WatchAsync(h, channel: "jk9");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual("not_on_air", await ErrorOf(response));
    }

    [TestMethod]
    [DataRow(true, 401, 401, "invalid_token")]
    [DataRow(true, 403, 403, "insufficient_scope")]
    [DataRow(true, 429, 429, "temporarily_unavailable")]
    [DataRow(true, 500, 502, "temporarily_unavailable")]
    [DataRow(true, 400, 502, "temporarily_unavailable")]
    [DataRow(false, 404, 404, "not_on_air")]
    [DataRow(false, 401, 401, "invalid_token")]
    [DataRow(false, 503, 502, "temporarily_unavailable")]
    public async Task 上流の失敗を契約の名前にする(bool program, int upstream, int status, string error)
    {
        await using var h = await Harness.StartAsync();
        Func<HttpContext, Task> fail = context =>
        {
            context.Response.StatusCode = upstream;
            return context.Response.WriteAsync("""{"meta":{"status":0}}""", TestContext.CancellationToken);
        };
        if (program) h.Provider.ProgramOverride = fail;
        else h.Provider.WatchOverride = fail;
        using var response = await WatchAsync(h);
        Assert.AreEqual(status, (int)response.StatusCode);
        Assert.AreEqual(error, await ErrorOf(response));
    }

    [TestMethod]
    public async Task 上流に届かなければ_502()
    {
        await using var h = await Harness.StartAsync();
        h.Provider.ProgramOverride = _ => throw new HttpRequestException("down");
        using var response = await WatchAsync(h);
        Assert.AreEqual(502, (int)response.StatusCode);
        Assert.AreEqual("temporarily_unavailable", await ErrorOf(response));
    }

    [TestMethod]
    public async Task 応答の形がずれても警告して読める所を読む()
    {
        await using var h = await Harness.StartAsync();
        // 番組の ID は決めた場所に無いが、同じ名前のプロパティはある
        h.Provider.ProgramOverride = context => context.Response.WriteAsync("""{"data":[{"program":"pg-moved"}]}""", TestContext.CancellationToken);
        // 接続先は決めた場所に無く、名前も違う。wss の URL を探して使う
        h.Provider.WatchOverride = context => context.Response.WriteAsync("{\"v2\":{\"links\":[\"https://example.test/\",\"" + FakeProvider.WatchUrl + "\"]}}", TestContext.CancellationToken);
        using var response = await WatchAsync(h);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.AreEqual(FakeProvider.WatchUrl, json.RootElement.GetProperty("url").GetString());
        Assert.Contains("watch ?program=pg-moved&user=12345", h.Provider.LiveRequests);
        Assert.AreEqual(2, h.Logs.Lines.Count(l => l.Contains("Warning") && l.Contains("version skew")));
    }

    [TestMethod]
    [DataRow("""{"endpoint":{"ws":"ws://insecure.test/"}}""")]
    [DataRow("""{"endpoint":{"ws":"https://not-a-socket.test/"}}""")]
    [DataRow("""{"endpoint":{}}""")]
    [DataRow("not json")]
    public async Task wss_の接続先が読めなければ_502(string body)
    {
        await using var h = await Harness.StartAsync();
        h.Provider.WatchOverride = context => context.Response.WriteAsync(body, TestContext.CancellationToken);
        using var response = await WatchAsync(h);
        Assert.AreEqual(502, (int)response.StatusCode);
        Assert.AreEqual("temporarily_unavailable", await ErrorOf(response));
    }

    [TestMethod]
    public async Task 番組の_ID_が読めなければ_502()
    {
        await using var h = await Harness.StartAsync();
        h.Provider.ProgramOverride = context => context.Response.WriteAsync("""{"result":{"program":"a/b"}}""", TestContext.CancellationToken);
        using var response = await WatchAsync(h);
        Assert.AreEqual(502, (int)response.StatusCode);
        Assert.AreEqual(0, h.Provider.LiveRequests.Count(r => r.StartsWith("watch")));
    }

    [TestMethod]
    public async Task ログに接続先やトークンや利用者を書かない()
    {
        await using var h = await Harness.StartAsync();
        using var ok = await WatchAsync(h, user: "98765");
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        h.Provider.ProgramOverride = context => context.Response.WriteAsync("""{"data":{"program":"pg-1"}}""", TestContext.CancellationToken);
        h.Provider.WatchOverride = context => context.Response.WriteAsync("""{"other":"wss://ws.provider.test/x?ticket=ticket-secret-2"}""", TestContext.CancellationToken);
        using var skewed = await WatchAsync(h, user: "98765");
        Assert.AreEqual(HttpStatusCode.OK, skewed.StatusCode);
        using var rejected = await WatchAsync(h, channel: "jk1\nforged log line", user: "98765");

        string[] secrets = ["access-1", "98765", "ticket-secret", "ws.provider.test", "ch-1", "pg-", "forged"];
        Assert.IsNotEmpty(h.Logs.Lines);
        foreach (var line in h.Logs.Lines)
            foreach (var secret in secrets)
                Assert.DoesNotContain(secret, line);
    }

    [TestMethod]
    public async Task 上流への全リクエストに_User_Agent_を付ける()
    {
        await using var h = await Harness.StartAsync();
        using var watch = await WatchAsync(h);
        using var refresh = await h.Server.PostAsync("/niconico/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = "refresh-1",
        }), TestContext.CancellationToken);
        Assert.HasCount(3, h.Provider.UserAgents);
        foreach (var agent in h.Provider.UserAgents)
        {
            Assert.StartsWith("denpa-hub/", agent);
            Assert.EndsWith("(+https://github.com/danything/denpa-hub)", agent);
        }
    }

    [TestMethod]
    public async Task User_Agent_は設定で替えられる()
    {
        await using var h = await Harness.StartAsync(new() { ["NICONICO_USER_AGENT"] = "denpa-hub-staging/1 (ops@example.jp)" });
        using var watch = await WatchAsync(h);
        Assert.IsNotEmpty(h.Provider.UserAgents);
        foreach (var agent in h.Provider.UserAgents)
            Assert.AreEqual("denpa-hub-staging/1 (ops@example.jp)", agent);
    }

    [TestMethod]
    public async Task 同じアドレスから続けて来ると_429()
    {
        await using var h = await Harness.StartAsync();
        HttpStatusCode last = 0;
        for (var i = 0; i < 61; i++)
        {
            using var response = await WatchAsync(h, channel: "jk404");
            last = response.StatusCode;
        }
        Assert.AreEqual(HttpStatusCode.TooManyRequests, last);
    }

    [TestMethod]
    public async Task 失効のエンドポイントは無い()
    {
        await using var h = await Harness.StartAsync();
        using var response = await h.Server.PostAsync("/niconico/revoke", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "x" }), TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
