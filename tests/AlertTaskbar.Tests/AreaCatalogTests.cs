using AlertTaskbar.Core;

namespace AlertTaskbar.Tests;

public class AreaCatalogTests
{
    private readonly AreaCatalog _catalog = AreaCatalog.Default;

    [Fact]
    public void CoversAllPrefecturesAndAreas()
    {
        Assert.Equal(47, _catalog.Prefectures.Count);
        Assert.Equal(188, _catalog.Municipalities.Select(m => m.Area).Distinct().Count());
        Assert.Equal(_catalog.Municipalities.Count, _catalog.Municipalities.Select(m => m.FullName).Distinct().Count());
    }

    [Theory]
    [InlineData(35.6812, 139.7671, "東京都", "千代田区", "東京都２３区")]       // 東京駅
    [InlineData(35.6131, 140.1134, "千葉県", "千葉市中央区", "千葉県北西部")]   // 千葉駅
    [InlineData(43.0687, 141.3508, "北海道", "札幌市北区", "石狩地方中部")]     // 札幌駅
    [InlineData(34.7025, 135.4959, "大阪府", "大阪市北区", "大阪府北部")]       // 大阪駅
    [InlineData(26.2124, 127.6809, "沖縄県", "那覇市", "沖縄県本島中南部")]     // 那覇市役所
    [InlineData(31.8570, 129.8600, "鹿児島県", "薩摩川内市（甑島）", "鹿児島県甑島")]
    [InlineData(35.5494, 139.7798, "東京都", "大田区", "東京都２３区")]         // 羽田空港
    public void FindsMunicipalityByLocation(double lat, double lon, string pref, string name, string area)
    {
        var m = _catalog.FindByLocation(lat, lon);
        Assert.Equal((pref, name, area), (m?.Pref, m?.Name, m?.Area));
    }

    [Theory]
    [InlineData(37.5665, 126.9780)]   // ソウル
    [InlineData(30.0, 150.0)]         // 太平洋
    [InlineData(0, 0)]
    public void ReturnsNullOutsideJapan(double lat, double lon) => Assert.Null(_catalog.FindByLocation(lat, lon));

    [Fact]
    public void EveryRepresentativePointResolvesToItsOwnMunicipality()
    {
        var wrong = _catalog.Municipalities.Where(m => _catalog.FindByLocation(m.Lat, m.Lon) != m).Select(m => m.FullName);
        Assert.Empty(wrong);
    }

    [Theory]
    [InlineData("千葉県", "千葉中央区都町", "千葉市中央区")]
    [InlineData("東京都", "東京千代田区大手町", "千代田区")]
    [InlineData("東京都", "東京府中市寿町", "府中市")]
    [InlineData("大阪府", "大阪堺市堺区山本町", "堺市堺区")]
    [InlineData("石川県", "輪島市鳳至町", "輪島市")]
    [InlineData("北海道", "渡島北斗市中央", "北斗市")]
    [InlineData("和歌山県", "和歌山日高川町土生", "日高川町")]
    [InlineData("茨城県", "龍ケ崎市役所", "龍ケ崎市")]
    [InlineData("高知県", "梼原町広野", "檮原町")]
    [InlineData("鹿児島県", "薩摩川内市中郷", "薩摩川内市")]
    [InlineData("鹿児島県", "薩摩川内市下甑町青瀬", "薩摩川内市（甑島）")]
    [InlineData("長崎県", "佐世保市宇久町", "佐世保市（宇久島）")]
    [InlineData("長崎県", "佐世保市干尽町", "佐世保市")]
    [InlineData("東京都", "東京国際空港", "大田区")]
    [InlineData("新潟県", "新潟空港", "新潟市東区")]
    public void FindsMunicipalityByStationName(string pref, string station, string name) =>
        Assert.Equal(name, _catalog.FindByStation(pref, station)?.Name);

    [Fact]
    public void AreaNamesIgnoreWidth()
    {
        Assert.True(AreaCatalog.SameArea("東京都23区", "東京都２３区"));
        Assert.True(_catalog.IsKnownArea("東京都23区"));
        Assert.False(_catalog.IsKnownArea("東京都中央部"));
    }
}
