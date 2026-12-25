namespace AlertTaskbar.Core;

/// <summary>緯度経度を画面の座標に変換する。日本周辺の表示用に、横方向を緯度に応じて縮めた簡単な図法を使う。</summary>
public sealed class MapProjection
{
    private readonly double _west, _north, _scaleX, _scaleY;

    private MapProjection(double west, double north, double scaleX, double scaleY, double width, double height)
    {
        (_west, _north, _scaleX, _scaleY) = (west, north, scaleX, scaleY);
        (East, South) = (west + width / scaleX, north - height / scaleY);
    }

    public double West => _west;
    public double North => _north;
    public double East { get; }
    public double South { get; }

    /// <summary>すべての地点が余白を持って収まる範囲を選ぶ。</summary>
    /// <param name="minSpanDegrees">狭すぎて場所が分からなくならないための、縦方向の最小範囲 (緯度)。</param>
    /// <param name="zoom">収まる大きさを1とした倍率。拡大するほど <paramref name="focus"/> を中央に寄せる。</param>
    public static MapProjection Fit(IReadOnlyCollection<GeoPoint> points, double width, double height, double margin,
        double minSpanDegrees = 2.2, double zoom = 1, GeoPoint? focus = null)
    {
        double south = points.Min(p => p.Lat), north = points.Max(p => p.Lat);
        double west = points.Min(p => p.Lon), east = points.Max(p => p.Lon);
        double lat = (south + north) / 2, lon = (west + east) / 2;
        var shrink = Math.Cos(lat * Math.PI / 180);

        double usableWidth = Math.Max(1, width - margin * 2), usableHeight = Math.Max(1, height - margin * 2);
        var scaleY = Math.Min(usableHeight / Math.Max(north - south, 1e-6), usableWidth / Math.Max((east - west) * shrink, 1e-6));
        scaleY = Math.Min(scaleY, height / minSpanDegrees) * zoom;
        if (focus is { } target)
        {
            var pull = Math.Clamp(Math.Log2(zoom), 0, 1);
            lat += (target.Lat - lat) * pull;
            lon += (target.Lon - lon) * pull;
        }
        var scaleX = scaleY * shrink;
        return new MapProjection(lon - width / 2 / scaleX, lat + height / 2 / scaleY, scaleX, scaleY, width, height);
    }

    public (double X, double Y) Project(double lat, double lon) => ((lon - _west) * _scaleX, (_north - lat) * _scaleY);

    public (double X, double Y) Project(GeoPoint p) => Project(p.Lat, p.Lon);
}
