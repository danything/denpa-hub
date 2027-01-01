namespace DenpaHub.Features.Admin;

/// <summary>htmx のリクエスト (画面の入れ替え) では済まないときに、ブラウザで開き直させる</summary>
public static class Htmx
{
    public static bool Is(HttpRequest request) => request.Headers["HX-Request"] == "true";

    public static void Reopen(HttpContext http, string origin) =>
        http.Response.Headers["HX-Redirect"] = origin + http.Request.Path.ToUriComponent() + http.Request.QueryString.ToUriComponent();

    /// <summary>開いたままの画面の htmx が古ければ、開き直させる</summary>
    public static void UseHtmx(this IApplicationBuilder app, string origin) =>
        app.Use((http, next) =>
        {
            if (!HttpMethods.IsGet(http.Request.Method) || !Is(http.Request) || http.Request.Headers["HX-Version"].ToString() == (Assets.Url("htmx.js") ?? "")) return next(http);
            Reopen(http, origin);
            return Task.CompletedTask;
        });
}
