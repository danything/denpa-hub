namespace DenpaHub.Features.Admin;

/// <summary>管理画面の設定。名前と意味は docs/admin.md の「設定」</summary>
/// <param name="DataPath">止める一覧とログインの Cookie の鍵を置くディレクトリ</param>
/// <param name="Role">通すロール。ID トークンの <c>roles</c> にこの値がある人だけ入れる</param>
public sealed record AdminSettings(string DataPath, string Issuer, string ClientId, string ClientSecret, string Role)
{
    /// <summary>止める一覧 (<see cref="Moderation"/>) の SQLite のファイル</summary>
    public string ModerationPath => Path.Combine(DataPath, "moderation.db");
    public string KeysPath => Path.Combine(DataPath, "keys");

    /// <summary><c>ADMIN_DATA</c> が無ければ null (この機能を外す)</summary>
    public static AdminSettings? Load(Env env)
    {
        var path = env.Get("ADMIN_DATA");
        if (path is null) return null;
        if (!Path.IsPathFullyQualified(path))
            throw new SettingsException("ADMIN_DATA は /data/admin のような絶対パスにしてください");
        return new AdminSettings(path, env.RequireUrl("OIDC_ISSUER").ToString().TrimEnd('/'), env.Require("OIDC_CLIENT_ID"), env.Require("OIDC_CLIENT_SECRET"), env.Get("OIDC_ROLE") ?? "admin");
    }
}
