namespace AlertTaskbar.Core;

/// <summary>
/// 地図に描く波の広がりの目安。地下の構造までは計算せず一定の速さで広がるとみなし、
/// その速さを気象庁の到達予想時刻に合わせることで、秒読みと円の動きをそろえる。
/// </summary>
public sealed record WaveModel(GeoPoint Epicenter, double DepthKm, double SWaveKmPerSecond)
{
    private const double DefaultSWaveSpeed = 3.8, MinSWaveSpeed = 2.8, MaxSWaveSpeed = 5.0;
    /// <summary>P波は S波のおよそ √3 倍の速さで伝わる。</summary>
    private const double PWaveRatio = 1.73;
    private const double DefaultDepthKm = 10;

    /// <returns>震源の位置や発生時刻が分からなければ null。</returns>
    public static WaveModel? Create(EewReport report, EewArea? local, Municipality? home)
    {
        if (report.Hypocenter.Location is not { } epicenter || report.OriginTime is not { } origin) return null;
        var depth = report.Hypocenter.DepthKm ?? DefaultDepthKm;
        var speed = DefaultSWaveSpeed;
        if (home is not null && local?.ArrivalTime is { } arrival && arrival > origin)
        {
            var distance = Math.Sqrt(Math.Pow(Geo.DistanceKm(epicenter, home.Location), 2) + depth * depth);
            speed = Math.Clamp(distance / (arrival - origin).TotalSeconds, MinSWaveSpeed, MaxSWaveSpeed);
        }
        return new WaveModel(epicenter, depth, speed);
    }

    /// <summary>地震発生から指定時間後に、波が地表で届いている範囲の半径。まだ地表に届いていなければ null。</summary>
    public double? SWaveRadiusKm(TimeSpan sinceOrigin) => Radius(SWaveKmPerSecond * sinceOrigin.TotalSeconds);

    public double? PWaveRadiusKm(TimeSpan sinceOrigin) => Radius(SWaveKmPerSecond * PWaveRatio * sinceOrigin.TotalSeconds);

    private double? Radius(double travelledKm) =>
        travelledKm > DepthKm ? Math.Sqrt(travelledKm * travelledKm - DepthKm * DepthKm) : null;
}
