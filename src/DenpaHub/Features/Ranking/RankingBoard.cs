using System.Text.Encodings.Web;
using System.Text.Json;

namespace DenpaHub.Features.Ranking;

/// <summary>
/// メモリに置く順位 (人気の番組)。毎時 0 分に作り直し、全部のトークンに同じものを返す。
/// 数えるのは家の数 (予約した家とライブで観た家の和集合。1 家 1) で、切り下げずに返す。出す番組の下限は運営の方針 (<see cref="RankingPolicy.MinHomes"/>) に、
/// 出さない番組名は管理画面で止めた一覧 (<see cref="Moderation.Hides"/>) にある。下限の決まりは docs/ranking.md の「少ない人数の番組は出さない」。
/// 地上波の地域をまたぐ放送は、同じ番組を 1 つにまとめてから数える (<see cref="Grouping"/>)
/// </summary>
public sealed class RankingBoard(RankingStore store, RankingPolicyHolder policy, Moderation moderation, TimeProvider time)
{
    /// <summary>持っておく件数。GET /ranking の limit の上限</summary>
    public const int MaxEntries = 300;
    /// <summary>一覧に入れる、終わった放送の幅。昨日よく観られた番組から、ルールを作れるように</summary>
    public static readonly TimeSpan ListAfterEnd = TimeSpan.FromHours(24);

    static readonly TimeSpan Japan = TimeSpan.FromHours(9);

    /// <summary>
    /// いま返している順位と、その元にした番組。<paramref name="Programs"/> は、読んだときに方針の下限以上だった番組の全部で、
    /// 方針か止めた番組名が変わったときに読み直さずに並べ直すのに使う
    /// </summary>
    sealed record Snapshot(DateTimeOffset GeneratedAt, IReadOnlyList<Entry> Entries, IReadOnlyList<Listed> Programs);

    /// <summary>まとめた番組 1 つ。<paramref name="Homes"/> は、まとめた放送それぞれの一覧の数を足したもの</summary>
    sealed record Listed(int Homes, Candidate Lead, IReadOnlyList<Candidate> Airings, string? Affiliation);

    /// <summary>順位の 1 件。<paramref name="Lead"/> は名前とジャンルを出す放送 (まとめた中で一覧の数のいちばん多いもの)</summary>
    /// <param name="Votes">一覧の数 (まとめた放送の合計)。切り下げない</param>
    /// <param name="Airings">まとめた放送の全部。始まりの順</param>
    /// <param name="Affiliation">地上波の系列の名前 (「TBS 系」)。無ければ null</param>
    public sealed record Entry(int Rank, int Votes, Candidate Lead, IReadOnlyList<Candidate> Airings, string? Affiliation);

    /// <summary>毎時 0 分の作り直しと管理画面からの並べ直しが重なっても、古いほうで上書きしないためのロック</summary>
    readonly Lock gate = new();
    volatile Snapshot current = new(DateTimeOffset.MinValue, [], []);

    public IReadOnlyList<Entry> Entries => current.Entries;

    /// <summary>順位を作り直す。これから・放送中・終わって 24 時間以内の放送を読み、数の多い順に混ぜて並べる</summary>
    public void Rebuild()
    {
        var now = time.GetUtcNow();
        var p = policy.Current;
        // 地上波は 1 つの放送では数が足りなくても、地域をまたいでまとめると足りることがあるので、全部を読んでからまとめる
        var programs = Grouping.Group(store.ReadListed(p.MinHomes, (now - ListAfterEnd).ToUnixTimeSeconds()))
            .Select(g =>
            {
                var airings = g.OrderBy(c => c.StartAt).ThenBy(c => c.Id.ServiceId).ThenBy(c => c.Id.EventId).ToList();
                var lead = airings.MaxBy(c => c.Counts.Homes)!;
                var affiliation = Terrestrial.AffiliationOf(lead.Id) is { } a ? Terrestrial.AffiliationNames[a] : null;
                // 数えるのはまとめた放送の合計
                return new Listed(g.Sum(c => c.Counts.Homes), lead, airings, affiliation);
            })
            .Where(e => e.Homes >= p.MinHomes)
            .ToList();
        lock (gate) current = new Snapshot(now, Rank(programs), programs);
    }

    /// <summary>
    /// 方針か止めた番組名が変わったときに、毎時 0 分に読んだ番組を並べ直す。票は読み直さない (並べ直しから、0 分のあとに送った家の票が見えないように)。
    /// 下限を下げたときは、前の下限より少ない番組が次の毎時 0 分に入る
    /// </summary>
    public void Apply()
    {
        lock (gate) current = current with { Entries = Rank(current.Programs) };
    }

    /// <summary>いまの方針の下限に届かない番組と出さない名前の番組を外し、数の多い順に並べる。同じ数の中は放送の順</summary>
    List<Entry> Rank(IEnumerable<Listed> programs) => [.. programs
        .Where(e => e.Homes >= policy.Current.MinHomes && !moderation.Hides(e.Lead.Name))
        .OrderByDescending(e => e.Homes)
        .ThenBy(e => e.Airings[0].StartAt)
        .ThenBy(e => e.Airings[0].Id.NetworkId)
        .ThenBy(e => e.Airings[0].Id.ServiceId)
        .ThenBy(e => e.Airings[0].Id.EventId)
        .Take(MaxEntries)
        .Select((e, i) => new Entry(i + 1, e.Homes, e.Lead, e.Airings, e.Affiliation))];

    /// <summary>GET /ranking の本文 (docs/ranking.md の形)</summary>
    public byte[] Write(int limit)
    {
        var snapshot = current;
        using var buffer = new MemoryStream();
        // 番組名は日本語なので、`\uXXXX` にエスケープせずに書く (応答は JSON だけで、HTML には埋めない)
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteNumber("v", 1);
            json.WriteString("generated_at", Iso(snapshot.GeneratedAt));
            json.WriteStartArray("entries");
            foreach (var entry in snapshot.Entries.Take(limit))
            {
                json.WriteStartObject();
                json.WriteNumber("rank", entry.Rank);
                json.WriteNumber("votes", entry.Votes);
                json.WriteString("name", entry.Lead.Name);
                json.WriteStartArray("genres");
                foreach (var genre in entry.Lead.Genres) json.WriteNumberValue(genre);
                json.WriteEndArray();
                json.WriteString("affiliation", entry.Affiliation);
                json.WriteStartArray("airings");
                foreach (var airing in entry.Airings)
                {
                    json.WriteStartObject();
                    json.WriteNumber("network_id", airing.Id.NetworkId);
                    json.WriteNumber("service_id", airing.Id.ServiceId);
                    json.WriteNumber("event_id", airing.Id.EventId);
                    json.WriteString("start_at", Iso(airing.StartAt));
                    json.WriteString("end_at", Iso(airing.EndAt));
                    json.WriteString("service_name", airing.ServiceName);
                    json.WriteString("region", Terrestrial.RegionName(airing.Id));
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return buffer.ToArray();
    }

    /// <summary>日本時間の ISO 8601 (<c>2026-11-20T21:00:00+09:00</c>)</summary>
    public static string Iso(DateTimeOffset value) => value.ToOffset(Japan).ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Unix 秒を日本時間の ISO 8601 に</summary>
    public static string Iso(long seconds) => Iso(DateTimeOffset.FromUnixTimeSeconds(seconds));
}

/// <summary>
/// 毎時 0 分に、消す時期を過ぎたものを消し (終わって 8 日たった放送は集計の表に移す)、順位を作り直す。起動したときにも 1 回する。
/// 順位を 1 時間ごとにまとめるのは、1 つの家の送信の前後で数が動いたのを見て、その家の観た番組の組を推し量れないようにするため
/// (家ごとの送る位置は 6 時間に散っているので、1 時間に何軒かの送信が混ざる)。
/// あわせて 30 秒ごとに方針のファイルを見て、変わっていれば読み直し、0 分に読んだ番組を並べ直す (<see cref="RankingBoard.Apply"/>)
/// </summary>
public sealed class RankingWorker(RankingStore store, RankingBoard board, RankingPolicyHolder policy, TimeProvider time, ILogger<RankingWorker> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    bool warned;

    /// <summary><paramref name="now"/> の次の毎時 0 分までの長さ</summary>
    public static TimeSpan UntilNext(DateTimeOffset now)
    {
        var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Offset) + Interval;
        return next - now;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 最初の回も起動 (Kestrel が受け始めるまで) を止めずに、後ろで動かす
        await Task.Yield();
        var due = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            due = Run(due);
            var wait = due - time.GetUtcNow();
            await Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait > Tick ? Tick : wait, time, stoppingToken);
        }
    }

    /// <summary>1 回分 (テストからも呼ぶ)。<paramref name="due"/> を過ぎていれば消す処理と作り直しをする。次に作り直す時刻を返す</summary>
    public DateTimeOffset Run(DateTimeOffset due)
    {
        var changed = false;
        try
        {
            if (policy.Reload() is not null)
            {
                log.LogInformation("ranking policy reloaded");
                warned = false;
                changed = true;
            }
        }
        catch (Exception e) when (e is PolicyException or IOException or UnauthorizedAccessException)
        {
            // 前の方針を使い続ける
            if (!warned) log.LogWarning("ranking policy not reloaded ({Reason})", e is PolicyException p ? p.Message : e.GetType().Name);
            warned = true;
        }

        var now = time.GetUtcNow();
        if (now < due)
        {
            if (changed) board.Apply();
            return due;
        }
        try
        {
            var (marks, airings, tallies, tokens) = store.Cleanup(now);
            log.LogInformation("ranking cleanup: marks={Marks} airings={Airings} tallies={Tallies} tokens={Tokens}", marks, airings, tallies, tokens);
            board.Rebuild();
            log.LogInformation("ranking rebuilt: entries={Entries}", board.Entries.Count);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // 次の回に作り直す。順位は前のものを返し続ける (方針が変わっていれば、並べ直しだけはする)
            log.LogError("ranking rebuild failed ({Type})", e.GetType().Name);
            if (changed) board.Apply();
        }
        return now + UntilNext(now);
    }
}
