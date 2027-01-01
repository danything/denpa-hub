using System.Globalization;
using DenpaHub.Features.Jikkyo;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Data.Sqlite;

namespace DenpaHub.Features.Admin;

/// <summary>独自コメントの絞り込み。画面の URL のクエリと同じ形で、時刻は日本時間 (<c>2026-11-28T21:00</c>)</summary>
/// <param name="Before">続きを読むときの位置 (前のページの最後の時刻と id を <c>.</c> でつないだもの)</param>
public sealed record CommentFilter(string Channel, string From, string To, string Text, string Home, string Author, string Before)
{
    public static CommentFilter Of(IQueryCollection q) => new(
        q["channel"].ToString().Trim(), q["from"].ToString(), q["to"].ToString(), q["text"].ToString().Trim(), q["home"].ToString(), q["author"].ToString(), q["before"].ToString());

    /// <summary>このフィルタの URL (<c>/admin/comments?…</c>)。空の欄は入れない</summary>
    public string Url
    {
        get
        {
            var q = new QueryBuilder();
            foreach (var (name, value) in new[] { ("channel", Channel), ("from", From), ("to", To), ("text", Text), ("home", Home), ("author", Author), ("before", Before) })
                if (value.Length > 0) q.Add(name, value);
            return AdminFeature.Root + "/comments" + q.ToQueryString();
        }
    }
}

/// <summary>
/// 独自コメントを管理画面のために新しい順に読む。読み取り専用の別の接続で読む
/// (<see cref="JikkyoStore"/> は接続 1 つをロックで順に使うので、30 日分の本文を探す間、購読や書き込みを待たせないため)
/// </summary>
public static class CommentSearch
{
    public const int PageSize = 100;

    public static (List<StoredComment> Comments, string? Next) Read(string path, CommentFilter filter)
    {
        using var db = Stats.Open(path);
        using var command = db.CreateCommand();
        var where = new List<string>();
        void Add(string condition, string name, object value)
        {
            where.Add(condition);
            command.Parameters.AddWithValue(name, value);
        }
        if (filter.Channel.Length > 0) Add("channel = $channel", "$channel", filter.Channel);
        if (Ms(filter.From) is { } from) Add("at >= $from", "$from", from);
        if (Ms(filter.To) is { } to) Add("at < $to", "$to", to);
        if (filter.Text.Length > 0) Add("instr(text, $text) > 0", "$text", filter.Text);
        if (filter.Home.Length > 0) Add("home = $home", "$home", filter.Home);
        if (filter.Author.Length > 0) Add("author = $author", "$author", filter.Author);
        if (filter.Before.Split('.', 2) is [var at, var id] && long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var before))
        {
            Add("(at, id) < ($at, $id)", "$at", before);
            command.Parameters.AddWithValue("$id", id);
        }
        command.CommandText = $"""
            SELECT id, channel, at, text, mail, home, author, relayed, removed, official FROM comments
            {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")} ORDER BY at DESC, id DESC LIMIT {PageSize + 1}
            """;
        var list = JikkyoStore.Read(command);
        if (list.Count <= PageSize) return (list, null);
        list.RemoveAt(PageSize);
        return (list, $"{list[^1].At}.{list[^1].Id}");
    }

    /// <summary>画面に入れた日本時間 (datetime-local の形) を unix ms に。空か形が違えば null。9 時間ずらすと表せない最初の日も null</summary>
    static long? Ms(string text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) && local.Kind == DateTimeKind.Unspecified && local > DateTime.MinValue.AddDays(1)
            ? new DateTimeOffset(local, TimeSpan.FromHours(9)).ToUnixTimeMilliseconds()
            : null;
}
