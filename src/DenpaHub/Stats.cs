using DenpaHub.Features.Jikkyo;
using DenpaHub.Features.Ranking;
using Microsoft.Data.Sqlite;

namespace DenpaHub;

/// <summary>使われ方の数 1 つ</summary>
public sealed record Stat(string Group, string Label, long Value);

/// <summary>
/// 使われ方の数 (管理画面の概要)。読むのは全体の件数だけで、家を見分けられるもの (ハッシュ・ID・番組名) は読まない。DB は読み取り専用の別の接続で開く
/// </summary>
public static class Stats
{
    const long Day = 24 * 60 * 60;

    /// <param name="minHomes">ランキングの一覧に出す下限 (方針)</param>
    public static List<Stat> Read(RankingSettings? ranking, int minHomes, JikkyoSettings? jikkyo, DateTimeOffset now)
    {
        var list = new List<Stat>();
        var seconds = now.ToUnixTimeSeconds();
        if (ranking is not null)
        {
            using var db = Open(ranking.DataPath);
            void Add(string label, string sql, long? value = null) => list.Add(new("番組ランキング", label, Count(db, sql, value)));
            Add("トークン", "SELECT count(*) FROM tokens");
            Add("24 時間以内に送ったトークン", "SELECT count(*) FROM tokens WHERE sent_at >= $value", seconds - Day);
            Add("7 日以内に送ったトークン", "SELECT count(*) FROM tokens WHERE sent_at >= $value", seconds - 7 * Day);
            Add("まだ送っていないトークン", "SELECT count(*) FROM tokens WHERE sent_at IS NULL");
            Add("票のある放送", "SELECT count(*) FROM airings");
            Add($"{minHomes} 家以上の放送", "SELECT count(*) FROM airings WHERE homes >= $value", minHomes);
            Add("集計した放送", "SELECT count(*) FROM tallies");
        }
        if (jikkyo is not null)
        {
            using var db = Open(jikkyo.DataPath);
            void Add(string label, string sql, long? value = null) => list.Add(new("実況", label, Count(db, sql, value)));
            // tokens の used_at は秒、comments の at はミリ秒
            var weekAgo = (seconds - 7 * Day) * 1000;
            Add("トークン", "SELECT count(*) FROM tokens");
            Add("7 日以内に使われたトークン", "SELECT count(*) FROM tokens WHERE used_at >= $value", seconds - 7 * Day);
            Add("24 時間以内の独自コメント", "SELECT count(*) FROM comments WHERE at >= $value", (seconds - Day) * 1000);
            Add("7 日以内の独自コメント", "SELECT count(*) FROM comments WHERE at >= $value", weekAgo);
            Add("7 日以内に書いた家", "SELECT count(DISTINCT home) FROM comments WHERE at >= $value", weekAgo);
            Add("7 日以内に書いた利用者", "SELECT count(DISTINCT author) FROM comments WHERE at >= $value", weekAgo);
        }
        return list;
    }

    /// <summary>読み取り専用で開く</summary>
    internal static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    static long Count(SqliteConnection db, string sql, long? value)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        if (value is { } v) command.Parameters.AddWithValue("$value", v);
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
