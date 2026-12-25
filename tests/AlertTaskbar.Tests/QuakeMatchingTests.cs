using AlertTaskbar.Core;
using Microsoft.Extensions.Time.Testing;

namespace AlertTaskbar.Tests;

/// <summary>いくつにも分けて届く発表を、地震ごとに正しくまとめられるか。値は、実際の地震の発表に合わせてある。</summary>
public class QuakeMatchingTests
{
    private static readonly DateTimeOffset Occurred = new(2026, 7, 28, 23, 1, 0, TimeSpan.FromHours(9));

    private readonly QuakeMonitor _monitor;
    private readonly List<int> _alerts = [];

    public QuakeMatchingTests()
    {
        _monitor = new QuakeMonitor(Samples.Catalog, new FakeTimeProvider()) { Home = Samples.Catalog.Find("熊本県", "宇城市"), NotifyScale = 30 };
        _monitor.QuakeAlert += (_, local) => _alerts.Add(local.Scale);
    }

    private static QuakeReport Report(QuakeReportType type, int minute, double issuedAfterMinutes, string name = "", double lat = 32.6, double lon = 130.7,
        int depth = 10, double magnitude = 4.8, params ObservedPoint[] points)
    {
        var issuedAt = Occurred.AddMinutes(issuedAfterMinutes);
        return new QuakeReport($"{type}-{minute}-{issuedAfterMinutes}-{lat}", issuedAt, type, issuedAt, Occurred.AddMinutes(minute),
            name.Length > 0 ? new Hypocenter(name, lat, lon, depth, magnitude) : Hypocenter.None, points.Select(p => p.Scale).DefaultIfEmpty(-1).Max(), "", points);
    }

    private static readonly ObservedPoint[] Prompt = [new("熊本県", "熊本県熊本", true, 40), new("長崎県", "長崎県島原半島", true, 30)];
    private static readonly ObservedPoint[] Detail =
        [new("熊本県", "宇城市松橋町", false, 40), new("熊本県", "八代市平山新町", false, 40), new("長崎県", "南島原市北有馬町", false, 30)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 別の配信元から、逆の順番で届いた
    public void JoinsReportsWhoseTimeWasCorrected(bool reversed)
    {
        // 震度速報では23:01、震源が決まってからは23:02とされた地震
        QuakeReport[] reports =
        [
            Report(QuakeReportType.ScalePrompt, 0, 2.2, points: Prompt),
            Report(QuakeReportType.Destination, 1, 4.2, "熊本県熊本地方"),
            Report(QuakeReportType.DetailScale, 1, 5, "熊本県熊本地方", points: Detail),
        ];
        foreach (var report in reversed ? reports.Reverse() : reports) _monitor.HandleLive(report);
        var record = Assert.Single(_monitor.Records);
        Assert.Equal((Occurred.AddMinutes(1), "熊本県熊本地方", 40), (record.OccurredAt, record.PlaceText, record.MaxScale));
        Assert.Equal([40], _alerts);
    }

    [Fact]
    public void JoinsPromptsThatGrowWhileTheTimeIsCorrected()
    {
        _monitor.HandleLive(Report(QuakeReportType.ScalePrompt, 0, 2, points: Prompt[..1]));
        _monitor.HandleLive(Report(QuakeReportType.ScalePrompt, 1, 2.3, points: Prompt));
        _monitor.HandleLive(Report(QuakeReportType.ScalePrompt, 0, 2.1, points: Prompt[..1])); // 遅れて届いた古い速報
        var record = Assert.Single(_monitor.Records);
        Assert.Equal((Occurred.AddMinutes(1), 2), (record.OccurredAt, record.AreaIntensities(Samples.Catalog).Count));
    }

    public static TheoryData<string, QuakeReport> DifferentQuakes => new()
    {
        { "速報より前に発表された", Report(QuakeReportType.DetailScale, -2, 1, "熊本県熊本地方", points: Detail) },
        { "3分離れている", Report(QuakeReportType.DetailScale, 3, 6, "熊本県熊本地方", points: Detail) },
        { "速報の区域の揺れが弱い", Report(QuakeReportType.DetailScale, 1, 5, "熊本県熊本地方", points: new ObservedPoint("熊本県", "宇城市松橋町", false, 20)) },
        { "速報の区域が揺れるはずのない遠さ", Report(QuakeReportType.Destination, 1, 5, "根室半島南東沖", 43, 146, 40, 5) },
        { "速報の区域を含まない別の速報", Report(QuakeReportType.ScalePrompt, 1, 3, points: new ObservedPoint("石川県", "石川県能登", true, 40)) },
    };

    [Theory]
    [MemberData(nameof(DifferentQuakes))]
    public void KeepsDifferentQuakesApart(string reason, QuakeReport other)
    {
        _monitor.HandleLive(Report(QuakeReportType.ScalePrompt, 0, 2.2, points: Prompt));
        _monitor.HandleLive(other);
        Assert.True(_monitor.Records.Count == 2, reason);
    }

    [Fact]
    public void SeparatesSwarmQuakesInTheSameMinuteByLocation()
    {
        // トカラ列島近海の群発地震では、同じ分に同じ震源名の地震が2つ起きた
        var point = new ObservedPoint("鹿児島県", "鹿児島十島村悪石島", false, 20);
        _monitor.HandleLive(Report(QuakeReportType.DetailScale, 0, 3, "トカラ列島近海", 29.4, 129.5, 30, 2.8, point));
        _monitor.HandleLive(Report(QuakeReportType.DetailScale, 0, 6, "トカラ列島近海", 29.2, 129.2, 20, 2.9, point));
        Assert.Equal([2.9, 2.8], _monitor.Records.Select(r => r.Hypocenter.Magnitude!.Value).OrderDescending());

        // 位置が同じなら、規模を見直した続報
        _monitor.HandleLive(Report(QuakeReportType.DetailScale, 0, 9, "トカラ列島近海", 29.4, 129.5, 30, 3.1, point));
        Assert.Equal([3.1, 2.9], _monitor.Records.Select(r => r.Hypocenter.Magnitude!.Value).OrderDescending());

        // 訂正なら、位置が変わっていても同じ地震
        _monitor.HandleLive(Report(QuakeReportType.DetailScale, 0, 12, "トカラ列島近海", 29.5, 129.6, 10, 3.2, point) with { IsCorrection = true });
        Assert.Equal(2, _monitor.Records.Count);
    }

    [Fact]
    public void OlderReportArrivingLateDoesNotReplaceTheNewerMagnitude()
    {
        _monitor.HandleLive(Report(QuakeReportType.DetailScale, 0, 8, "熊本県熊本地方", magnitude: 7.6, points: Detail));
        _monitor.HandleLive(Report(QuakeReportType.Destination, 0, 3, "熊本県熊本地方", magnitude: 7.2));
        Assert.Equal(7.6, Assert.Single(_monitor.Records).Hypocenter.Magnitude);
    }

    [Fact]
    public void SortsAgainWhenTheTimeIsCorrected()
    {
        _monitor.HandleLive(Report(QuakeReportType.ScalePrompt, 0, 2.2, points: Prompt));
        _monitor.HandleLive(Report(QuakeReportType.DetailScale, 1, 3, "石川県能登地方", 37.5, 137.2, points: new ObservedPoint("石川県", "輪島市鳳至町", false, 20)));
        _monitor.HandleLive(Report(QuakeReportType.DetailScale, 2, 5, "熊本県熊本地方", points: Detail));
        Assert.Equal(["熊本県熊本地方", "石川県能登地方"], _monitor.Records.Select(r => r.PlaceText));
    }

    [Theory]
    [InlineData("None", false)]
    [InlineData("DestinationOnly", true)]
    [InlineData("ScaleAndDestination", true)]
    public void ReadsTheCorrectionFlag(string value, bool expected) =>
        Assert.Equal(expected, Samples.Quake(Samples.QuakeJson("1", "DetailScale").Replace("\"correct\":\"None\"", $"\"correct\":\"{value}\"")).IsCorrection);
}
