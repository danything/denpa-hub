using System.Text.Json;

namespace DenpaHub;

/// <summary>方針のファイルの形が違う。メッセージには欄の名前だけを入れる</summary>
public sealed class PolicyException(string message) : Exception(message);

/// <summary>
/// 運営の方針を書いた JSON のファイル (<c>JIKKYO_POLICY</c>・<c>RANKING_POLICY</c>)。運営者が決めることはここに置き、コードには書かない。
/// 中身を読んで前と比べ、変わっていたら読み直す (呼ぶのは各機能の定期の処理で、30 秒ごと)。
/// 更新の時刻では比べない。Kubernetes の ConfigMap のファイルはシンボリックリンクで、書き換えると差し替わるのはその先の `..data` なので、
/// リンクの時刻は変わらない (v0.8.0 では、方針を書き換えても Pod を入れ替えるまで読み直さなかった)。
/// 起動のときに読めなければ設定の誤りにする。動いている間に読めなくなったら、前のものを使い続ける
/// </summary>
public class PolicyFile<T> where T : class
{
    readonly string path;
    readonly Func<byte[], T> parse;
    byte[] last;

    public T Current { get; private set; }

    /// <param name="path">ファイルの場所</param>
    /// <param name="name">設定の名前。設定の誤りのメッセージに入れる</param>
    /// <param name="parse">中身を読む。形が違えば <see cref="PolicyException"/></param>
    public PolicyFile(string path, string name, Func<byte[], T> parse)
    {
        this.path = path;
        this.parse = parse;
        try
        {
            last = File.ReadAllBytes(path);
            Current = parse(last);
        }
        catch (PolicyException e)
        {
            throw new SettingsException($"{name} の中身が違います ({e.Message})");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SettingsException($"{name} のファイルを読めません ({e.GetType().Name})");
        }
    }

    /// <summary>変わっていたら読み直す。読み直したら新しい方針、変わっていなければ null。読めなければ例外 (前のものは残す)</summary>
    public T? Reload()
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.AsSpan().SequenceEqual(last)) return null;
        var next = parse(bytes);
        last = bytes;
        Current = next;
        return next;
    }
}

/// <summary>方針の JSON の欄を読む。合わなければ、欄の名前と決まりを入れた <see cref="PolicyException"/></summary>
public static class PolicyJson
{
    /// <summary>JSON のオブジェクトとして読み、<paramref name="read"/> で欄を読む。知らない欄は無視する</summary>
    public static T Read<T>(ReadOnlySpan<byte> json, Func<JsonElement, T> read)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.ToArray());
        }
        catch (JsonException)
        {
            throw new PolicyException("JSON として読めません");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new PolicyException("中身はオブジェクトにしてください");
            return read(root);
        }
    }

    public static int Int(JsonElement root, string name, int min, int max)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n) || n < min || n > max)
            throw new PolicyException($"{name} は {min}〜{max} の整数にしてください");
        return n;
    }

    public static bool Bool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new PolicyException($"{name} は true か false にしてください");
        return value.GetBoolean();
    }

    public static List<string> Strings(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            throw new PolicyException($"{name} は文字列の配列にしてください");
        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new PolicyException($"{name} は文字列の配列にしてください");
            list.Add(item.GetString()!);
        }
        return list;
    }
}
