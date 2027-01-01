using System.Globalization;

namespace DenpaHub.Features.Jikkyo;

/// <summary>
/// **運営の方針** (<c>JIKKYO_POLICY</c> の JSON)。運営者が決めることはここに置き、コードには書かない。欄の意味は docs/jikkyo.md の「運営の方針」。
/// 管理画面で止めるもの (NG ワード・家・利用者) は <see cref="Moderation"/>
/// </summary>
public sealed record Policy(
    int RetentionDays,
    int MaxLength,
    int PostGapSeconds,
    bool RelayToNx,
    int MaxAuthorsPerHome,
    IReadOnlySet<string> Channels)
{
    public static Policy Parse(ReadOnlySpan<byte> json) => PolicyJson.Read(json, root => new Policy(
        PolicyJson.Int(root, "retentionDays", 1, 3650),
        PolicyJson.Int(root, "maxLength", 1, 1000),
        PolicyJson.Int(root, "postGapSeconds", 1, 3600),
        PolicyJson.Bool(root, "relayToNx"),
        PolicyJson.Int(root, "maxAuthorsPerHome", 1, 1000),
        PolicyJson.Strings(root, "channels").ToHashSet(StringComparer.Ordinal)));

    /// <summary>書記素の数 (本文の長さの上限は書記素で数える。denpa の post.ts と同じ)</summary>
    public static int Graphemes(string text) => new StringInfo(text).LengthInTextElements;
}

/// <summary>いまの実況の方針。読み直すのは <see cref="JikkyoWorker"/> (30 秒ごと)</summary>
public sealed class PolicyHolder(JikkyoSettings settings) : PolicyFile<Policy>(settings.PolicyPath, "JIKKYO_POLICY", json => Policy.Parse(json));
