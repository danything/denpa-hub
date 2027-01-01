using System.Text;
using Microsoft.Data.Sqlite;

namespace DenpaHub;

/// <summary>止めるものの種類。値は DB と画面のフォームに入るので変えない</summary>
public enum BanKind
{
    /// <summary>NG ワード</summary>
    Word = 1,
    /// <summary>実況の利用者の ID</summary>
    Author = 2,
    /// <summary>実況の家の ID</summary>
    Home = 3,
    /// <summary>ランキングに出さない番組名</summary>
    Program = 4,
}

/// <summary>止めているもの 1 つと、止めた日時</summary>
public sealed record Ban(BanKind Kind, string Value, DateTimeOffset At);

/// <summary>
/// **運営者が管理画面で止めたもの** (NG ワード・書き込みを止める利用者と家・ランキングに出さない番組名)。種類と決まりは docs/admin.md の「止める一覧」。
/// 管理画面を入れていなければ (<c>ADMIN_DATA</c> が無い) いつも空。読むほうはロックを取らず、変えるたびに作り直した一覧を見る
/// </summary>
public sealed class Moderation : IDisposable
{
    /// <summary>1 つの長さの上限。番組名 (SDT の名前) と NG ワードが収まる</summary>
    public const int MaxLength = 200;

    sealed record Snapshot(IReadOnlyList<Ban> Bans, string[] Words, IReadOnlySet<string> Authors, IReadOnlySet<string> Homes, IReadOnlySet<string> Programs);

    readonly SqliteConnection? db;
    readonly TimeProvider time;
    readonly Lock gate = new();
    volatile Snapshot current;

    /// <param name="path">SQLite のファイル。null なら何も止めない</param>
    public Moderation(string? path, TimeProvider time)
    {
        this.time = time;
        if (path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS bans (
                    kind INTEGER NOT NULL,
                    value TEXT NOT NULL,
                    at INTEGER NOT NULL,
                    PRIMARY KEY (kind, value)
                ) WITHOUT ROWID;
                """;
            command.ExecuteNonQuery();
        }
        current = Load();
    }

    /// <summary>止めているもの (新しい順)</summary>
    public IReadOnlyList<Ban> Bans => current.Bans;

    /// <summary>NG ワードを含むか</summary>
    public bool IsNg(string text)
    {
        var words = current.Words;
        if (words.Length == 0) return false;
        var folded = Fold(text);
        foreach (var word in words)
            if (folded.Contains(word, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>書き込みを止めた家か利用者か</summary>
    public bool Blocks(string home, string author) => current.Homes.Contains(home) || current.Authors.Contains(author);

    /// <summary>
    /// ランキングに出さない番組名か。前後の空白を除いて、文字がそのまま同じものだけを当てる。
    /// 地域をまたいでまとめるときの整えた名前 (<see cref="Features.Ranking.TitleKey"/>) は、局名の前置き・話数・飾りを落とすので、同じ番組のほかの回や正しい名前まで隠しうるため使わない
    /// </summary>
    public bool Hides(string program) => current.Programs.Contains(program.Trim());

    /// <summary>止める。形の違うもの (空・長すぎるもの・家や利用者の ID でないもの) は足さずに false</summary>
    public bool Add(BanKind kind, string value)
    {
        value = value.Trim();
        var valid = value.Length <= MaxLength && kind switch
        {
            BanKind.Word => Fold(value).Length > 0,
            BanKind.Author => value.Length == 32 && value.All(char.IsAsciiHexDigitLower),
            BanKind.Home => value.Length == 16 && value.All(char.IsAsciiHexDigitLower),
            BanKind.Program => value.Length > 0,
            _ => false,
        };
        if (!valid) return false;
        Write("INSERT OR IGNORE INTO bans (kind, value, at) VALUES ($kind, $value, $at)", kind, value);
        return true;
    }

    /// <summary>止めるのをやめる</summary>
    public void Remove(BanKind kind, string value) => Write("DELETE FROM bans WHERE kind = $kind AND value = $value", kind, value);

    void Write(string sql, BanKind kind, string value)
    {
        if (db is null) throw new InvalidOperationException("管理画面を入れていません");
        lock (gate)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$kind", (int)kind);
            command.Parameters.AddWithValue("$value", value);
            if (sql.Contains("$at", StringComparison.Ordinal)) command.Parameters.AddWithValue("$at", time.GetUtcNow().ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
            current = Load();
        }
    }

    Snapshot Load()
    {
        var bans = new List<Ban>();
        if (db is not null)
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT kind, value, at FROM bans ORDER BY at DESC, value";
            using var reader = command.ExecuteReader();
            while (reader.Read()) bans.Add(new((BanKind)reader.GetInt32(0), reader.GetString(1), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2))));
        }
        IEnumerable<string> Of(BanKind kind) => bans.Where(b => b.Kind == kind).Select(b => b.Value);
        return new(bans, [.. Of(BanKind.Word).Select(Fold)], Of(BanKind.Author).ToHashSet(StringComparer.Ordinal), Of(BanKind.Home).ToHashSet(StringComparer.Ordinal), Of(BanKind.Program).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// NG ワードを比べる前にそろえる。英字の大小・全角と半角の英数字と記号・ひらがなとカタカナを区別しない。
    /// ICU を使わない (本番は InvariantGlobalization) ので、文字の表で寄せる
    /// </summary>
    internal static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var ch = c;
            // 全角の英数字と記号 (！〜～) を半角に
            if (ch is >= '！' and <= '～') ch = (char)(ch - 0xFEE0);
            else if (ch == '　') ch = ' ';
            // カタカナをひらがなに (ァ〜ヶ)
            else if (ch is >= 'ァ' and <= 'ヶ') ch = (char)(ch - 0x60);
            builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString().Trim();
    }

    public void Dispose()
    {
        lock (gate) db?.Dispose();
    }
}
