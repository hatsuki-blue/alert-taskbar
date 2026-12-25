namespace AlertTaskbar.Core;

public enum ArrivalKind
{
    /// <summary>気象庁が発表した、現在地の区域への到達予想。</summary>
    Official,
    /// <summary>震源からの距離で計算した目安。気象庁が区域の予想を出していないときに使う。</summary>
    Estimate,
    /// <summary>すでに届いた。</summary>
    Arrived,
    /// <summary>近くで強い揺れが観測されていて、すぐに届くおそれがある。</summary>
    Imminent,
    /// <summary>時間を示せない (震源が未確定、または揺れを感じないほど遠い)。</summary>
    None,
}

public readonly record struct ArrivalForecast(ArrivalKind Kind, TimeSpan Remaining = default)
{
    public int Seconds => (int)Math.Ceiling(Remaining.TotalSeconds);
}

/// <summary>1つの地震についての、緊急地震速報の最新の状態。</summary>
/// <param name="Local">登録地点の区域に予想が出ていれば、その内容。</param>
/// <param name="ReceivedTimestamp"><see cref="FeedMessage.ReceivedAt"/> と同じ時点の <see cref="TimeProvider.GetTimestamp"/>。</param>
public sealed record EewStatus(EewReport Report, EewArea? Local, bool IsDrill, long ReceivedTimestamp)
{
    public int MaxScale => Report.MaxScale;
    /// <summary>強さの比較や色分けに使う値。登録地点の予想があればそれを優先する。</summary>
    public int PeakScale => Local?.PeakScale ?? MaxScale;

    /// <summary>揺れが届いたあとも、この間は速報を優先して見せる。</summary>
    private static readonly TimeSpan ShakingTime = TimeSpan.FromSeconds(20);

    /// <summary>登録地点に震度4以上の予想が出ているか。登録地点がどの程度揺れるかを、警報か予報かによらずに表す。</summary>
    public bool IsLocalStrong => Local is { IsWarned: true } or { PeakScale: >= 40 };

    /// <summary>
    /// 続報で改めて知らせるかを決めるための強さ。登録地点の強い揺れの予想を、ほかの地域のどんな予想よりも上にする。
    /// </summary>
    public int AlertLevel => PeakScale + (IsLocalStrong ? 100 : 0);

    /// <summary>
    /// 登録地点への強い揺れがこれから届くか、届いて間もないか。これに当てはまる間だけ、発表中の津波警報より優先して見せる。
    /// </summary>
    public bool IsUrgent(Municipality? home, TimeProvider time) => !Report.IsCancelled && IsLocalStrong && Local is { } local &&
        (time.GetElapsedTime(ReceivedTimestamp) < ShakingTime ||
         (local.Arrival == EewArrival.Unstated ? EstimateTimeToArrival(home, time) : TimeToArrival(time)) > -ShakingTime);

    /// <summary>地震発生からの経過時間。PCの時計がずれていても正しいよう、配信サーバーの時刻と受信後の経過時間だけから計算する。</summary>
    public TimeSpan? TimeSinceOrigin(TimeProvider time)
    {
        if (Report.IsAssumed || Report.OriginTime is not { } origin || Report.ReceivedAt is not { } received) return null;
        var delay = received - origin;
        return delay < TimeSpan.Zero || delay > TimeSpan.FromMinutes(10) ? null : delay + time.GetElapsedTime(ReceivedTimestamp);
    }

    /// <summary>気象庁が発表した到達予想時刻までの残り時間。過ぎていれば負の値。</summary>
    public TimeSpan? TimeToArrival(TimeProvider time)
    {
        if (Local is not { Arrival: EewArrival.Expected, ArrivalTime: { } arrival } || Report.ReceivedAt is not { } received) return null;
        var lead = arrival - received;
        return lead.Duration() > TimeSpan.FromMinutes(10) ? null : lead - time.GetElapsedTime(ReceivedTimestamp);
    }

    /// <summary>登録地点への揺れの到達について、画面に出す内容。</summary>
    public ArrivalForecast ArrivalAt(Municipality? home, TimeProvider time)
    {
        if (Local is { Arrival: not EewArrival.Unstated } local)
        {
            if (TimeToArrival(time) is { } left)
                return left > TimeSpan.Zero ? new ArrivalForecast(ArrivalKind.Official, left) : new ArrivalForecast(ArrivalKind.Arrived);
            return new ArrivalForecast(local.Arrival == EewArrival.Arrived ? ArrivalKind.Arrived : ArrivalKind.Imminent);
        }

        // 強い揺れの予想が出ているのに時間が分からなければ、すぐに届くものとして扱う
        if (EstimateTimeToArrival(home, time) is not { } remaining) return new ArrivalForecast(Local is null ? ArrivalKind.None : ArrivalKind.Imminent);
        return remaining > TimeSpan.Zero ? new ArrivalForecast(ArrivalKind.Estimate, remaining) : new ArrivalForecast(ArrivalKind.Arrived);
    }

    /// <summary>震源からの距離で計算した、揺れが届くまでの残り時間。過ぎていれば負の値。計算できないか、揺れを感じないほど遠ければ null。</summary>
    private TimeSpan? EstimateTimeToArrival(Municipality? home, TimeProvider time)
    {
        if (home is null || TimeSinceOrigin(time) is not { } elapsed || WaveModel.Create(Report, null, home) is not { } wave) return null;
        if (Local is null && !WaveModel.MayBeFelt(Report.Hypocenter.Magnitude, Geo.DistanceKm(wave.Epicenter, home.Location))) return null;
        return wave.SWaveTravelTime(home.Location) - elapsed;
    }

    /// <summary>地図の塗り分け用に、区域ごとの予想震度をまとめたもの。</summary>
    public IReadOnlyDictionary<AreaShape, int> AreaIntensities(AreaCatalog catalog)
    {
        var result = new Dictionary<AreaShape, int>();
        foreach (var a in Report.Areas)
            if (a.PeakScale > 0 && catalog.FindArea(a.Name) is { } shape) result[shape] = Math.Max(result.GetValueOrDefault(shape), a.PeakScale);
        return result;
    }
}
