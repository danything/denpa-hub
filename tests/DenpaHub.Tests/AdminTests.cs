using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DenpaHub.Features.Admin;
using DenpaHub.Features.Jikkyo;
using DenpaHub.Features.Ranking;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DenpaHub.Tests;

/// <summary>管理画面 (docs/admin.md) を、偽の IdP を相手に HTTP で通す</summary>
[TestClass]
public sealed partial class AdminTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    /// <summary>運営者のブラウザ。Cookie を持ち、転送は自分で追う (hub は TestServer、偽の IdP は loopback)</summary>
    sealed class Browser(Harness hub) : IDisposable
    {
        readonly HttpClient web = new(new HttpClientHandler { AllowAutoRedirect = false });
        readonly CookieContainer cookies = new();
        static readonly Uri Origin = new(Harness.RelayOrigin);

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, CancellationToken ct, HttpContent? content = null, string? origin = Harness.RelayOrigin, params (string Name, string Value)[] headers)
        {
            var uri = new Uri(Origin, url);
            using var request = new HttpRequestMessage(method, uri) { Content = content };
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            if (uri.Host != Origin.Host) return await web.SendAsync(request, ct);
            if (cookies.GetCookieHeader(uri) is { Length: > 0 } cookie) request.Headers.Add("Cookie", cookie);
            if (method != HttpMethod.Get && origin is not null) request.Headers.Add("Origin", origin);
            var response = await hub.Server.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var c in set) cookies.SetCookies(uri, c);
            return response;
        }

        /// <summary>転送を追って、最後の応答を返す</summary>
        public async Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
        {
            var response = await SendAsync(HttpMethod.Get, url, ct);
            for (var i = 0; i < 10 && response.StatusCode == HttpStatusCode.Found; i++) response = await SendAsync(HttpMethod.Get, response.Headers.Location!.ToString(), ct);
            return response;
        }

        public async Task<string> PageAsync(string url, CancellationToken ct)
        {
            using var response = await GetAsync(url, ct);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, url);
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(ct));
        }

        public Task<HttpResponseMessage> PostAsync(string url, CancellationToken ct, params (string Name, string Value)[] form) =>
            SendAsync(HttpMethod.Post, url, ct, new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Name, f.Value))));

        public void Dispose() => web.Dispose();
    }

    [TestMethod]
    public async Task ログインしていなければ画面を開けず_hub_の_API_は変わらない()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await JikkyoHarness.StartAsync(idp.Issuer);
        using var browser = new Browser(h.Hub);
        foreach (var path in new[] { "/admin", "/admin/comments", "/admin/bans" })
        {
            using var response = await browser.SendAsync(HttpMethod.Get, path, Ct);
            Assert.AreEqual(HttpStatusCode.Found, response.StatusCode, path);
            Assert.StartsWith($"{idp.Issuer}/authorize?", response.Headers.Location!.ToString());
            Assert.Contains(Uri.EscapeDataString(Harness.RelayOrigin + "/admin/login/callback"), response.Headers.Location!.ToString());
            Assert.IsTrue(response.Headers.CacheControl!.NoStore);
        }
        using (var post = await browser.PostAsync("/admin/bans", Ct, ("kind", "Word"), ("value", "x"))) Assert.AreEqual(HttpStatusCode.Unauthorized, post.StatusCode);
        Assert.IsFalse(h.Moderation.IsNg("x"));
        foreach (var path in new[] { "/admin/logged-out", "/admin/app.css", "/admin/icon.svg" })
        {
            using var response = await browser.SendAsync(HttpMethod.Get, path, Ct);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
        }

        using var health = await h.Server.GetAsync("/healthz", Ct);
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        Assert.AreEqual("default-src 'none'; frame-ancestors 'none'", health.Headers.GetValues("Content-Security-Policy").Single());
        // Origin も Cookie も付けない denpa のサーバからの書き込み
        using var comment = await h.PostAsync(await h.IssueAsync(), "ふつうの書き込み");
        Assert.AreEqual(HttpStatusCode.OK, comment.StatusCode);
    }

    [TestMethod]
    public async Task ロールが無い人と_署名の無い_ID_トークンは入れない()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await JikkyoHarness.StartAsync(idp.Issuer);
        using var browser = new Browser(h.Hub);
        idp.Roles = ["user"];
        using (var refused = await browser.GetAsync("/admin", Ct)) Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
        idp.Roles = ["admin"];
        idp.Unsigned = true;
        using (var unsigned = await browser.GetAsync("/admin", Ct)) Assert.AreEqual(HttpStatusCode.Forbidden, unsigned.StatusCode);
        idp.Unsigned = false;
        Assert.Contains("概要", await browser.PageAsync("/admin", Ct));
        // ログアウトすると、また IdP へ送る
        using (var logout = await browser.PostAsync("/admin/logout", Ct)) Assert.AreEqual("/admin/logged-out", logout.Headers.Location!.ToString());
        using var after = await browser.SendAsync(HttpMethod.Get, "/admin", Ct);
        Assert.AreEqual(HttpStatusCode.Found, after.StatusCode);
    }

    [TestMethod]
    public async Task 一日で切れ_使い続けても延びない()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await JikkyoHarness.StartAsync(idp.Issuer);
        using var browser = new Browser(h.Hub);
        await browser.PageAsync("/admin", Ct);
        h.Hub.Time.Now += TimeSpan.FromHours(20);
        using (var used = await browser.SendAsync(HttpMethod.Get, "/admin", Ct)) Assert.AreEqual(HttpStatusCode.OK, used.StatusCode);
        h.Hub.Time.Now += TimeSpan.FromHours(5);
        using var expired = await browser.SendAsync(HttpMethod.Get, "/admin", Ct);
        Assert.AreEqual(HttpStatusCode.Found, expired.StatusCode);
    }

    [TestMethod]
    public async Task ほかのサイトから送られた操作は断る()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await JikkyoHarness.StartAsync(idp.Issuer);
        using var browser = new Browser(h.Hub);
        var page = await browser.GetAsync("/admin", Ct);
        // no-referrer だと、ブラウザは自分の画面からのフォームにも Origin: null を付ける
        Assert.AreEqual("same-origin", page.Headers.GetValues("Referrer-Policy").Single());
        foreach (var origin in new[] { "https://evil.test", "null", null })
        {
            using var form = new FormUrlEncodedContent([KeyValuePair.Create("kind", "Word"), KeyValuePair.Create("value", "x")]);
            using var response = await browser.SendAsync(HttpMethod.Post, "/admin/bans", Ct, form, origin);
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, origin);
        }
        Assert.IsFalse(h.Moderation.IsNg("x"));
    }

    [TestMethod]
    public async Task 消したコメントは配らず_過去ログにも出さない()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await JikkyoHarness.StartAsync(idp.Issuer);
        using var browser = new Browser(h.Hub);
        var token = await h.IssueAsync();
        using var open = await h.SubscribeAsync(token);
        await open.NextAsync();
        using var post = await h.PostAsync(token, "<b>消されるコメント</b>");
        var id = JsonDocument.Parse(await post.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetString();
        using (var raw = await browser.GetAsync("/admin/comments", Ct)) Assert.DoesNotContain("<b>消される", await raw.Content.ReadAsStringAsync(Ct));
        Assert.Contains("<b>消されるコメント</b>", await browser.PageAsync("/admin/comments", Ct));

        using var removed = await browser.PostAsync($"/admin/comments/{id}/remove", Ct, ("back", "/admin/comments?channel=jk1"));
        Assert.AreEqual("/admin/comments?channel=jk1", removed.Headers.Location!.ToString());
        var stored = h.Hub.App.Services.GetRequiredService<JikkyoStore>().Comments("jk1", 0, long.MaxValue).Single();
        Assert.IsTrue(stored.Removed);
        Assert.AreEqual("", stored.Text);
        Assert.Contains("削除済み", await browser.PageAsync("/admin/comments", Ct));
        var now = h.Hub.Time.Now;
        using var response = await h.GetAsync(token, $"/jikkyo/channels/jk1/kakolog?from={now.AddMinutes(-5).ToUnixTimeMilliseconds()}&to={now.ToUnixTimeMilliseconds() + 1}");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.AreEqual(0, json.RootElement.GetProperty("comments").GetArrayLength());
        // 開いたままの局の控えからも消えている
        using var live = await h.SubscribeAsync(await h.IssueAsync());
        await live.NextAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await live.CommentsAsync(TimeSpan.FromMilliseconds(500)));
        // 記録に本文も id も書かない
        var logs = string.Join('\n', h.Hub.Logs.Lines);
        Assert.Contains("admin: comment removed", logs);
        Assert.DoesNotContain("消されるコメント", logs);
        Assert.DoesNotContain(id!, logs);
    }

    [TestMethod]
    public async Task 止めた利用者と家は書けず_外すと書ける()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await JikkyoHarness.StartAsync(idp.Issuer);
        using var browser = new Browser(h.Hub);
        await browser.PageAsync("/admin", Ct);
        var token = await h.IssueAsync();
        using (await h.PostAsync(token, "1 件め")) { }
        var stored = h.Hub.App.Services.GetRequiredService<JikkyoStore>().Comments("jk1", 0, long.MaxValue).Single();
        foreach (var (kind, value) in new[] { ("Author", stored.Author), ("Home", stored.Home) })
        {
            using (var add = await browser.PostAsync("/admin/bans", Ct, ("kind", kind), ("value", value), ("back", "https://evil.test/"))) Assert.AreEqual("/admin", add.Headers.Location!.ToString());
            Assert.Contains(value, await browser.PageAsync("/admin/bans", Ct));
            Assert.Contains("停止中", await browser.PageAsync("/admin/comments", Ct));
            h.Hub.Time.Now += TimeSpan.FromSeconds(10);
            using (var blocked = await h.PostAsync(token, "止まる")) Assert.AreEqual(HttpStatusCode.Forbidden, blocked.StatusCode);
            using (await browser.PostAsync("/admin/bans/remove", Ct, ("kind", kind), ("value", value))) { }
            h.Hub.Time.Now += TimeSpan.FromSeconds(10);
            using var ok = await h.PostAsync(token, "また書ける");
            Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        }
        foreach (var (kind, value) in new[] { ("Word", "　"), ("Author", "short"), ("Home", stored.Author), ("9", "x") })
        {
            using var bad = await browser.PostAsync("/admin/bans", Ct, ("kind", kind), ("value", value));
            Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode, $"{kind} {value}");
        }
    }

    [TestMethod]
    public async Task コメントは新しい順に_100_件ずつ_条件で絞って出す()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await JikkyoHarness.StartAsync(idp.Issuer);
        var store = h.Hub.App.Services.GetRequiredService<JikkyoStore>();
        // 昨日 (UTC の日付) の 21:00:00 (日本時間) から 1 秒ごと。最後の 2 件は同じ時刻。古い日付にすると、起動したときの掃除が消す
        var day = h.Hub.Time.Now.UtcDateTime.Date.AddDays(-1);
        var start = new DateTimeOffset(day.AddHours(12), TimeSpan.Zero).ToUnixTimeMilliseconds();
        for (var i = 0; i < 150; i++)
            store.AddComment(new StoredComment($"id-{i:000}", i % 2 == 0 ? "jk1" : "jk9", start + Math.Min(i, 148) * 1000, $"本文{i:000}", null, new string(i < 75 ? 'a' : 'b', 16), new string('c', 32), false));
        store.MarkRelayed("id-003");
        using var browser = new Browser(h.Hub);
        var first = await browser.PageAsync("/admin/comments", Ct);
        Assert.HasCount(100, Body().Matches(first));
        Assert.AreEqual("149", Body().Match(first).Groups[1].Value);
        var next = Next().Match(first).Groups[1].Value;
        var second = Body().Matches(await browser.PageAsync(next, Ct));
        Assert.AreEqual(string.Join(' ', Enumerable.Range(0, 50).Reverse().Select(i => $"{i:000}")), string.Join(' ', second.Select(m => m.Groups[1].Value)));

        async Task<string> Found(string query) => string.Join(' ', Body().Matches(await browser.PageAsync("/admin/comments?" + query, Ct)).Select(m => m.Groups[1].Value));
        Assert.AreEqual("003", await Found("text=" + Uri.EscapeDataString("本文003")));
        Assert.AreEqual("", await Found("text=%25"));
        Assert.AreEqual("074 073", await Found($"home=aaaaaaaaaaaaaaaa&from={day:yyyy-MM-dd}T21:01:13"));
        Assert.AreEqual("001", await Found($"channel=jk9&to={day:yyyy-MM-dd}T21:00:03"));
        // 表せない日時は無いものとして扱う
        Assert.AreEqual("003", await Found("from=0001-01-01T00:00&text=" + Uri.EscapeDataString("本文003")));
        var relayed = await browser.PageAsync("/admin/comments?text=" + Uri.EscapeDataString("本文003"), Ct);
        Assert.Contains("NX-Jikkyo にも書いた", relayed);
        Assert.Contains($"{day:yyyy}/{day:MM}/{day:dd} 21:00:03", relayed);
    }

    [TestMethod]
    public async Task ランキングから番組を外し_戻す()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await RankingHarness.StartAsync(issuer: idp.Issuer);
        using var browser = new Browser(h.Hub);
        var tokens = await h.VoteManyAsync(2, RankingHarness.Airing(1, h.Time.Now.AddDays(1), name: "外す番組"));
        await h.RankingAsync(tokens[0]);
        Assert.Contains("1 位 外す番組", await browser.PageAsync("/admin/ranking", Ct));
        using (await browser.PostAsync("/admin/bans", Ct, ("kind", "Program"), ("value", "外す番組"), ("back", "/admin/ranking"))) { }
        var board = h.Hub.App.Services.GetRequiredService<RankingBoard>();
        Assert.IsEmpty(board.Entries);
        Assert.Contains("外している番組", await browser.PageAsync("/admin/ranking", Ct));
        using (await browser.PostAsync("/admin/bans/remove", Ct, ("kind", "Program"), ("value", "外す番組"), ("back", "/admin/ranking"))) { }
        Assert.HasCount(1, board.Entries);
        // 実況を入れていない hub では、実況の画面は無い
        using var comments = await browser.GetAsync("/admin/comments", Ct);
        Assert.AreEqual(HttpStatusCode.NotFound, comments.StatusCode);
    }

    [TestMethod]
    public async Task ログインが切れているか_htmx_が古いときは_ブラウザで開き直させる()
    {
        await using var idp = await FakeIdp.StartAsync(Ct);
        await using var h = await JikkyoHarness.StartAsync(idp.Issuer);
        using var browser = new Browser(h.Hub);
        async Task<string?> ReopenAsync(string version)
        {
            using var response = await browser.SendAsync(HttpMethod.Get, "/admin/comments?channel=jk1", Ct, headers: [("HX-Request", "true"), ("HX-Version", version)]);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return response.Headers.TryGetValues("HX-Redirect", out var to) ? to.Single() : null;
        }
        var current = Assets.Url("htmx.js") ?? "";
        Assert.AreEqual(Harness.RelayOrigin + "/admin/comments?channel=jk1", await ReopenAsync(current));
        await browser.PageAsync("/admin", Ct);
        Assert.IsNull(await ReopenAsync(current));
        Assert.AreEqual(Harness.RelayOrigin + "/admin/comments?channel=jk1", await ReopenAsync("old"));
    }

    [TestMethod]
    public async Task ADMIN_DATA_が無ければ管理画面は無く_何も止めない()
    {
        await using var h = await Harness.StartAsync();
        using var response = await h.Server.GetAsync("/admin", Ct);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsFalse(h.App.Services.GetRequiredService<Moderation>().IsNg("何か"));
    }

    [TestMethod]
    public async Task 止める一覧は開き直しても残り_番組名は文字がそのまま同じものだけに当てる()
    {
        var path = Path.Combine(Path.GetTempPath(), $"denpa-hub-admin-{Guid.NewGuid():N}", "moderation.db");
        using (var first = new Moderation(path, TimeProvider.System))
        {
            Assert.IsTrue(first.Add(BanKind.Program, " 偽の名前 "));
            Assert.IsTrue(first.Add(BanKind.Word, "ネタバレ"));
            Assert.IsFalse(first.Add(BanKind.Word, new string('あ', Moderation.MaxLength + 1)));
        }
        using var second = new Moderation(path, TimeProvider.System);
        Assert.IsTrue(second.Hides("  偽の名前"));
        // 文字が違えば当てない (全角と半角・前置きや話数の違いも)
        Assert.IsFalse(second.Hides("偽の名前 #2"));
        Assert.IsFalse(second.Hides("偽ノ名前"));
        Assert.IsTrue(second.IsNg("これはねたばれです"));
    }

    [TestMethod]
    [DataRow("ADMIN_DATA", "admin")]
    [DataRow("OIDC_ISSUER", null)]
    [DataRow("OIDC_CLIENT_ID", null)]
    [DataRow("OIDC_CLIENT_SECRET", null)]
    public async Task 設定が足りなければ起動しない(string name, string? value)
    {
        var env = Harness.AdminEnv(Path.GetTempPath());
        env[name] = value;
        var error = Assert.Throws<SettingsException>(() => AdminSettings.Load(new Env(n => env.GetValueOrDefault(n))));
        Assert.Contains(name, error!.Message);
    }

    [GeneratedRegex(@"<p class=""text"">本文(\d+)</p>")]
    private static partial Regex Body();

    [GeneratedRegex(@"<a class=""button"" href=""([^""]+)""")]
    private static partial Regex Next();
}
