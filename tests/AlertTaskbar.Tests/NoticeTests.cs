using System.Text.Json;
using AlertTaskbar.Core;
using Microsoft.Extensions.Time.Testing;

namespace AlertTaskbar.Tests;

public class NoticeParserTests
{
    private static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    [Fact]
    public void ParsesP2pTsunamiSequence()
    {
        // 2026-04-20 の実際の発表: 警報 → 警報 (区域追加) → 注意報に切り替え → 解除
        var reports = MessageParser.ParseHistory(Samples.File("p2p/tsunami.json")).Cast<TsunamiReport>().OrderBy(r => r.IssuedAt).ToList();
        Assert.Equal([TsunamiGrade.Warning, TsunamiGrade.Warning, TsunamiGrade.Watch, TsunamiGrade.None], reports.Select(r => r.Grade));
        Assert.Equal([7, 8, 8, 0], reports.Select(r => r.InEffect.Count));

        var iwate = reports[0].Areas.Single(a => a.Name == "岩手県");
        Assert.Equal(new TsunamiArea("岩手県", TsunamiGrade.Warning, "3m", new DateTimeOffset(2026, 4, 20, 17, 0, 0, Jst), "ただちに津波来襲と予測"), iwate);
        Assert.True(iwate.IsImmediate);
        Assert.True(reports[2].Areas[0].HasArrived);
    }

    [Fact]
    public void ParsesWolfxTsunami()
    {
        var warning = WolfxParser.ParseTsunami(Samples.Json("wolfx/tsunami_warning.json"))!;
        Assert.Equal(new DateTimeOffset(2024, 4, 3, 9, 1, 28, Jst), warning.IssuedAt);
        Assert.Equal(TsunamiGrade.Warning, warning.Grade);
        Assert.Equal(["沖縄本島地方", "宮古島・八重山地方"], warning.InEffect.Take(2).Select(a => a.Name));
        Assert.Equal(new DateTimeOffset(2024, 4, 3, 10, 0, 0, Jst), warning.InEffect[0].ArrivalTime);
        Assert.Equal("3m", warning.InEffect[0].Height);
        Assert.Equal(TsunamiGrade.Forecast, warning.Areas[^1].Grade);

        var major = WolfxParser.ParseTsunami(Samples.Json("wolfx/tsunami_major_warning.json"))!;
        Assert.Equal((TsunamiGrade.MajorWarning, "巨大"), (major.Grade, major.InEffect[0].Height));

        Assert.Empty(WolfxParser.ParseTsunami(Samples.Json("wolfx/tsunami_cleared.json"))!.Areas);
        Assert.Empty(WolfxParser.ParseTsunami(Samples.Json("wolfx/tsunami_forecast_only.json"))!.InEffect);
        // 「不明」は解除ではない
        Assert.Null(WolfxParser.ParseTsunami(Samples.Json("wolfx/tsunami_cancelled.json")));
    }

    [Fact]
    public void ParsesJmaTsunami()
    {
        var entry = JmaParser.ParseList(Samples.File("jma/tsunami_list.json"))[0];
        Assert.True(entry.IsTsunamiWarning);
        var forecast = JmaParser.ParseTsunami(entry, Samples.File("jma/tsunami_forecast.json"));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 22, 0, 55, Jst), forecast.IssuedAt);
        Assert.Equal((5, TsunamiGrade.Forecast, "0.2m未満"), (forecast.Areas.Count, forecast.Grade, forecast.Areas[0].Height));
        Assert.Empty(forecast.InEffect);
    }

    [Theory]
    [InlineData("53", "大津波警報：発表", """{"TsunamiHeight":">10"}""", TsunamiGrade.MajorWarning, "10m超")]
    [InlineData("51", "津波警報", """{"TsunamiHeight":"3"}""", TsunamiGrade.Warning, "3m")]
    [InlineData("62", "津波注意報", """{}""", TsunamiGrade.Watch, "")]
    [InlineData("52", "大津波警報", """{"TsunamiHeight":"巨大","Condition":"不明"}""", TsunamiGrade.MajorWarning, "巨大")]
    [InlineData("99", "津波警報（新しい番号）", """{"TsunamiHeight":"３ｍ"}""", TsunamiGrade.Warning, "3m")]
    public void ParsesJmaGradesAndHeights(string code, string name, string height, TsunamiGrade grade, string expected)
    {
        var entry = JmaParser.ParseList(Samples.File("jma/tsunami_list.json"))[0];
        var report = JmaParser.ParseTsunami(entry, $$$"""
            {"Body":{"Tsunami":{"Forecast":{"Item":[{"Area":{"Name":"岩手県"},"Category":{"Kind":{"Code":"{{{code}}}","Name":"{{{name}}}"} },"MaxHeight": {{{height}}} },
            {"Area":{"Name":"宮城県"},"Category":{"Kind":{"Code":"60","Name":"津波注意報解除"} } }] } } } }
            """);
        Assert.Equal([new TsunamiArea("岩手県", grade, expected, null, "")], report.Areas);
    }

    [Fact]
    public void JmaQuakesMatchTheFormOfOtherSources()
    {
        var entries = JmaParser.ParseList(Samples.File("jma/quake_list.json"));
        var detail = entries.Single(e => e.QuakeType == QuakeReportType.DetailScale);
        var quake = JmaParser.ParseQuake(detail, Samples.File("jma/quake_detail.json"))!;
        Assert.Equal(new Hypocenter("熊本県天草・芦北地方", 32.3, 130.5, 0, 2.6), quake.Hypocenter);
        Assert.Equal((10, "None"), (quake.MaxScale, quake.DomesticTsunami));
        Assert.Contains(new ObservedPoint("熊本県", "水俣市牧ノ内", false, 10), quake.Points);
        Assert.Equal("水俣市", Samples.Catalog.FindByStation("熊本県", "水俣市牧ノ内")!.Name);

        var prompt = JmaParser.ParseQuake(entries.Single(e => e.QuakeType == QuakeReportType.ScalePrompt), Samples.File("jma/quake_prompt.json"))!;
        Assert.Equal([new ObservedPoint("東京都", "東京都２３区", true, 30), new ObservedPoint("東京都", "東京都多摩東部", true, 30)], prompt.Points);
        Assert.Equal("Checking", prompt.DomesticTsunami);

        var destination = entries.Single(e => e.QuakeType == QuakeReportType.Destination);
        Assert.Equal((100, 4.3, prompt.OccurredAt), (destination.Hypocenter.DepthKm!.Value, destination.Hypocenter.Magnitude!.Value, destination.OccurredAt));
        Assert.Null(entries.Single(e => e.QuakeType == QuakeReportType.Foreign).Hypocenter.DepthKm);
    }

    [Fact]
    public void SpecialNoticesHaveTheSameKeyFromEverySource()
    {
        var wolfx = Assert.Single(WolfxParser.ParseSpecials(Samples.Json("wolfx/special.json"))); // 定例解説は含めない
        var entry = JmaParser.ParseList(Samples.File("jma/quake_list.json")).Single(e => e.SpecialKind is not null);
        var jma = JmaParser.ParseSpecial(entry, Samples.File("jma/subsequent.json"))!;
        Assert.Equal(SpecialKind.SubsequentEarthquake, wolfx.Kind);
        Assert.Equal((wolfx.Key, wolfx.FullTitle, wolfx.Text), (jma.Key, jma.FullTitle, jma.Text));
    }

    [Fact]
    public void ParsesFeltReports()
    {
        var felt = Assert.IsType<FeltReport>(MessageParser.Parse(Samples.File("p2p/felt.json")));
        Assert.True(felt.Confidence > 0.9);
        Assert.Equal(["東京", "神奈川"], felt.Prefs.Take(2));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"Body":[]}""")]
    [InlineData("""{"Body":{"Tsunami":{"Forecast":{"Item":[1,null,{}]}},"Intensity":{"Observation":{"Pref":[{"Area":[{"City":[3]}]}]}}}}""")]
    public void BrokenJmaFilesAreHarmless(string json)
    {
        var entries = JmaParser.ParseList(Samples.File("jma/quake_list.json"));
        foreach (var parse in new Func<FeedMessage?>[]
                 {
                     () => JmaParser.ParseTsunami(entries[0], json), () => JmaParser.ParseQuake(entries[0], json),
                     () => JmaParser.ParseSpecial(entries.Single(e => e.SpecialKind is not null), json),
                 })
        {
            var error = Record.Exception(parse);
            Assert.True(error is null or JsonException or InvalidOperationException, error?.ToString());
        }
    }
}

public class CoastCatalogTests
{
    private static Municipality Find(string pref, string name) => Samples.Catalog.Find(pref, name)!;

    [Theory]
    [InlineData("北海道", "根室市", "北海道太平洋沿岸東部")]
    [InlineData("岩手県", "宮古市", "岩手県")]
    [InlineData("東京都", "江東区", "東京湾内湾")]
    [InlineData("青森県", "むつ市", "陸奥湾")]
    [InlineData("沖縄県", "石垣市", "宮古島・八重山地方")]
    public void FindsSeasideOfMunicipality(string pref, string name, string coast) =>
        Assert.Contains(coast, Samples.Coasts.SeasideOf(Find(pref, name)));

    [Theory]
    [InlineData("北海道", "むかわ町", "北海道太平洋沿岸西部")] // 隣の「中部」との境に近い
    [InlineData("北海道", "浦幌町", "北海道太平洋沿岸中部")]
    [InlineData("福岡県", "北九州市小倉北区", "福岡県日本海沿岸")]
    [InlineData("福岡県", "北九州市門司区", "福岡県瀬戸内海沿岸")]
    [InlineData("三重県", "伊勢市", "三重県南部")]
    [InlineData("佐賀県", "唐津市", "佐賀県北部")]
    public void DoesNotMixInTheNeighbouringArea(string pref, string name, string coast) =>
        Assert.Equal([coast], Samples.Coasts.SeasideOf(Find(pref, name)));

    [Fact]
    public void PutsTheCoastNearerToTheRegisteredPointFirst()
    {
        var yakumo = Find("北海道", "八雲町"); // 太平洋側と日本海側の両方に面する
        Assert.Equal(["北海道太平洋沿岸西部", "北海道日本海沿岸南部"], Samples.Coasts.SeasideOf(yakumo with { Lat = 42.256, Lon = 140.265 }));
        Assert.Equal(["北海道日本海沿岸南部", "北海道太平洋沿岸西部"], Samples.Coasts.SeasideOf(yakumo with { Lat = 42.127, Lon = 139.985 }));
        var report = Report(("北海道太平洋沿岸西部", TsunamiGrade.Watch), ("北海道日本海沿岸南部", TsunamiGrade.Watch));
        Assert.Equal("北海道日本海沿岸南部", Samples.Coasts.FindLocal(report, yakumo with { Lat = 42.127, Lon = 139.985 })!.Name);
    }

    [Theory]
    [InlineData("長野県", "長野市")]
    [InlineData("京都府", "京都市左京区")]
    [InlineData("岩手県", "盛岡市")]
    public void InlandMunicipalitiesHaveNoSeaside(string pref, string name) => Assert.Empty(Samples.Coasts.SeasideOf(Find(pref, name)));

    [Fact]
    public void EveryMunicipalityKeyExistsAndEveryCoastIsUsed()
    {
        var used = Samples.Catalog.Municipalities.SelectMany(Samples.Coasts.SeasideOf).ToHashSet();
        Assert.Equal(66, Samples.Coasts.Coasts.Count);
        Assert.Empty(Samples.Coasts.Coasts.Select(c => c.Name).Except(used));
    }

    private static TsunamiReport Report(params (string Name, TsunamiGrade Grade)[] areas) =>
        new("", null, DateTimeOffset.UnixEpoch, [.. areas.Select(a => new TsunamiArea(a.Name, a.Grade, "", null, ""))]);

    [Fact]
    public void PicksTheHeaviestOfNearbyCoasts()
    {
        var report = Report(("陸奥湾", TsunamiGrade.Watch), ("青森県太平洋沿岸", TsunamiGrade.Warning), ("岩手県", TsunamiGrade.MajorWarning));
        Assert.Equal("青森県太平洋沿岸", Samples.Coasts.FindLocal(report, Find("青森県", "むつ市"))!.Name);
        Assert.Null(Samples.Coasts.FindLocal(report, Find("長野県", "長野市")));
        Assert.Null(Samples.Coasts.FindLocal(report, null));
    }

    [Fact]
    public void WarningsReachALittleFurtherInlandThanAdvisories()
    {
        var bunkyo = Find("東京都", "文京区"); // 海から約5km
        Assert.Null(Samples.Coasts.FindLocal(Report(("東京湾内湾", TsunamiGrade.Watch)), bunkyo));
        Assert.NotNull(Samples.Coasts.FindLocal(Report(("東京湾内湾", TsunamiGrade.Warning)), bunkyo));
    }

    [Fact]
    public void RenamedAreaInTheSamePrefectureStillCounts()
    {
        var report = Report(("岩手県北部沿岸（新名称）", TsunamiGrade.Watch));
        Assert.NotNull(Samples.Coasts.FindLocal(report, Find("岩手県", "宮古市")));
        Assert.Null(Samples.Coasts.FindLocal(report, Find("宮城県", "石巻市")));
        Assert.Null(Samples.Coasts.FindLocal(report, Find("岩手県", "盛岡市")));
    }
}

public class NoticeMonitorTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 4, 20, 8, 0, 0, TimeSpan.Zero));
    private readonly NoticeMonitor _monitor;
    private readonly List<(TsunamiChange Change, TsunamiGrade? Local)> _alerts = [];
    private readonly List<string> _specials = [];

    public NoticeMonitorTests()
    {
        _monitor = new NoticeMonitor(Samples.Coasts, _time) { Home = Samples.Catalog.Find("岩手県", "宮古市") };
        _monitor.TsunamiAlert += (s, c) => _alerts.Add((c, s.Local?.Grade));
        _monitor.SpecialAlert += s => _specials.Add(s.Key);
    }

    private static List<TsunamiReport> RealSequence() =>
        [.. MessageParser.ParseHistory(Samples.File("p2p/tsunami.json")).Cast<TsunamiReport>().OrderBy(r => r.IssuedAt)];

    private static TsunamiReport FromOtherSource(TsunamiReport r) => r with { Id = "other-" + r.Id };

    [Fact]
    public void AlertsOncePerChangeEvenWithThreeSources()
    {
        foreach (var report in RealSequence())
        {
            _monitor.Handle(report);
            _monitor.Handle(FromOtherSource(report));
        }
        Assert.Equal([(TsunamiChange.Raised, TsunamiGrade.Warning), (TsunamiChange.Lowered, TsunamiGrade.Watch), (TsunamiChange.Lifted, null)], _alerts);
        Assert.Null(_monitor.Tsunami);
    }

    [Fact]
    public void LateOldReportDoesNotReviveALiftedWarning()
    {
        var reports = RealSequence();
        _monitor.Handle(reports[^1]);
        _monitor.Handle(reports[0]);
        Assert.Null(_monitor.Tsunami);
        Assert.Empty(_alerts);
    }

    [Fact]
    public void DistantCoastAlertsOnlyWhenAsked()
    {
        _monitor.Home = Samples.Catalog.Find("高知県", "高知市");
        _monitor.Handle(RealSequence()[0]);
        Assert.Empty(_alerts);
        Assert.Equal((TsunamiGrade.Warning, false), (_monitor.Tsunami!.Report.Grade, _monitor.Tsunami.IsLocalInEffect));

        _monitor.NotifyAll = true;
        _monitor.Handle(RealSequence()[2]);
        Assert.Equal([(TsunamiChange.Raised, null)], _alerts);
    }

    [Fact]
    public void AlertsAgainWhenTheExpectedHeightRises()
    {
        var minute = 0;
        void Issue(TsunamiGrade grade, string height) => _monitor.Handle(new TsunamiReport($"h{minute}", null, _time.GetUtcNow().AddMinutes(minute++),
            [new TsunamiArea("岩手県", grade, height, null, "")]));
        Issue(TsunamiGrade.MajorWarning, "5m");
        Issue(TsunamiGrade.MajorWarning, "5m");
        Assert.Single(_alerts);
        Issue(TsunamiGrade.MajorWarning, "10m");
        Issue(TsunamiGrade.MajorWarning, "10m超");
        Assert.Equal([TsunamiChange.Raised, TsunamiChange.Raised, TsunamiChange.Raised], _alerts.Select(a => a.Change));
        Issue(TsunamiGrade.MajorWarning, "巨大"); // 言い回しが変わっただけ
        Issue(TsunamiGrade.MajorWarning, "5m");
        Assert.Equal(3, _alerts.Count);
        Issue(TsunamiGrade.Warning, "3m");
        Assert.Equal(TsunamiChange.Lowered, _alerts[^1].Change);
    }

    [Theory]
    [InlineData("巨大", 11)]
    [InlineData("10m超", 11)]
    [InlineData("10m", 10)]
    [InlineData("高い", 3)]
    [InlineData("3m", 3)]
    [InlineData("0.2m未満", 0.2)]
    [InlineData("", 0)]
    public void ReadsHeights(string text, double meters) => Assert.Equal(meters, new TsunamiArea("岩手県", TsunamiGrade.Watch, text, null, "").HeightMeters);

    [Fact]
    public void OwnCoastMattersMoreThanHeavierWarningsElsewhere()
    {
        _monitor.NotifyAll = true;
        _monitor.Home = Samples.Catalog.Find("高知県", "高知市");
        var iwate = new TsunamiArea("岩手県", TsunamiGrade.MajorWarning, "5m", null, "");
        void Issue(int minute, params TsunamiArea[] areas) => _monitor.Handle(new TsunamiReport($"o{minute}", null, _time.GetUtcNow().AddMinutes(minute), areas));
        Issue(0, iwate);
        Issue(1, iwate, new TsunamiArea("高知県", TsunamiGrade.Watch, "1m", null, "")); // 近くにも注意報が加わった
        Issue(2, iwate); // 近くだけ解除された
        Issue(3);
        Assert.Equal([(TsunamiChange.Raised, null), (TsunamiChange.Raised, TsunamiGrade.Watch), (TsunamiChange.Lifted, null), (TsunamiChange.Lifted, null)], _alerts);
    }

    [Fact]
    public void ChangingHomeDuringAWarningAlertsForTheNewPlace()
    {
        _monitor.Home = Samples.Catalog.Find("高知県", "高知市");
        _monitor.Handle(RealSequence()[0]);
        _monitor.Home = Samples.Catalog.Find("岩手県", "宮古市");
        _monitor.Home = Samples.Catalog.Find("岩手県", "宮古市");
        Assert.Equal([(TsunamiChange.Raised, TsunamiGrade.Warning)], _alerts);
    }

    [Fact]
    public void ForecastOfSlightSeaLevelChangeIsNotAnAlert()
    {
        _monitor.Handle(JmaParser.ParseTsunami(JmaParser.ParseList(Samples.File("jma/tsunami_list.json"))[0], Samples.File("jma/tsunami_forecast.json")));
        Assert.Empty(_alerts);
        Assert.Null(_monitor.Tsunami);
    }

    [Fact]
    public void DrillDoesNotDisturbTheRealWarning()
    {
        var drill = new TsunamiReport("drill", null, _time.GetUtcNow(), [new TsunamiArea("岩手県", TsunamiGrade.Watch, "1m", null, "")]);
        _monitor.HandleDrill(drill);
        Assert.True(_monitor.Tsunami!.IsDrill);
        _monitor.Handle(RealSequence()[0]);
        Assert.False(_monitor.Tsunami!.IsDrill);
        _monitor.HandleDrill(drill);
        _monitor.ClearDrill();
        Assert.False(_monitor.Tsunami!.IsDrill);
        Assert.Equal([(TsunamiChange.Raised, TsunamiGrade.Watch), (TsunamiChange.Raised, TsunamiGrade.Warning)], _alerts);
    }

    [Fact]
    public void SpecialNoticeStaysForAWeekAndAlertsOnce()
    {
        var special = Assert.Single(WolfxParser.ParseSpecials(Samples.Json("wolfx/special.json")));
        _time.SetUtcNow(special.IssuedAt.AddDays(6));
        _monitor.Handle(special);
        _monitor.Handle(special with { Id = "jma" });
        Assert.Equal([special.Key], _specials);
        Assert.Single(_monitor.Specials);
        _time.Advance(TimeSpan.FromDays(1));
        Assert.Empty(_monitor.Specials);
    }

    [Fact]
    public void ExpiredOrCancelledSpecialNoticeIsSilent()
    {
        var special = Assert.Single(WolfxParser.ParseSpecials(Samples.Json("wolfx/special.json")));
        _time.SetUtcNow(special.IssuedAt.AddDays(8));
        _monitor.Handle(special);
        _time.SetUtcNow(special.IssuedAt.AddDays(9));
        _monitor.Handle(special with { IssuedAt = special.IssuedAt.AddDays(9), IsCancelled = true });
        Assert.Empty(_specials);
        Assert.Empty(_monitor.Specials);
    }

    [Fact]
    public void FeltReportsDisappearWhenTheyStop()
    {
        var felt = (FeltReport)MessageParser.Parse(Samples.File("p2p/felt.json"))!;
        _monitor.Handle(felt with { Confidence = 0 });
        Assert.Null(_monitor.Felt);
        _monitor.Handle(felt);
        Assert.NotNull(_monitor.Felt);
        _time.Advance(TimeSpan.FromSeconds(91));
        Assert.Null(_monitor.Felt);
    }
}

public class SourceFallbackTests
{
    [Fact]
    public void WolfxQuakesHaveTheSameContentAsTheOfficialData()
    {
        var quakes = WolfxParser.ParseQuakes(Samples.Json("wolfx/quake_detail.json")).ToList();
        Assert.Equal([QuakeReportType.DetailScale, QuakeReportType.ScalePrompt, QuakeReportType.Destination, QuakeReportType.DetailScale], quakes.Select(q => q.Type));

        var entries = JmaParser.ParseList(Samples.File("jma/quake_list.json"));
        foreach (var (wolfx, file) in new[] { (quakes[0], "quake_detail"), (quakes[1], "quake_prompt") })
        {
            var official = JmaParser.ParseQuake(entries.Single(e => e.QuakeType == wolfx.Type), Samples.File($"jma/{file}.json"))!;
            Assert.Equal(official.Points, wolfx.Points);
            Assert.Equal(official with { Id = "", Points = [], Hypocenter = Hypocenter.None }, wolfx with { Id = "", Points = [], Hypocenter = Hypocenter.None });
            Assert.Equal(official.Hypocenter, wolfx.Hypocenter);
        }
    }

    [Fact]
    public void ReadsTheNewestQuakeFromTheWolfxList()
    {
        var head = WolfxParser.ParseListHead(Samples.Json("wolfx/quake_list.json"));
        Assert.Equal((QuakeReportType.DetailScale, new DateTimeOffset(2026, 12, 25, 17, 9, 0, TimeSpan.FromHours(9))), head);
        Assert.Null(WolfxParser.ParseListHead(default));
    }

    [Fact]
    public void JmaFillsInWhenP2pMissedAReportAndDoesNotAlertTwice()
    {
        var entries = JmaParser.ParseList(Samples.File("jma/quake_list.json"));
        var quake = JmaParser.ParseQuake(entries.Single(e => e.QuakeType == QuakeReportType.DetailScale), Samples.File("jma/quake_detail.json"))!;
        var monitor = new QuakeMonitor(Samples.Catalog, new FakeTimeProvider(quake.IssuedAt!.Value)) { Home = Samples.Catalog.Find("熊本県", "水俣市"), NotifyScale = 10 };
        var alerts = 0;
        monitor.QuakeAlert += (_, _) => alerts++;
        Assert.False(monitor.HasReport(quake.Type, quake.OccurredAt, quake.IssuedAt.Value));
        monitor.HandleHistory([quake], quake.IssuedAt.Value.AddSeconds(30));
        Assert.True(monitor.HasReport(quake.Type, quake.OccurredAt, quake.IssuedAt.Value));
        monitor.HandleLive(quake with { Id = "p2p" });
        Assert.Equal((1, 1), (alerts, monitor.Records.Count));
    }

    [Fact]
    public void OlderReportOfTheSameTypeDoesNotReplaceACorrection()
    {
        var monitor = new QuakeMonitor(Samples.Catalog, TimeProvider.System);
        var corrected = Samples.Quake(Samples.QuakeJson("new", "DetailScale", maxScale: 50));
        monitor.HandleLive(corrected);
        monitor.HandleLive(corrected with { Id = "old", MaxScale = 40, IssuedAt = corrected.IssuedAt - TimeSpan.FromMinutes(3) });
        Assert.Equal(50, monitor.Records[0].MaxScale);
    }
}

public class EewUrgencyTests
{
    [Fact]
    public void EewGivesWayToTsunamiOnceTheShakingHasPassedOrItIsCancelled()
    {
        var time = new FakeTimeProvider();
        var received = new DateTimeOffset(2026, 12, 25, 5, 58, 10, TimeSpan.FromHours(9));
        var area = new EewArea("千葉県", "千葉県北西部", 45, 50, EewArrival.Expected, received.AddSeconds(30));
        var report = new EewReport("e", received, "E", 1, received, false, false, received.AddSeconds(-10), Hypocenter.None, [area]);
        var status = new EewStatus(report, area, false, time.GetTimestamp());
        Assert.True(status.IsUrgent(Samples.Chiba, time));
        Assert.False((status with { Local = null }).IsUrgent(Samples.Chiba, time)); // 現在地が対象外
        Assert.False((status with { Report = report with { IsCancelled = true } }).IsUrgent(Samples.Chiba, time));
        time.Advance(TimeSpan.FromSeconds(49));
        Assert.True(status.IsUrgent(Samples.Chiba, time)); // 揺れている最中
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(status.IsUrgent(Samples.Chiba, time));
    }

    [Fact]
    public void EstimatesTheArrivalWhenTheSourceDoesNotStateIt()
    {
        var time = new FakeTimeProvider();
        var received = new DateTimeOffset(2026, 12, 25, 5, 58, 10, TimeSpan.FromHours(9));
        var area = new EewArea("", "千葉県北西部", 45, 50, EewArrival.Unstated, null);
        var report = new EewReport("e", received, "E", 1, received, false, false, received.AddSeconds(-10), new Hypocenter("福島県沖", 37.7, 141.8, 50, 7.4), [area]);
        var status = new EewStatus(report, area, false, time.GetTimestamp()); // 約270km。揺れが届くのは約60秒後
        time.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal(ArrivalKind.Estimate, status.ArrivalAt(Samples.Chiba, time).Kind);
        Assert.True(status.IsUrgent(Samples.Chiba, time));
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.False(status.IsUrgent(Samples.Chiba, time));
    }
}
