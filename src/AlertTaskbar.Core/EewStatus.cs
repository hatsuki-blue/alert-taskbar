namespace AlertTaskbar.Core;

public enum ArrivalKind
{
    /// <summary>気象庁が発表した到達予想時刻まで、まだ時間がある。</summary>
    Expected,
    /// <summary>気象庁が発表した到達予想時刻を過ぎたか、すでに到達したと発表されている。</summary>
    Arrived,
    /// <summary>現在地の区域に震度の予想は出ているが、到達予想時刻は分からない。</summary>
    Unstated,
    /// <summary>現在地の区域に予想が出ていない。</summary>
    None,
}

/// <summary>
/// 揺れの到達について、気象庁が区域ごとに発表した内容。独自に予想して提供するには気象業務法の許可が必要なので、
/// 震源からの距離などによる計算は、どの場合にも行わない。
/// </summary>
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
    /// <summary>到達予想時刻が伝えられていないとき、最後の報からこの間は速報を優先して見せる。</summary>
    private static readonly TimeSpan UnstatedArrivalTime = TimeSpan.FromSeconds(60);

    /// <summary>登録地点に震度4以上の予想が出ているか。登録地点がどの程度揺れるかを、警報か予報かによらずに表す。</summary>
    public bool IsLocalStrong => Local is { IsWarned: true } or { PeakScale: >= 40 };

    /// <summary>
    /// 続報で改めて知らせるかを決めるための強さ。登録地点の強い揺れの予想を、ほかの地域のどんな予想よりも上にする。
    /// </summary>
    public int AlertLevel => PeakScale + (IsLocalStrong ? 100 : 0);

    /// <summary>
    /// 登録地点への強い揺れがこれから届くか、届いて間もないか。これに当てはまる間だけ、発表中の津波警報より優先して見せる。
    /// </summary>
    public bool IsUrgent(TimeProvider time) => !Report.IsCancelled && IsLocalStrong && Local is { } local &&
        (time.GetElapsedTime(ReceivedTimestamp) < (local.Arrival == EewArrival.Unstated ? UnstatedArrivalTime : ShakingTime) ||
         TimeToArrival(time) > -ShakingTime);

    /// <summary>
    /// 気象庁が発表した到達予想時刻までの残り時間。過ぎていれば負の値。
    /// PCの時計がずれていても正しいよう、配信サーバーの時刻と受信後の経過時間だけから求める。
    /// </summary>
    public TimeSpan? TimeToArrival(TimeProvider time)
    {
        if (Local is not { Arrival: EewArrival.Expected, ArrivalTime: { } arrival } || Report.ReceivedAt is not { } received) return null;
        var lead = arrival - received;
        return lead.Duration() > TimeSpan.FromMinutes(10) ? null : lead - time.GetElapsedTime(ReceivedTimestamp);
    }

    /// <summary>登録地点の区域への揺れの到達について、画面に出す内容。</summary>
    public ArrivalForecast ArrivalAt(TimeProvider time)
    {
        if (Local is not { } local) return new ArrivalForecast(ArrivalKind.None);
        if (TimeToArrival(time) is { } left)
            return left > TimeSpan.Zero ? new ArrivalForecast(ArrivalKind.Expected, left) : new ArrivalForecast(ArrivalKind.Arrived);
        return new ArrivalForecast(local.Arrival == EewArrival.Arrived ? ArrivalKind.Arrived : ArrivalKind.Unstated);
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
