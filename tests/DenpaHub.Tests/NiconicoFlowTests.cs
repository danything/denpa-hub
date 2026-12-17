using System.Net;
using System.Text.Json;
using DenpaHub;
using DenpaHub.Features.Niconico;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;

namespace DenpaHub.Tests;

[TestClass]
public sealed class FlowTests
{
    public TestContext TestContext { get; set; } = null!;

    static (string Name, string Value) Fragment(HttpResponseMessage response)
    {
        var location = response.Headers.Location!.OriginalString;
        var hash = location.IndexOf('#');
        var pair = location[(hash + 1)..].Split('=', 2);
        return (pair[0], pair[1]);
    }

    [TestMethod]
    public async Task 連携を通すと暗号化したトークンが戻り先のフラグメントに届く()
    {
        await using var h = await Harness.StartAsync();
        var (authorize, cookie) = await h.AuthorizeAsync();
        Assert.AreEqual(HttpStatusCode.Redirect, authorize.StatusCode);
        Assert.IsNotNull(cookie);

        var location = authorize.Headers.Location!;
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.AreEqual(FakeProvider.Origin + "/oauth/authorize", location.GetLeftPart(UriPartial.Path));
        Assert.AreEqual(Harness.RelayOrigin + "/niconico/callback", query["redirect_uri"].ToString());
        Assert.AreEqual("openid offline_access", query["scope"].ToString());
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());

        var callback = await h.ConsentAsync(location);
        var back = await h.CallbackAsync(callback, cookie);
        Assert.AreEqual(HttpStatusCode.SeeOther, back.StatusCode);
        Assert.StartsWith(Harness.Return + "#result=", back.Headers.Location!.OriginalString);
        Assert.IsTrue(back.Headers.CacheControl!.NoStore);
        Assert.AreEqual("no-referrer", back.Headers.GetValues("Referrer-Policy").Single());

        using var token = JsonDocument.Parse(h.Open(Fragment(back).Value));
        Assert.AreEqual("access-1", token.RootElement.GetProperty("access_token").GetString());
        Assert.AreEqual("refresh-1", token.RootElement.GetProperty("refresh_token").GetString());
    }

    [TestMethod]
    public async Task 結果は別の戻り先として開くと読めない()
    {
        await using var h = await Harness.StartAsync();
        var back = await h.LinkAsync();
        Assert.Throws<Exception>(() => h.Open(Fragment(back).Value, "http://192.168.1.21:3000" + ReturnTarget.Path));
    }

    [TestMethod]
    public async Task 利用者が断るとエラーの名前だけを戻り先へ返す()
    {
        await using var h = await Harness.StartAsync();
        var back = await h.LinkAsync(deny: true);
        Assert.AreEqual(HttpStatusCode.SeeOther, back.StatusCode);
        Assert.AreEqual(Harness.Return + "#error=access_denied", back.Headers.Location!.OriginalString);
        Assert.AreEqual(0, h.Provider.TokenRequests);
    }

    [TestMethod]
    public async Task トークンのエンドポイントが断るとそのエラーの名前を返す()
    {
        await using var h = await Harness.StartAsync();
        h.Provider.TokenOverride = async context =>
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsync("""{"error":"invalid_grant","error_description":"<script>"}""", TestContext.CancellationToken);
        };
        var back = await h.LinkAsync();
        Assert.AreEqual(Harness.Return + "#error=invalid_grant", back.Headers.Location!.OriginalString);
    }

    [TestMethod]
    public async Task access_token_の無い応答は渡さない()
    {
        await using var h = await Harness.StartAsync();
        h.Provider.TokenOverride = context => context.Response.WriteAsync("""{"token_type":"Bearer"}""", TestContext.CancellationToken);
        var back = await h.LinkAsync();
        Assert.AreEqual(Harness.Return + "#error=invalid_token_response", back.Headers.Location!.OriginalString);
    }

    [TestMethod]
    public async Task Cookie_が無いコールバックは断る()
    {
        await using var h = await Harness.StartAsync();
        var (authorize, _) = await h.AuthorizeAsync();
        var callback = await h.ConsentAsync(authorize.Headers.Location!);
        var back = await h.CallbackAsync(callback, cookie: null);
        Assert.AreEqual(HttpStatusCode.BadRequest, back.StatusCode);
        Assert.AreEqual(0, h.Provider.TokenRequests);
    }

    [TestMethod]
    public async Task 別のブラウザの_Cookie_では通らない()
    {
        await using var h = await Harness.StartAsync();
        var (first, _) = await h.AuthorizeAsync();
        var (_, otherCookie) = await h.AuthorizeAsync();
        var callback = await h.ConsentAsync(first.Headers.Location!);
        var back = await h.CallbackAsync(callback, otherCookie);
        Assert.AreEqual(HttpStatusCode.BadRequest, back.StatusCode);
    }

    [TestMethod]
    public async Task 書き換えた_state_は読めない()
    {
        await using var h = await Harness.StartAsync();
        var (authorize, cookie) = await h.AuthorizeAsync();
        var callback = await h.ConsentAsync(authorize.Headers.Location!);
        var query = QueryHelpers.ParseQuery(callback.Query);
        var state = query["state"].ToString();
        var tampered = state[..10] + (state[10] == 'A' ? 'B' : 'A') + state[11..];
        var url = new Uri($"{Harness.RelayOrigin}/niconico/callback?code={query["code"]}&state={tampered}");
        var back = await h.CallbackAsync(url, cookie);
        Assert.AreEqual(HttpStatusCode.BadRequest, back.StatusCode);
    }

    [TestMethod]
    public async Task 期限を過ぎた_state_は断る()
    {
        await using var h = await Harness.StartAsync();
        var (authorize, cookie) = await h.AuthorizeAsync();
        var callback = await h.ConsentAsync(authorize.Headers.Location!);
        h.Time.Now += NiconicoFeature.StateLifetime + TimeSpan.FromSeconds(1);
        var back = await h.CallbackAsync(callback, cookie);
        Assert.AreEqual(HttpStatusCode.BadRequest, back.StatusCode);
        Assert.AreEqual(0, h.Provider.TokenRequests);
    }

    [TestMethod]
    public async Task 戻り先が外のアドレスなら認可の画面へ送らない()
    {
        await using var h = await Harness.StartAsync();
        var (response, cookie) = await h.AuthorizeAsync("https://evil.example" + ReturnTarget.Path);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsNull(cookie);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("not-base64!")]
    [DataRow("BAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task 公開鍵として読めない_key_は断る(string key)
    {
        await using var h = await Harness.StartAsync();
        var (response, _) = await h.AuthorizeAsync(key: key);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ログにシークレットやコードやトークンやstateを書かない()
    {
        await using var h = await Harness.StartAsync();
        var (authorize, cookie) = await h.AuthorizeAsync();
        var callback = await h.ConsentAsync(authorize.Headers.Location!);
        var back = await h.CallbackAsync(callback, cookie);
        Assert.AreEqual(HttpStatusCode.SeeOther, back.StatusCode);
        using var refresh = await h.Server.PostAsync("/niconico/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = "refresh-1",
        }), TestContext.CancellationToken);

        var query = QueryHelpers.ParseQuery(callback.Query);
        string[] secrets =
        [
            FakeProvider.ClientSecret, query["code"].ToString(), query["state"].ToString()[..40],
            cookie!.Split('=')[1], "access-1", "refresh-1", "access-2", "192.168.1.20",
        ];
        Assert.IsNotEmpty(h.Logs.Lines);
        foreach (var line in h.Logs.Lines)
            foreach (var secret in secrets)
                Assert.DoesNotContain(secret, line);
    }
}

[TestClass]
public sealed class TokenTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task 更新はシークレットを付けて送り応答をそのまま返す()
    {
        await using var h = await Harness.StartAsync();
        using var response = await h.Server.PostAsync("/niconico/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = "refresh-1",
        }), TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.AreEqual("access-2", json.RootElement.GetProperty("access_token").GetString());
    }

    [TestMethod]
    public async Task 古い_refresh_token_はニコニコのエラーをそのまま返す()
    {
        await using var h = await Harness.StartAsync();
        using var response = await h.Server.PostAsync("/niconico/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = "stale",
        }), TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_grant", await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow("authorization_code")]
    [DataRow("client_credentials")]
    [DataRow("password")]
    public async Task 更新以外の種類は受けない(string grant)
    {
        await using var h = await Harness.StartAsync();
        using var response = await h.Server.PostAsync("/niconico/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = grant,
            ["code"] = "x",
        }), TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("unsupported_grant_type", await response.Content.ReadAsStringAsync(TestContext.CancellationToken));
        Assert.AreEqual(0, h.Provider.TokenRequests);
    }

    [TestMethod]
    public async Task client_secret_post_ではフォームにシークレットを入れる()
    {
        await using var h = await Harness.StartAsync(new() { ["NICONICO_TOKEN_AUTH"] = "client_secret_post" });
        string? seen = null;
        h.Provider.TokenOverride = async context =>
        {
            var form = await context.Request.ReadFormAsync(TestContext.CancellationToken);
            seen = $"{form["client_id"]}:{form["client_secret"]}:{context.Request.Headers.Authorization}";
            await context.Response.WriteAsync("""{"access_token":"a"}""", TestContext.CancellationToken);
        };
        using var response = await h.Server.PostAsync("/niconico/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = "r",
        }), TestContext.CancellationToken);
        Assert.AreEqual($"{FakeProvider.ClientId}:{FakeProvider.ClientSecret}:", seen);
    }

    [TestMethod]
    public async Task ニコニコに届かなければ_502()
    {
        await using var h = await Harness.StartAsync();
        h.Provider.TokenOverride = _ => throw new HttpRequestException("down");
        using var response = await h.Server.PostAsync("/niconico/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = "refresh-1",
        }), TestContext.CancellationToken);
        Assert.AreEqual(502, (int)response.StatusCode);
    }

    [TestMethod]
    public async Task 同じアドレスから続けて来ると_429()
    {
        await using var h = await Harness.StartAsync();
        HttpStatusCode last = 0;
        for (var i = 0; i < 31; i++)
        {
            using var response = await h.Server.GetAsync("/niconico/authorize", TestContext.CancellationToken);
            last = response.StatusCode;
        }
        Assert.AreEqual(HttpStatusCode.TooManyRequests, last);
    }

    [TestMethod]
    public async Task Cloudflare_と_Gateway_の後ろでは利用者のアドレスごとに数える()
    {
        // Cloudflare の範囲とクラスタの Pod の網を信じる (deploy/deployment.yaml と同じ形)
        await using var h = await Harness.StartAsync(new() { ["TRUSTED_PROXIES"] = "173.245.48.0/20,10.42.0.0/16" });
        var server = h.App.GetTestServer();
        Task<HttpContext> Send(string forwardedFor) => server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Path = "/niconico/authorize";
            context.Connection.RemoteIpAddress = IPAddress.Parse("10.42.0.148");
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }, TestContext.CancellationToken);

        // 同じ Cloudflare の端を通る 2 人。1 人目が上限に当たっても、2 人目は通る
        var last = 0;
        for (var i = 0; i < 31; i++) last = (await Send("203.0.113.5, 173.245.48.1")).Response.StatusCode;
        Assert.AreEqual(429, last);
        Assert.AreEqual(400, (await Send("203.0.113.6, 173.245.48.1")).Response.StatusCode);
        // 範囲外のアドレスより左は偽れるので読まない (上限に当たった 203.0.113.5 を名乗っても、数えるのは 198.51.100.7)
        Assert.AreEqual(400, (await Send("203.0.113.5, 198.51.100.7")).Response.StatusCode);
    }
}
