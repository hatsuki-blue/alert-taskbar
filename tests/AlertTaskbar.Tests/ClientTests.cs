using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar.Tests;

/// <summary>テスト内で立てるAPIサーバー。</summary>
internal sealed class FakeServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<WebSocket, byte> _sockets = [];
    private readonly Task _loop;

    public FakeServer(int? port = null, string history = "[]")
    {
        Port = port ?? FreePort();
        History = history;
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public int Port { get; }
    public string History { get; }
    public ConcurrentQueue<string> Requests { get; } = [];
    public int Connections { get; private set; }
    public bool RejectSockets { get; set; }
    public Uri SocketUri => new($"ws://127.0.0.1:{Port}/v2/ws");
    public Uri ApiUri => new($"http://127.0.0.1:{Port}/v2/");

    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private async Task AcceptAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }
            if (context.Request.IsWebSocketRequest && RejectSockets)
            {
                context.Response.StatusCode = 429;
                context.Response.Close();
            }
            else if (context.Request.IsWebSocketRequest)
            {
                var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                _sockets[socket] = 0;
                Connections++;
            }
            else
            {
                Requests.Enqueue(context.Request.RawUrl!);
                context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(History));
                context.Response.Close();
            }
        }
    }

    public async Task SendAsync(string text)
    {
        foreach (var socket in _sockets.Keys)
        {
            try
            {
                await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default);
            }
            catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                _sockets.TryRemove(socket, out _);
            }
        }
    }

    /// <summary>サーバー側から接続を閉じる。</summary>
    public async Task DropAllAsync()
    {
        foreach (var socket in _sockets.Keys)
        {
            _sockets.TryRemove(socket, out _);
            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", default);
            }
            catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // すでに切れていた
            }
            socket.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DropAllAsync();
        _listener.Close();
        await _loop;
    }
}

public class ClientTests
{
    private readonly ConcurrentQueue<string> _live = [];
    private readonly ConcurrentQueue<string> _history = [];
    private readonly ConcurrentQueue<FeedState> _states = [];

    private Task WithClientAsync(FakeServer server, TimeSpan lifetime, Func<Task> body) =>
        WithClientAsync(new P2pQuakeClient(server.SocketUri, server.ApiUri) { ConnectionLifetime = lifetime }, body);

    private async Task WithClientAsync(FeedClient client, Func<Task> body)
    {
        using var stop = new CancellationTokenSource();
        using var _ = client;
        client.MessageReceived += m => _live.Enqueue(m.Id);
        client.HistoryReceived += (messages, _) => { foreach (var m in messages) _history.Enqueue(m.Id); };
        client.StateChanged += _states.Enqueue;
        var run = client.RunAsync(stop.Token);
        try
        {
            await body();
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "時間内に条件を満たしませんでした");
    }

    [Fact]
    public async Task ReceivesHistoryAndLiveMessagesAndSkipsBrokenOnes()
    {
        await using var server = new FakeServer(history: $"[{Samples.QuakeJson("h1", "DetailScale")}]");
        await WithClientAsync(server, TimeSpan.FromMinutes(1), async () =>
        {
            await UntilAsync(() => _history.Contains("h1"));
            Assert.Equal("/v2/history?codes=551&codes=556&limit=50", server.Requests.First());
            await server.SendAsync("{ broken");
            await server.SendAsync("""{"code":555,"id":"peers","areas":[]}""");
            await server.SendAsync(Samples.QuakeJson("l1", "ScalePrompt"));
            await UntilAsync(() => _live.Contains("l1"));
            Assert.Equal(["l1"], _live);
        });
    }

    [Fact]
    public async Task ReconnectsAfterServerRestart()
    {
        var port = FakeServer.FreePort();
        var first = new FakeServer(port);
        await WithClientAsync(first, TimeSpan.FromMinutes(1), async () =>
        {
            await UntilAsync(() => _states.Contains(FeedState.Connected));
            await first.DisposeAsync();
            await UntilAsync(() => _states.Contains(FeedState.Disconnected));

            await using var second = new FakeServer(port);
            await UntilAsync(() => second.Connections > 0);
            await UntilAsync(() => _states.Last() == FeedState.Connected);
            await second.SendAsync(Samples.QuakeJson("again", "ScalePrompt"));
            await UntilAsync(() => _live.Contains("again"));
        });
    }

    [Fact]
    public async Task RotatesConnectionWithoutLosingMessages()
    {
        await using var server = new FakeServer();
        await WithClientAsync(server, TimeSpan.FromMilliseconds(250), async () =>
        {
            await UntilAsync(() => server.Connections > 0);
            var sent = new List<string>();
            while (server.Connections < 6)
            {
                var id = $"m{sent.Count}";
                await server.SendAsync(Samples.QuakeJson(id, "ScalePrompt"));
                sent.Add(id);
                await Task.Delay(5);
            }
            await UntilAsync(() => _live.Contains(sent[^1]));
            Assert.Empty(sent.Except(_live));
            Assert.DoesNotContain(FeedState.Disconnected, _states); // 切り替えは切断として扱わない
        });
    }

    private static string WolfxJson(int serial, DateTimeOffset issued, string eventId = "E") => $$"""
        {"type":"jma_eew","EventID":"{{eventId}}","Serial":{{serial}},"AnnouncedTime":"{{issued.ToOffset(TimeSpan.FromHours(9)):yyyy/MM/dd HH:mm:ss}}","Hypocenter":"千葉県東方沖","MaxIntensity":"3","WarnArea":[]}
        """;

    [Fact]
    public async Task WolfxUsesServerClockAndIgnoresReplayedReports()
    {
        // サーバーの時計がこのPCより1時間進んでいても、サーバー基準で新しい速報かどうかを判断する
        var serverNow = DateTimeOffset.UtcNow.AddHours(1);
        await using var server = new FakeServer(history: WolfxJson(9, serverNow.AddDays(-1), "yesterday"));
        var received = new ConcurrentQueue<EewReport>();
        var client = new WolfxClient(server.SocketUri, new Uri(server.ApiUri, "latest"), TimeProvider.System);
        client.MessageReceived += m => received.Enqueue((EewReport)m);
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => _history.Contains("wolfx-yesterday-9"));
            await server.SendAsync($$"""{"type":"heartbeat","timestamp":{{serverNow.ToUnixTimeMilliseconds()}}}""");
            await server.SendAsync(WolfxJson(1, serverNow.AddMinutes(-10), "old"));
            await server.SendAsync("""{"type":"jma_eew","EventID":5,"AnnouncedTime":"broken"}""");
            await server.SendAsync(WolfxJson(2, serverNow));
            await UntilAsync(() => _live.Contains("wolfx-E-2"));
            Assert.Equal(["wolfx-E-2"], _live);
            Assert.InRange((received.Single().ReceivedAt!.Value - serverNow).TotalSeconds, -0.1, 5);
        });
    }

    [Fact]
    public async Task BacksOffWhenServerKeepsClosingConnections()
    {
        await using var server = new FakeServer();
        await WithClientAsync(server, TimeSpan.FromMinutes(1), async () =>
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until)
            {
                await server.DropAllAsync();
                await Task.Delay(20);
            }
            Assert.InRange(server.Connections, 2, 3); // 1秒、2秒、4秒…と間隔が延びる
        });
    }

    [Fact]
    public async Task KeepsCurrentConnectionWhenRotationFails()
    {
        await using var server = new FakeServer();
        await WithClientAsync(server, TimeSpan.FromMilliseconds(200), async () =>
        {
            await UntilAsync(() => server.Connections > 0);
            server.RejectSockets = true; // 接続数の上限などで、新しい接続が断られる
            await Task.Delay(700);
            await server.SendAsync(Samples.QuakeJson("still", "ScalePrompt"));
            await UntilAsync(() => _live.Contains("still"));
            Assert.DoesNotContain(FeedState.Disconnected, _states);
        });
    }
}
