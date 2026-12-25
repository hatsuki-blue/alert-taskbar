using AlertTaskbar.Core;
using Microsoft.Extensions.Time.Testing;

namespace AlertTaskbar.Tests;

/// <summary>P2P地震情報 (警報のみ) と Wolfx (予報を含む) から、同じ地震の速報が届いたときの動き。</summary>
public class TwoSourceTests
{
    private static readonly DateTimeOffset Issued = new(2026, 12, 25, 5, 58, 10, TimeSpan.FromHours(9));

    private readonly FakeTimeProvider _time = new(Issued);
    private readonly QuakeMonitor _monitor;
    private readonly List<(EewStatus Status, bool IsFirst)> _alerts = [];

    public TwoSourceTests()
    {
        _monitor = new QuakeMonitor(Samples.Catalog, _time) { Home = Samples.Chiba };
        _monitor.EewAlert += (s, first) => _alerts.Add((s, first));
    }

    private static EewArea Area(string name, int scale, int? arrivalSeconds = 15) => new("", name, scale, scale,
        arrivalSeconds is null ? EewArrival.NoEstimate : EewArrival.Expected, arrivalSeconds is { } s ? Issued.AddSeconds(s) : null);

    private static EewReport Report(FeedSource source, int serial, int second, bool warning = false, bool cancelled = false,
        string eventId = "E", double magnitude = 6.5, int max = 30, params EewArea[] areas) =>
        new($"{source}-{eventId}-{serial}-{cancelled}", Issued.AddSeconds(second + 0.4), eventId, serial, Issued.AddSeconds(second), false, cancelled,
            Issued.AddSeconds(-8), new Hypocenter("千葉県東方沖", 35.5, 141.0, 30, magnitude), [.. areas.Select(a => a with { IsWarned = warning })])
        { Source = source, IsWarning = warning, ForecastMaxScale = max };

    private void Wolfx(int serial, int second, bool warning = false, bool cancelled = false, string eventId = "E", params EewArea[] areas) =>
        _monitor.HandleLive(Report(FeedSource.Wolfx, serial, second, warning, cancelled, eventId, areas: areas));

    private void P2p(int serial, int second, bool cancelled = false, string eventId = "E", params EewArea[] areas) =>
        _monitor.HandleLive(Report(FeedSource.P2pQuake, serial, second, true, cancelled, eventId, max: Intensity.Unknown, areas: areas));

    [Fact]
    public void ForecastAlertsFirstThenWarningEscalates()
    {
        Wolfx(1, 0);
        Assert.Empty(_alerts); // 現在地に強い揺れの予想がない予報は、表示だけ
        Assert.NotNull(_monitor.ActiveEew);

        Wolfx(3, 1, areas: Area("千葉県北西部", 40));
        Wolfx(5, 3, warning: true, areas: Area("千葉県北西部", 50));
        Assert.Equal([(false, true), (true, true)], _alerts.Select(a => (a.Status.Report.IsWarning, a.IsFirst)));
    }

    [Fact]
    public void SameWarningFromSecondSourceDoesNotAlertAgain()
    {
        P2p(1, 3, areas: Area("千葉県北西部", 50));
        Wolfx(5, 3, warning: true, areas: Area("千葉県北西部", 50));
        Assert.Equal([true, false], _alerts.Select(a => a.IsFirst));
        Assert.Equal("第5報", _monitor.ActiveEew!.Report.SerialText); // 通し番号のある方で表示する

        _alerts.Clear();
        _monitor.HandleLive(Report(FeedSource.P2pQuake, 2, 3, true, areas: Area("千葉県北西部", 50)));
        Assert.Empty(_alerts); // 新しい内容がなければ何もしない
        Assert.Equal("第5報", _monitor.ActiveEew!.Report.SerialText);
    }

    [Fact]
    public void LateWarningStillUpgradesNewerForecast()
    {
        Wolfx(8, 5);                                    // 予報の続報が先に進んでいる
        P2p(1, 3, areas: Area("千葉県北西部", 50));     // 遅れて警報が届いた
        var (status, isFirst) = Assert.Single(_alerts);
        Assert.True(isFirst);
        Assert.True(status.Report.IsWarning);
        Assert.Equal(("第8報", 50), (status.Report.SerialText, status.Local!.PeakScale));
    }

    [Fact]
    public void WarningIsNotForgottenByLaterForecast()
    {
        P2p(1, 3, areas: [Area("千葉県北西部", 50), Area("千葉県南部", 50)]);
        Wolfx(6, 4, areas: Area("千葉県南部", 45)); // 警報の印がなく、現在地の区域も含まない続報
        var eew = _monitor.ActiveEew!;
        Assert.True(eew.Report.IsWarning);
        Assert.NotNull(eew.Local);
        Assert.Equal(45, eew.Report.Areas.Single(a => a.Name == "千葉県南部").PeakScale);
    }

    [Fact]
    public void WeakenedForecastIsReflected()
    {
        Wolfx(1, 0, areas: Area("千葉県北西部", 40));
        Wolfx(2, 1);
        Assert.Null(_monitor.ActiveEew!.Local);
        Assert.Equal([true, false], _alerts.Select(a => a.IsFirst)); // 一度通知したので表示は更新し続ける
    }

    [Fact]
    public void P2pReportKeepsForecastAreasItCannotKnow()
    {
        Wolfx(4, 2, areas: [Area("千葉県北西部", 45), Area("埼玉県南部", 40)]);
        P2p(1, 3, areas: Area("千葉県北西部", 50));
        Assert.Equal(["千葉県北西部", "埼玉県南部"], _monitor.ActiveEew!.Report.Areas.Select(a => a.Name));
        Assert.Equal(50, _monitor.ActiveEew.Local!.PeakScale);
    }

    [Fact]
    public void ForecastOnlyAreaOfAWarningCanBeDropped()
    {
        // 警報の報には、震度3以下の予報だけの区域も含まれる
        var report = Report(FeedSource.Wolfx, 5, 3, warning: true, areas: [Area("千葉県南部", 50), Area("千葉県北西部", 30)]);
        _monitor.HandleLive(report with { Areas = [report.Areas[0], report.Areas[1] with { IsWarned = false }] });
        Assert.Equal(30, _monitor.ActiveEew!.Local!.PeakScale);
        Assert.False(_monitor.ActiveEew.IsLocalStrong);
        _monitor.HandleLive(Report(FeedSource.Wolfx, 6, 5));
        Assert.Equal(["千葉県南部"], _monitor.ActiveEew.Report.Areas.Select(a => a.Name)); // 警報の区域だけが残る
        Assert.Null(_monitor.ActiveEew.Local);
    }

    [Theory]
    [InlineData(30, 30, true)]
    [InlineData(20, 30, false)]
    [InlineData(30, 45, false)]
    [InlineData(40, 45, true)] // 震度4以上の予想は、設定によらず知らせる
    public void WeakForecastsFollowTheIntensitySetting(int forecast, int setting, bool alerts)
    {
        _monitor.NotifyScale = setting;
        Wolfx(1, 0, areas: Area("千葉県北西部", forecast));
        Assert.Equal(alerts, _alerts.Count == 1);
        Assert.NotNull(_monitor.ActiveEew!.Local); // 帯には出す
    }

    [Fact]
    public void ForecastForHomeOutranksAnyForecastElsewhere()
    {
        _monitor.NotifyAllEew = true;
        P2p(1, 1, areas: Area("石川県能登", 70));
        P2p(2, 4, areas: [Area("石川県能登", 70), Area("千葉県北西部", 40)]);
        Assert.Equal(2, _alerts.Count);
        Assert.True(_alerts[1].Status.AlertLevel > _alerts[0].Status.AlertLevel); // 改めて音を鳴らし、閉じられていても開き直す
    }

    [Theory]
    [InlineData(FeedSource.P2pQuake)]
    [InlineData(FeedSource.Wolfx)]
    public void CancellationFromEitherSourceWins(FeedSource source)
    {
        Wolfx(3, 1, warning: true, areas: Area("千葉県北西部", 50));
        P2p(1, 1, areas: Area("千葉県北西部", 50));
        _alerts.Clear();
        if (source == FeedSource.Wolfx) Wolfx(4, 6, cancelled: true);
        else P2p(2, 6, cancelled: true);
        Assert.True(Assert.Single(_alerts).Status.Report.IsCancelled);

        // もう一方から遅れて届いた報で、警報が復活してはいけない
        if (source == FeedSource.Wolfx) P2p(2, 5, areas: Area("千葉県北西部", 50));
        else Wolfx(4, 5, warning: true, areas: Area("千葉県北西部", 50));
        Assert.True(_monitor.ActiveEew!.Report.IsCancelled);
        Assert.Single(_alerts);
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(_monitor.ActiveEew);
    }

    [Fact]
    public void ObservedShakingReplacesCancellationNotice()
    {
        P2p(1, 1, areas: Area("千葉県北西部", 50));
        P2p(2, 6, cancelled: true);
        Assert.NotNull(_monitor.ActiveEew);
        _monitor.HandleLive(Samples.Quake(Samples.QuakeJson("q", "DetailScale", points: ("千葉県", "千葉中央区都町", false, 30))));
        Assert.Null(_monitor.ActiveEew);
    }

    [Fact]
    public void UnalertedForecastIsCancelledQuietly()
    {
        Wolfx(1, 0);
        Wolfx(2, 3, cancelled: true);
        Assert.Empty(_alerts);
    }

    [Fact]
    public void ForecastSettingControlsQuietForecasts()
    {
        _monitor.NotifyAllEew = true; // 警報だけの設定なので、予報には効かない
        Wolfx(1, 0);
        Assert.Empty(_alerts);
        _monitor.NotifyForecast = true;
        Wolfx(2, 1);
        Assert.Single(_alerts);
    }

    [Fact]
    public void MostRelevantOfOverlappingEarthquakesIsShown()
    {
        P2p(1, 0, eventId: "local", areas: Area("千葉県北西部", 50));
        P2p(1, 5, eventId: "far", areas: Area("石川県能登", 60));
        Wolfx(1, 6, eventId: "small");
        Assert.Equal("local", _monitor.ActiveEew!.Report.EventId);
        Assert.True(_monitor.IsEewActive("far"));

        P2p(2, 8, cancelled: true, eventId: "local");
        Assert.Equal("far", _monitor.ActiveEew!.Report.EventId);
        Assert.True(_monitor.IsEewActive("local")); // 取り消しの表示はしばらく残せる
    }

    [Fact]
    public void TwoEarthquakesForHomeDoNotFlicker()
    {
        P2p(1, 0, eventId: "strong", areas: Area("千葉県北西部", 55, 40));
        P2p(1, 2, eventId: "weak", areas: Area("千葉県北西部", 40, 90));
        Assert.Equal("strong", _monitor.ActiveEew!.Report.EventId);
        P2p(2, 3, eventId: "weak", areas: Area("千葉県北西部", 45, 90));
        Assert.Equal("strong", _monitor.ActiveEew!.Report.EventId); // 続報のたびに入れ替わらない
        Assert.True(_monitor.WasEewAlerted("weak"));
        _time.Advance(TimeSpan.FromSeconds(65)); // 強い方の揺れが過ぎた
        Assert.Equal("weak", _monitor.ActiveEew!.Report.EventId);
    }

    [Fact]
    public void ForecastShowsEstimatedArrivalOnlyWhenShakingMayBeFelt()
    {
        Wolfx(1, 0);
        var near = _monitor.ActiveEew!.ArrivalAt(_monitor.Home, _time);
        Assert.Equal(ArrivalKind.Estimate, near.Kind);
        Assert.InRange(near.Seconds, 10, 18); // 約78km・深さ30km を 3.8km/s で約22秒、発生から8.4秒経過

        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(ArrivalKind.Arrived, _monitor.ActiveEew!.ArrivalAt(_monitor.Home, _time).Kind);

        _monitor.Home = Samples.Catalog.Find("沖縄県", "那覇市");
        Assert.Equal(ArrivalKind.None, _monitor.ActiveEew!.ArrivalAt(_monitor.Home, _time).Kind);
    }

    [Fact]
    public void OfficialArrivalIsUsedForHomeArea()
    {
        Wolfx(1, 0, areas: Area("千葉県北西部", 40, 15));
        var arrival = _monitor.ActiveEew!.ArrivalAt(_monitor.Home, _time);
        Assert.Equal((ArrivalKind.Official, 15), (arrival.Kind, arrival.Seconds));
        Wolfx(2, 1, areas: Area("千葉県北西部", 40, null));
        Assert.Equal(ArrivalKind.Imminent, _monitor.ActiveEew!.ArrivalAt(_monitor.Home, _time).Kind);
    }

    [Theory]
    [InlineData("2026/12/25 05:58:00", 35.6, 141.1, true)]   // 同じ地震
    [InlineData("2026/12/25 05:57:00", 35.6, 141.1, true)]   // 分の切り捨てによるずれ
    [InlineData("2026/12/25 05:58:00", 37.5, 137.2, false)]  // 同時刻の、離れた場所の地震
    [InlineData("2026/12/25 05:52:00", 35.6, 141.1, false)]  // 数分前の地震
    public void OnlyReportOfSameEarthquakeEndsEew(string occurredAt, double lat, double lon, bool ends)
    {
        Wolfx(1, 0, warning: true, areas: Area("千葉県北西部", 50, null));
        var report = Samples.Quake(Samples.QuakeJson("q", "DetailScale", name: "どこか", time: occurredAt, points: ("千葉県", "千葉中央区都町", false, 50)));
        _monitor.HandleLive(report with { Hypocenter = report.Hypocenter with { Latitude = lat, Longitude = lon } });
        Assert.Equal(!ends, _monitor.IsEewActive("E"));
    }

    [Fact]
    public void FailureWhileLoadingHistoryDoesNotStopLaterUpdates()
    {
        var changes = 0;
        _monitor.Changed += () => changes++;
        IEnumerable<FeedMessage> Broken()
        {
            yield return Samples.Quake(Samples.QuakeJson("1", "DetailScale"));
            throw new InvalidOperationException();
        }
        Assert.Throws<InvalidOperationException>(() => _monitor.HandleHistory(Broken(), Issued));
        Wolfx(1, 0);
        Assert.True(changes > 0);
    }

    [Fact]
    public void RealSequenceOfOfficialSamplesFlowsThrough()
    {
        _monitor.Home = Samples.Catalog.Find("静岡県", "浜松市中央区");
        _monitor.HandleLive(Samples.Wolfx("forecast_first"));
        Assert.Null(_monitor.ActiveEew!.Local);
        _monitor.HandleLive(Samples.Wolfx("forecast_update"));
        Assert.Equal((40, true), (_monitor.ActiveEew!.Local!.PeakScale, Assert.Single(_alerts).IsFirst));
        Assert.Equal(ArrivalKind.Arrived, _monitor.ActiveEew.ArrivalAt(_monitor.Home, _time).Kind);
    }
}
