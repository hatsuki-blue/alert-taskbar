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
    private readonly HttpListener _listener;
    private readonly ConcurrentDictionary<WebSocket, byte> _sockets = [];
    private readonly Task _loop;

    public FakeServer(int? port = null, string history = "[]")
    {
        History = history;
        for (var attempt = 0; ; attempt++)
        {
            Port = port ?? FreePort();
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            try
            {
                _listener.Start();
                break;
            }
            catch (HttpListenerException) when (port is null && attempt < 10)
            {
                // 空いていた番号を、同時に動いている別のテストに先に使われた
            }
        }
        _loop = Task.Run(AcceptAsync);
    }

    public int Port { get; }
    public string History { get; }
    public ConcurrentQueue<string> Requests { get; } = [];
    /// <summary>パスの終わりごとの応答。ここにないものには <see cref="History"/> を返す。null なら 500 を返す。</summary>
    public ConcurrentDictionary<string, string?> Files { get; } = [];
    public int Connections { get; private set; }
    public bool RejectSockets { get; set; }
    /// <summary>WebSocket ではない要求への応答を、これだけ遅らせる。</summary>
    public TimeSpan Delay { get; set; }
    /// <summary>指定すると、このトークンが付いていない要求を断る。</summary>
    public string? Token { get; set; }
    /// <summary>応答に付ける Cache-Control と Age。</summary>
    public (string CacheControl, int Age)? CacheHeaders { get; set; }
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
            if (Token is not null && context.Request.Headers["Authorization"] != "Bearer " + Token)
            {
                Requests.Enqueue(context.Request.RawUrl!);
                context.Response.StatusCode = 401;
                context.Response.Close();
            }
            else if (context.Request.IsWebSocketRequest && RejectSockets)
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
                if (Delay > TimeSpan.Zero) _ = Task.Delay(Delay).ContinueWith(_ => Respond(context));
                else Respond(context);
            }
        }
    }

    private void Respond(HttpListenerContext context)
    {
        var path = context.Request.Url!.AbsolutePath;
        var body = Files.Where(f => path.EndsWith(f.Key, StringComparison.Ordinal)).Select(f => f.Value).DefaultIfEmpty(History).First();
        if (body is null)
        {
            context.Response.StatusCode = 500;
            context.Response.Close();
            return;
        }
        var tag = $"\"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..16]}\"";
        context.Response.Headers["ETag"] = tag;
        if (CacheHeaders is { } cache)
        {
            context.Response.Headers["Cache-Control"] = cache.CacheControl;
            context.Response.Headers["Age"] = cache.Age.ToString();
        }
        if (context.Request.Headers["If-None-Match"] == tag) context.Response.StatusCode = 304;
        else context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(body));
        context.Response.Close();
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

public abstract class ClientTestBase
{
    protected readonly ConcurrentQueue<string> _live = [];
    protected readonly ConcurrentQueue<string> _history = [];
    protected readonly ConcurrentQueue<FeedState> _states = [];

    protected async Task WithClientAsync(FeedClient client, Func<Task> body)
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

    protected static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "時間内に条件を満たしませんでした");
    }
}

public class ClientTests : ClientTestBase
{
    private Task WithClientAsync(FakeServer server, TimeSpan lifetime, Func<Task> body) =>
        WithClientAsync(new P2pQuakeClient(server.SocketUri, server.ApiUri, TimeProvider.System) { ConnectionLifetime = lifetime }, body);

    [Fact]
    public async Task ReceivesHistoryAndLiveMessagesAndSkipsBrokenOnes()
    {
        await using var server = new FakeServer(history: $"[{Samples.QuakeJson("h1", "DetailScale")}]");
        await WithClientAsync(server, TimeSpan.FromMinutes(1), async () =>
        {
            await UntilAsync(() => _history.Contains("h1"));
            Assert.Equal("/v2/history?codes=551&codes=552&codes=556&limit=50", server.Requests.First());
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
        var first = new FakeServer();
        var port = first.Port;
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

    [Fact]
    public async Task ShortensTheCountdownOfADelayedWarning()
    {
        var received = new ConcurrentDictionary<string, EewReport>();
        await using var server = new FakeServer();
        var client = new P2pQuakeClient(server.SocketUri, server.ApiUri, TimeProvider.System);
        client.MessageReceived += m => received[m.Id] = (EewReport)m;
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => server.Requests.Count == 1);
            await Task.Delay(200);
            async Task<DateTimeOffset> SendAsync(string id, double secondsAgo)
            {
                var at = DateTimeOffset.UtcNow.AddSeconds(-secondsAgo).ToOffset(TimeSpan.FromHours(9));
                await server.SendAsync(Samples.EewJson(id, id, 1).Replace("2026/12/25 05:58:10.500", $"{at:yyyy/MM/dd HH:mm:ss.fff}")
                    .Replace("2026/12/25 05:58:10", $"{at:yyyy/MM/dd HH:mm:ss}"));
                return at;
            }
            var sentAt = await SendAsync("ontime", 0.3);
            await SendAsync("late", 40);      // スリープなどで、途中で滞っていた
            await SendAsync("tooLate", 200);  // もう速報ではない
            await SendAsync("last", 0);
            await UntilAsync(() => received.ContainsKey("last"));
            Assert.Equal(["last", "late", "ontime"], received.Keys.Order());
            Assert.Equal(sentAt.ToUnixTimeMilliseconds(), received["ontime"].ReceivedAt!.Value.ToUnixTimeMilliseconds());
            Assert.InRange((DateTimeOffset.UtcNow - received["late"].ReceivedAt!.Value).TotalSeconds, -1, 2);
        });
    }

    [Fact]
    public async Task NoticesTheDisconnectionWhileTheHistoryIsSlow()
    {
        await using var server = new FakeServer { Delay = TimeSpan.FromSeconds(8) };
        await WithClientAsync(server, TimeSpan.FromMinutes(1), async () =>
        {
            await UntilAsync(() => server.Requests.Count == 1);
            var started = System.Diagnostics.Stopwatch.StartNew();
            await server.DropAllAsync();
            await UntilAsync(() => _states.Contains(FeedState.Disconnected));
            Assert.InRange(started.Elapsed.TotalSeconds, 0, 3);
        });
    }

    [Fact]
    public async Task AsksForTheHistoryAgainWhenItFails()
    {
        await using var server = new FakeServer(history: $"[{Samples.QuakeJson("h1", "DetailScale")}]");
        server.Files["history"] = null;
        var client = new P2pQuakeClient(server.SocketUri, server.ApiUri, TimeProvider.System) { HistoryRetryDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(100), 20)] };
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => server.Requests.Count >= 2);
            server.Files.Clear();
            await UntilAsync(() => _history.Contains("h1"));
            var requests = server.Requests.Count;
            await Task.Delay(300);
            Assert.Equal(requests, server.Requests.Count);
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
        var client = CreateWolfx(server);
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
    public async Task WolfxDeliversTsunamiAndSpecialNoticesOnOneConnection()
    {
        await using var server = new FakeServer(history: "{}");
        server.Files["jma_tsunami.json"] = Samples.File("wolfx/tsunami_warning.json");
        server.Files["jma_special_eq.json"] = Samples.File("wolfx/special.json");
        server.Files["jma_eew.json"] = null; // 1つが取れなくても、ほかは届く
        await WithClientAsync(CreateWolfx(server), async () =>
        {
            await UntilAsync(() => _history.Count == 2);
            Assert.Contains("wolfx-19cf7feac3fcf00d29b3327af9238ab4", _history);
            var cleared = System.Text.Json.Nodes.JsonNode.Parse(Samples.File("wolfx/tsunami_cleared.json"))!;
            cleared["type"] = "jma_tsunami";
            await server.SendAsync("""{"type":"cenc_eqlist","No1":{}}""");
            await server.SendAsync("""{"type":"jma_tsunami","status":"active","trusted":true}""");
            await server.SendAsync(cleared.ToJsonString());
            await UntilAsync(() => !_live.IsEmpty);
            Assert.Equal(["wolfx-78979e8e5aaffa7b452f220323887d41"], _live);
        });
    }

    private delegate bool HasReport(QuakeReportType type, DateTimeOffset occurredAt, DateTimeOffset? issuedAt);

    private static WolfxClient CreateWolfx(FakeServer server, HasReport? hasReport = null) =>
        new(server.SocketUri, server.ApiUri, (type, occurred, issued) => hasReport?.Invoke(type, occurred, issued) ?? false, TimeProvider.System)
        {
            QuakeRetryDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(30), 20)],
        };

    private static JmaClient CreateJma(FakeServer server, HasReport? hasReport = null) =>
        new(server.ApiUri, (type, occurred, issued) => hasReport?.Invoke(type, occurred, issued) ?? false, TimeProvider.System)
        {
            StartDelay = TimeSpan.Zero, Interval = TimeSpan.FromMilliseconds(60), HurryInterval = TimeSpan.FromMilliseconds(20),
        };

    private static FakeServer CreateJmaServer()
    {
        var server = new FakeServer();
        server.Files["quake/data/list.json"] = Samples.File("jma/quake_list.json");
        server.Files["tsunami/data/list.json"] = Samples.File("jma/tsunami_list.json");
        server.Files["VXSE51_0.json"] = Samples.File("jma/quake_prompt.json");
        server.Files["VXSE5k_1.json"] = Samples.File("jma/quake_detail.json");
        server.Files["VXSE52_0.json"] = "{}";
        server.Files["VXSE5e_2.json"] = "{}";
        server.Files["VYSE60_0.json"] = Samples.File("jma/subsequent.json");
        server.Files["VTSE41_0.json"] = Samples.File("jma/tsunami_forecast.json");
        return server;
    }

    [Fact]
    public async Task JmaFetchesOnlyWhatOtherSourcesMissed()
    {
        await using var server = CreateJmaServer();
        // 各地の震度だけが、ほかの配信元から届いていない
        await WithClientAsync(CreateJma(server, (type, _, _) => type != QuakeReportType.DetailScale), async () =>
        {
            await UntilAsync(() => server.Requests.Count(r => r.EndsWith("list.json")) > 8);
            Assert.Equal(["jma-20261218220055_20261218215508_VTSE41_0.json", "jma-20261219001517_20261219001500_VYSE60_0.json",
                "jma-20261225171137_20261225170909_VXSE5k_1.json"], _history.Order());
            // 一度取ったものは、二度と取りに行かない
            Assert.Equal(3, server.Requests.Count(r => !r.EndsWith("list.json")));
            Assert.Equal([FeedState.Connecting, FeedState.Connected], _states.Distinct());
        });
    }

    [Fact]
    public async Task JmaRetriesFailedFilesAFewTimesAndRecovers()
    {
        await using var server = CreateJmaServer();
        server.Files["VXSE5k_1.json"] = null;
        server.Files["VTSE41_0.json"] = "{ broken";
        await WithClientAsync(CreateJma(server), async () =>
        {
            await UntilAsync(() => server.Requests.Count(r => r.EndsWith("list.json")) > 12);
            Assert.Equal(3, server.Requests.Count(r => r.EndsWith("VXSE5k_1.json")));
            Assert.Equal(3, server.Requests.Count(r => r.EndsWith("VTSE41_0.json")));
            Assert.Contains("jma-20261225080306_20261225080035_VXSE51_0.json", _history);

            server.Files["quake/data/list.json"] = null;
            await UntilAsync(() => _states.Last() == FeedState.Disconnected);
            server.Files["quake/data/list.json"] = "[]";
            await UntilAsync(() => _states.Last() == FeedState.Connected);
        });
    }

    [Fact]
    public async Task WolfxFetchesIntensitiesWhenP2pIsLate()
    {
        await using var server = new FakeServer(history: "{}");
        server.Files["jma_earthquake_detail.json"] = """{"events":[]}""";
        // 震源の情報だけは、P2P地震情報から届いている
        await WithClientAsync(CreateWolfx(server, (type, _, _) => type == QuakeReportType.Destination), async () =>
        {
            await UntilAsync(() => server.Requests.Count(r => r.EndsWith("jma_special_eq.json")) == 1);
            await server.SendAsync(Samples.File("wolfx/quake_list.json"));
            // 通知の直後はまだ反映されていないことがあるので、反映されるまで確かめ直す
            await UntilAsync(() => server.Requests.Count(r => r.EndsWith("detail.json")) > 3);
            Assert.Empty(_history);
            server.Files["jma_earthquake_detail.json"] = Samples.File("wolfx/quake_detail.json");
            await UntilAsync(() => _history.Count == 3);
            Assert.Contains("wolfx-3f2cf37844629957188b226a746b87107207e6ac89e24ac2df68a43a2f7786ec691c2d154cb01bda291402e94bb5c424", _history);
            var requests = server.Requests.Count;
            await Task.Delay(200);
            Assert.Equal(requests, server.Requests.Count); // 取れたら、もう取りに行かない
        });
    }

    [Fact]
    public async Task WolfxDoesNotFetchWhatP2pAlreadyDelivered()
    {
        await using var server = new FakeServer(history: "{}");
        await WithClientAsync(CreateWolfx(server, (_, _, _) => true), async () =>
        {
            await UntilAsync(() => server.Connections > 0);
            await server.SendAsync(Samples.File("wolfx/quake_list.json"));
            await UntilAsync(() => _live.Count == 1); // 気象庁の確認を早める合図は出す
            await Task.Delay(150);
            Assert.DoesNotContain(server.Requests, r => r.EndsWith("detail.json"));
        });
    }

    [Fact]
    public async Task RefreshSwitchesToANewConnectionWithoutAGap()
    {
        await using var server = new FakeServer();
        var client = new P2pQuakeClient(server.SocketUri, server.ApiUri, TimeProvider.System);
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => server.Connections == 1);
            for (var i = 2; i <= 4; i++)
            {
                client.Refresh();
                await UntilAsync(() => server.Connections == i);
            }
            await Task.Delay(100);
            Assert.Equal(4, server.Connections);
            Assert.DoesNotContain(FeedState.Disconnected, _states);
            await server.SendAsync(Samples.QuakeJson("after", "ScalePrompt"));
            await UntilAsync(() => _live.Contains("after"));
        });
    }

    [Fact]
    public async Task RefreshSkipsTheWaitBeforeReconnecting()
    {
        var port = FakeServer.FreePort();
        var client = new P2pQuakeClient(new Uri($"ws://127.0.0.1:{port}/v2/ws"), new Uri($"http://127.0.0.1:{port}/v2/"), TimeProvider.System);
        await WithClientAsync(client, async () =>
        {
            // 4回続けて失敗すると、次は8秒待つ
            await UntilAsync(() => _states.Count(s => s == FeedState.Disconnected) >= 3);
            await UntilAsync(() => _states.Count(s => s == FeedState.Disconnected) >= 4);
            await using var server = new FakeServer(port);
            var started = System.Diagnostics.Stopwatch.StartNew();
            client.Refresh();
            await UntilAsync(() => server.Connections == 1);
            Assert.InRange(started.Elapsed.TotalSeconds, 0, 3);
        });
    }

    [Fact]
    public async Task RefreshGivesUpOnAServerThatNeverAnswers()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        var client = new P2pQuakeClient(new Uri($"ws://127.0.0.1:{port}/"), new Uri($"http://127.0.0.1:{port}/"), TimeProvider.System);
        await WithClientAsync(client, async () =>
        {
            using var first = await silent.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            client.Refresh();
            using var second = await silent.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
        });
    }

    [Theory]
    [InlineData(true)]  // 切れているはずのキャッシュが返り続ける
    [InlineData(false)] // 失敗が続く
    public async Task JmaSlowsDownWhenCheckingAgainDoesNotHelp(bool isStale)
    {
        await using var server = CreateJmaServer();
        server.CacheHeaders = ("max-age=60", 90);
        if (!isStale) server.Files["quake/data/list.json"] = server.Files["tsunami/data/list.json"] = null;
        var client = new JmaClient(server.ApiUri, (_, _, _) => true, TimeProvider.System)
        {
            StartDelay = TimeSpan.Zero, Interval = TimeSpan.FromMinutes(5), MinInterval = TimeSpan.FromMilliseconds(100),
        };
        await WithClientAsync(client, async () =>
        {
            await Task.Delay(1800);
            // 0.1秒後、0.2秒後、0.4秒後、0.8秒後…
            Assert.InRange(server.Requests.Count(r => r.EndsWith("quake/data/list.json")), 4, 5);
        });
    }

    [Fact]
    public async Task JmaChecksRightAfterTheServerCacheExpires()
    {
        await using var server = CreateJmaServer();
        server.CacheHeaders = ("max-age=60", 59); // あと1秒でキャッシュが切れる
        var client = new JmaClient(server.ApiUri, (_, _, _) => true, TimeProvider.System)
        {
            StartDelay = TimeSpan.Zero, Interval = TimeSpan.FromMinutes(5), MinInterval = TimeSpan.Zero,
        };
        await WithClientAsync(client, async () =>
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            await UntilAsync(() => server.Requests.Count(r => r.EndsWith("list.json")) >= 4);
            Assert.InRange(started.Elapsed.TotalSeconds, 1.2, 4);
        });
    }

    [Fact]
    public async Task JmaChecksSoonerAfterAnEarthquake()
    {
        await using var server = CreateJmaServer();
        var client = new JmaClient(server.ApiUri, (_, _, _) => true, TimeProvider.System)
        {
            StartDelay = TimeSpan.Zero, Interval = TimeSpan.FromMinutes(5), HurryInterval = TimeSpan.FromMilliseconds(20),
        };
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => _states.Contains(FeedState.Connected));
            await Task.Delay(100);
            Assert.Equal(2, server.Requests.Count(r => r.EndsWith("list.json")));
            client.Hurry();
            await UntilAsync(() => server.Requests.Count(r => r.EndsWith("list.json")) > 8);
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
