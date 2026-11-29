namespace DenpaHub.Features.Ranking;

/// <summary>
/// **番組ランキングの運営の方針** (<c>RANKING_POLICY</c> の JSON)。運営者が決めることはここに置き、コードには書かない。欄の意味は docs/ranking.md の「運営の方針」
/// </summary>
/// <param name="MinHomes">番組を一覧に出すのに要る、一覧の数の下限</param>
/// <param name="HiddenNames">一覧に出さない番組名 (前後の空白を除いたもの)</param>
public sealed record RankingPolicy(int MinHomes, IReadOnlySet<string> HiddenNames)
{
    public static RankingPolicy Parse(ReadOnlySpan<byte> json) => PolicyJson.Read(json, root => new RankingPolicy(
        PolicyJson.Int(root, "minHomes", 1, 100),
        PolicyJson.Strings(root, "hiddenNames").Select(n => n.Trim()).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal)));

    /// <summary>
    /// 一覧に出さない名前か。前後の空白を除いて、文字がそのまま同じものだけを当てる。
    /// 地域をまたいでまとめるときの整えた名前 (<see cref="TitleKey"/>) は、局名の前置き・話数・飾りを落とすので、同じ番組のほかの回や正しい名前まで隠しうるため使わない
    /// </summary>
    public bool Hides(string name) => HiddenNames.Contains(name.Trim());
}

/// <summary>いまの番組ランキングの方針。読み直すのは <see cref="RankingWorker"/> (30 秒ごと)</summary>
public sealed class RankingPolicyHolder(RankingSettings settings) : PolicyFile<RankingPolicy>(settings.PolicyPath, "RANKING_POLICY", json => RankingPolicy.Parse(json));
