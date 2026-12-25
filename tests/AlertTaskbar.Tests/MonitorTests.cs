using AlertTaskbar.Core;
using Microsoft.Extensions.Time.Testing;

namespace AlertTaskbar.Tests;

public class MonitorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 6, 0, 0, TimeSpan.FromHours(9));

    private readonly FakeTimeProvider _time = new(Now);
    private readonly QuakeMonitor _monitor;
    private readonly List<(EewStatus Status, bool IsFirst)> _eews = [];
    private readonly List<LocalIntensity> _quakes = [];

    public MonitorTests()
    {
        _monitor = new QuakeMonitor(Samples.Catalog, _time) { Home = Samples.Chiba, NotifyScale = 30 };
        _monitor.EewAlert += (s, first) => _eews.Add((s, first));
        _monitor.QuakeAlert += (_, local) => _quakes.Add(local);
    }

    private void Live(string json) => _monitor.HandleLive(MessageParser.Parse(json)!);

    private static (string, string, int, int, string, string?) ChibaArea(int from = 45, int to = 50) =>
        ("千葉", "千葉県北西部", from, to, "10", "2026/12/25 05:58:25");

    [Fact]
    public void MergesReportsOfOneQuakeAndRefinesLocalIntensity()
    {
        Live(Samples.QuakeJson("1", "ScalePrompt", name: "", maxScale: 40, points: ("千葉県", "千葉県北西部", true, 30)));
        var record = Assert.Single(_monitor.Records);
        Assert.Equal("震源調査中", record.PlaceText);
        Assert.Equal(new LocalIntensity(30, LocalScope.Area), record.LocalIntensityAt(_monitor.Home, Samples.Catalog));

        Live(Samples.QuakeJson("2", "Destination", maxScale: -1));
        Assert.Equal(("千葉県北西部", 40), (record.PlaceText, record.MaxScale));

        Live(Samples.QuakeJson("3", "DetailScale", maxScale: 40, points:
            [("千葉県", "千葉中央区都町", false, 20), ("千葉県", "千葉中央区中央港", false, 30), ("千葉県", "船橋市湊町", false, 40)]));
        Assert.Single(_monitor.Records);
        Assert.Equal(new LocalIntensity(30, LocalScope.City), record.LocalIntensityAt(_monitor.Home, Samples.Catalog));
        Assert.Equal("千葉市中央区 震度3", record.LocalText(_monitor.Home, Samples.Catalog));

        Assert.Single(_quakes); // 同じ震度では1回しか通知しない
    }

    [Fact]
    public void NotifiesAgainOnlyWhenLocalIntensityRises()
    {
        Live(Samples.QuakeJson("1", "ScalePrompt", points: ("千葉県", "千葉県北西部", true, 30)));
        Live(Samples.QuakeJson("2", "DetailScale", points: ("千葉県", "千葉中央区都町", false, 40)));
        Assert.Equal([30, 40], _quakes.Select(q => q.Scale));
    }

    [Fact]
    public void DoesNotNotifyBelowThresholdOrElsewhere()
    {
        Live(Samples.QuakeJson("1", "DetailScale", points: [("千葉県", "千葉中央区都町", false, 20), ("石川県", "輪島市鳳至町", false, 60)]));
        Assert.Empty(_quakes);
        Assert.Single(_monitor.Records);
    }

    [Fact]
    public void DistinguishesNoShakingFromNotYetReported()
    {
        Live(Samples.QuakeJson("1", "ScalePrompt", points: ("石川県", "石川県能登", true, 30)));
        Assert.Equal("千葉市中央区 震度は未発表", _monitor.Records[0].LocalText(_monitor.Home, Samples.Catalog));
        Live(Samples.QuakeJson("2", "DetailScale", points: ("石川県", "輪島市鳳至町", false, 30)));
        Assert.Equal("千葉市中央区 震度1以上の観測なし", _monitor.Records[0].LocalText(_monitor.Home, Samples.Catalog));
    }

    [Fact]
    public void AlertsEewForHomeAreaAndUpdates()
    {
        Live(Samples.EewJson("1", "E", 1, areas: ChibaArea()));
        Live(Samples.EewJson("1", "E", 1, areas: ChibaArea()));          // 重複配信
        Live(Samples.EewJson("2", "E", 3, areas: ChibaArea(50, 55)));
        Live(Samples.EewJson("3", "E", 2, areas: ChibaArea()));          // 順序の逆転
        Live(Samples.EewJson("4", "E", 4, cancelled: true));
        Assert.Equal([(1, true), (3, false), (4, false)], _eews.Select(e => (e.Status.Report.Serial, e.IsFirst)));
        Assert.True(_eews[^1].Status.Report.IsCancelled);
        Assert.NotNull(_eews[^1].Status.Local);
    }

    [Fact]
    public void EewOutsideHomeIsShownWithoutAlert()
    {
        Live(Samples.EewJson("1", "E", 1, areas: ("石川", "石川県能登", 60, 99, "10", null)));
        Assert.Empty(_eews);
        Assert.Null(_monitor.ActiveEew!.Local);

        // 続報で登録地点が対象に加わったら初回として通知する
        Live(Samples.EewJson("2", "E", 2, areas: [("石川", "石川県能登", 60, 99, "10", null), ChibaArea()]));
        Assert.True(Assert.Single(_eews).IsFirst);
    }

    [Fact]
    public void EewOutsideHomeAlertsWhenNationwideIsOn()
    {
        _monitor.NotifyAllEew = true;
        Live(Samples.EewJson("1", "E", 1, areas: ("石川", "石川県能登", 60, 99, "10", null)));
        Assert.Single(_eews);
    }

    [Fact]
    public void UnknownAreaNameFallsBackToPrefecture()
    {
        Live(Samples.EewJson("1", "E", 1, areas: ("千葉", "千葉県新区域", 50, 50, "10", null)));
        Assert.Single(_eews);
        Live(Samples.EewJson("2", "F", 1, areas: ("千葉", "千葉県南部", 50, 50, "10", null)));
        Assert.Single(_eews); // 既知の別区域は対象外のまま
    }

    [Fact]
    public void TestEewIsIgnored()
    {
        Live(Samples.EewJson("1", "E", 1, test: true, areas: ChibaArea()));
        Assert.Empty(_eews);
        Assert.Null(_monitor.ActiveEew);
    }

    [Fact]
    public void DistantEewDoesNotReplaceLocalOne()
    {
        Live(Samples.EewJson("1", "E", 1, areas: ChibaArea()));
        Live(Samples.EewJson("2", "F", 1, areas: ("石川", "石川県能登", 60, 99, "10", null)));
        Assert.Equal("E", _monitor.ActiveEew!.Report.EventId);
    }

    [Fact]
    public void ObservedIntensityEndsEewOnlyAfterExpectedArrival()
    {
        Live(Samples.EewJson("1", "E", 1, areas: ChibaArea()));
        Live(Samples.QuakeJson("2", "ScalePrompt", points: ("千葉県", "千葉県北西部", true, 50)));
        Assert.NotNull(_monitor.ActiveEew); // まだ揺れが届いていないので警報を続ける
        _time.Advance(TimeSpan.FromSeconds(15));
        Assert.Null(_monitor.ActiveEew);

        Live(Samples.EewJson("3", "E", 2, areas: ChibaArea(55, 60)));
        Assert.NotNull(_monitor.ActiveEew); // 続報が来たら再び警報に戻る
        Assert.False(_eews[^1].IsFirst);
    }

    [Fact]
    public void UnrelatedOldReportDoesNotEndEew()
    {
        Live(Samples.EewJson("1", "E", 1, areas: ChibaArea()));
        _time.Advance(TimeSpan.FromSeconds(30));
        Live(Samples.QuakeJson("2", "DetailScale", time: "2026/12/25 05:40:00", points: ("石川県", "輪島市鳳至町", false, 30)));
        Assert.NotNull(_monitor.ActiveEew);
    }

    [Fact]
    public void CountdownIgnoresPcClock()
    {
        _time.SetUtcNow(Now.AddHours(5)); // PCの時計が大きくずれている
        Live(Samples.EewJson("1", "E", 1, areas: ChibaArea()));
        var eew = _monitor.ActiveEew!;
        Assert.Equal(14.5, eew.TimeToArrival(_time)!.Value.TotalSeconds, 3);
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(4.5, eew.TimeToArrival(_time)!.Value.TotalSeconds, 3);
        _time.Advance(TimeSpan.FromMinutes(3));
        Assert.Null(_monitor.ActiveEew);
    }

    [Fact]
    public void HistoryNotifiesOnlyRecentEvents()
    {
        FeedMessage[] history =
        [
            Samples.Quake(Samples.QuakeJson("new", "ScalePrompt", time: "2026/12/25 05:58:00", points: ("千葉県", "千葉県北西部", true, 30))),
            Samples.Quake(Samples.QuakeJson("old", "ScalePrompt", time: "2026/12/25 01:00:00", points: ("千葉県", "千葉県北西部", true, 50))),
            Samples.Eew(Samples.EewJson("eew", "E", 1, areas: ChibaArea())),
        ];
        _monitor.HandleHistory(history, Now);
        Assert.Equal([30], _quakes.Select(q => q.Scale));
        Assert.Empty(_eews); // 発表から90秒以上経過
        Assert.Equal([5, 1], _monitor.Records.Select(r => r.OccurredAt.Hour));

        _monitor.HandleHistory(history, Now); // 再接続時に同じ履歴を取得しても再通知しない
        Assert.Single(_quakes);
    }

    [Fact]
    public void HistoryRaisesChangedOnce()
    {
        var changes = 0;
        _monitor.Changed += () => changes++;
        var history = Enumerable.Range(0, 15).Select(i => Samples.Quake(Samples.QuakeJson("q" + i, "DetailScale", time: $"2026/12/25 03:{i:00}:00"))).ToArray();
        _monitor.HandleHistory(history, Now);
        Assert.Equal(1, changes);
        _monitor.HandleHistory(history, Now); // 新しい情報がなければ通知しない
        Assert.Equal(1, changes);
        Live(Samples.QuakeJson("live", "DetailScale"));
        Assert.Equal(2, changes);
    }

    [Fact]
    public void MissedEewIsAlertedAfterQuickReconnect()
    {
        _monitor.HandleHistory([Samples.Eew(Samples.EewJson("eew", "E", 1, areas: ChibaArea()))], new(2026, 12, 25, 5, 58, 40, TimeSpan.FromHours(9)));
        Assert.Single(_eews);
    }

    [Fact]
    public void CountdownOfAnEewFromHistoryStartsFromNow()
    {
        // 配信元が 05:58:10.5 に受け取った速報を、起動したばかりのアプリが 05:58:18 に取りに行った。到達予想は 05:58:25
        _monitor.HandleHistory([Samples.Eew(Samples.EewJson("eew", "E", 1, areas: ChibaArea()))], new(2026, 12, 25, 5, 58, 18, TimeSpan.FromHours(9)));
        Assert.Equal(7, _monitor.ActiveEew!.ArrivalAt(_monitor.Home, _time).Seconds);
    }

    [Fact]
    public void DrillDoesNotStayInHistoryNorBlockRealEew()
    {
        _monitor.HandleDrill(Samples.Eew(Samples.EewJson("d", "DRILL", 1, areas: ChibaArea())));
        Assert.True(Assert.Single(_eews).Status.IsDrill);
        Live(Samples.EewJson("1", "E", 1, areas: ("石川", "石川県能登", 60, 99, "10", null)));
        Assert.Equal("E", _monitor.ActiveEew!.Report.EventId);
        _monitor.HandleDrill(Samples.Quake(Samples.QuakeJson("dq", "DetailScale", points: ("千葉県", "千葉中央区都町", false, 20))));
        _monitor.ClearDrill();
        Assert.Empty(_monitor.Records);
        Assert.Equal("E", _monitor.ActiveEew!.Report.EventId);
    }

    [Fact]
    public void KeepsLimitedNumberOfRecords()
    {
        for (var i = 0; i < 30; i++) Live(Samples.QuakeJson("q" + i, "DetailScale", time: $"2026/12/25 05:{i:00}:00"));
        Assert.Equal(QuakeMonitor.MaxRecords, _monitor.Records.Count);
        Assert.Equal(29, _monitor.Records[0].OccurredAt.Minute);
    }
}
