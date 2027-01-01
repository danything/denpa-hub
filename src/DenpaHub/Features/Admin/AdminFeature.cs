using System.Text.Encodings.Web;
using System.Text.Unicode;
using DenpaHub.Features.Admin.Slices;
using DenpaHub.Features.Admin.Slices.Pages;
using DenpaHub.Features.Jikkyo;
using DenpaHub.Features.Ranking;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;

namespace DenpaHub.Features.Admin;

/// <summary>
/// 運営者のための管理画面 (docs/admin.md)。独自コメントを消す・書き込みを止める・ランキングから番組を外す・使われ方の数を見る。
/// **ここで足すミドルウェアは /admin の下だけに効かせる。** hub の API は denpa のサーバが Origin も Cookie も付けずに呼ぶため
/// </summary>
public static class AdminFeature
{
    public const string Root = "/admin";

    public static void Add(WebApplicationBuilder builder, AdminSettings? settings, string origin)
    {
        // 止める一覧は、管理画面を入れていなくても実況とランキングが見る (そのときは空)
        builder.Services.AddSingleton(sp => new Moderation(settings?.ModerationPath, sp.GetRequiredService<TimeProvider>()));
        if (settings is null) return;
        builder.WebHost.UseStaticWebAssets();
        // ログインの鍵は DB と同じボリュームに暗号化せずに置く。毎回出るその警告は消す
        builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);
        builder.Services.AddSingleton(settings)
            // 既定では日本語が &#x..; になる
            .AddSingleton(HtmlEncoder.Create(UnicodeRanges.All))
            .AddLogin(settings, origin);
        builder.Services.AddDataProtection().SetApplicationName("denpa-hub").PersistKeysToFileSystem(new(settings.KeysPath));
    }

    /// <summary>画面のヘッダ (共通のものの代わり)。CSS と htmx は自分のところからだけ読む。本文と ID の出る画面なので、ブラウザに持たせない</summary>
    public static void WriteHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        headers.XContentTypeOptions = "nosniff";
        // no-referrer だと、フォームの送信の Origin が null になり、UseSameOrigin が断る
        headers["Referrer-Policy"] = "same-origin";
        context.Response.OnStarting(() =>
        {
            // 静的ファイルは自分で付ける (URL にハッシュが入っているので長く持てる)
            if (headers.CacheControl.Count == 0) headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    }

    /// <summary>ミドルウェア。エンドポイントより前に呼ぶ</summary>
    public static void Use(WebApplication app, string origin)
    {
        if (app.Services.GetService<AdminSettings>() is null) return;
        app.UseWhen(http => http.Request.Path.StartsWithSegments(Root), admin =>
        {
            // 本文の無い応答は、htmx が白い画面にする
            admin.UseStatusCodePages("text/plain; charset=utf-8", "開けませんでした ({0})");
            admin.UseSameOrigin(origin);
            admin.UseHtmx(origin);
        });
        // 明示して呼ぶ (呼ばないと WebApplication が先頭に足し、ログインへの転送に共通のヘッダが付かない)。認可の印が無い API は素通りする
        app.UseAuthentication();
        app.UseAuthorization();
        app.PrefetchLogin();
    }

    /// <summary>設定が無ければ何も足さない (/admin は 404)</summary>
    public static void Map(WebApplication app)
    {
        if (app.Services.GetService<AdminSettings>() is null) return;
        var ranking = app.Services.GetService<RankingSettings>();
        var jikkyo = app.Services.GetService<JikkyoSettings>();
        NavLink[] links = [.. NavLink.All.Where(l => (l.Jikkyo && jikkyo is not null) || (l.Ranking && ranking is not null) || l is { Jikkyo: false, Ranking: false })];

        app.MapStaticAssets();
        Assets.Load(app);
        app.MapGet(Root + "/logged-out", IResult () => LoggedOutPage.Create());

        var admin = app.MapGroup(Root).RequireAuthorization();
        admin.MapGet("", IResult (TimeProvider time) => OverviewPage.Create(new(links, Stats.Read(ranking, ranking is null ? 0 : app.Services.GetRequiredService<RankingPolicyHolder>().Current.MinHomes, jikkyo, time.GetUtcNow()))));
        admin.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync();
            return Results.Redirect(Root + "/logged-out");
        });
        admin.MapPost("/bans", async Task<IResult> (HttpRequest request, Moderation moderation, ILoggerFactory logs) =>
        {
            var form = await request.ReadFormAsync();
            if (!Enum.TryParse<BanKind>(form["kind"], out var kind) || !moderation.Add(kind, form["value"].ToString()))
                return Results.Text("止められませんでした。空の語、長すぎる語、形の違う ID は足せません", "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
            Changed(logs, "ban added", kind);
            return Results.Redirect(Back(form["back"]));
        });
        admin.MapPost("/bans/remove", async Task<IResult> (HttpRequest request, Moderation moderation, ILoggerFactory logs) =>
        {
            var form = await request.ReadFormAsync();
            if (!Enum.TryParse<BanKind>(form["kind"], out var kind)) return Results.BadRequest();
            moderation.Remove(kind, form["value"].ToString());
            Changed(logs, "ban removed", kind);
            return Results.Redirect(Back(form["back"]));
        });

        if (jikkyo is not null)
        {
            admin.MapGet("/comments", IResult (HttpRequest request, Moderation moderation, PolicyHolder policy) =>
            {
                var filter = CommentFilter.Of(request.Query);
                var (comments, next) = CommentSearch.Read(jikkyo.DataPath, filter);
                return CommentsPage.Create(new(links, filter, [.. policy.Current.Channels.OrderBy(c => c.Length).ThenBy(c => c, StringComparer.Ordinal)], comments, next, moderation));
            });
            admin.MapPost("/comments/{id}/remove", async Task<IResult> (string id, HttpRequest request, JikkyoStore store, LiveHub live, ILoggerFactory logs) =>
            {
                var form = await request.ReadFormAsync();
                // DB から消してから控えを外す (逆だと、その間に局を開いた家の控えに残る)
                store.Remove(id);
                live.Drop(id);
                Log(logs).LogInformation("admin: comment removed");
                return Results.Redirect(Back(form["back"]));
            });
            admin.MapGet("/bans", IResult (Moderation moderation) => BansPage.Create(new(links, moderation.Bans)));
        }
        if (ranking is not null)
            admin.MapGet("/ranking", IResult (RankingBoard board, Moderation moderation) => RankingPage.Create(new(links, board.Entries, [.. moderation.Bans.Where(b => b.Kind == BanKind.Program)])));

        void Changed(ILoggerFactory logs, string what, BanKind kind)
        {
            if (kind == BanKind.Program) app.Services.GetService<RankingBoard>()?.Apply();
            // 種類だけを書く。語・ID・番組名は書かない
            Log(logs).LogInformation("admin: {What} ({Kind})", what, kind);
        }
    }

    static ILogger Log(ILoggerFactory logs) => logs.CreateLogger("DenpaHub.Admin");

    /// <summary>フォームに入れておいた、操作の後に戻る画面。管理画面の中の URL だけを通す</summary>
    static string Back(string? to) =>
        to is not null && (to == Root || to.StartsWith(Root + "/", StringComparison.Ordinal) || to.StartsWith(Root + "?", StringComparison.Ordinal)) && to.All(c => c is > ' ' and < (char)0x7f and not '\\') ? to : Root;
}
