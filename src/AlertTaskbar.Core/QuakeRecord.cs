namespace AlertTaskbar.Core;

public enum LocalScope { City, Area }

/// <summary>登録地点の震度。市区町村の観測値があればそれを、なければ区域の最大値を使う。</summary>
public sealed record LocalIntensity(int Scale, LocalScope Scope);

/// <summary>同じ地震についての複数の発表 (震度速報→震源→各地の震度) を1件にまとめたもの。</summary>
public sealed class QuakeRecord
{
    private readonly Dictionary<QuakeReportType, QuakeReport> _reports = [];
    /// <summary>画面更新のたびに全観測点を調べ直さないための、直近の計算結果。</summary>
    private (Municipality Home, LocalIntensity? Value)? _localCache;
    private IReadOnlyDictionary<AreaShape, int>? _areaCache;

    public QuakeRecord(QuakeReport first, bool isDrill = false)
    {
        IsDrill = isDrill;
        OccurredAt = first.OccurredAt;
        Add(first);
    }

    public DateTimeOffset OccurredAt { get; }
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

    internal bool Accepts(QuakeReport report) =>
        report.OccurredAt == OccurredAt &&
        (Hypocenter.Name.Length == 0 || report.Hypocenter.Name.Length == 0 || Hypocenter.Name == report.Hypocenter.Name);

    /// <returns>内容を反映したか。同じ種類のより新しい発表 (訂正など) をすでに持っていれば false。</returns>
    internal bool Add(QuakeReport report)
    {
        if (_reports.TryGetValue(report.Type, out var known) && known.IssuedAt > report.IssuedAt) return false;
        _reports[report.Type] = report;
        _localCache = null;
        _areaCache = null;
        if (report.Hypocenter.Name.Length > 0) Hypocenter = report.Hypocenter;
        if (report.DomesticTsunami is not ("" or "Unknown")) DomesticTsunami = report.DomesticTsunami;
        return true;
    }

    /// <summary>地図の塗り分け用に、区域ごとの最大震度をまとめたもの。</summary>
    public IReadOnlyDictionary<AreaShape, int> AreaIntensities(AreaCatalog catalog)
    {
        if (_areaCache is not null) return _areaCache;
        var result = new Dictionary<AreaShape, int>();
        foreach (var point in BestPoints?.Points ?? [])
        {
            var name = point.IsArea ? point.Address : catalog.FindByStation(point.Pref, point.Address)?.Area;
            if (name is null || point.Scale <= 0 || catalog.FindArea(name) is not { } area) continue;
            result[area] = Math.Max(result.GetValueOrDefault(area), point.Scale);
        }
        return _areaCache = result;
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

    public string LocalText(Municipality? home, AreaCatalog catalog)
    {
        if (home is null) return "現在地が未登録です";
        return LocalIntensityAt(home, catalog) switch
        {
            { Scope: LocalScope.City } local => $"{home.Name} 震度{Intensity.Label(local.Scale)}",
            { } local => $"{home.Area} 最大震度{Intensity.Label(local.Scale)}",
            null when HasDetail || IsForeign => $"{home.Name} 震度1以上の観測なし",
            // 震度速報の段階では震度3以上の区域しか発表されない
            null => $"{home.Name} 震度は未発表",
        };
    }
}
