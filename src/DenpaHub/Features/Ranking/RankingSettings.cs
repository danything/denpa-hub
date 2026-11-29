namespace DenpaHub.Features.Ranking;

/// <summary>番組ランキングの設定。名前と意味は docs/ranking.md の「データの持ち方」</summary>
/// <param name="DataPath">SQLite のファイルの場所</param>
/// <param name="MarkKey">二重に数えない印を作る鍵 (32 バイト)</param>
/// <param name="PolicyPath">運営の方針を書いた JSON のファイル</param>
public sealed record RankingSettings(string DataPath, byte[] MarkKey, string PolicyPath)
{
    /// <summary><c>RANKING_DATA</c> が無ければ null (この機能を外す)</summary>
    public static RankingSettings? Load(Env env)
    {
        var path = env.Get("RANKING_DATA");
        if (path is null) return null;
        if (!Path.IsPathFullyQualified(path))
            throw new SettingsException("RANKING_DATA は /data/ranking.db のような絶対パスにしてください");

        byte[] key;
        try
        {
            key = Convert.FromBase64String(env.Get("RANKING_MARK_KEY")
                ?? throw new SettingsException("RANKING_DATA があるときは RANKING_MARK_KEY が要ります"));
        }
        catch (FormatException)
        {
            throw new SettingsException("RANKING_MARK_KEY は base64 で書いてください");
        }
        if (key.Length != 32)
            throw new SettingsException("RANKING_MARK_KEY は 32 バイトにしてください (openssl rand -base64 32)");

        var policy = env.Get("RANKING_POLICY")
            ?? throw new SettingsException("RANKING_DATA があるときは RANKING_POLICY が要ります");
        if (!Path.IsPathFullyQualified(policy))
            throw new SettingsException("RANKING_POLICY は /config/ranking-policy.json のような絶対パスにしてください");
        return new RankingSettings(path, key, policy);
    }
}
