using DenpaHub.Features.Jikkyo;
using DenpaHub.Features.Ranking;
using Microsoft.Data.Sqlite;

namespace DenpaHub;

/// <summary>
/// **使われ方の数を読み出す** (<c>denpa-hub stats</c>)。動いているコンテナの中で実行ファイルを引数付きで動かし、<c>名前\t値</c> の行を標準出力に書く
/// (<c>kubectl exec -n denpa-hub deploy/denpa-hub -- /app/denpa-hub stats</c>)。サーバは立てない (<c>denpa-hub tallies</c> と同じ)。
/// 書くのは全体の件数だけで、家を見分けられるもの (ハッシュ・ID・番組名) は書かない。DB は読み取り専用で開く。
/// 名前と意味は docs/ranking.md の「使われ方の数」と docs/jikkyo.md の「使われ方の数」
/// </summary>
public static class Stats
{
    public const string Command = "stats";

    const long Day = 24 * 60 * 60;

    /// <summary>入っている機能の数を書く。終了コードを返す (引数か設定の誤りは 2)</summary>
    public static int Run(string[] args, RankingSettings? ranking, JikkyoSettings? jikkyo, DateTimeOffset now, TextWriter output, TextWriter error)
    {
        if (args.Length != 1)
        {
            error.WriteLine("使い方: denpa-hub stats (引数は取らない)");
            return 2;
        }
        if (ranking is null && jikkyo is null)
        {
            error.WriteLine("設定の誤り: RANKING_DATA も JIKKYO_DATA もありません");
            return 2;
        }
        var lines = new List<(string Name, long Value)>();
        var seconds = now.ToUnixTimeSeconds();
        if (ranking is not null)
        {
            // 下限は方針のファイルから読む。読めなければ設定の誤り (SettingsException)
            var minHomes = new RankingPolicyHolder(ranking).Current.MinHomes;
            using var db = Open(ranking.DataPath);
            lines.Add(("ranking_tokens", Count(db, "SELECT count(*) FROM tokens")));
            lines.Add(("ranking_tokens_sent_24h", Count(db, "SELECT count(*) FROM tokens WHERE sent_at >= $value", seconds - Day)));
            lines.Add(("ranking_tokens_sent_7d", Count(db, "SELECT count(*) FROM tokens WHERE sent_at >= $value", seconds - 7 * Day)));
            lines.Add(("ranking_tokens_never_sent", Count(db, "SELECT count(*) FROM tokens WHERE sent_at IS NULL")));
            lines.Add(("ranking_airings", Count(db, "SELECT count(*) FROM airings")));
            lines.Add(("ranking_min_homes", minHomes));
            lines.Add(("ranking_airings_min_homes", Count(db, "SELECT count(*) FROM airings WHERE homes >= $value", minHomes)));
            lines.Add(("ranking_tallies", Count(db, "SELECT count(*) FROM tallies")));
        }
        if (jikkyo is not null)
        {
            using var db = Open(jikkyo.DataPath);
            // tokens の used_at は秒、comments の at はミリ秒
            var weekAgo = (seconds - 7 * Day) * 1000;
            lines.Add(("jikkyo_tokens", Count(db, "SELECT count(*) FROM tokens")));
            lines.Add(("jikkyo_tokens_used_7d", Count(db, "SELECT count(*) FROM tokens WHERE used_at >= $value", seconds - 7 * Day)));
            lines.Add(("jikkyo_comments_24h", Count(db, "SELECT count(*) FROM comments WHERE at >= $value", (seconds - Day) * 1000)));
            lines.Add(("jikkyo_comments_7d", Count(db, "SELECT count(*) FROM comments WHERE at >= $value", weekAgo)));
            lines.Add(("jikkyo_homes_7d", Count(db, "SELECT count(DISTINCT home) FROM comments WHERE at >= $value", weekAgo)));
            lines.Add(("jikkyo_authors_7d", Count(db, "SELECT count(DISTINCT author) FROM comments WHERE at >= $value", weekAgo)));
        }
        foreach (var (name, value) in lines) output.WriteLine($"{name}\t{value}");
        return 0;
    }

    static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    static long Count(SqliteConnection db, string sql, long? value = null)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        if (value is { } v) command.Parameters.AddWithValue("$value", v);
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
