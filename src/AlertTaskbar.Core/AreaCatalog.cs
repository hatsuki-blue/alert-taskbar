using System.Text;
using System.Text.Json;

namespace AlertTaskbar.Core;

/// <param name="Area">気象庁の地震情報で使われる区域名 (例: 千葉県北西部)。</param>
public sealed record Municipality(string Pref, string City, string Ward, string Name, string Area, double Lat, double Lon)
{
    public string FullName => Pref + Name;
    /// <summary>市区町村の代表点。登録地点では、利用者が指定した座標に置き換わっていることがある。</summary>
    public GeoPoint Location => new(Lat, Lon);
    public bool IsSameCity(Municipality other) => Pref == other.Pref && Name == other.Name;
    public override string ToString() => Name;
}

/// <summary>地図に描く区域の形。各面は (経度, 緯度) の列。</summary>
public sealed record AreaShape(string Name, string Pref, (double X, double Y)[][] Rings);

/// <summary>市区町村と気象庁の区域の対応表。座標や観測点名から市区町村を引く。</summary>
public sealed class AreaCatalog
{
    /// <summary>海岸の埋立地など、境界線の外でもこの距離 (度) までなら最寄りの市区町村とみなす。</summary>
    private const double NearestLimit = 0.2;

    /// <summary>名前に市区町村が入っていない観測点。</summary>
    private static readonly (string Pref, string Station, string Name)[] Airports =
    [
        ("北海道", "新千歳空港", "千歳市"),
        ("宮城県", "仙台空港", "名取市"),
        ("千葉県", "成田国際空港", "成田市"),
        ("東京都", "東京国際空港", "大田区"),
        ("新潟県", "新潟空港", "新潟市東区"),
        ("愛知県", "中部国際空港", "常滑市"),
        ("大阪府", "大阪国際空港", "豊中市"),
        ("大阪府", "関西国際空港", "泉佐野市"),
        ("福岡県", "福岡空港", "福岡市博多区"),
        ("鹿児島県", "鹿児島空港", "霧島市"),
        ("沖縄県", "那覇空港", "那覇市"),
    ];

    /// <summary>本土側と区域が分かれている島。観測点名の町名で見分ける。</summary>
    private static readonly Dictionary<string, string[]> SplitIslands = new()
    {
        ["薩摩川内市（甑島）"] = ["薩摩川内市里町", "薩摩川内市上甑町", "薩摩川内市下甑町", "薩摩川内市鹿島町", "薩摩川内市甑島"],
        ["佐世保市（宇久島）"] = ["佐世保市宇久"],
    };

    private sealed record Shape(Municipality Municipality, (double X, double Y)[][] Rings, double MinX, double MinY, double MaxX, double MaxY);
    private sealed record Alias(string Text, Municipality Municipality);

    private readonly List<Shape> _shapes = [];
    private readonly Dictionary<string, List<Alias>> _aliases = [];
    private readonly Dictionary<string, AreaShape> _areas = [];

    public static AreaCatalog Default { get; } = LoadEmbedded();

    public IReadOnlyCollection<AreaShape> Areas => _areas.Values;
    public IReadOnlyList<string> Prefectures { get; }
    public IReadOnlyList<Municipality> Municipalities { get; }

    private static AreaCatalog LoadEmbedded()
    {
        using var stream = typeof(AreaCatalog).Assembly.GetManifestResourceStream("areas.json")!;
        using var document = JsonDocument.Parse(stream);
        return new AreaCatalog(document.RootElement);
    }

    private AreaCatalog(JsonElement root)
    {
        foreach (var area in root.GetProperty("areas").EnumerateArray())
        {
            var name = area.GetProperty("name").GetString()!;
            _areas[Normalize(name)] = new AreaShape(name, area.GetProperty("pref").GetString()!, [.. area.GetProperty("rings").EnumerateArray().Select(DecodeRing)]);
        }

        foreach (var m in root.GetProperty("municipalities").EnumerateArray())
        {
            string Get(string key) => m.GetProperty(key).GetString()!;
            var municipality = new Municipality(Get("pref"), Get("city"), Get("ward"), Get("name"), Get("area"),
                m.GetProperty("lat").GetDouble(), m.GetProperty("lon").GetDouble());
            var rings = m.GetProperty("rings").EnumerateArray().Select(DecodeRing).ToArray();
            var points = rings.SelectMany(r => r).ToArray();
            _shapes.Add(new Shape(municipality, rings,
                points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y)));
            AddAliases(municipality);
        }

        Municipalities = [.. _shapes.Select(s => s.Municipality)];
        Prefectures = [.. Municipalities.Select(m => m.Pref).Distinct()];
        foreach (var (pref, station, name) in Airports) _aliases[pref].Add(new Alias(station, Find(pref, name)!));
    }

    /// <summary>1/1000 度単位の差分で書かれた座標の列を読む。</summary>
    internal static (double X, double Y)[] DecodeRing(JsonElement ring)
    {
        var values = ring.EnumerateArray().Select(v => v.GetInt32()).ToArray();
        var points = new (double X, double Y)[values.Length / 2];
        int x = 0, y = 0;
        for (var i = 0; i < points.Length; i++)
        {
            x += values[i * 2];
            y += values[i * 2 + 1];
            points[i] = (x / 1000.0, y / 1000.0);
        }
        return points;
    }

    private void AddAliases(Municipality m)
    {
        if (!_aliases.TryGetValue(m.Pref, out var list)) _aliases[m.Pref] = list = [];
        if (SplitIslands.TryGetValue(m.Name, out var towns))
        {
            list.AddRange(towns.Select(t => new Alias(Normalize(t), m)));
        }
        else if (m.Ward.Length > 0)
        {
            // 観測点名では「千葉市中央区」が「千葉中央区」と書かれる
            list.Add(new Alias(Normalize(m.City + m.Ward), m));
            list.Add(new Alias(Normalize(m.City.TrimEnd('市') + m.Ward), m));
        }
        else
        {
            list.Add(new Alias(Normalize(m.City), m));
        }
    }

    /// <summary>全角/半角、「ヶ・ケ」、旧字体 (檮原町と梼原町) などの表記ゆれを吸収する。</summary>
    internal static string Normalize(string s) => string.Concat(
        s.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)).Select(c => c switch
        {
            'ヶ' => 'ケ',
            '檮' => '梼',
            _ => c,
        }));

    public bool IsKnownArea(string name) => _areas.ContainsKey(Normalize(name));

    /// <summary>表記ゆれのある区域名から、地図の区域を引く。</summary>
    public AreaShape? FindArea(string name) => _areas.GetValueOrDefault(Normalize(name));

    public static bool SameArea(string a, string b) => Normalize(a) == Normalize(b);

    public Municipality? Find(string pref, string name) =>
        Municipalities.FirstOrDefault(m => m.Pref == pref && m.Name == name);

    /// <summary>緯度経度から市区町村を求める。日本の外なら null。</summary>
    public Municipality? FindByLocation(double latitude, double longitude)
    {
        // 他の自治体に囲まれた村 (刈羽村など) は両方の境界線の内側になるので、小さい方を採る
        var inside = _shapes
            .Where(s => longitude >= s.MinX && longitude <= s.MaxX && latitude >= s.MinY && latitude <= s.MaxY &&
                        s.Rings.Any(r => Contains(r, longitude, latitude)))
            .MinBy(s => (s.MaxX - s.MinX) * (s.MaxY - s.MinY));
        if (inside is not null) return inside.Municipality;

        var shrink = Math.Cos(latitude * Math.PI / 180);
        Municipality? best = null;
        var bestDistance = NearestLimit * NearestLimit;
        foreach (var s in _shapes)
        {
            foreach (var ring in s.Rings)
            {
                for (var i = 0; i < ring.Length; i++)
                {
                    var d = DistanceSquared(ring[i], ring[(i + 1) % ring.Length], longitude, latitude, shrink);
                    if (d < bestDistance) (best, bestDistance) = (s.Municipality, d);
                }
            }
        }
        return best;
    }

    /// <summary>震度観測点名 (例: 千葉中央区都町) から市区町村を推定する。</summary>
    public Municipality? FindByStation(string pref, string station)
    {
        if (!_aliases.TryGetValue(pref, out var aliases)) return null;
        var text = Normalize(station);
        Municipality? best = null;
        int bestIndex = int.MaxValue, bestLength = 0;
        foreach (var alias in aliases)
        {
            var index = text.IndexOf(alias.Text, StringComparison.Ordinal);
            if (index < 0 || index > bestIndex || (index == bestIndex && alias.Text.Length <= bestLength)) continue;
            (best, bestIndex, bestLength) = (alias.Municipality, index, alias.Text.Length);
        }
        return best;
    }

    private static bool Contains((double X, double Y)[] ring, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var (a, b) = (ring[i], ring[j]);
            if (a.Y > y != b.Y > y && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }

    /// <summary>点 (x, y) と線分の距離の2乗。横方向だけ shrink 倍に縮めて測る。</summary>
    internal static double DistanceSquared((double X, double Y) a, (double X, double Y) b, double x, double y, double shrink)
    {
        double ax = (a.X - x) * shrink, ay = a.Y - y, dx = (b.X - a.X) * shrink, dy = b.Y - a.Y;
        var length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Clamp(-(ax * dx + ay * dy) / length, 0, 1);
        double px = ax + t * dx, py = ay + t * dy;
        return px * px + py * py;
    }
}
