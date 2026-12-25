using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace AlertTaskbar.Core;

public enum FeedState { Connecting, Connected, Disconnected }

/// <summary>1つの配信元からの受信。イベントは受信処理のスレッドで発生する。</summary>
public abstract class FeedClient(FeedSource source) : IDisposable
{
    protected static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    protected const int MaxMessageBytes = 8 * 1024 * 1024;

    protected HttpClient Http { get; } = new(new ArrivalRecorder())
    {
        Timeout = ConnectTimeout,
        MaxResponseContentBufferSize = MaxMessageBytes,
    };

    public FeedSource Source => source;

    public event Action<FeedMessage>? MessageReceived;
    /// <summary>あとから取りに行った情報と、そのときのサーバー時刻。古いものも含む。</summary>
    public event Action<IReadOnlyList<FeedMessage>, DateTimeOffset>? HistoryReceived;
    public event Action<FeedState>? StateChanged;

    /// <summary>止められるまで受信を続ける。</summary>
    public abstract Task RunAsync(CancellationToken token);

    /// <summary>ネットワークが変わったときなどに、待たずに受信し直す。どのスレッドから呼んでもよい。</summary>
    public abstract void Refresh();

    protected void OnMessage(FeedMessage message) => MessageReceived?.Invoke(message);
    protected void OnHistory(IReadOnlyList<FeedMessage> messages, DateTimeOffset serverNow) => HistoryReceived?.Invoke(messages, serverNow);
    protected void OnState(FeedState state) => StateChanged?.Invoke(state);

    /// <summary>届いた内容が壊れているときに起きる例外。</summary>
    protected static bool IsMalformed(Exception e) =>
        e is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException;

    /// <summary>1つのファイルの取得に失敗したか、中身が壊れていたときの例外。</summary>
    protected static bool IsFetchFailure(Exception e) => IsMalformed(e) || e is HttpRequestException or OperationCanceledException;

    /// <summary>今のサーバー時刻。途中のキャッシュに置かれていた時間と、切り捨てられている秒未満の平均を足す。</summary>
    protected static DateTimeOffset ServerTime(HttpResponseMessage response)
    {
        if (response.Headers.Date is not { } date) return DateTimeOffset.UtcNow;
        var sinceArrival = response.RequestMessage?.Options.TryGetValue(ArrivalRecorder.ArrivedAt, out var at) == true ? Stopwatch.GetElapsedTime(at) : TimeSpan.Zero;
        return date + (response.Headers.Age ?? TimeSpan.Zero) + TimeSpan.FromSeconds(0.5) + sinceArrival;
    }

    /// <summary>応答の先頭が届いた時点を記録する。回線が遅くて本文の受信に時間がかかっても、サーバー時刻を正しく求めるために使う。</summary>
    private sealed class ArrivalRecorder() : DelegatingHandler(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        public static readonly HttpRequestOptionsKey<long> ArrivedAt = new("ArrivedAt");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            request.Options.Set(ArrivedAt, Stopwatch.GetTimestamp());
            return response;
        }
    }

    public void Dispose()
    {
        Http.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>配信元のサーバーの時計。PCの時計がずれていても、到達までの秒数や情報の新しさを正しく判断するために使う。</summary>
public sealed class ServerClock(TimeProvider time)
{
    private sealed record Reading(DateTimeOffset ServerTime, long Timestamp, bool IsExact);

    /// <summary>受信と取得の別々のスレッドから使うので、時刻とその時点を1つの参照にまとめて差し替える。</summary>
    private volatile Reading? _reading;

    /// <summary>今のサーバー時刻。まだ知らされていなければ null。</summary>
    public DateTimeOffset? Now => _reading is { } r ? r.ServerTime + time.GetElapsedTime(r.Timestamp) : null;

    /// <param name="isExact">秒より細かい時刻か。秒までしか分からない時刻では、細かい時刻を上書きしない。</param>
    public void Set(DateTimeOffset serverTime, bool isExact)
    {
        if (isExact || _reading is not { IsExact: true }) _reading = new Reading(serverTime, time.GetTimestamp(), isExact);
    }
}

/// <summary>WebSocket での常時接続。切れたら自動でつなぎ直し、つなぐたびに直前の情報を取りに行く。</summary>
/// <param name="socketUri">接続先。接続のたびに決める配信元では null にして <see cref="PrepareAsync"/> で決める。</param>
public abstract class SocketFeedClient(FeedSource source, Uri? socketUri) : FeedClient(source)
{
    /// <summary>つなぎ直しを続けて失敗したときの、間隔の上限。</summary>
    protected virtual TimeSpan MaxRetryDelay => TimeSpan.FromSeconds(15);
    /// <summary>切り替えのとき、新しい接続と古い接続を一瞬だけ同時に使ってよいか。</summary>
    protected virtual bool AllowsOverlap => true;
    /// <summary>安定していた接続が切れたとき、つなぎ直すまでに待つ時間。</summary>
    protected virtual TimeSpan FirstRetryDelay => TimeSpan.Zero;
    /// <summary>応答のない接続を見つけるための、呼びかけの間隔と応答を待つ時間。大地震の直後は回線が混むので、短くしすぎない。</summary>
    protected virtual (TimeSpan Interval, TimeSpan Timeout) KeepAlive => (TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    /// <summary>これより長く続いた接続は、正常だったとみなす。</summary>
    private static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(30);

    /// <summary><see cref="Refresh"/> で、つなぎ直しの待ち時間や次の切り替えまでの時間を打ち切る。</summary>
    private readonly SemaphoreSlim _refresh = new(0, 1);
    /// <summary>接続を試している最中なら、それをやめさせるもの。</summary>
    private CancellationTokenSource? _connecting;

    /// <summary>
    /// この時間ごとに新しい接続へ切り替える。長時間の接続が黙って配信対象から外れていても、
    /// 気づかないまま待ち続けることを防ぐ。
    /// </summary>
    public TimeSpan ConnectionLifetime { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>届いた1件の電文を解析する。表示に関係ない電文なら空。</summary>
    protected abstract IReadOnlyList<FeedMessage> Parse(string text);

    /// <summary>接続する前に出ていた情報を取りに行き、<see cref="FeedClient.HistoryReceived"/> で知らせる。</summary>
    protected abstract Task FetchHistoryAsync(CancellationToken token);

    public override void Refresh()
    {
        lock (_refresh)
        {
            if (_refresh.CurrentCount == 0) _refresh.Release();
            // 前のネットワークで始めた接続の返事を待ち続けず、すぐに試し直す
            _connecting?.Cancel();
        }
    }

    public override async Task RunAsync(CancellationToken token)
    {
        var failures = 0;
        while (true)
        {
            OnState(FeedState.Connecting);
            var startedAt = Stopwatch.GetTimestamp();
            try
            {
                await StayConnectedAsync(token);
            }
            catch (Exception e) when (!token.IsCancellationRequested && !IsFatal(e))
            {
                Trace.WriteLine($"{Source}: {e.Message}");
            }
            token.ThrowIfCancellationRequested();
            OnState(FeedState.Disconnected);
            // 安定していた接続が切れたら、すぐにつなぎ直す。続けて失敗したら間隔を延ばす。
            // つながった直後に切られるのが続くときも、配信元に負担をかけないよう間隔を延ばす
            var wasStable = Stopwatch.GetElapsedTime(startedAt) > StableConnection;
            if (wasStable) failures = 0;
            var delay = wasStable ? FirstRetryDelay : TimeSpan.FromSeconds(Math.Min(MaxRetryDelay.TotalSeconds, Math.Pow(2, failures++)));
            if (delay > TimeSpan.Zero) await WaitBeforeRetryAsync(delay, token);
        }
    }

    /// <summary>次につなぎ直すまで待つ。<see cref="Refresh"/> が呼ばれたら、待つのをやめる。</summary>
    protected virtual Task WaitBeforeRetryAsync(TimeSpan delay, CancellationToken token) => _refresh.WaitAsync(delay, token);

    /// <summary>つなぎ直しても直らない失敗か。そうなら受信を終える。</summary>
    protected virtual bool IsFatal(Exception e) => false;

    /// <summary>接続先を決め、認証など接続に必要な設定をする。</summary>
    protected virtual Task<Uri> PrepareAsync(ClientWebSocketOptions options, CancellationToken token) =>
        Task.FromResult(socketUri ?? throw new InvalidOperationException("接続先が決まっていません"));

    /// <summary>接続が切れるまで受信を続ける。</summary>
    private async Task StayConnectedAsync(CancellationToken token)
    {
        var current = await ConnectAsync(token);
        try
        {
            while (true)
            {
                var receiving = ReceiveAsync(current, token);
                OnState(FeedState.Connected);
                // 取得に時間がかかっている間も、接続が切れたらすぐ気づけるように、終わるのを待たない
                _ = LoadHistoryAsync(token);

                ClientWebSocket? next = null;
                while (next is null)
                {
                    if (!await WaitForRenewalAsync(receiving, token))
                    {
                        await receiving;
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    // 今の接続を閉じて、つなぎ直しに任せる
                    if (!AllowsOverlap) return;
                    try
                    {
                        // 新しい方がつながってから古い方を閉じ、受信の空白を作らない
                        next = await ConnectAsync(token);
                    }
                    catch (Exception e) when (!token.IsCancellationRequested && !IsFatal(e))
                    {
                        // 切り替えに失敗しても、今の接続が生きている限りそのまま使う
                        Trace.WriteLine($"{Source}: 切り替えを見送りました: {e.Message}");
                    }
                }
                Discard(current, receiving);
                current = next;
            }
        }
        finally
        {
            current.Dispose();
        }
    }

    /// <summary>接続を切り替える時期が来たら true、その前に受信が終わったら false。</summary>
    private async Task<bool> WaitForRenewalAsync(Task receiving, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var isFinished = await Task.WhenAny(receiving, _refresh.WaitAsync(ConnectionLifetime, stop.Token)) == receiving;
        // 残った待ち受けが、次の合図を横取りしないようにする
        stop.Cancel();
        return !isFinished;
    }

    private static void Discard(ClientWebSocket socket, Task receiving)
    {
        socket.Dispose();
        // 破棄に伴う受信側の例外は無視する
        receiving.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task<ClientWebSocket> ConnectAsync(CancellationToken token)
    {
        var socket = new ClientWebSocket();
        try
        {
            (socket.Options.KeepAliveInterval, socket.Options.KeepAliveTimeout) = KeepAlive;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ConnectTimeout);
            lock (_refresh) _connecting = timeout;
            try
            {
                await socket.ConnectAsync(await PrepareAsync(socket.Options, timeout.Token), timeout.Token);
            }
            finally
            {
                lock (_refresh) _connecting = null;
            }
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task ReceiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (result.MessageType == WebSocketMessageType.Close) return;
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxMessageBytes) throw new InvalidDataException("メッセージが大きすぎます");
            if (!result.EndOfMessage) continue;

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            try
            {
                foreach (var parsed in Parse(text)) OnMessage(parsed);
            }
            catch (Exception e) when (IsMalformed(e))
            {
                // 1件が壊れていても受信は続ける
                Trace.WriteLine($"{Source}: 解析できない情報を無視しました: {e.Message}");
            }
        }
    }

    private async Task LoadHistoryAsync(CancellationToken token)
    {
        try
        {
            await FetchHistoryAsync(token);
        }
        catch (Exception e)
        {
            // 直前の情報が取れなくてもリアルタイム受信は続ける
            Trace.WriteLine($"{Source}: 直前の情報を取得できませんでした: {e.Message}");
        }
    }

    /// <summary>直前の情報が取れなかったとき、もう一度取りに行くまでの時間。大地震の直後は配信元が混み合うことがある。</summary>
    public IReadOnlyList<TimeSpan> HistoryRetryDelays { get; init; } = [.. new[] { 3, 10, 30 }.Select(s => TimeSpan.FromSeconds(s))];

    /// <summary>直前の情報を1種類取りに行く。取れなければ、少し待って取り直す。</summary>
    protected async Task RetryAsync(Func<Task> fetch, CancellationToken token)
    {
        foreach (var delay in HistoryRetryDelays)
        {
            try
            {
                await fetch();
                return;
            }
            catch (Exception e) when (!token.IsCancellationRequested && IsFetchFailure(e))
            {
                Trace.WriteLine($"{Source}: {e.Message}");
            }
            await Task.Delay(delay, token);
        }
        await fetch();
    }
}

/// <summary>
/// P2P地震情報 JSON API v2 (https://www.p2pquake.net/develop/json_api_v2/)。
/// 地震情報、緊急地震速報の警報、津波警報・注意報、利用者からの揺れの報告。
/// </summary>
public sealed class P2pQuakeClient(Uri socketUri, Uri apiBaseUri, TimeProvider time) : SocketFeedClient(FeedSource.P2pQuake, socketUri)
{
    public static readonly Uri DefaultSocketUri = new("wss://api.p2pquake.net/v2/ws");
    public static readonly Uri DefaultApiBaseUri = new("https://api.p2pquake.net/v2/");

    /// <summary>配信された時刻からこれより長くかかって届いたら、途中で滞っていたとみなす。</summary>
    private static readonly TimeSpan UsualDelay = TimeSpan.FromSeconds(2);

    private readonly ServerClock _clock = new(time);

    protected override IReadOnlyList<FeedMessage> Parse(string text) => MessageParser.Parse(text) switch
    {
        null => [],
        // 回線の詰まりやスリープで滞っていた速報は、そのぶん到達までの時間を短くする。古すぎるものは、今の速報として扱わない
        EewReport { ReceivedAt: { } sentAt } eew when _clock.Now is { } now && now - sentAt > UsualDelay =>
            now - (eew.IssuedAt ?? sentAt) <= QuakeMonitor.EewFreshness ? [eew with { ReceivedAt = now }] : [],
        var message => [message],
    };

    protected override Task FetchHistoryAsync(CancellationToken token) => RetryAsync(async () =>
    {
        using var response = await Http.GetAsync(new Uri(apiBaseUri, "history?codes=551&codes=552&codes=556&limit=50"), token);
        response.EnsureSuccessStatusCode();
        _clock.Set(ServerTime(response), isExact: false);
        OnHistory(MessageParser.ParseHistory(await response.Content.ReadAsStringAsync(token)), _clock.Now!.Value);
    }, token);
}

/// <summary>
/// Wolfx Project (https://wolfx.jp/) の全種類をまとめた配信。
/// 予報を含むすべての緊急地震速報と、地震情報、津波警報・注意報、南海トラフ地震臨時情報など。
/// </summary>
/// <param name="hasReport">この地震情報を、ほかの配信元からすでに受け取っているか。別のスレッドから呼ばれる。</param>
public sealed class WolfxClient(Uri socketUri, Uri apiBaseUri, Func<QuakeReportType, DateTimeOffset, DateTimeOffset?, bool> hasReport, TimeProvider time)
    : SocketFeedClient(FeedSource.Wolfx, socketUri)
{
    public static readonly Uri DefaultSocketUri = new("wss://ws-api.wolfx.jp/all_eew");
    public static readonly Uri DefaultApiBaseUri = new("https://api.wolfx.jp/");

    private readonly ServerClock _clock = new(time);

    protected override IReadOnlyList<FeedMessage> Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        switch (MessageParser.Text(root, "type"))
        {
            case "heartbeat":
                if (WolfxParser.ParseHeartbeat(root) is { } serverTime) _clock.Set(serverTime, isExact: true);
                return [];
            case "jma_eew":
                var now = _clock.Now ?? time.GetUtcNow();
                // 過去の速報が送り直されても、今の速報として扱わない
                return WolfxParser.ParseEew(root, now) is { } eew && now - eew.IssuedAt <= QuakeMonitor.EewFreshness ? [eew] : [];
            case "jma_tsunami":
                return WolfxParser.ParseTsunami(root) is { } tsunami ? [tsunami] : [];
            case "jma_special_eq":
                return [.. WolfxParser.ParseSpecials(root)];
            case "jma_eqlist":
                // この一覧には各地の震度がないので、P2P地震情報からまだ届いていなければ、くわしいデータを取りに行く
                var head = WolfxParser.ParseListHead(root);
                if (!IsReceived(head)) RequestQuakes(head);
                return [new QuakeHint()];
            default:
                // 中国の地震情報など、使わない種類
                return [];
        }
    }

    // それぞれ届いたものから順に知らせ、どれかが取れなくてもほかは使えるようにする
    protected override Task FetchHistoryAsync(CancellationToken token) => Task.WhenAll(
        LoadAsync("jma_eew.json", (root, now) => WolfxParser.ParseEew(root, now) is { } eew ? [eew] : [], token),
        LoadAsync("jma_tsunami.json", (root, _) => WolfxParser.ParseTsunami(root) is { } tsunami ? [tsunami] : [], token),
        LoadAsync("jma_special_eq.json", (root, _) => [.. WolfxParser.ParseSpecials(root)], token));

    private Task LoadAsync(string path, Func<JsonElement, DateTimeOffset, IReadOnlyList<FeedMessage>> parse, CancellationToken token) => RetryAsync(async () =>
    {
        using var response = await Http.GetAsync(new Uri(apiBaseUri, path), token);
        response.EnsureSuccessStatusCode();
        _clock.Set(ServerTime(response), isExact: false);
        var now = _clock.Now!.Value;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        OnHistory(parse(document.RootElement, now), now);
    }, token);

    /// <summary>くわしいデータに反映されるのを待って確かめ直す間隔。</summary>
    public IReadOnlyList<TimeSpan> QuakeRetryDelays { get; init; } = [.. new[] { 0, 1, 1.5, 2, 3, 5, 10 }.Select(TimeSpan.FromSeconds)];

    private readonly SemaphoreSlim _quakeRequest = new(1, 1);
    private EntityTagHeaderValue? _quakeTag;
    private readonly Lock _lock = new();
    private bool _isQuakeRequested;
    /// <summary>更新の知らせにあった地震。くわしいデータにこれが入るまで確かめ直す。</summary>
    private (QuakeReportType Type, DateTimeOffset OccurredAt)? _wanted;

    private bool IsReceived((QuakeReportType Type, DateTimeOffset OccurredAt)? quake) =>
        quake is { } q && hasReport(q.Type, q.OccurredAt, null);

    /// <summary>各地の震度を含む地震情報のうち、ほかの配信元から届いていないものを取りに行く。どのスレッドから呼んでもよい。</summary>
    public void RequestQuakes() => RequestQuakes(null);

    private void RequestQuakes((QuakeReportType, DateTimeOffset)? wanted)
    {
        lock (_lock) (_isQuakeRequested, _wanted) = (true, wanted ?? _wanted);
        _ = Task.Run(LoadQuakesAsync);
    }

    private async Task LoadQuakesAsync()
    {
        // 取りに行っている間に次の合図が来たら、終わってからもう一度確かめる
        if (!await _quakeRequest.WaitAsync(0)) return;
        try
        {
            while (true)
            {
                (QuakeReportType, DateTimeOffset)? wanted;
                lock (_lock)
                {
                    if (!_isQuakeRequested) return;
                    (wanted, _isQuakeRequested, _wanted) = (_wanted, false, null);
                }
                foreach (var delay in QuakeRetryDelays)
                {
                    await Task.Delay(delay);
                    // 待っている間にほかの配信元から届いたら、もう要らない
                    if (IsReceived(wanted) || await TryLoadQuakesAsync(wanted)) break;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // 受信を終えた
        }
        finally
        {
            _quakeRequest.Release();
        }
        // 終わる直前に来た要求を取りこぼさない
        bool isRequested;
        lock (_lock) isRequested = _isQuakeRequested;
        if (isRequested) await LoadQuakesAsync();
    }

    /// <returns>取得できて、<paramref name="wanted"/> の地震が入っていれば true。</returns>
    private async Task<bool> TryLoadQuakesAsync((QuakeReportType Type, DateTimeOffset OccurredAt)? wanted)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiBaseUri, "jma_earthquake_detail.json"));
            if (_quakeTag is { } tag) request.Headers.IfNoneMatch.Add(tag);
            using var response = await Http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotModified) return wanted is null;
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var quakes = WolfxParser.ParseQuakes(document.RootElement).ToList();
            _quakeTag = response.Headers.ETag;
            var missing = quakes.Where(q => !hasReport(q.Type, q.OccurredAt, q.IssuedAt)).ToList();
            if (missing.Count > 0) OnHistory(missing, _clock.Now ?? ServerTime(response));
            return wanted is not { } w || quakes.Any(q => q.Type == w.Type && q.OccurredAt == w.OccurredAt);
        }
        catch (Exception e) when (IsFetchFailure(e) && e is not ObjectDisposedException)
        {
            Trace.WriteLine($"{Source}: 地震情報を取得できませんでした: {e.Message}");
            return false;
        }
    }
}
