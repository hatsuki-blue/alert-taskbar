using AlertTaskbar.Core;
using Microsoft.Extensions.Time.Testing;

namespace AlertTaskbar.Tests;

public class MapTests
{
    private static readonly GeoPoint Tokyo = new(35.6812, 139.7671), Osaka = new(34.7025, 135.4959);

    [Fact]
    public void DistanceAndDestinationAgree()
    {
        Assert.InRange(Geo.DistanceKm(Tokyo, Osaka), 395, 410); // 東京駅〜大阪駅は約403km
        foreach (var bearing in new[] { 0, 90, 200, 330 })
            Assert.Equal(150, Geo.DistanceKm(Tokyo, Geo.Destination(Tokyo, bearing, 150)), 3);
        Assert.True(Geo.Destination(Tokyo, 90, 100).Lon > Tokyo.Lon);
        Assert.True(Geo.Destination(Tokyo, 180, 100).Lat < Tokyo.Lat);
    }

    [Fact]
    public void EveryAreaHasShapeContainingItsMunicipalities()
    {
        Assert.Equal(188, Samples.Catalog.Areas.Count);
        Assert.All(Samples.Catalog.Areas, a => Assert.NotEmpty(a.Rings));
        foreach (var m in Samples.Catalog.Municipalities)
        {
            var points = Samples.Catalog.FindArea(m.Area)!.Rings.SelectMany(r => r).ToArray();
            Assert.InRange(m.Lon, points.Min(p => p.X) - 0.05, points.Max(p => p.X) + 0.05);
            Assert.InRange(m.Lat, points.Min(p => p.Y) - 0.05, points.Max(p => p.Y) + 0.05);
        }
    }

    [Fact]
    public void ProjectionKeepsAllPointsInsideMargin()
    {
        GeoPoint[] points = [Tokyo, Osaka, new(43.06, 141.35)];
        var map = MapProjection.Fit(points, 400, 240, 20);
        foreach (var (x, y) in points.Select(map.Project))
        {
            Assert.InRange(x, 19.9, 380.1);
            Assert.InRange(y, 19.9, 220.1);
        }
        Assert.True(map.Project(Tokyo).X > map.Project(Osaka).X); // 東が右
        Assert.True(map.Project(43, 140).Y < map.Project(35, 140).Y); // 北が上
    }

    [Fact]
    public void ProjectionOfSinglePointIsNotZoomedTooFar()
    {
        var map = MapProjection.Fit([Tokyo], 400, 240, 20);
        Assert.Equal((200, 120), (Math.Round(map.Project(Tokyo).X), Math.Round(map.Project(Tokyo).Y)));
        Assert.Equal(2.2, map.North - map.South, 6);
    }

    [Fact]
    public void ZoomEnlargesAroundFocus()
    {
        GeoPoint[] points = [Tokyo, Osaka];
        var normal = MapProjection.Fit(points, 400, 240, 20);
        var zoomed = MapProjection.Fit(points, 400, 240, 20, zoom: 4, focus: Tokyo);
        Assert.Equal((normal.North - normal.South) / 4, zoomed.North - zoomed.South, 6);
        Assert.Equal((200, 120), (Math.Round(zoomed.Project(Tokyo).X), Math.Round(zoomed.Project(Tokyo).Y)));
        // 倍率1では全体が収まる位置のまま
        Assert.Equal(normal.West, MapProjection.Fit(points, 400, 240, 20, zoom: 1, focus: Tokyo).West, 9);
    }

    [Fact]
    public void AreaIntensitiesUseMaximumPerArea()
    {
        var record = new QuakeRecord(Samples.Quake(Samples.QuakeJson("1", "DetailScale", points:
            [("千葉県", "千葉中央区都町", false, 20), ("千葉県", "船橋市湊町", false, 40), ("東京都", "東京千代田区大手町", false, 10)])));
        Assert.Equal(new Dictionary<string, int> { ["千葉県北西部"] = 40, ["東京都２３区"] = 10 },
            record.AreaIntensities(Samples.Catalog).ToDictionary(a => a.Key.Name, a => a.Value));
    }
}
