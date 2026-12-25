using System.Text.Json;

namespace AlertTaskbar.Core;

/// <summary>津波予報区の海岸線。各線は (経度, 緯度) の列。</summary>
public sealed record CoastShape(string Name, (double X, double Y)[][] Lines);

/// <summary>津波予報区の海岸線と、市区町村の近くにある津波予報区の対応表。</summary>
public sealed class CoastCatalog
{
    /// <summary>海に面しているとみなす距離。海岸線のデータの粗さの分だけ余裕を持たせる。</summary>
    private const double SeasideKm = 3;
    /// <summary>警報では津波が川をさかのぼることもあるので、海から少し離れた市区町村にも知らせる。</summary>
    private const double WarningKm = 10;

    private readonly Dictionary<string, CoastShape> _coasts = [];
    private readonly Dictionary<string, (string Name, double DistanceKm)[]> _near = [];

    public static CoastCatalog Default { get; } = new();

    private CoastCatalog()
    {
        using var stream = typeof(CoastCatalog).Assembly.GetManifestResourceStream("coasts.json")!;
        using var document = JsonDocument.Parse(stream);
        foreach (var coast in document.RootElement.GetProperty("coasts").EnumerateArray())
        {
            var name = coast.GetProperty("name").GetString()!;
            _coasts[AreaCatalog.Normalize(name)] = new CoastShape(name, [.. coast.GetProperty("lines").EnumerateArray().Select(AreaCatalog.DecodeRing)]);
        }
        foreach (var municipality in document.RootElement.GetProperty("municipalities").EnumerateObject())
            _near[municipality.Name] = [.. municipality.Value.EnumerateArray().Select(n => (n[0].GetString()!, n[1].GetDouble()))];
    }

    public IReadOnlyCollection<CoastShape> Coasts => _coasts.Values;

    public CoastShape? Find(string name) => _coasts.GetValueOrDefault(AreaCatalog.Normalize(name));

    /// <summary>市区町村の海岸の津波予報区。近い順。海に面していなければ空。</summary>
    public IReadOnlyList<string> SeasideOf(Municipality home) =>
        [.. Near(home).Where(n => n.DistanceKm <= SeasideKm).Select(n => n.Name)];

    private (string Name, double DistanceKm)[] Near(Municipality home) => _near.GetValueOrDefault(home.Pref + home.Name) ?? [];

    /// <summary>登録地点の近くの海岸に出ている、最も重い発表。なければ null。</summary>
    public TsunamiArea? FindLocal(TsunamiReport report, Municipality? home)
    {
        if (home is null || Near(home) is not { Length: > 0 } near) return null;
        return report.Areas
            .Select(area => (Area: area, Distance: DistanceTo(area)))
            .Where(x => x.Distance <= (x.Area.Grade >= TsunamiGrade.Warning ? WarningKm : SeasideKm))
            .OrderByDescending(x => x.Area.Grade).ThenBy(x => x.Distance)
            .FirstOrDefault().Area;

        double DistanceTo(TsunamiArea area)
        {
            // 予報区の名前が改められて表にないときは、同じ都道府県なら対象とみなす (見逃しを避ける)
            if (Find(area.Name) is null) return area.Name.StartsWith(home.Pref[..2], StringComparison.Ordinal) ? 0 : double.MaxValue;
            foreach (var n in near)
                if (AreaCatalog.SameArea(n.Name, area.Name)) return n.DistanceKm;
            return double.MaxValue;
        }
    }
}
