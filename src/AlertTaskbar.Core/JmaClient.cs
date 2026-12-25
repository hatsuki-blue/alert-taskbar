using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace AlertTaskbar.Core;

/// <summary>
/// 気象庁ホームページの公式データ。地震情報と津波の発表を定期的に確認し、ほかの配信元から届いていないものだけを取りに行く。
/// 緊急地震速報は公開されていない。
/// </summary>
/// <param name="hasReport">この地震情報を、ほかの配信元からすでに受け取っているか。別のスレッドから呼ばれる。</param>
public sealed class JmaClient(Uri baseUri, Func<QuakeReportType, DateTimeOffset, DateTimeOffset, bool> hasReport, TimeProvider time) : FeedClient(FeedSource.Jma)
{
    public static readonly Uri DefaultBaseUri = new("https://www.jma.go.jp/bosai/");

    /// <summary>気象庁のサーバーが一覧をキャッシュする時間 (60秒) に合わせる。</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>地震が起きた直後の確認の間隔。</summary>
    public TimeSpan HurryInterval { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>起動直後は、まずほかの配信元の履歴を待ち、足りないものだけを取りに行く。</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(4);

    private static readonly TimeSpan HurryTime = TimeSpan.FromMinutes(5);
    /// <summary>一覧のうち、足りないものがないかを確かめる新しい地震情報の数。</summary>
    private const int MaxQuakes = 15;
    private const int MaxAttempts = 3;

    private readonly SemaphoreSlim _wake = new(0, 1);
    private long? _hurrySince;
    /// <summary>一覧ごとの、処理し終えた版の印 (ETag)。変わっていなければ中身は送られてこない。</summary>
    private readonly ConcurrentDictionary<string, EntityTagHeaderValue> _tags = [];
    /// <summary>くわしい内容の取得に失敗した回数。成功したものは <see cref="MaxAttempts"/> にして、二度と取りに行かない。</summary>
    private readonly ConcurrentDictionary<string, int> _attempts = [];

    /// <summary>地震が起きたようなので、しばらく短い間隔で確認する。どのスレッドから呼んでもよい。</summary>
    public void Hurry()
    {
        lock (_wake)
        {
            var isHurrying = IsHurrying;
            _hurrySince = time.GetTimestamp();
            if (!isHurrying && _wake.CurrentCount == 0) _wake.Release();
        }
    }

    private bool IsHurrying => _hurrySince is { } since && time.GetElapsedTime(since) < HurryTime;

    public override async Task RunAsync(CancellationToken token)
    {
        OnState(FeedState.Connecting);
        await Task.Delay(StartDelay, token);
        while (true)
        {
            // 一方が失敗しても、もう一方は確認する
            var results = await Task.WhenAll(TryAsync(PollQuakesAsync, token), TryAsync(PollTsunamiAsync, token));
            OnState(results.All(ok => ok) ? FeedState.Connected : FeedState.Disconnected);
            bool isHurrying;
            lock (_wake) isHurrying = IsHurrying;
            await _wake.WaitAsync(isHurrying ? HurryInterval : Interval, token);
        }
    }

    private async Task<bool> TryAsync(Func<CancellationToken, Task> poll, CancellationToken token)
    {
        try
        {
            await poll(token);
            return true;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Trace.WriteLine($"{Source}: {e.Message}");
            return false;
        }
    }

    private Task PollQuakesAsync(CancellationToken token) => PollAsync("quake", entries =>
    [
        // 臨時情報は、種類ごとに最新のものだけでよい
        .. entries.Where(e => e.SpecialKind is not null).GroupBy(e => e.SpecialKind).Select(g => g.MaxBy(e => e.IssuedAt)!),
        .. entries.Where(e => e.QuakeType is not null && !e.IsCancelled).OrderByDescending(e => e.IssuedAt).Take(MaxQuakes)
            .Where(e => !hasReport(e.QuakeType!.Value, e.OccurredAt, e.IssuedAt)),
    ], (entry, json) => entry.SpecialKind is null ? JmaParser.ParseQuake(entry, json) : JmaParser.ParseSpecial(entry, json), token);

    // 津波の発表には毎回すべての予報区が入っているので、最新の1件だけでよい
    private Task PollTsunamiAsync(CancellationToken token) => PollAsync("tsunami", entries =>
        entries.Where(e => e.IsTsunamiWarning).MaxBy(e => e.IssuedAt) is { } latest ? [latest] : [], JmaParser.ParseTsunami, token);

    private async Task PollAsync(string kind, Func<IReadOnlyList<JmaEntry>, IReadOnlyList<JmaEntry>> choose,
        Func<JmaEntry, string, FeedMessage?> parse, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, $"{kind}/data/list.json"));
        if (_tags.TryGetValue(kind, out var tag)) request.Headers.IfNoneMatch.Add(tag);
        using var response = await Http.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotModified) return;
        response.EnsureSuccessStatusCode();

        var now = ServerTime(response);
        var entries = JmaParser.ParseList(await response.Content.ReadAsStringAsync(token));
        var messages = new List<FeedMessage>();
        var isComplete = true;
        foreach (var entry in choose(entries))
        {
            var attempts = _attempts.GetValueOrDefault(entry.Path);
            if (attempts >= MaxAttempts) continue;
            try
            {
                var json = await Http.GetStringAsync(new Uri(baseUri, $"{kind}/data/{Uri.EscapeDataString(entry.Path)}"), token);
                if (parse(entry, json) is { } message) messages.Add(message);
                _attempts[entry.Path] = MaxAttempts;
            }
            catch (Exception e) when (!token.IsCancellationRequested && IsFetchFailure(e))
            {
                Trace.WriteLine($"{Source}: {entry.Path} を取得できませんでした: {e.Message}");
                _attempts[entry.Path] = attempts + 1;
                isComplete = false;
            }
        }
        if (messages.Count > 0) OnHistory(messages, now);
        // 取れなかったものがあれば、一覧が変わっていなくても次の確認でもう一度試す
        if (isComplete && response.Headers.ETag is { } etag) _tags[kind] = etag;
        else _tags.TryRemove(kind, out _);
    }
}
