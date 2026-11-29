using System.Globalization;
using System.Text;

namespace DenpaHub.Features.Jikkyo;

/// <summary>
/// **運営の方針** (<c>JIKKYO_POLICY</c> の JSON)。運営者が決めることはここに置き、コードには書かない。欄の意味は docs/jikkyo.md の「運営の方針」
/// </summary>
public sealed record Policy(
    int RetentionDays,
    int MaxLength,
    int PostGapSeconds,
    bool RelayToNx,
    int MaxAuthorsPerHome,
    IReadOnlySet<string> Channels,
    IReadOnlyList<string> NgWords,
    IReadOnlySet<string> BlockedHomes,
    IReadOnlySet<string> BlockedAuthors,
    IReadOnlySet<string> RemovedComments)
{
    /// <summary>語の正規化を済ませた NG ワード</summary>
    readonly string[] ng = [.. NgWords.Select(Fold).Where(w => w.Length > 0)];

    public static Policy Parse(ReadOnlySpan<byte> json) => PolicyJson.Read(json, root => new Policy(
        PolicyJson.Int(root, "retentionDays", 1, 3650),
        PolicyJson.Int(root, "maxLength", 1, 1000),
        PolicyJson.Int(root, "postGapSeconds", 1, 3600),
        PolicyJson.Bool(root, "relayToNx"),
        PolicyJson.Int(root, "maxAuthorsPerHome", 1, 1000),
        PolicyJson.Strings(root, "channels").ToHashSet(StringComparer.Ordinal),
        PolicyJson.Strings(root, "ngWords"),
        PolicyJson.Strings(root, "blockedHomes").ToHashSet(StringComparer.Ordinal),
        PolicyJson.Strings(root, "blockedAuthors").ToHashSet(StringComparer.Ordinal),
        PolicyJson.Strings(root, "removedComments").ToHashSet(StringComparer.Ordinal)));

    /// <summary>NG ワードを含むか</summary>
    public bool IsNg(string text)
    {
        if (ng.Length == 0) return false;
        var folded = Fold(text);
        foreach (var word in ng)
            if (folded.Contains(word, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 比べる前にそろえる。英字の大小・全角と半角の英数字と記号・ひらがなとカタカナを区別しない。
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

    /// <summary>書記素の数 (本文の長さの上限は書記素で数える。denpa の post.ts と同じ)</summary>
    public static int Graphemes(string text) => new StringInfo(text).LengthInTextElements;
}

/// <summary>いまの実況の方針。読み直すのは <see cref="JikkyoWorker"/> (30 秒ごと)</summary>
public sealed class PolicyHolder(JikkyoSettings settings) : PolicyFile<Policy>(settings.PolicyPath, "JIKKYO_POLICY", json => Policy.Parse(json));
