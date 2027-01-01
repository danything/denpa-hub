using System.Globalization;
using DenpaHub.Features.Jikkyo;
using DenpaHub.Features.Ranking;

namespace DenpaHub.Features.Admin.Slices;

/// <summary>画面の枠。<paramref name="Links"/> が空なら、主な画面への行き来を出さない</summary>
public sealed record LayoutModel(string Title, IReadOnlyList<NavLink> Links, string Path);

/// <summary>主な画面へのリンク</summary>
/// <param name="Jikkyo">実況を入れているときだけ出す</param>
/// <param name="Ranking">ランキングを入れているときだけ出す</param>
public sealed record NavLink(string Href, string Label, bool Jikkyo = false, bool Ranking = false)
{
    public static readonly NavLink[] All =
    [
        new(AdminFeature.Root, "概要"),
        new(AdminFeature.Root + "/comments", "コメント", Jikkyo: true),
        new(AdminFeature.Root + "/bans", "止める一覧", Jikkyo: true),
        new(AdminFeature.Root + "/ranking", "ランキング", Ranking: true),
    ];
}

public sealed record OverviewModel(IReadOnlyList<NavLink> Links, IReadOnlyList<Stat> Stats);

/// <param name="Next">続きの位置 (<see cref="CommentFilter.Before"/>)。無ければ null</param>
public sealed record CommentsModel(IReadOnlyList<NavLink> Links, CommentFilter Filter, IReadOnlyList<string> Channels, IReadOnlyList<StoredComment> Comments, string? Next, Moderation Moderation)
{
    public bool Stopped(BanKind kind, string value) => Moderation.Bans.Any(b => b.Kind == kind && b.Value == value);
}

public sealed record BansModel(IReadOnlyList<NavLink> Links, IReadOnlyList<Ban> Bans)
{
    /// <summary>種類ごとの見出しと説明</summary>
    public static readonly (BanKind Kind, string Title, string Label, string Help)[] Kinds =
    [
        (BanKind.Word, "NG ワード", "語", "含む書き込みを断り、NX-Jikkyo から届いたものも配りません。英字の大小、全角と半角、ひらがなとカタカナは区別しません。短い語は関係の無いコメントにも当たります。"),
        (BanKind.Author, "利用者", "利用者の ID (32 文字)", "この利用者の書き込みを断ります。"),
        (BanKind.Home, "家", "家の ID (16 文字)", "この家の書き込みをすべて断ります。トークンを取り直されると ID が変わり、効かなくなります。"),
    ];
}

public sealed record RankingModel(IReadOnlyList<NavLink> Links, IReadOnlyList<RankingBoard.Entry> Entries, IReadOnlyList<Ban> Hidden);

public static class Format
{
    /// <summary>日本時間 (コンテナの時計は UTC)</summary>
    public static string Time(DateTimeOffset at) => at.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
}
