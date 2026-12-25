using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AlertTaskbar.Core;
using Microsoft.Extensions.Time.Testing;

namespace AlertTaskbar.Tests;

public class AxisTests : ClientTestBase
{
    private static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    private static string Token(DateTimeOffset expiresAt, string name = "test")
    {
        static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Encode("""{"alg":"HS256"}""")}.{Encode($$"""{"user":"{{name}}","exp":{{expiresAt.ToUnixTimeSeconds()}} }""")}.c2lnbmF0dXJl";
    }

    /// <summary>公開されている利用例の項目に合わせて作った電文。</summary>
    private static string Eew(DateTimeOffset at, int serial = 1, string title = "緊急地震速報（警報）", string flags = "", string eventId = "20261225055800",
        string magnitude = "6.8", string depth = "30km") => $$$"""
        {"channel":"eew","message":{"Title":"{{{title}}}","EventID":"{{{eventId}}}","Serial":{{{serial}}},"ReportDateTime":"{{{at.ToOffset(Jst):yyyy-MM-ddTHH:mm:sszzz}}}",
        "OriginDateTime":"{{{at.AddSeconds(-10).ToOffset(Jst):yyyy-MM-ddTHH:mm:sszzz}}}","Flag":{"is_final":false,"is_cancel":false,"is_training":false{{{flags}}} },
        "Intensity":"5+","Magnitude":"{{{magnitude}}}","Hypocenter":{"Name":"千葉県東方沖","Code":471,"Depth":"{{{depth}}}","Coordinate":[141.0,35.5]},
        "Forecast":[{"Code":"341","Name":"千葉県北西部","Intensity":{"From":"5-","To":"5+"}},{"Code":"301","Name":"茨城県南部","Intensity":{"From":"4","To":"over"}},
        {"Code":"350","Name":"東京都２３区","Intensity":{"From":"3","To":"3"} }] } }
        """;

    private static EewReport Parse(string json, DateTimeOffset at)
    {
        using var document = JsonDocument.Parse(json);
        return AxisParser.ParseEew(document.RootElement.GetProperty("message"), at.AddSeconds(1))!;
    }

    private static readonly DateTimeOffset At = new(2026, 12, 25, 5, 58, 10, Jst);

    [Fact]
    public void ParsesEew()
    {
        var eew = Parse(Eew(At), At);
        Assert.Equal(("20261225055800", 1, At, true, false, false), (eew.EventId, eew.Serial, eew.IssuedAt!.Value, eew.IsWarning, eew.IsCancelled, eew.IsTest));
        Assert.Equal(new Hypocenter("千葉県東方沖", 35.5, 141.0, 30, 6.8), eew.Hypocenter);
        Assert.Equal(new EewArea("", "千葉県北西部", 45, 50, EewArrival.Unstated, null) { IsWarned = true }, eew.Areas[0]);
        Assert.Equal([true, true, false], eew.Areas.Select(a => a.IsWarned)); // 警報は震度4以上を予想した区域だけ
        Assert.Equal("4程度以上", eew.Areas[1].ScaleText);
        Assert.False(Parse(Eew(At, title: "緊急地震速報（予報）"), At).IsWarning);
        Assert.True(Parse(Eew(At, flags: ""","is_cancel":true"""), At).IsCancelled);
        Assert.True(Parse(Eew(At, magnitude: "1.0", depth: "10km"), At).IsAssumed);
    }

    [Theory]
    [InlineData("2026-12-25T05:58:10+09:00", 0)]
    [InlineData("2026-12-25 05:58:10", 0)]           // 時差がなければ日本時間
    [InlineData("2026-12-24T20:58:10Z", 0)]
    [InlineData("2026-12-25T14:58:10+09:00", 1)]     // ありえない未来の時刻では、ほかの配信元の新しい報を負かしてしまう
    [InlineData("", 1)]
    public void ReadsTimesSafely(string reported, int secondsAfter)
    {
        using var document = JsonDocument.Parse($$"""{"EventID":"ND20261225055800","ReportDateTime":"{{reported}}","Title":"緊急地震速報（キャンセル）"}""");
        var eew = AxisParser.ParseEew(document.RootElement, At.AddSeconds(1))!;
        Assert.Equal(At.AddSeconds(secondsAfter), eew.IssuedAt);
        Assert.Equal(("20261225055800", true), (eew.EventId, eew.IsCancelled));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"EventID":"1"}""")]
    [InlineData("""{"EventID":"1","Serial":"x","Hypocenter":{"Coordinate":["a",null]},"Forecast":[1,{},{"Name":"千葉県北西部"}],"Flag":[],"Magnitude":"不明"}""")]
    public void ToleratesMissingFields(string json)
    {
        using var document = JsonDocument.Parse(json);
        var eew = AxisParser.ParseEew(document.RootElement, At);
        Assert.True(eew is null || (eew.Areas.Count == 0 && eew.Hypocenter.Location is null));
    }

    [Fact]
    public void EstimatesArrivalOnlyWhileNoOtherSourceStatesIt()
    {
        var time = new FakeTimeProvider();
        var monitor = new QuakeMonitor(Samples.Catalog, time) { Home = Samples.Chiba };
        monitor.HandleLive(Parse(Eew(At), At));
        var arrival = monitor.ActiveEew!.ArrivalAt(monitor.Home, time);
        Assert.Equal(ArrivalKind.Estimate, arrival.Kind);
        Assert.InRange(arrival.Seconds, 5, 25);

        // 同じ報が P2P地震情報から届いたら、気象庁の到達予想を使う。予報の区域は失わない
        monitor.HandleLive(Samples.Eew(Samples.EewJson("p", "20261225055800", 1,
            areas: ("千葉県", "千葉県北西部", 45, 50, "10", "2026/12/25 05:58:24"))));
        Assert.Equal(ArrivalKind.Official, monitor.ActiveEew!.ArrivalAt(monitor.Home, time).Kind);

        // 続報が AXIS から先に届いても、分かっている到達予想を引き継ぐ
        monitor.HandleLive(Parse(Eew(At.AddSeconds(3), serial: 5), At.AddSeconds(3)));
        Assert.Equal((FeedSource.Axis, 5), (monitor.ActiveEew!.Report.Source, monitor.ActiveEew.Report.Serial));
        Assert.Equal(ArrivalKind.Official, monitor.ActiveEew.ArrivalAt(monitor.Home, time).Kind);
        Assert.Equal(3, monitor.ActiveEew.Report.Areas.Count);
    }

    [Fact]
    public void ReadsExpiryAndCleansPastedToken()
    {
        var expiresAt = new DateTimeOffset(2027, 1, 31, 15, 0, 0, TimeSpan.Zero);
        var token = Token(expiresAt);
        Assert.Equal(expiresAt, AxisToken.ExpiresAt(token));
        Assert.Equal(token, AxisToken.Clean($" Bearer {token[..20]}\r\n{token[20..]}\n"));
        Assert.Equal("", AxisToken.Clean("これはトークンではない"));
        Assert.Equal("", AxisToken.Clean("a.b.c"));
    }

    [Theory]
    [InlineData("""{"channels":["eew","jmx-seismology"]}""", true)]
    [InlineData("""{"sub":{"EEW":true}}""", true)]
    [InlineData("""{"channels":["jmx-seismology"]}""", false)]
    [InlineData("{}", false)]
    public void LooksForTheEewChannel(string payload, bool expected) =>
        Assert.Equal(expected, AxisToken.MentionsEew($"e30.{Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=')}.c2ln"));

    private static FakeServer CreateServer(string token)
    {
        var server = new FakeServer(history: "{}") { Token = token };
        server.Files["server/list/"] = $$"""{"status":"return available servers list","servers":["ws://127.0.0.1:{{server.Port}}/"]}""";
        return server;
    }

    [Fact]
    public async Task ConnectsWithTokenAndIgnoresPlainTextMessages()
    {
        var token = Token(DateTimeOffset.UtcNow.AddDays(20));
        await using var server = CreateServer(token);
        await WithClientAsync(new AxisClient(server.ApiUri, token, TimeProvider.System), async () =>
        {
            await UntilAsync(() => server.Connections == 1 && _states.Contains(FeedState.Connected));
            await server.SendAsync("hello");
            await server.SendAsync("hb");
            await server.SendAsync("""{"channel":"breaking-news","message":{}}""");
            await server.SendAsync(Eew(DateTimeOffset.UtcNow.AddMinutes(-10), eventId: "old"));
            await server.SendAsync(Eew(DateTimeOffset.UtcNow, eventId: "now"));
            await UntilAsync(() => !_live.IsEmpty);
            Assert.Equal(["axis-now-1"], _live);
            Assert.Equal(["/v2/server/list/"], server.Requests); // 期限が遠いので、更新は頼まない
        });
    }

    [Fact]
    public async Task StopsWhenTheTokenIsRejected()
    {
        await using var server = CreateServer("another");
        var client = new AxisClient(server.ApiUri, Token(DateTimeOffset.UtcNow.AddDays(20)), TimeProvider.System);
        var problems = new ConcurrentQueue<AxisTokenProblem>();
        client.TokenFailed += problems.Enqueue;
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => !problems.IsEmpty);
            client.Refresh();
            await Task.Delay(1500);
            Assert.Single(server.Requests);
            Assert.Equal([AxisTokenProblem.Rejected], problems);
            Assert.Equal(FeedState.Disconnected, _states.Last());
        });
    }

    [Fact]
    public async Task RecoversWhenTheTokenIsRefusedForAWhile()
    {
        var token = Token(DateTimeOffset.UtcNow.AddDays(20));
        await using var server = CreateServer(token);
        var client = new AxisClient(server.ApiUri, token, TimeProvider.System)
        {
            ConnectionLifetime = TimeSpan.FromMilliseconds(300), RejectedRetryDelays = [TimeSpan.FromMilliseconds(400)],
        };
        var problems = new ConcurrentQueue<AxisTokenProblem>();
        client.TokenFailed += problems.Enqueue;
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => server.Connections == 1);
            var asked = server.Requests.Count;
            server.Token = "maintenance";
            await UntilAsync(() => server.Requests.Count == asked + 1);
            await Task.Delay(100);
            Assert.Empty(problems); // 使えていたトークンが1回断られただけでは知らせない
            await UntilAsync(() => problems.Count == 1);
            server.Token = token;
            await UntilAsync(() => server.Connections >= 2);
            Assert.Single(problems);
        });
    }

    [Fact]
    public async Task DoesNotContactTheServerWithAnExpiredToken()
    {
        var token = Token(DateTimeOffset.UtcNow.AddMinutes(-1));
        await using var server = CreateServer(token);
        var client = new AxisClient(server.ApiUri, token, TimeProvider.System);
        var problems = new ConcurrentQueue<AxisTokenProblem>();
        client.TokenFailed += problems.Enqueue;
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => !problems.IsEmpty);
            Assert.Equal([AxisTokenProblem.Expired], problems);
            Assert.Empty(server.Requests);
        });
    }

    [Theory]
    [InlineData(6.9, true, 1)]
    [InlineData(6.9, false, 0)] // 今日はもう試した
    [InlineData(7.1, true, 0)]
    public async Task RefreshesTheTokenOnlyInTheLastWeek(double daysLeft, bool mayRefresh, int expectedRequests)
    {
        var token = Token(DateTimeOffset.UtcNow.AddDays(daysLeft));
        await using var server = CreateServer(token);
        var renewed = Token(DateTimeOffset.UtcNow.AddDays(37));
        server.Files["token/refresh/"] = $$"""{"status":"generate a new token","token":"{{renewed}}"}""";
        var client = new AxisClient(server.ApiUri, token, TimeProvider.System) { MayRefreshToken = () => mayRefresh };
        var received = new ConcurrentQueue<string>();
        client.TokenRefreshed += t =>
        {
            received.Enqueue(t);
            server.Token = t;
        };
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => server.Connections == 1);
            Assert.Equal(expectedRequests, server.Requests.Count(r => r.EndsWith("token/refresh/")));
            Assert.Equal(expectedRequests == 1 ? [renewed] : [], received);
        });
    }

    [Fact]
    public async Task NeverUsesTwoConnectionsAtOnce()
    {
        var token = Token(DateTimeOffset.UtcNow.AddDays(20));
        await using var server = CreateServer(token);
        var client = new AxisClient(server.ApiUri, token, TimeProvider.System) { ConnectionLifetime = TimeSpan.FromMilliseconds(200) };
        await WithClientAsync(client, async () =>
        {
            await UntilAsync(() => server.Connections == 3);
            // 前の接続を閉じて、切れたことを知らせてから、次につなぐ
            Assert.Equal([FeedState.Connecting, FeedState.Connected, FeedState.Disconnected, FeedState.Connecting, FeedState.Connected, FeedState.Disconnected],
                _states.Take(6));
        });
    }

    [Fact]
    public async Task SlowsDownWhenConnectionsKeepFailing()
    {
        var token = Token(DateTimeOffset.UtcNow.AddDays(20));
        await using var server = CreateServer(token);
        var client = new AxisClient(server.ApiUri, token, TimeProvider.System);
        await WithClientAsync(client, async () =>
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until)
            {
                await server.SendAsync("error: Connection limit exceeded. max=2");
                client.Refresh(); // ネットワークの変化が続いても、すぐにはつなぎ直さない
                await Task.Delay(50);
            }
            Assert.InRange(server.Connections, 2, 3); // 1秒後、2秒後、4秒後…
        });
    }
}
