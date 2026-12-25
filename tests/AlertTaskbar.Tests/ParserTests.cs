using AlertTaskbar.Core;

namespace AlertTaskbar.Tests;

public class ParserTests
{
    [Fact]
    public void ParsesQuakeAsJapanTime()
    {
        var q = Samples.Quake(Samples.QuakeJson("a", "DetailScale", points: ("千葉県", "千葉中央区都町", false, 30)));
        Assert.Equal(QuakeReportType.DetailScale, q.Type);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 5, 58, 0, TimeSpan.FromHours(9)), q.OccurredAt);
        Assert.Equal("M4.5", q.Hypocenter.MagnitudeText);
        Assert.Equal("深さ約70km", q.Hypocenter.DepthText);
        Assert.Equal(new ObservedPoint("千葉県", "千葉中央区都町", false, 30), Assert.Single(q.Points));
    }

    [Fact]
    public void SentinelValuesBecomeUnknown()
    {
        var q = Samples.Quake(Samples.QuakeJson("a", "ScalePrompt", name: ""));
        Assert.Equal(new Hypocenter("", null, null, null, null), q.Hypocenter);
        Assert.Equal("M不明", q.Hypocenter.MagnitudeText);
    }

    [Fact]
    public void ParsesEew()
    {
        var e = Samples.Eew(Samples.EewJson("x", "20261225055800", 2,
            areas: [("千葉", "千葉県北西部", 45, 50, "10", "2026/12/25 05:58:25"), ("東京", "東京都２３区", 50, 99, "11", null)]));
        Assert.Equal(("20261225055800", 2, false), (e.EventId, e.Serial, e.IsCancelled));
        Assert.Equal("5弱～5強程度", e.Areas[0].ScaleText);
        Assert.Equal("5強程度以上", e.Areas[1].ScaleText);
        Assert.Equal(50, e.Areas[1].PeakScale);
        Assert.Equal(EewArrival.Arrived, e.Areas[1].Arrival);
        Assert.Null(e.Areas[1].ArrivalTime);
    }

    [Fact]
    public void AssumedHypocenterIsNotShownAsRealValues()
    {
        var json = Samples.EewJson("x", "E", 1, areas: ("千葉", "千葉県北西部", 45, 99, "19", null)).Replace("\"condition\":\"\"", "\"condition\":\"\\u4EEE\\u5B9A\\u9707\\u6E90\\u8981\\u7D20\"");
        var e = Samples.Eew(json);
        Assert.True(e.IsAssumed);
        Assert.Null(e.Hypocenter.Location);
        Assert.Null(e.Hypocenter.Magnitude);
        Assert.Equal(EewArrival.NoEstimate, e.Areas[0].Arrival);
    }

    [Theory]
    [InlineData("""{"code":555,"areas":[]}""")]
    [InlineData("""{"code":551}""")]
    [InlineData("""{"code":551,"earthquake":{"time":""}}""")]
    [InlineData("[]")]
    [InlineData("null")]
    public void IgnoresUnrelatedOrIncomplete(string json) => Assert.Null(MessageParser.Parse(json));

    [Fact]
    public void ToleratesMissingFields()
    {
        var e = Samples.Eew("""{"code":556,"_id":"z","earthquake":null,"cancelled":true}""");
        Assert.Equal(("z", "z", true, 0), (e.Id, e.EventId, e.IsCancelled, e.Areas.Count));
    }
}
