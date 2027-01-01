using DenpaHub.Features.Admin;
using DenpaHub.Features.Jikkyo;
using DenpaHub.Features.Niconico;
using DenpaHub.Features.Ranking;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace DenpaHub;

/// <summary>
/// サーバの組み立て。機能をまたぐもの (ログの出力レベル・応答のヘッダ・エラーの JSON・プロキシ・レート制限の断り方・/healthz) だけをここに置き、
/// 各機能は Features/&lt;名前&gt;/ の Add と Map で足す
/// </summary>
public static class Hub
{
    public static WebApplication Build(
        WebApplicationBuilder builder,
        HubSettings hub,
        NiconicoSettings niconico,
        HttpMessageHandler? upstream = null,
        TimeProvider? time = null,
        RankingSettings? ranking = null,
        JikkyoSettings? jikkyo = null,
        JikkyoUpstream? jikkyoUpstream = null,
        AdminSettings? admin = null)
    {
        // ASP.NET Core と HttpClient のログは URL (OAuth のコードや state を含む) を書くので、警告より下は出さない
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);

        builder.Services.AddSingleton(hub);
        builder.Services.AddSingleton(time ?? TimeProvider.System);
        // 各機能は名前つきの方針を足すか、自分で数えて RejectAsync で断る。ここは断ったときの返事だけを決める
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (context, ct) => new ValueTask(RejectAsync(context.HttpContext, ct));
        });
        if (hub.TrustedProxies.Count > 0)
        {
            builder.Services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
                // 手前が何段でも (Cloudflare → Gateway など)、右から信じる範囲のアドレスを外していき、最初の範囲外を利用者とする
                o.ForwardLimit = null;
                o.KnownProxies.Clear();
                o.KnownIPNetworks.Clear();
                foreach (var network in hub.TrustedProxies) o.KnownIPNetworks.Add(network);
            });
        }

        AdminFeature.Add(builder, admin, hub.PublicOrigin);
        NiconicoFeature.Add(builder.Services, niconico, upstream);
        RankingFeature.Add(builder.Services, ranking);
        JikkyoFeature.Add(builder.Services, jikkyo, jikkyoUpstream);

        var app = builder.Build();
        if (hub.TrustedProxies.Count > 0) app.UseForwardedHeaders();
        // 管理画面のほかは、返すのが JSON・短い文・リダイレクトだけなので、どれにも同じ制限のヘッダを付ける
        app.Use((context, next) =>
        {
            if (admin is not null && context.Request.Path.StartsWithSegments(AdminFeature.Root))
            {
                AdminFeature.WriteHeaders(context);
                return next(context);
            }
            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers["Referrer-Policy"] = "no-referrer";
            headers.XContentTypeOptions = "nosniff";
            headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            return next(context);
        });
        app.UseRateLimiter();
        AdminFeature.Use(app, hub.PublicOrigin);

        app.MapGet("/healthz", (RequestDelegate)(context => context.Response.WriteAsync("ok")));
        NiconicoFeature.Map(app);
        RankingFeature.Map(app);
        JikkyoFeature.Map(app);
        AdminFeature.Map(app);
        return app;
    }

    /// <summary>レート制限で断ったときの返事。名前つきの方針で断ったときも、機能が自分で数えて断ったときも同じにする</summary>
    public static Task RejectAsync(HttpContext http, CancellationToken ct)
    {
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("DenpaHub")
            // パスそのもの (実況の局を含む) ではなく、ルートの形を書く
            .LogWarning("rate limited: {Route}", (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unknown");
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.ContentType = "text/plain; charset=utf-8";
        return http.Response.WriteAsync("時間をおいてやり直してください。", ct);
    }

    /// <summary>JSON で返すエラー (<c>{"error":"&lt;名前&gt;"}</c>)。名前は各機能の文書の契約にある固定の値だけで、外から来た値は入れない</summary>
    public static Task ErrorAsync(HttpContext context, int status, string error)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync($$"""{"error":"{{error}}"}""");
    }

    /// <summary>レート制限を分ける単位。TRUSTED_PROXIES があれば X-Forwarded-For から取った利用者のアドレス</summary>
    public static string ClientKey(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
