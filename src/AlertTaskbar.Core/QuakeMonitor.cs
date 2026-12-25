namespace AlertTaskbar.Core;

/// <param name="Local">登録地点が警報の対象に入っていれば、その区域の予想。</param>
/// <param name="ReceivedTimestamp">受信時の <see cref="TimeProvider.GetTimestamp"/>。</param>
public sealed record EewStatus(EewReport Report, EewArea? Local, bool IsDrill, long ReceivedTimestamp)
{
    /// <summary>地震発生からの経過時間。<see cref="TimeToArrival"/> と同じくPCの時計には頼らない。</summary>
    public TimeSpan? TimeSinceOrigin(TimeProvider time)
    {
        if (Report.OriginTime is not { } origin || Report.ReceivedAt is not { } received) return null;
        var delay = received - origin;
        return delay < TimeSpan.Zero || delay > TimeSpan.FromMinutes(10) ? null : delay + time.GetElapsedTime(ReceivedTimestamp);
    }

    /// <summary>地図の塗り分け用に、警報の対象区域ごとの予想震度をまとめたもの。</summary>
    public IReadOnlyDictionary<AreaShape, int> AreaIntensities(AreaCatalog catalog)
    {
        var result = new Dictionary<AreaShape, int>();
        foreach (var a in Report.Areas)
            if (a.PeakScale > 0 && catalog.FindArea(a.Name) is { } shape) result[shape] = Math.Max(result.GetValueOrDefault(shape), a.PeakScale);
        return result;
    }

    public int MaxScale => Report.Areas.Select(a => a.PeakScale).DefaultIfEmpty(Intensity.Unknown).Max();

    /// <summary>
    /// 登録地点への到達までの残り時間。PCの時計がずれていても正しく出るよう、
    /// 配信サーバーの時刻と受信後の経過時間だけから計算する。
    /// </summary>
    public TimeSpan? TimeToArrival(TimeProvider time)
    {
        if (Local is not { ArrivalTime: { } arrival, HasArrived: false } || Report.ReceivedAt is not { } received) return null;
        var lead = arrival - received;
        return lead.Duration() > TimeSpan.FromMinutes(10) ? null : lead - time.GetElapsedTime(ReceivedTimestamp);
    }
}

/// <summary>受信した情報をまとめ、登録地点に応じて通知すべきかを判断する。UIスレッドから呼ぶこと。</summary>
public sealed class QuakeMonitor(AreaCatalog catalog, TimeProvider time)
{
    public const int MaxRecords = 20;

    /// <summary>起動時や再接続時に履歴から拾った情報を、まだ「速報」として扱う期限。</summary>
    private static readonly TimeSpan EewFreshness = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan QuakeFreshness = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan EewDisplayTime = TimeSpan.FromMinutes(3);

    /// <summary>緊急地震速報の発表と地震の発生時刻 (分単位) の差がこの範囲なら同じ地震とみなす。</summary>
    private static readonly TimeSpan SameQuakeWindow = TimeSpan.FromMinutes(3);

    private readonly List<QuakeRecord> _records = [];
    private readonly HashSet<string> _seenIds = [];
    private readonly Queue<string> _seenOrder = new();

    public AreaCatalog Catalog => catalog;
    public Municipality? Home { get; set; }
    /// <summary>登録地点がこの震度以上のとき地震情報を通知する。</summary>
    public int NotifyScale { get; set; } = 30;
    /// <summary>登録地点が対象外の緊急地震速報も通知する。</summary>
    public bool NotifyAllEew { get; set; }

    /// <summary>新しい順。</summary>
    public IReadOnlyList<QuakeRecord> Records => _records;

    private EewStatus? _eew;
    /// <summary>_eew と同じ地震とみられる、実際の震度の発表が届いたか。</summary>
    private bool _eewFollowedByReport;

    /// <summary>
    /// 現在表示すべき緊急地震速報。最終報から一定時間が過ぎるか、到達予想時刻を過ぎて
    /// 実際の震度が発表されると null になる。
    /// </summary>
    public EewStatus? ActiveEew
    {
        get
        {
            if (_eew is not { } e || time.GetElapsedTime(e.ReceivedTimestamp) >= EewDisplayTime) return null;
            var awaitingArrival = !e.Report.IsCancelled && e.TimeToArrival(time) > TimeSpan.Zero;
            return _eewFollowedByReport && !awaitingArrival ? null : e;
        }
    }

    public event Action? Changed;
    private bool _loadingHistory, _changedWhileLoading;
    /// <summary>第2引数は、同じ地震の初めての通知なら true。</summary>
    public event Action<EewStatus, bool>? EewAlert;
    public event Action<QuakeRecord, LocalIntensity>? QuakeAlert;

    /// <summary>WebSocket で届いた情報。</summary>
    public void HandleLive(FeedMessage message) => Handle(message, notify: true);

    /// <summary>履歴APIで取得した情報。古いものは通知せず一覧にだけ加える。</summary>
    public void HandleHistory(IEnumerable<FeedMessage> messages, DateTimeOffset serverNow)
    {
        // 1件ごとに画面を描き直すと起動時に待たされるので、変更の通知は最後に1回だけ出す
        _loadingHistory = true;
        foreach (var message in messages.OrderBy(m => m.ReceivedAt ?? DateTimeOffset.MinValue))
        {
            switch (message)
            {
                case EewReport e when serverNow - (e.IssuedAt ?? e.ReceivedAt) < EewFreshness:
                    Handle(e, notify: true);
                    break;
                case QuakeReport q:
                    Handle(q, notify: serverNow - q.OccurredAt < QuakeFreshness);
                    break;
            }
        }
        _loadingHistory = false;
        if (_changedWhileLoading) RaiseChanged();
        _changedWhileLoading = false;
    }

    private void RaiseChanged()
    {
        if (_loadingHistory) _changedWhileLoading = true;
        else Changed?.Invoke();
    }

    /// <summary>動作確認用の訓練情報。通知条件や現在の一覧に関係なく表示する。</summary>
    public void HandleDrill(FeedMessage message)
    {
        if (message is EewReport eew) ApplyEew(eew, notify: true, isDrill: true);
        else if (message is QuakeReport quake) ApplyQuake(quake, notify: true, isDrill: true);
    }

    public void ClearDrill()
    {
        if (_eew is { IsDrill: true }) _eew = null;
        _records.RemoveAll(r => r.IsDrill);
        RaiseChanged();
    }

    private void Handle(FeedMessage message, bool notify)
    {
        // 同じ情報が複数回配信されることがある
        if (message.Id.Length > 0 && !_seenIds.Add(message.Id)) return;
        _seenOrder.Enqueue(message.Id);
        if (_seenOrder.Count > 500) _seenIds.Remove(_seenOrder.Dequeue());

        if (message is EewReport { IsTest: false } eew) ApplyEew(eew, notify, isDrill: false);
        else if (message is QuakeReport quake) ApplyQuake(quake, notify, isDrill: false);
    }

    private void ApplyEew(EewReport report, bool notify, bool isDrill)
    {
        var previous = _eew is { } e && e.Report.EventId == report.EventId ? e : null;
        if (previous is not null && !report.IsCancelled &&
            (previous.Report.IsCancelled || report.Serial <= previous.Report.Serial)) return;

        // 取消報には区域が付かないので、直前の報の対象を引き継ぐ
        var local = FindLocalArea(report) ?? previous?.Local;
        var wasAlerted = previous is not null && ShouldAlert(previous.Local);

        // 登録地点への警報を表示している間は、対象外の別の地震で上書きしない
        if (local is null && previous is null && ActiveEew is { IsDrill: false, Local: not null, Report.IsCancelled: false }) return;

        _eew = new EewStatus(report, local, isDrill, time.GetTimestamp());
        _eewFollowedByReport = false;
        if (notify && (report.IsCancelled ? wasAlerted : isDrill || ShouldAlert(local)))
            EewAlert?.Invoke(_eew, !wasAlerted);
        RaiseChanged();
    }

    private bool ShouldAlert(EewArea? local) => local is not null || NotifyAllEew;

    private EewArea? FindLocalArea(EewReport report)
    {
        if (Home is not { } home) return null;
        return report.Areas.FirstOrDefault(a => AreaCatalog.SameArea(a.Name, home.Area))
            // 区域名の改定などで名前が一致しない区域は、都道府県が同じなら対象とみなす (見逃しを避ける)
            ?? report.Areas.FirstOrDefault(a => a.Pref.Length > 0 && !catalog.IsKnownArea(a.Name) &&
                                                (home.Pref.StartsWith(a.Pref) || a.Pref.StartsWith(home.Pref)));
    }

    private void ApplyQuake(QuakeReport report, bool notify, bool isDrill)
    {
        var record = _records.FirstOrDefault(r => r.IsDrill == isDrill && r.Accepts(report));
        if (record is not null)
        {
            record.Add(report);
        }
        else
        {
            record = new QuakeRecord(report, isDrill);
            var index = _records.FindIndex(r => r.OccurredAt <= record.OccurredAt);
            _records.Insert(index < 0 ? _records.Count : index, record);
            if (_records.Count > MaxRecords) _records.RemoveAt(_records.Count - 1);
        }

        if (_eew is { } eew && eew.IsDrill == isDrill && record.MaxScale > 0 &&
            (report.OccurredAt - eew.Report.IssuedAt)?.Duration() < SameQuakeWindow) _eewFollowedByReport = true;

        if (record.LocalIntensityAt(Home, catalog) is { } local && local.Scale > record.NotifiedScale &&
            (isDrill || local.Scale >= NotifyScale))
        {
            record.NotifiedScale = local.Scale;
            if (notify) QuakeAlert?.Invoke(record, local);
        }
        RaiseChanged();
    }
}
