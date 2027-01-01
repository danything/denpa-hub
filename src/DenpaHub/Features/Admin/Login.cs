using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace DenpaHub.Features.Admin;

/// <summary>
/// 管理画面のログイン (danything/koukan・danything/ennichi の Login.cs と同じ考え方)。プロトコルは Microsoft の OpenIdConnect に任せ、
/// ここでは誰を通すか (アプリのロール) だけを決める。
/// **全体の既定 (FallbackPolicy) にはしない。** hub の API は denpa のサーバが Cookie 無しで呼ぶので、ログインを求めるのは /admin のエンドポイントだけ
/// </summary>
public static class Login
{
    const string Oidc = "oidc";
    public const string CallbackPath = AdminFeature.Root + "/login/callback";

    public static void AddLogin(this IServiceCollection services, AdminSettings settings, string origin)
    {
        // 手前のプロキシが https を受けるので、リクエストが http でも PUBLIC_ORIGIN に合わせる (X-Forwarded-Proto は読まない)
        var secure = origin.StartsWith("https:", StringComparison.Ordinal) ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        services.AddAuthentication(o =>
            {
                o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = Oidc;
            })
            .AddCookie(o =>
            {
                o.Cookie.Name = "denpa-hub-admin";
                o.Cookie.Path = AdminFeature.Root;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = secure;
                // 1 日で切り、IdP へ送り直してロールを確かめ直す (IdP のログインが続いていれば、画面は出ない)
                o.ExpireTimeSpan = TimeSpan.FromDays(1);
                o.SlidingExpiration = false;
            })
            .AddOpenIdConnect(Oidc, o =>
            {
                o.Authority = settings.Issuer;
                o.ClientId = settings.ClientId;
                o.ClientSecret = settings.ClientSecret;
                o.ResponseType = OpenIdConnectResponseType.Code;
                // 戻りはクエリで受ける (form_post は他所からの POST になり、SameSite=Lax の Cookie が付かない)
                o.ResponseMode = OpenIdConnectResponseMode.Query;
                o.CallbackPath = CallbackPath;
                // 使わないパスは外す (IdP からのログアウトは、GET だけでログアウトさせられる)。既定のままだと /signout-oidc などを受ける
                o.RemoteSignOutPath = default;
                o.SignedOutCallbackPath = AdminFeature.Root + "/logout/callback";
                // http の IdP は、手元とテストの偽物 (loopback) だけ
                o.RequireHttpsMetadata = !new Uri(settings.Issuer).IsLoopback;
                o.MapInboundClaims = false;
                o.DisableTelemetry = true;
                o.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
                o.CorrelationCookie.SameSite = o.NonceCookie.SameSite = SameSiteMode.Lax;
                o.CorrelationCookie.SecurePolicy = o.NonceCookie.SecurePolicy = secure;
                o.Events = new OpenIdConnectEvents
                {
                    OnRedirectToIdentityProvider = async ctx =>
                    {
                        // フォームの送信は、ログインの後に続きができないので IdP へ送らない
                        if (!HttpMethods.IsGet(ctx.Request.Method))
                        {
                            ctx.HandleResponse();
                            await RefuseAsync(ctx.Response, StatusCodes.Status401Unauthorized, "ログインが切れました。画面を開き直してください");
                            return;
                        }
                        // htmx は IdP への転送を追えないので、ブラウザで開き直させる
                        if (Htmx.Is(ctx.Request))
                        {
                            ctx.HandleResponse();
                            Htmx.Reopen(ctx.HttpContext, origin);
                            return;
                        }
                        // 戻り先は PUBLIC_ORIGIN から組む (Host ヘッダに頼らない)
                        ctx.ProtocolMessage.RedirectUri = origin + CallbackPath;
                    },
                    OnTokenValidated = ctx =>
                    {
                        // ハンドラはコードの引き換えで受けた署名の無い ID トークンも通すので、ここで必ず求める
                        if (string.IsNullOrEmpty(ctx.SecurityToken.RawSignature) || ctx.SecurityToken.Header.Alg != SecurityAlgorithms.RsaSha256)
                            ctx.Fail("署名の無い ID トークンは受けません");
                        else if (!ctx.Principal!.FindAll("roles").Any(c => c.Value == settings.Role))
                            ctx.Fail($"アプリのロール {settings.Role} がありません");
                        // Cookie に名前などは持たない
                        else ctx.Principal = new(new ClaimsIdentity([new("sub", ctx.Principal!.FindFirstValue("sub") ?? "")], Oidc));
                        return Task.CompletedTask;
                    },
                    // 理由はログにだけ出す
                    OnRemoteFailure = async ctx =>
                    {
                        ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("DenpaHub.Admin")
                            .LogWarning("admin login refused: {Reason}", LogText.Safe(ctx.Failure?.Message));
                        ctx.HandleResponse();
                        await RefuseAsync(ctx.Response, StatusCodes.Status403Forbidden, "ログインできませんでした (理由はサーバのログにあります)");
                    },
                };
            });
        services.AddAuthorization();
    }

    static Task RefuseAsync(HttpResponse response, int status, string text)
    {
        response.StatusCode = status;
        response.ContentType = "text/plain; charset=utf-8";
        return response.WriteAsync(text);
    }

    /// <summary>IdP の設定と鍵を、起動した後に裏で取得しておく (最初に開いた人を待たせない)。取得できなければ、ログインへ送るときにまた取得する</summary>
    public static void PrefetchLogin(this WebApplication app) => app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
    {
        var stop = app.Lifetime.ApplicationStopping;
        try
        {
            await app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(Oidc).ConfigurationManager!.GetConfigurationAsync(stop);
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            app.Logger.LogWarning("admin: IdP configuration not fetched ({Type})", e.GetType().Name);
        }
        catch (Exception)
        {
            // 止めるところ
        }
    }));

    /// <summary>状態を変えるリクエストは、PUBLIC_ORIGIN からだけ受ける。Origin が無ければ Sec-Fetch-Site で見る</summary>
    public static void UseSameOrigin(this IApplicationBuilder app, string origin) =>
        app.Use((http, next) =>
        {
            var request = http.Request;
            if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
                || (request.Headers.Origin.Count > 0 ? request.Headers.Origin == origin : request.Headers["Sec-Fetch-Site"] == "same-origin")) return next(http);
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
}
