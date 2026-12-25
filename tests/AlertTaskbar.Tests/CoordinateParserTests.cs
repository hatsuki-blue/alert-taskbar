using AlertTaskbar.Core;

namespace AlertTaskbar.Tests;

public class CoordinateParserTests
{
    [Theory]
    [InlineData("35.6812, 139.7671")]
    [InlineData("35.6812,139.7671")]
    [InlineData("  35.6812   139.7671 ")]
    [InlineData("(35.6812, 139.7671)")]
    [InlineData("３５．６８１２、１３９．７６７１")]
    [InlineData("139.7671, 35.6812")]
    [InlineData("北緯35.6812度 東経139.7671度")]
    [InlineData("東経139.7671 北緯35.6812")]
    [InlineData("緯度:35.6812 経度:139.7671")]
    [InlineData("N35.6812 E139.7671")]
    [InlineData("35°40'52.3\"N 139°46'01.6\"E")]
    [InlineData("35°40′52.3″N 139°46′01.6″E")]
    [InlineData("北緯35度40分52.3秒、東経139度46分1.6秒")]
    [InlineData("https://www.google.com/maps/@35.6812,139.7671,15z")]
    [InlineData("https://www.google.com/maps?q=35.6812,139.7671")]
    [InlineData("https://www.google.com/maps/place/X/@35.1,139.1,17z/data=!3m1!4b1!4m6!3m5!1s0x0:0x0!8m2!3d35.6812!4d139.7671!16s")]
    public void ReadsCommonFormats(string text)
    {
        var point = CoordinateParser.Parse(text);
        Assert.NotNull(point);
        Assert.Equal(35.6812, point.Value.Lat, 3);
        Assert.Equal(139.7671, point.Value.Lon, 3);
    }

    [Fact]
    public void ReadsSouthAndWestAsNegative() =>
        Assert.Equal(new GeoPoint(-33.5, -70.25), CoordinateParser.Parse("33.5S 70.25W"));

    [Theory]
    [InlineData("")]
    [InlineData("35.6812")]
    [InlineData("東京駅")]
    [InlineData("1丁目2番3号")]
    [InlineData("35.6812, 139.7671, 10")]
    [InlineData("35.6812, 239.7671")]
    [InlineData("N35.6 N36.1")]
    [InlineData("03-1234-5678")]
    [InlineData("35.68.12, 139.7")]
    public void RejectsOtherText(string text) => Assert.Null(CoordinateParser.Parse(text));

    [Fact]
    public void ExactLocationKeepsCityIntensity()
    {
        // 座標を指定しても、市区町村としての震度の判定は変わらない
        var home = Samples.Chiba with { Lat = 35.6, Lon = 140.12 };
        var record = new QuakeRecord(Samples.Quake(Samples.QuakeJson("1", "DetailScale", points: ("千葉県", "千葉中央区都町", false, 30))));
        Assert.Equal(new LocalIntensity(30, LocalScope.City), record.LocalIntensityAt(home, Samples.Catalog));
    }
}
