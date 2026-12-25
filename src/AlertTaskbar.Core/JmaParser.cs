using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AlertTaskbar.Core;

/// <summary>気象庁ホームページの一覧にある1件の発表。</summary>
/// <param name="Path">くわしい内容のファイル名。</param>
/// <param name="IssuedAt">発表時刻 (秒まで)。P2P地震情報の発表時刻と同じ値になる。</param>
public sealed record JmaEntry(string Path, string Title, DateTimeOffset IssuedAt, DateTimeOffset OccurredAt, bool IsCancelled, Hypocenter Hypocenter, int MaxScale)
{
    /// <summary>前の発表を訂正するものか。</summary>
    public bool IsCorrection { get; init; }

    public QuakeReportType? QuakeType => JmaParser.QuakeTypeOf(Title);

    public SpecialKind? SpecialKind => JmaParser.SpecialKindOf(Path);

    /// <summary>津波警報・注意報・予報 (VTSE41)。到達時刻や観測値の情報は含まない。</summary>
    public bool IsTsunamiWarning => Path.Contains("VTSE41");
}

/// <summary>気象庁ホームページ (https://www.jma.go.jp/bosai/map.html) が使っている公式データを解析する。</summary>
public static partial class JmaParser
{
    [GeneratedRegex(@"^([+-]\d+(?:\.\d+)?)([+-]\d+(?:\.\d+)?)([+-]\d+)?/?$")]
    private static partial Regex Coordinate();

    /// <summary>気象庁の発表の題名から、地震情報の種類を決める。</summary>
    internal static QuakeReportType? QuakeTypeOf(string title) => title switch
    {
        "震度速報" => QuakeReportType.ScalePrompt,
        "震源に関する情報" => QuakeReportType.Destination,
        "震源・震度情報" or "震源・震度に関する情報" => QuakeReportType.DetailScale,
        "遠地地震に関する情報" => QuakeReportType.Foreign,
        _ => null,
    };

    /// <summary>電文の種類を表す記号から、臨時情報の種類を決める。定例の解説 (VYSE51, VYSE52) は対象外。</summary>
    internal static SpecialKind? SpecialKindOf(string product) =>
        product.Contains("VYSE50") ? SpecialKind.NankaiTrough : product.Contains("VYSE60") ? SpecialKind.SubsequentEarthquake : null;

    /// <summary>地震または津波の一覧 (list.json)。</summary>
    public static IReadOnlyList<JmaEntry> ParseList(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
        var entries = new List<JmaEntry>();
        foreach (var e in document.RootElement.EnumerateArray())
        {
            var path = MessageParser.Text(e, "json");
            if (path.Length == 0 || !DateTime.TryParseExact(MessageParser.Text(e, "ctt"), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var issued)) continue;
            var issuedAt = new DateTimeOffset(issued, MessageParser.Jst);
            entries.Add(new JmaEntry(path, MessageParser.Text(e, "ttl"), issuedAt, MessageParser.IsoTime(e, "at") ?? issuedAt,
                MessageParser.Text(e, "ift") == "取消",
                ParseHypocenter(MessageParser.Text(e, "anm"), MessageParser.Text(e, "cod"), MessageParser.Number(e, "mag")),
                Intensity.Parse(MessageParser.Text(e, "maxi"))) { IsCorrection = MessageParser.Text(e, "ift") == "訂正" });
        }
        return entries;
    }

    /// <param name="coordinate">「+35.4+139.5-100000/」の形の、緯度・経度・深さ (m)。</param>
    private static Hypocenter ParseHypocenter(string name, string coordinate, double? magnitude)
    {
        double? latitude = null, longitude = null;
        int? depth = null;
        if (Coordinate().Match(coordinate) is { Success: true } m)
        {
            double Value(int group) => double.Parse(m.Groups[group].ValueSpan, CultureInfo.InvariantCulture);
            if (Math.Abs(Value(1)) <= 90 && Math.Abs(Value(2)) <= 180) (latitude, longitude) = (Value(1), Value(2));
            if (m.Groups[3].Success && Math.Abs(Value(3) / 1000) < Hypocenter.DepthLimit) depth = (int)Math.Abs(Value(3) / 1000);
        }
        return new Hypocenter(name, latitude, longitude, depth, magnitude is >= 0 and < Hypocenter.MagnitudeLimit ? magnitude : null);
    }

    /// <summary>地震情報のくわしい内容 (観測点ごとの震度と、津波の有無)。</summary>
    public static QuakeReport? ParseQuake(JmaEntry entry, string json)
    {
        if (entry.QuakeType is not { } type) return null;
        using var document = JsonDocument.Parse(json);
        var body = MessageParser.Child(document.RootElement, "Body");
        var points = new List<ObservedPoint>();
        foreach (var pref in MessageParser.Items(MessageParser.Child(MessageParser.Child(body, "Intensity"), "Observation"), "Pref"))
        {
            var prefName = MessageParser.Text(pref, "Name");
            foreach (var area in MessageParser.Items(pref, "Area"))
            {
                var cities = MessageParser.Items(area, "City").ToList();
                // 震度速報には区域ごとの震度しかない
                if (cities.Count == 0)
                    points.Add(new ObservedPoint(prefName, MessageParser.Text(area, "Name"), true, Intensity.Parse(MessageParser.Text(area, "MaxInt"))));
                foreach (var station in cities.SelectMany(c => MessageParser.Items(c, "IntensityStation")))
                    points.Add(new ObservedPoint(prefName, MessageParser.Text(station, "Name").TrimEnd('＊', '*'), false, Intensity.Parse(MessageParser.Text(station, "Int"))));
            }
        }
        return new QuakeReport("jma-" + entry.Path, entry.IssuedAt, type, entry.IssuedAt, entry.OccurredAt, entry.Hypocenter, entry.MaxScale,
            ParseTsunamiComment(MessageParser.Text(MessageParser.Child(MessageParser.Child(body, "Comments"), "ForecastComment"), "Code")),
            [.. points.Where(p => p.Scale > 0)]) { IsCorrection = entry.IsCorrection };
    }

    /// <summary>気象庁の定型文の番号を、P2P地震情報と同じ表し方にする。</summary>
    private static string ParseTsunamiComment(string codes)
    {
        var set = codes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return set.Contains("0211") ? "Warning" : set.Contains("0212") || set.Contains("0213") || set.Contains("0214") ? "NonEffective"
            : set.Contains("0215") ? "None" : set.Contains("0217") ? "Checking" : "Unknown";
    }

    public static TsunamiReport ParseTsunami(JmaEntry entry, string json)
    {
        using var document = JsonDocument.Parse(json);
        var forecast = MessageParser.Child(MessageParser.Child(MessageParser.Child(document.RootElement, "Body"), "Tsunami"), "Forecast");
        return new TsunamiReport("jma-" + entry.Path, entry.IssuedAt, entry.IssuedAt, entry.IsCancelled ? [] :
        [
            .. MessageParser.Items(forecast, "Item").Select(item =>
            {
                var first = MessageParser.Child(item, "FirstHeight");
                var kind = MessageParser.Child(MessageParser.Child(item, "Category"), "Kind");
                return new TsunamiArea(MessageParser.Text(MessageParser.Child(item, "Area"), "Name"), GradeOf(MessageParser.Text(kind, "Code"), MessageParser.Text(kind, "Name")),
                    ParseHeight(MessageParser.Child(item, "MaxHeight")), MessageParser.IsoTime(first, "ArrivalTime"), MessageParser.Text(first, "Condition"));
            }).Where(a => a.Grade > TsunamiGrade.None),
        ]);
    }

    private static TsunamiGrade GradeOf(string code, string name) => code switch
    {
        "52" or "53" => TsunamiGrade.MajorWarning,
        "51" => TsunamiGrade.Warning,
        "62" => TsunamiGrade.Watch,
        "71" or "72" or "73" => TsunamiGrade.Forecast,
        "00" or "50" or "60" => TsunamiGrade.None,
        // 知らない番号は名前で判断する
        _ when name.Contains("解除") || name.Contains("なし") => TsunamiGrade.None,
        _ when name.StartsWith("大津波警報") => TsunamiGrade.MajorWarning,
        _ when name.StartsWith("津波警報") => TsunamiGrade.Warning,
        _ when name.StartsWith("津波注意報") => TsunamiGrade.Watch,
        _ => TsunamiGrade.Forecast,
    };

    /// <summary>「3」「&gt;10」「&lt;0.2」のような数値だけの高さを、発表文と同じ表し方にする。</summary>
    private static string ParseHeight(JsonElement height)
    {
        var text = MessageParser.TsunamiHeight(MessageParser.Text(height, "TsunamiHeight"));
        var number = text.TrimStart('<', '>', '=');
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            return text is "" or "NaN" ? MessageParser.TsunamiHeight(MessageParser.Text(height, "Condition")).Replace("不明", "").Replace("重要", "") : text;
        return number + (text[0] switch { '<' => "m未満", '>' => "m超", _ => "m" });
    }

    public static SpecialReport? ParseSpecial(JmaEntry entry, string json)
    {
        if (entry.SpecialKind is not { } kind) return null;
        using var document = JsonDocument.Parse(json);
        var info = MessageParser.Child(MessageParser.Child(document.RootElement, "Body"), "EarthquakeInfo");
        return new SpecialReport("jma-" + entry.Path, entry.IssuedAt, kind, entry.IssuedAt, entry.Title,
            MessageParser.Text(MessageParser.Child(info, "InfoSerial"), "Name"), MessageParser.Text(info, "Text"), entry.IsCancelled);
    }
}
