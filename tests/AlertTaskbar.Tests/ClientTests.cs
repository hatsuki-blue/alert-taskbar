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
            if (context.Request.IsWebSocketRequest)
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

    public void DropAll()
    {
        foreach (var socket in _sockets.Keys)
        {
            _sockets.TryRemove(socket, out _);
            socket.Abort();
        }
    }

    public async ValueTask DisposeAsync()
    {
        DropAll();
        _listener.Close();
        await _loop;
    }
}

public class ClientTests
{
    private readonly ConcurrentQueue<string> _live = [];
    private readonly ConcurrentQueue<string> _history = [];
    private readonly ConcurrentQueue<FeedState> _states = [];

    private async Task WithClientAsync(FakeServer server, TimeSpan lifetime, Func<Task> body)
    {
        using var stop = new CancellationTokenSource();
        using var client = new P2pQuakeClient(server.SocketUri, server.ApiUri) { ConnectionLifetime = lifetime };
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
}
