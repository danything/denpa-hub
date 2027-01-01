namespace DenpaHub.Features.Ranking;

/// <summary>
/// **番組ランキングの運営の方針** (<c>RANKING_POLICY</c> の JSON)。運営者が決めることはここに置き、コードには書かない。欄の意味は docs/ranking.md の「運営の方針」。
/// 出さない番組名は管理画面で決める (<see cref="Moderation"/>)
/// </summary>
/// <param name="MinHomes">番組を一覧に出すのに要る、一覧の数の下限</param>
public sealed record RankingPolicy(int MinHomes)
{
    public static RankingPolicy Parse(ReadOnlySpan<byte> json) => PolicyJson.Read(json, root => new RankingPolicy(PolicyJson.Int(root, "minHomes", 1, 100)));
}

/// <summary>いまの番組ランキングの方針。読み直すのは <see cref="RankingWorker"/> (30 秒ごと)</summary>
public sealed class RankingPolicyHolder(RankingSettings settings) : PolicyFile<RankingPolicy>(settings.PolicyPath, "RANKING_POLICY", json => RankingPolicy.Parse(json));
