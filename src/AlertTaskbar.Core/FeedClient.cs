using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace AlertTaskbar.Core;

public enum FeedState { Connecting, Connected, Disconnected }

/// <summary>WebSocket での常時接続。切れたら自動でつなぎ直し、つなぐたびに直前の情報を取りに行く。</summary>
public abstract class FeedClient(FeedSource source, Uri socketUri) : IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(15);
    /// <summary>これより長く続いた接続は、正常だったとみなす。</summary>
    private static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(30);
    private const int MaxMessageBytes = 8 * 1024 * 1024;

    protected HttpClient Http { get; } = new() { Timeout = ConnectTimeout };

    public FeedSource Source => source;

    /// <summary>
    /// この時間ごとに新しい接続へ切り替える。長時間の接続が黙って配信対象から外れていても、
    /// 気づかないまま待ち続けることを防ぐ。
    /// </summary>
    public TimeSpan ConnectionLifetime { get; init; } = TimeSpan.FromMinutes(30);

    public event Action<FeedMessage>? MessageReceived;
    /// <summary>接続直後に取得した直前の情報と、そのときのサーバー時刻。</summary>
    public event Action<IReadOnlyList<FeedMessage>, DateTimeOffset>? HistoryReceived;
    public event Action<FeedState>? StateChanged;

    /// <summary>届いた1件を解析する。表示に関係ない情報なら null。</summary>
    protected abstract FeedMessage? Parse(string text);

    protected abstract Task<(IReadOnlyList<FeedMessage> Messages, DateTimeOffset ServerNow)> FetchHistoryAsync(CancellationToken token);

    public async Task RunAsync(CancellationToken token)
    {
        var failures = 0;
        while (true)
        {
            StateChanged?.Invoke(FeedState.Connecting);
            var startedAt = Stopwatch.GetTimestamp();
            try
            {
                await StayConnectedAsync(token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Trace.WriteLine($"{source}: {e.Message}");
            }
            token.ThrowIfCancellationRequested();
            StateChanged?.Invoke(FeedState.Disconnected);
            // 1回目はすぐに、続けて失敗したら間隔を延ばしてつなぎ直す。
            // つながった直後に切られるのが続くときも、配信元に負担をかけないよう間隔を延ばす
            if (Stopwatch.GetElapsedTime(startedAt) > StableConnection) failures = 0;
            var delay = TimeSpan.FromSeconds(Math.Min(MaxRetryDelay.TotalSeconds, Math.Pow(2, failures++)));
            await Task.Delay(delay, token);
        }
    }

    /// <summary>接続が切れるまで受信を続ける。</summary>
    private async Task StayConnectedAsync(CancellationToken token)
    {
        var current = await ConnectAsync(token);
        try
        {
            while (true)
            {
                var receiving = ReceiveAsync(current, token);
                StateChanged?.Invoke(FeedState.Connected);
                await LoadHistoryAsync(token);

                ClientWebSocket? next = null;
                while (next is null)
                {
                    if (await Task.WhenAny(receiving, Task.Delay(ConnectionLifetime, token)) == receiving)
                    {
                        await receiving;
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        // 新しい方がつながってから古い方を閉じ、受信の空白を作らない
                        next = await ConnectAsync(token);
                    }
                    catch (Exception e) when (!token.IsCancellationRequested)
                    {
                        // 切り替えに失敗しても、今の接続が生きている限りそのまま使う
                        Trace.WriteLine($"{source}: 切り替えを見送りました: {e.Message}");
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
            // 応答のない接続 (スリープ復帰後など) を早く見つけて再接続する
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(socketUri, timeout.Token);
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
                if (Parse(text) is { } parsed) MessageReceived?.Invoke(parsed);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
            {
                // 1件が壊れていても受信は続ける
                Trace.WriteLine($"{source}: 解析できない情報を無視しました: {e.Message}");
            }
        }
    }

    private async Task LoadHistoryAsync(CancellationToken token)
    {
        try
        {
            var (messages, serverNow) = await FetchHistoryAsync(token);
            HistoryReceived?.Invoke(messages, serverNow);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // 直前の情報が取れなくてもリアルタイム受信は続ける
            Trace.WriteLine($"{source}: 直前の情報を取得できませんでした: {e.Message}");
        }
    }

    /// <summary>応答を作ったときのサーバー時刻。途中のキャッシュに置かれていた時間も足す。</summary>
    protected static DateTimeOffset ServerTime(HttpResponseMessage response) =>
        response.Headers.Date is { } date ? date + (response.Headers.Age ?? TimeSpan.Zero) : DateTimeOffset.UtcNow;

    public void Dispose()
    {
        Http.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>P2P地震情報 JSON API v2 (https://www.p2pquake.net/develop/json_api_v2/)。地震情報と、緊急地震速報の警報。</summary>
public sealed class P2pQuakeClient(Uri socketUri, Uri apiBaseUri) : FeedClient(FeedSource.P2pQuake, socketUri)
{
    public static readonly Uri DefaultSocketUri = new("wss://api.p2pquake.net/v2/ws");
    public static readonly Uri DefaultApiBaseUri = new("https://api.p2pquake.net/v2/");

    protected override FeedMessage? Parse(string text) => MessageParser.Parse(text);

    protected override async Task<(IReadOnlyList<FeedMessage>, DateTimeOffset)> FetchHistoryAsync(CancellationToken token)
    {
        using var response = await Http.GetAsync(new Uri(apiBaseUri, "history?codes=551&codes=556&limit=50"), token);
        response.EnsureSuccessStatusCode();
        return (MessageParser.ParseHistory(await response.Content.ReadAsStringAsync(token)), ServerTime(response));
    }
}

/// <summary>Wolfx Project (https://wolfx.jp/) の緊急地震速報。予報を含むすべての報が届く。</summary>
public sealed class WolfxClient(Uri socketUri, Uri latestUri, TimeProvider time) : FeedClient(FeedSource.Wolfx, socketUri)
{
    public static readonly Uri DefaultSocketUri = new("wss://ws-api.wolfx.jp/jma_eew");
    public static readonly Uri DefaultLatestUri = new("https://api.wolfx.jp/jma_eew.json");

    /// <summary>生存確認で知らされたサーバー時刻と、それを受け取った時点。</summary>
    private (DateTimeOffset ServerTime, long Timestamp)? _clock;

    private DateTimeOffset? ServerNow => _clock is { } c ? c.ServerTime + time.GetElapsedTime(c.Timestamp) : null;

    protected override FeedMessage? Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        if (WolfxParser.ParseHeartbeat(document.RootElement) is { } serverTime)
        {
            _clock = (serverTime, time.GetTimestamp());
            return null;
        }
        var now = ServerNow ?? time.GetUtcNow();
        var report = WolfxParser.ParseEew(document.RootElement, now);
        // 過去の速報が送り直されても、今の速報として扱わない
        return report is null || now - report.IssuedAt > QuakeMonitor.EewFreshness ? null : report;
    }

    protected override async Task<(IReadOnlyList<FeedMessage>, DateTimeOffset)> FetchHistoryAsync(CancellationToken token)
    {
        using var response = await Http.GetAsync(latestUri, token);
        response.EnsureSuccessStatusCode();
        var now = ServerNow ?? ServerTime(response);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return (WolfxParser.ParseEew(document.RootElement, now) is { } report ? [report] : [], now);
    }
}
