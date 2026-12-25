using System.Text.Json;
using AlertTaskbar.Core;

namespace AlertTaskbar.Tests;

public class WolfxTests
{
    private static DateTimeOffset Jst(int y, int mo, int d, int h, int mi, int s) => new(y, mo, d, h, mi, s, TimeSpan.FromHours(9));

    [Fact]
    public void ReadsForecastWithoutAreas()
    {
        var e = Samples.Wolfx("forecast_first");
        Assert.Equal(("20261108010441", 1, false, false, false), (e.EventId, e.Serial, e.IsWarning, e.IsFinal, e.IsCancelled));
        Assert.Equal(Jst(2026, 11, 8, 1, 4, 44), e.IssuedAt);
        Assert.Equal(Jst(2026, 11, 8, 1, 4, 38), e.OriginTime);
        Assert.Equal(new Hypocenter("愛知県東部", 35.0, 137.7, 10, 4.4), e.Hypocenter);
        Assert.Equal((30, 0), (e.MaxScale, e.Areas.Count));
        Assert.Equal("第1報", e.SerialText);
    }

    [Fact]
    public void ReadsAreasWithUpperAndLowerIntensity()
    {
        var area = Assert.Single(Samples.Wolfx("forecast_update").Areas);
        Assert.Equal(new EewArea("", "静岡県西部", 30, 40, EewArrival.Arrived, null), area);
        Assert.Equal("3～4程度", area.ScaleText);
    }

    [Fact]
    public void ReadsWarningOfNotoEarthquake()
    {
        var e = Samples.Wolfx("forecast_final");
        Assert.Equal((true, true, 70, 77), (e.IsWarning, e.IsFinal, e.MaxScale, e.Areas.Count));
        Assert.Equal("第46報（最終）", e.SerialText);
        Assert.Equal("6強～7程度", e.Areas.Single(a => a.Name == "石川県能登").ScaleText);
        // PLUM 法の区域に付いている時刻は、到達予想時刻ではない
        var plum = e.Areas.Single(a => a.Name == "石川県加賀");
        Assert.Equal((EewArrival.NoEstimate, null), (plum.Arrival, plum.ArrivalTime));
    }

    [Fact]
    public void EveryAreaNameIsKnownToTheMap()
    {
        foreach (var name in new[] { "forecast_update", "forecast_final", "warning", "plum_forecast", "plum_warning", "sea_earthquake", "assumed_hypocenter" })
            Assert.All(Samples.Wolfx(name).Areas, a => Assert.True(Samples.Catalog.IsKnownArea(a.Name), a.Name));
    }

    [Fact]
    public void ReadsExpectedArrivalTimes()
    {
        var area = Samples.Wolfx("sea_earthquake").Areas.Single(a => a.Name == "東京都２３区");
        Assert.Equal(EewArrival.Expected, area.Arrival);
        Assert.Equal(Jst(2026, 10, 29, 0, 8, 17), area.ArrivalTime);
    }

    [Theory]
    [InlineData("assumed_hypocenter")]
    [InlineData("plum_forecast")]
    [InlineData("plum_warning")]
    [InlineData("level_method")]
    public void AssumedSourceHasNoPositionOrMagnitude(string name)
    {
        var e = Samples.Wolfx(name);
        Assert.True(e.IsAssumed);
        Assert.Null(e.Hypocenter.Location);
        Assert.Null(e.Hypocenter.Magnitude);
        Assert.Contains("震源は推定中", e.SourceText);
        Assert.True(e.MaxScale >= 40);
    }

    [Fact]
    public void UnknownLowerIntensityMeansOrMore() =>
        Assert.Equal("6弱程度以上", Assert.Single(Samples.Wolfx("plum_warning").Areas).ScaleText);

    [Fact]
    public void ReadsCancellation()
    {
        var e = Samples.Wolfx("cancelled");
        Assert.True(e.IsCancelled);
        Assert.Equal("20230906063640", e.EventId);
    }

    [Theory]
    [InlineData("23:59:55", "000010", 2)]  // 日付をまたいで到達
    [InlineData("00:00:05", "235958", 1)]  // 発表直前の時刻
    [InlineData("12:00:00", "120015", 1)]
    public void ArrivalDateIsNearestToAnnouncement(string issued, string arrival, int day)
    {
        using var json = JsonDocument.Parse($$"""
            {"EventID":"E","Serial":1,"AnnouncedTime":"2026/01/01 {{issued}}","WarnArea":[{"Chiiki":"千葉県北西部","Shindo1":"4","Shindo2":"4","Time":"{{arrival}}","Arrive":"未到達"}]}
            """);
        var time = WolfxParser.ParseEew(json.RootElement, null)!.Areas[0].ArrivalTime!.Value;
        Assert.Equal(arrival, time.ToString("HHmmss"));
        Assert.Equal(day == 2 ? new DateTime(2026, 1, 2) : issued.StartsWith("00") ? new DateTime(2025, 12, 31) : new DateTime(2026, 1, 1), time.Date);
    }

    [Theory]
    [InlineData("""{"type":"pong","timestamp":1}""")]
    [InlineData("""{"type":"cenc_eew","EventID":"1","AnnouncedTime":"2026/01/01 00:00:00"}""")]
    [InlineData("""{"type":"jma_eew"}""")]
    [InlineData("[]")]
    public void IgnoresOtherMessages(string text)
    {
        using var json = JsonDocument.Parse(text);
        Assert.Null(WolfxParser.ParseEew(json.RootElement, null));
    }

    [Fact]
    public void ReadsHeartbeatTime()
    {
        using var json = JsonDocument.Parse("""{"type":"heartbeat","ver":29,"id":"431168","timestamp":1798185805932}""");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1798185805932), WolfxParser.ParseHeartbeat(json.RootElement));
    }
}
