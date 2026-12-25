using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace AlertTaskbar.Core;

public enum FeedState { Connecting, Connected, Disconnected }

/// <summary>P2P地震情報 JSON API v2 (https://www.p2pquake.net/develop/json_api_v2/) の受信クライアント。</summary>
public sealed class P2pQuakeClient(Uri socketUri, Uri apiBaseUri) : IDisposable
{
    public static readonly Uri DefaultSocketUri = new("wss://api.p2pquake.net/v2/ws");
    public static readonly Uri DefaultApiBaseUri = new("https://api.p2pquake.net/v2/");

    /// <summary>サーバーは10分で接続を切るため、その前に次の接続へ切り替えて受信の空白をなくす。</summary>
    public TimeSpan ConnectionLifetime { get; init; } = TimeSpan.FromMinutes(9);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(15);
    private const int MaxMessageBytes = 8 * 1024 * 1024;

    private readonly HttpClient _http = new() { Timeout = ConnectTimeout };

    public event Action<FeedMessage>? MessageReceived;
    /// <summary>接続直後に取得した履歴と、そのときのサーバー時刻。</summary>
    public event Action<IReadOnlyList<FeedMessage>, DateTimeOffset>? HistoryReceived;
    public event Action<FeedState>? StateChanged;

    public async Task RunAsync(CancellationToken token)
    {
        var failures = 0;
        ClientWebSocket? current = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task? receiving = null;
                try
                {
                    if (current is null)
                    {
                        StateChanged?.Invoke(FeedState.Connecting);
                        current = await ConnectAsync(token);
                    }
                    failures = 0;
                    receiving = ReceiveAsync(current, token);
                    StateChanged?.Invoke(FeedState.Connected);
                    await FetchHistoryAsync(token);

                    if (await Task.WhenAny(receiving, Task.Delay(ConnectionLifetime, token)) == receiving)
                    {
                        await receiving;
                        throw new WebSocketException("サーバーから切断されました");
                    }

                    var next = await ConnectAsync(token);
                    Discard(current, receiving);
                    current = next;
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    Trace.WriteLine($"feed: {e.Message}");
                    if (current is not null) Discard(current, receiving);
                    current = null;
                    StateChanged?.Invoke(FeedState.Disconnected);
                    // 1回目は即時に近い再接続、以降は間隔を延ばす
                    var delay = TimeSpan.FromSeconds(Math.Min(MaxRetryDelay.TotalSeconds, Math.Pow(2, failures++)));
                    await Task.Delay(delay, token);
                }
            }
        }
        finally
        {
            current?.Dispose();
        }
    }

    private static void Discard(ClientWebSocket socket, Task? receiving)
    {
        socket.Dispose();
        // 破棄に伴う受信側の例外は無視する
        receiving?.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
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
                if (MessageParser.Parse(text) is { } parsed) MessageReceived?.Invoke(parsed);
            }
            catch (JsonException e)
            {
                Trace.WriteLine($"feed: 解析できない情報を無視しました: {e.Message}");
            }
        }
    }

    private async Task FetchHistoryAsync(CancellationToken token)
    {
        try
        {
            using var response = await _http.GetAsync(new Uri(apiBaseUri, "history?codes=551&codes=556&limit=50"), token);
            response.EnsureSuccessStatusCode();
            var messages = MessageParser.ParseHistory(await response.Content.ReadAsStringAsync(token));
            HistoryReceived?.Invoke(messages, response.Headers.Date ?? DateTimeOffset.UtcNow);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // 履歴が取れなくてもリアルタイム受信は続ける
            Trace.WriteLine($"history: {e.Message}");
        }
    }

    public void Dispose() => _http.Dispose();
}
