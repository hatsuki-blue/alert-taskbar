namespace AlertTaskbar.Core;

public enum LocalScope { City, Area }

/// <summary>登録地点の震度。市区町村の観測値があればそれを、なければ区域の最大値を使う。</summary>
public sealed record LocalIntensity(int Scale, LocalScope Scope);

/// <summary>同じ地震についての複数の発表 (震度速報→震源→各地の震度) を1件にまとめたもの。</summary>
public sealed class QuakeRecord
{
    /// <summary>震度速報に書かれた発生時刻が、震源の決まったあとの発表で直されるときの、ずれの上限。</summary>
    private static readonly TimeSpan MaxTimeShift = TimeSpan.FromMinutes(2);

    private readonly Dictionary<QuakeReportType, QuakeReport> _reports = [];
    /// <summary>この地震の発表に書かれていた発生時刻。</summary>
    private readonly HashSet<DateTimeOffset> _times = [];
    /// <summary>画面更新のたびに全観測点を調べ直さないための、直近の計算結果。</summary>
    private (Municipality Home, LocalIntensity? Value)? _localCache;
    private IReadOnlyDictionary<AreaShape, int>? _areaCache;

    public QuakeRecord(QuakeReport first, bool isDrill = false)
    {
        IsDrill = isDrill;
        Add(first);
    }

    public DateTimeOffset OccurredAt { get; private set; }
    public bool IsDrill { get; }
    public Hypocenter Hypocenter { get; private set; } = Hypocenter.None;
    public string DomesticTsunami { get; private set; } = "";

    /// <summary>通知済みの登録地点の震度。同じ地震で二重に通知しないために使う。</summary>
    internal int NotifiedScale { get; set; } = Intensity.Unknown;

    /// <summary>各地の震度 (震度1以上の全地点) まで発表されたか。</summary>
    public bool HasDetail => _reports.ContainsKey(QuakeReportType.DetailScale);
    public bool IsForeign => _reports.ContainsKey(QuakeReportType.Foreign);

    private QuakeReport? BestPoints =>
        new[] { QuakeReportType.DetailScale, QuakeReportType.ScaleAndDestination, QuakeReportType.ScalePrompt }
            .Select(t => _reports.GetValueOrDefault(t)).FirstOrDefault(r => r is { Points.Count: > 0 });

    public int MaxScale => BestPoints is { } best && Intensity.IsKnown(best.MaxScale)
        ? best.MaxScale
        : _reports.Values.Select(r => r.MaxScale).DefaultIfEmpty(Intensity.Unknown).Max();

    public string MaxScaleText => IsForeign ? "海外の地震" : $"最大震度{Intensity.Label(MaxScale)}";

    public string PlaceText => Hypocenter.Name.Length > 0 ? Hypocenter.Name : "震源調査中";

    public string TsunamiText => DomesticTsunami switch
    {
        "None" => "津波の心配なし",
        "Checking" => "津波の有無を調査中",
        "NonEffective" => "若干の海面変動の可能性（被害の心配なし）",
        "Watch" => "津波注意報を発表",
        "Warning" => "津波警報・注意報等を発表",
        _ => "",
    };

    public bool HasTsunamiWarning => DomesticTsunami is "Watch" or "Warning";

    /// <summary>発生時刻と震源から、この地震についての発表だと分かるか。</summary>
    internal bool Accepts(QuakeReport report)
    {
        if (!_times.Contains(report.OccurredAt)) return false;
        if (Hypocenter.Name.Length == 0 || report.Hypocenter.Name.Length == 0) return true;
        if (Hypocenter.Location is not { } known || report.Hypocenter.Location is not { } added) return Hypocenter.Name == report.Hypocenter.Name;
        if (report.IsCorrection) return Geo.DistanceKm(known, added) < 100;
        if (Hypocenter.Name != report.Hypocenter.Name) return false;
        // 群発地震では、同じ分に同じ海域で別の地震が起きる。同じ地震の続報では、規模が変わることはあっても震源の位置は変わらない
        return IsForeign || (Geo.DistanceKm(known, added) < 1 &&
                             (Hypocenter.DepthKm is null || report.Hypocenter.DepthKm is null || Hypocenter.DepthKm == report.Hypocenter.DepthKm));
    }

    /// <summary>
    /// 発生時刻が少し違っていても、この地震についての発表とみられるか。震度速報の発生時刻は、あとの発表で1〜2分直されることがある。
    /// </summary>
    internal bool IsLikelySame(QuakeReport report, AreaCatalog catalog)
    {
        var shift = (report.OccurredAt - OccurredAt).Duration();
        if (shift > MaxTimeShift || IsForeign || report.Type == QuakeReportType.Foreign) return false;
        var prompt = _reports.GetValueOrDefault(QuakeReportType.ScalePrompt);
        var isPrompt = report.Type == QuakeReportType.ScalePrompt;
        if (Hypocenter.Name.Length > 0)
            // 震源の決まった地震に、遅れて震度速報が届いた
            return isPrompt && prompt is null && _reports.Values.MinBy(r => r.IssuedAt) is { } first && IsFollowedBy(report, first, catalog);
        if (prompt is null) return false;
        if (!isPrompt) return IsFollowedBy(prompt, report, catalog);
        // 震度速報どうしでは、発表し直すたびに区域が増えていく
        var (older, newer) = prompt.IssuedAt <= report.IssuedAt ? (prompt, report) : (report, prompt);
        return shift <= TimeSpan.FromMinutes(1) && MaxByArea(newer, catalog) is var areas &&
               MaxByArea(older, catalog).All(a => areas.GetValueOrDefault(a.Key) >= a.Value);
    }

    /// <summary>
    /// 揺れを感じうる距離か。すでに起きた地震についての2つの発表が、同じ地震のものか見分けるためだけに使い、画面には出さない。
    /// M4 で約90km、M5 で約220km、M6 で約590km。
    /// </summary>
    private static bool MayBeFelt(double? magnitude, double distanceKm) =>
        magnitude is { } m && distanceKm <= Math.Pow(10, 0.42 * m + 0.25);

    /// <summary>震度速報のあとに出た、震源や各地の震度の発表が、同じ地震のものとみられるか。</summary>
    private static bool IsFollowedBy(QuakeReport prompt, QuakeReport later, AreaCatalog catalog)
    {
        if (later.Hypocenter.Name.Length == 0 || !(later.IssuedAt >= prompt.IssuedAt) || later.IssuedAt - prompt.IssuedAt > TimeSpan.FromMinutes(15)) return false;
        // 速報で最も強く揺れた区域が、あとの発表でも同じように揺れているか
        var strongest = MaxByArea(prompt, catalog).GroupBy(a => a.Value, a => a.Key).MaxBy(g => g.Key);
        if (strongest is null) return false;
        if (later.Points.Count > 0) return MaxByArea(later, catalog) is var areas && strongest.All(a => areas.GetValueOrDefault(a) >= strongest.Key);
        // 震源だけの発表なら、その揺れを感じうる距離か
        return later.Hypocenter.Location is { } source &&
               strongest.All(a => MayBeFelt(later.Hypocenter.Magnitude, a.Rings.SelectMany(r => r).Min(p => Geo.DistanceKm(source, new GeoPoint(p.Y, p.X)))));
    }

    /// <returns>内容を反映したか。同じ種類のより新しい発表 (訂正など) をすでに持っていれば false。</returns>
    internal bool Add(QuakeReport report)
    {
        if (_reports.TryGetValue(report.Type, out var known) && known.IssuedAt > report.IssuedAt) return false;
        _reports[report.Type] = report;
        _times.Add(report.OccurredAt);
        _localCache = null;
        _areaCache = null;
        // 別の配信元から古い発表が遅れて届いても、最新の内容を保つ。同時に発表されていたら、くわしい方を使う
        var reports = _reports.Values.OrderBy(r => r.IssuedAt).ThenBy(r => r.Type).ToList();
        var located = reports.LastOrDefault(r => r.Hypocenter.Name.Length > 0);
        Hypocenter = located?.Hypocenter ?? Hypocenter.None;
        OccurredAt = (located ?? reports[^1]).OccurredAt;
        DomesticTsunami = reports.LastOrDefault(r => r.DomesticTsunami is not ("" or "Unknown"))?.DomesticTsunami ?? "";
        return true;
    }

    /// <summary>地図の塗り分け用に、区域ごとの最大震度をまとめたもの。</summary>
    public IReadOnlyDictionary<AreaShape, int> AreaIntensities(AreaCatalog catalog) => _areaCache ??= MaxByArea(BestPoints, catalog);

    private static Dictionary<AreaShape, int> MaxByArea(QuakeReport? report, AreaCatalog catalog)
    {
        var result = new Dictionary<AreaShape, int>();
        foreach (var point in report?.Points ?? [])
        {
            var name = point.IsArea ? point.Address : catalog.FindByStation(point.Pref, point.Address)?.Area;
            if (name is null || point.Scale <= 0 || catalog.FindArea(name) is not { } area) continue;
            result[area] = Math.Max(result.GetValueOrDefault(area), point.Scale);
        }
        return result;
    }

    public LocalIntensity? LocalIntensityAt(Municipality? home, AreaCatalog catalog)
    {
        if (home is null) return null;
        if (_localCache is { } cache && cache.Home == home) return cache.Value;
        var value = BestPoints is { } report ? FindLocalIntensity(report, home, catalog) : null;
        _localCache = (home, value);
        return value;
    }

    private static LocalIntensity? FindLocalIntensity(QuakeReport report, Municipality home, AreaCatalog catalog)
    {
        int city = Intensity.Unknown, area = Intensity.Unknown;
        foreach (var point in report.Points)
        {
            if (point.IsArea)
            {
                if (AreaCatalog.SameArea(point.Address, home.Area)) area = Math.Max(area, point.Scale);
            }
            else if (point.Pref == home.Pref && catalog.FindByStation(point.Pref, point.Address) is { } m)
            {
                if (m.IsSameCity(home)) city = Math.Max(city, point.Scale);
                if (m.Area == home.Area) area = Math.Max(area, point.Scale);
            }
        }

        if (city > 0) return new LocalIntensity(city, LocalScope.City);
        return area > 0 ? new LocalIntensity(area, LocalScope.Area) : null;
    }

    /// <summary>登録地点の震度を、場所と内容に分けたもの。未登録なら場所は空。</summary>
    public (string Place, string Value) LocalSummary(Municipality? home, AreaCatalog catalog)
    {
        if (home is null) return ("", "現在地が未登録です");
        return LocalIntensityAt(home, catalog) switch
        {
            { Scope: LocalScope.City } local => (home.Name, $"震度{Intensity.Label(local.Scale)}"),
            { } local => (home.Area, $"最大震度{Intensity.Label(local.Scale)}"),
            null when HasDetail || IsForeign => (home.Name, "震度1以上の観測なし"),
            // 震度速報の段階では震度3以上の区域しか発表されない
            null => (home.Name, "震度は未発表"),
        };
    }

    public string LocalText(Municipality? home, AreaCatalog catalog)
    {
        var (place, value) = LocalSummary(home, catalog);
        return place.Length > 0 ? $"{place} {value}" : value;
    }
}
