using System.Text.Json;

namespace AlertTaskbar.Core;

/// <summary>津波予報区の海岸線。各線は (経度, 緯度) の列。</summary>
public sealed record CoastShape(string Name, (double X, double Y)[][] Lines);

/// <summary>津波予報区の海岸線と、市区町村と津波予報区の対応表。海に面した市町村は、気象庁の対応表のとおり。</summary>
public sealed class CoastCatalog
{
    private readonly Dictionary<string, CoastShape> _coasts = [];
    /// <summary>海に面した市区町村と、面している予報区。</summary>
    private readonly Dictionary<string, string[]> _seaside = [];
    /// <summary>海に面していないが海に近い (10km以内) 市区町村と、近くの予報区。近い順。</summary>
    private readonly Dictionary<string, string[]> _inland = [];

    public static CoastCatalog Default { get; } = new();

    private CoastCatalog()
    {
        using var stream = typeof(CoastCatalog).Assembly.GetManifestResourceStream("coasts.json")!;
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        foreach (var coast in root.GetProperty("coasts").EnumerateArray())
        {
            var name = coast.GetProperty("name").GetString()!;
            _coasts[AreaCatalog.Normalize(name)] = new CoastShape(name, [.. coast.GetProperty("lines").EnumerateArray().Select(AreaCatalog.DecodeRing)]);
        }
        foreach (var m in root.GetProperty("seaside").EnumerateObject())
            _seaside[m.Name] = [.. m.Value.EnumerateArray().Select(n => n.GetString()!)];
        foreach (var m in root.GetProperty("inland").EnumerateObject())
            _inland[m.Name] = [.. m.Value.EnumerateArray().Select(n => n[0].GetString()!)];
    }

    public IReadOnlyCollection<CoastShape> Coasts => _coasts.Values;

    public CoastShape? Find(string name) => _coasts.GetValueOrDefault(AreaCatalog.Normalize(name));

    /// <summary>市区町村が面している津波予報区。2つの海に面していれば、登録地点に近い順。海に面していなければ空。</summary>
    public IReadOnlyList<string> SeasideOf(Municipality home)
    {
        var names = _seaside.GetValueOrDefault(home.Pref + home.Name) ?? [];
        return names.Length < 2 ? names : [.. names.OrderBy(n => Find(n) is { } shape ? DistanceKm(shape, home.Location) : double.MaxValue)];
    }

    /// <summary>登録地点の近くの海岸に出ている、最も重い発表。なければ null。</summary>
    public TsunamiArea? FindLocal(TsunamiReport report, Municipality? home)
    {
        if (home is null) return null;
        var seaside = SeasideOf(home);
        // 警報では津波が川をさかのぼることもあるので、海に面していなくても近ければ知らせる
        IReadOnlyList<string> near = seaside.Count > 0 ? seaside : _inland.GetValueOrDefault(home.Pref + home.Name) ?? [];
        if (near.Count == 0) return null;
        return report.Areas
            .Where(a => seaside.Count > 0 || a.Grade >= TsunamiGrade.Warning)
            .Select(area => (Area: area, Order: OrderOf(area)))
            .Where(x => x.Order >= 0)
            .OrderByDescending(x => x.Area.Grade).ThenBy(x => x.Order)
            .FirstOrDefault().Area;

        // 近い方から何番目の予報区か。近くになければ -1
        int OrderOf(TsunamiArea area)
        {
            // 予報区の名前が改められて表にないときは、同じ都道府県なら対象とみなす (見逃しを避ける)
            if (Find(area.Name) is null) return area.Name.StartsWith(home.Pref[..2], StringComparison.Ordinal) ? near.Count : -1;
            for (var i = 0; i < near.Count; i++)
                if (AreaCatalog.SameArea(near[i], area.Name)) return i;
            return -1;
        }
    }

    private static double DistanceKm(CoastShape coast, GeoPoint p)
    {
        const double kmPerDegree = 111.2;
        var shrink = Math.Cos(p.Lat * Math.PI / 180);
        var nearest = double.MaxValue;
        foreach (var line in coast.Lines)
            for (var i = 1; i < line.Length; i++)
                nearest = Math.Min(nearest, AreaCatalog.DistanceSquared(line[i - 1], line[i], p.Lon, p.Lat, shrink));
        return Math.Sqrt(nearest) * kmPerDegree;
    }
}
