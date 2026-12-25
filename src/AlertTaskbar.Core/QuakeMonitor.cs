using System.Collections.Concurrent;

namespace AlertTaskbar.Core;

/// <summary>受信した情報をまとめ、登録地点に応じて通知すべきかを判断する。UIスレッドから呼ぶこと。</summary>
public sealed class QuakeMonitor(AreaCatalog catalog, TimeProvider time)
{
    public const int MaxRecords = 20;

    /// <summary>起動時や再接続時に履歴から拾った情報を、まだ「速報」として扱う期限。</summary>
    public static readonly TimeSpan EewFreshness = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan QuakeFreshness = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan EewDisplayTime = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan CancelDisplayTime = TimeSpan.FromSeconds(30);

    private const double SameQuakeDistanceKm = 150;

    private readonly List<QuakeRecord> _records = [];
    private readonly HashSet<string> _seenIds = [];
    private readonly Queue<string> _seenOrder = new();
    /// <summary>受け取り済みの地震情報。別の配信元から同じものを取りに行かないために使う。</summary>
    private readonly ConcurrentDictionary<(QuakeReportType, DateTimeOffset Occurred, DateTimeOffset Issued), byte> _received = [];

    public AreaCatalog Catalog => catalog;
    public Municipality? Home { get; set; }
    /// <summary>登録地点がこの震度以上のとき地震情報を通知する。</summary>
    public int NotifyScale { get; set; } = 30;
    /// <summary>登録地点が対象外でも、緊急地震速報の警報なら通知する。</summary>
    public bool NotifyAllEew { get; set; }
    /// <summary>登録地点に強い揺れの予想がない、緊急地震速報の予報も通知する。</summary>
    public bool NotifyForecast { get; set; }

    /// <summary>新しい順。</summary>
    public IReadOnlyList<QuakeRecord> Records => _records;

    /// <summary>1つの地震の速報と、その受信状況。</summary>
    private sealed class EewEvent(EewStatus status)
    {
        public EewStatus Status { get; set; } = status;
        /// <summary>配信元ごとの、受け取り済みの最新の報番号。</summary>
        public Dictionary<FeedSource, int> Serials { get; } = [];
        public bool WasAlerted { get; set; }
        /// <summary>同じ地震とみられる、実際の震度の発表が届いたか。</summary>
        public bool IsFollowedByReport { get; set; }
    }

    private readonly Dictionary<string, EewEvent> _eews = [];

    /// <summary>
    /// 現在表示すべき緊急地震速報。複数の地震の速報が重なったら、登録地点に影響するもの、警報、予報の順に選ぶ。
    /// </summary>
    public EewStatus? ActiveEew => _eews.Values.Where(IsActive).Select(e => e.Status)
        .OrderByDescending(Priority).ThenByDescending(e => e.ReceivedTimestamp).FirstOrDefault();

    public bool IsEewActive(string eventId) => _eews.TryGetValue(eventId, out var e) && IsActive(e);

    /// <summary>最終報から一定時間が過ぎるか、揺れの到達後に実際の震度が発表されたら、表示を終える。</summary>
    private bool IsActive(EewEvent e)
    {
        var status = e.Status;
        var age = time.GetElapsedTime(status.ReceivedTimestamp);
        // 取り消しのお知らせより、実際に揺れたという情報を優先する
        if (status.Report.IsCancelled) return age < CancelDisplayTime && !e.IsFollowedByReport;
        // まだ揺れが届いていない間は、必ず表示を続ける
        if (status.ArrivalAt(Home, time).Kind is ArrivalKind.Official or ArrivalKind.Estimate) return true;
        return age < EewDisplayTime && !e.IsFollowedByReport;
    }

    private static int Priority(EewStatus e) =>
        e.Report.IsCancelled ? 0 : e.IsDrill ? 1 : e.Local is not null ? 4 : e.Report.IsWarning ? 3 : 2;

    /// <summary>この地震情報をすでに受け取っているか。どのスレッドから呼んでもよい。</summary>
    /// <param name="issuedAt">発表時刻。null なら、いつの発表でもよい。</param>
    public bool HasReport(QuakeReportType type, DateTimeOffset occurredAt, DateTimeOffset? issuedAt) => issuedAt is { } issued
        ? _received.ContainsKey((type, occurredAt, issued))
        : _received.Keys.Any(k => k.Item1 == type && k.Occurred == occurredAt);

    public event Action? Changed;
    private bool _loadingHistory, _changedWhileLoading;
    /// <summary>第2引数は、同じ地震の初めての通知か、予報から警報に変わったときに true。</summary>
    public event Action<EewStatus, bool>? EewAlert;
    public event Action<QuakeRecord, LocalIntensity>? QuakeAlert;

    /// <summary>WebSocket で届いた情報。</summary>
    public void HandleLive(FeedMessage message) => Handle(message, notify: true);

    /// <summary>履歴APIで取得した情報。古いものは通知せず一覧にだけ加える。</summary>
    public void HandleHistory(IEnumerable<FeedMessage> messages, DateTimeOffset serverNow)
    {
        // 1件ごとに画面を描き直すと起動時に待たされるので、変更の通知は最後に1回だけ出す
        _loadingHistory = true;
        try
        {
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
        }
        finally
        {
            _loadingHistory = false;
            var changed = _changedWhileLoading;
            _changedWhileLoading = false;
            if (changed) RaiseChanged();
        }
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
        foreach (var id in _eews.Where(e => e.Value.Status.IsDrill).Select(e => e.Key).ToList()) _eews.Remove(id);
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
        else if (message is QuakeReport quake)
        {
            if (_received.Count > 1000) _received.Clear();
            if (quake.IssuedAt is { } issuedAt) _received[(quake.Type, quake.OccurredAt, issuedAt)] = 0;
            ApplyQuake(quake, notify, isDrill: false);
        }
    }

    private void ApplyEew(EewReport report, bool notify, bool isDrill)
    {
        foreach (var id in _eews.Where(e => e.Key != report.EventId && !IsActive(e.Value)).Select(e => e.Key).ToList()) _eews.Remove(id);

        var now = time.GetTimestamp();
        EewStatus status;
        var isEscalated = false;
        if (_eews.TryGetValue(report.EventId, out var known))
        {
            var previous = known.Status;
            // 取り消し後に遅れて届いた報や、同じ配信元の古い報は使わない
            if (previous.Report.IsCancelled) return;
            if (!report.IsCancelled && known.Serials.TryGetValue(report.Source, out var last) && report.Serial <= last) return;
            known.Serials[report.Source] = report.Serial;

            var (merged, usesNew) = Merge(previous.Report, report);
            if (merged == previous.Report) return;
            // 警報の対象は続報で一覧から外れても解除されない。取消報には区域が付かないので、直前の内容を引き継ぐ。
            // 予報だけのときは、予想が弱まって対象から外れたことをそのまま反映する
            var keepsLocal = previous.Report.IsWarning || merged.IsCancelled;
            status = new EewStatus(merged, FindLocalArea(merged) ?? (keepsLocal ? previous.Local : null), isDrill,
                usesNew ? now : previous.ReceivedTimestamp);
            isEscalated = merged.IsWarning && !previous.Report.IsWarning;
            known.Status = status;
            known.IsFollowedByReport &= !usesNew;
        }
        else
        {
            status = new EewStatus(report, FindLocalArea(report), isDrill, now);
            known = _eews[report.EventId] = new EewEvent(status) { Serials = { [report.Source] = report.Serial } };
        }

        // いったん通知した地震は、続報で対象から外れても表示を更新し続ける
        if (notify && (known.WasAlerted || (!report.IsCancelled && (isDrill || ShouldAlert(status)))))
        {
            var isFirst = !known.WasAlerted || isEscalated;
            known.WasAlerted = true;
            EewAlert?.Invoke(status, isFirst);
        }
        RaiseChanged();
    }

    /// <summary>
    /// 同じ地震について、新しく届いた報を反映する。2つの配信元から同じ報が前後して届くので、
    /// 発表時刻の新しい方を土台にし、警報の情報はどちらから届いたものも失わないようにする。
    /// </summary>
    /// <returns>まとめた報と、新しく届いた方を土台にしたか。</returns>
    private static (EewReport Report, bool UsesNew) Merge(EewReport old, EewReport added)
    {
        if (added.IsCancelled) return (added, true);

        var usesNew = added.IssuedAt is not { } a || old.IssuedAt is not { } o || a > o ||
                      // 同時刻なら、内容のくわしい配信元の方を土台にする
                      (a == o && Detail(added.Source) >= Detail(old.Source));
        var (main, other) = usesNew ? (added, old) : (old, added);

        // Wolfx は毎回すべての区域を伝えるが、P2P地震情報は警報の区域しか伝えない。
        // 警報の区域と、P2P の報では分からない区域は、もう一方から補う
        IReadOnlyList<EewArea> areas = main.Areas;
        // AXIS は到達時刻を伝えないので、もう一方の報にあれば補う
        if (main.Areas.Any(x => x.Arrival == EewArrival.Unstated && FindArrival(x) is not null))
            areas = [.. main.Areas.Select(x => x.Arrival == EewArrival.Unstated && FindArrival(x) is { } known
                ? x with { Arrival = known.Arrival, ArrivalTime = known.ArrivalTime } : x)];
        if ((other.IsWarning || main.Source == FeedSource.P2pQuake) &&
            other.Areas.Where(x => !main.Areas.Any(y => AreaCatalog.SameArea(x.Name, y.Name))).ToList() is { Count: > 0 } missing)
            areas = [.. areas, .. missing];

        var isWarning = main.IsWarning || other.IsWarning;
        // 何も増えていなければ元の報をそのまま返し、無駄な更新を起こさない
        return !usesNew && isWarning == main.IsWarning && ReferenceEquals(areas, main.Areas)
            ? (old, false)
            : (main with { IsWarning = isWarning, Areas = areas }, usesNew);

        EewArea? FindArrival(EewArea area) =>
            other.Areas.FirstOrDefault(x => x.Arrival is EewArrival.Expected or EewArrival.Arrived && AreaCatalog.SameArea(x.Name, area.Name));
    }

    /// <summary>同じ報の内容のくわしさ。Wolfx は予報を含む全区域と到達時刻、P2P は警報の区域と到達時刻、AXIS は区域と震度だけ。</summary>
    private static int Detail(FeedSource source) => source switch { FeedSource.Wolfx => 2, FeedSource.P2pQuake => 1, _ => 0 };

    /// <summary>
    /// 緊急地震速報と地震情報が同じ地震のものか。余震が続くときに、別の地震の情報で警報を終わらせないようにする。
    /// </summary>
    private static bool IsSameQuake(EewReport eew, QuakeRecord quake)
    {
        // 地震情報の発生時刻は分単位 (切り捨て)。震源が未確定の速報は発生時刻も仮なので、発表時刻で比べる
        var hasOrigin = !eew.IsAssumed && eew.OriginTime is not null;
        if ((hasOrigin ? eew.OriginTime : eew.IssuedAt) - quake.OccurredAt is not { } difference ||
            difference < TimeSpan.FromMinutes(-1) || difference > TimeSpan.FromMinutes(hasOrigin ? 2 : 3)) return false;
        return eew.Hypocenter.Location is not { } a || quake.Hypocenter.Location is not { } b || Geo.DistanceKm(a, b) < SameQuakeDistanceKm;
    }

    private bool ShouldAlert(EewStatus e) => e.Local is not null || (e.Report.IsWarning ? NotifyAllEew : NotifyForecast);

    private EewArea? FindLocalArea(EewReport report)
    {
        if (Home is not { } home) return null;
        return report.Areas.FirstOrDefault(a => AreaCatalog.SameArea(a.Name, home.Area))
            // 区域名の改定などで名前が一致しない区域は、都道府県が同じなら対象とみなす (見逃しを避ける)
            ?? report.Areas.FirstOrDefault(a => !catalog.IsKnownArea(a.Name) &&
                (a.Name.StartsWith(home.Pref) || (a.Pref.Length > 0 && (home.Pref.StartsWith(a.Pref) || a.Pref.StartsWith(home.Pref)))));
    }

    private void ApplyQuake(QuakeReport report, bool notify, bool isDrill)
    {
        var record = _records.FirstOrDefault(r => r.IsDrill == isDrill && r.Accepts(report));
        if (record is not null)
        {
            if (!record.Add(report)) return;
        }
        else
        {
            record = new QuakeRecord(report, isDrill);
            var index = _records.FindIndex(r => r.OccurredAt <= record.OccurredAt);
            _records.Insert(index < 0 ? _records.Count : index, record);
            if (_records.Count > MaxRecords) _records.RemoveAt(_records.Count - 1);
        }

        if (record.MaxScale > 0)
        {
            foreach (var eew in _eews.Values.Where(e => e.Status.IsDrill == isDrill && IsSameQuake(e.Status.Report, record)))
                eew.IsFollowedByReport = true;
        }

        if (record.LocalIntensityAt(Home, catalog) is { } local && local.Scale > record.NotifiedScale &&
            (isDrill || local.Scale >= NotifyScale))
        {
            record.NotifiedScale = local.Scale;
            if (notify) QuakeAlert?.Invoke(record, local);
        }
        RaiseChanged();
    }
}
