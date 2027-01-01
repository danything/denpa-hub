using System.Text.RegularExpressions;

namespace DenpaHub.Features.Admin;

/// <summary>外から来た文字 (IdP の返した理由・例外の文) をログに出す前に通す。改行と制御文字を \uXXXX に変え、ログの行を偽れないようにする</summary>
public static partial class LogText
{
    // Cc (CR・LF・ESC など)、Cf (向きを変える字など)、行と段落の区切り。サロゲートは触らない (絵文字を割らない)
    [GeneratedRegex(@"[\p{Cc}\p{Cf}\u2028\u2029]")]
    private static partial Regex Unsafe();

    public static string Safe(string? text) =>
        text is null ? "" : Unsafe().Replace(text, m => $"\\u{(int)m.Value[0]:x4}");
}
