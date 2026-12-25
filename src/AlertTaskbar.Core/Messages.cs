using System.Globalization;
using System.Text.Json;

namespace AlertTaskbar.Core;

public sealed record Hypocenter(string Name, double? Latitude, double? Longitude, int? DepthKm, double? Magnitude)
{
    public static readonly Hypocenter None = new("", null, null, null, null);

    /// <summary>地震としてありえない深さ (km)。壊れた値で到達時刻を計算すると、速報がいつまでも画面に残ってしまう。</summary>
    internal const int DepthLimit = 1000;
    /// <summary>地震としてありえない規模。</summary>
    internal const int MagnitudeLimit = 12;

    public GeoPoint? Location => Latitude is { } lat && Longitude is { } lon ? new GeoPoint(lat, lon) : null;

    public string MagnitudeText => Magnitude is { } m ? "M" + m.ToString("0.0", CultureInfo.InvariantCulture) : "M不明";

    public string DepthText => DepthKm switch
    {
        null => "深さ不明",
        0 => "ごく浅い",
        { } d => $"深さ約{d}km",
    };
}

public abstract record FeedMessage(string Id, DateTimeOffset? ReceivedAt);

/// <summary>地震情報の種類。くわしくないものから順に並べてある。</summary>
public enum QuakeReportType { ScalePrompt, Destination, ScaleAndDestination, DetailScale, Foreign, Other }

public sealed record ObservedPoint(string Pref, string Address, bool IsArea, int Scale);

/// <summary>code 551: 気象庁の地震情報。</summary>
public sealed record QuakeReport(
    string Id, DateTimeOffset? ReceivedAt, QuakeReportType Type, DateTimeOffset? IssuedAt, DateTimeOffset OccurredAt,
    Hypocenter Hypocenter, int MaxScale, string DomesticTsunami, IReadOnlyList<ObservedPoint> Points)
    : FeedMessage(Id, ReceivedAt)
{
    /// <summary>前の発表を訂正するものか。</summary>
    public bool IsCorrection { get; init; }
}

public enum EewArrival
{
    /// <summary>これから届く。<see cref="EewArea.ArrivalTime"/> が予想時刻。</summary>
    Expected,
    /// <summary>すでに届いていると予想。</summary>
    Arrived,
    /// <summary>到達時刻の予想なし (近くで観測された揺れから震度を予想する PLUM 法)。</summary>
    NoEstimate,
    /// <summary>配信元が到達時刻を伝えていない (AXIS)。気象庁の予想がないという意味ではない。</summary>
    Unstated,
}

public sealed record EewArea(string Pref, string Name, int ScaleFrom, int ScaleTo, EewArrival Arrival, DateTimeOffset? ArrivalTime)
{
    public string ScaleText => Intensity.RangeLabel(ScaleFrom, ScaleTo);
    /// <summary>色や比較に使う代表値。「〜程度以上」のときは下限。</summary>
    public int PeakScale => Intensity.IsKnown(ScaleTo) ? ScaleTo : ScaleFrom;
    /// <summary>警報の対象の区域か。警報の報にも、震度3以下の予報だけの区域が含まれる。</summary>
    public bool IsWarned { get; init; }
}

public enum FeedSource { P2pQuake, Wolfx, Jma, Axis }

/// <summary>緊急地震速報。P2P地震情報 (code 556) は警報だけ、Wolfx は予報も含む。</summary>
/// <param name="Serial">報番号。配信元によって数え方が違うので、同じ配信元の中でだけ比べられる。</param>
public sealed record EewReport(
    string Id, DateTimeOffset? ReceivedAt, string EventId, int Serial, DateTimeOffset? IssuedAt, bool IsTest, bool IsCancelled,
    DateTimeOffset? OriginTime, Hypocenter Hypocenter, IReadOnlyList<EewArea> Areas)
    : FeedMessage(Id, ReceivedAt)
{
    public FeedSource Source { get; init; } = FeedSource.P2pQuake;
    public bool IsWarning { get; init; } = true;
    public bool IsFinal { get; init; }
    /// <summary>震源が決まっておらず、位置や規模が仮の値になっている。</summary>
    public bool IsAssumed { get; init; }
    /// <summary>全国の予想最大震度。区域ごとの予想がない小さな地震でも分かる。</summary>
    public int ForecastMaxScale { get; init; } = Intensity.Unknown;

    public int MaxScale => Areas.Select(a => a.PeakScale).Append(ForecastMaxScale).Max();

    public string SerialText => (Source == FeedSource.P2pQuake ? "警報 " : "") + $"第{Serial}報" + (IsFinal ? "（最終）" : "");

    public string SourceText => (Hypocenter.Name.Length > 0, IsAssumed) switch
    {
        (false, _) => "震源調査中",
        (_, true) => $"{Hypocenter.Name}付近（震源は推定中）",
        _ => $"{Hypocenter.Name} {Hypocenter.MagnitudeText}",
    };
}

public static class MessageParser
{
    internal static readonly TimeSpan Jst = TimeSpan.FromHours(9);
    private static readonly string[] TimeFormats = ["yyyy/MM/dd HH:mm:ss.FFF", "yyyy/MM/dd HH:mm:ss", "yyyy/MM/dd HH:mm"];

    /// <summary>1件のJSONを解析する。対象外のコードや必須項目の欠けたものは null。</summary>
    public static FeedMessage? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Parse(document.RootElement);
    }

    public static IReadOnlyList<FeedMessage> ParseHistory(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
        return [.. document.RootElement.EnumerateArray().Select(Parse).OfType<FeedMessage>()];
    }

    private static FeedMessage? Parse(JsonElement root) => Number(root, "code") switch
    {
        551 => ParseQuake(root),
        552 => ParseTsunami(root),
        556 => ParseEew(root),
        9611 => ParseFelt(root),
        _ => null,
    };

    private static string MessageId(JsonElement root) => Text(root, "id") is { Length: > 0 } id ? id : Text(root, "_id");

    private static QuakeReport? ParseQuake(JsonElement root)
    {
        var quake = Child(root, "earthquake");
        var issue = Child(root, "issue");
        if (Time(quake, "time") is not { } occurredAt) return null;

        return new QuakeReport(
            MessageId(root), Time(root, "time"),
            Enum.TryParse<QuakeReportType>(Text(issue, "type"), out var type) ? type : QuakeReportType.Other,
            Time(issue, "time"), occurredAt,
            ParseHypocenter(quake),
            (int)(Number(quake, "maxScale") ?? Intensity.Unknown),
            Text(quake, "domesticTsunami"),
            [.. Items(root, "points").Select(p => new ObservedPoint(
                Text(p, "pref"), Text(p, "addr"), Flag(p, "isArea"), (int)(Number(p, "scale") ?? Intensity.Unknown)))])
        { IsCorrection = Text(issue, "correct") is not ("" or "None" or "Unknown") };
    }

    private static TsunamiReport? ParseTsunami(JsonElement root)
    {
        if (Time(Child(root, "issue"), "time") is not { } issuedAt) return null;
        // 解除のときは区域が空になる
        return new TsunamiReport(MessageId(root), Time(root, "time"), issuedAt, Flag(root, "cancelled") ? [] :
        [
            .. Items(root, "areas").Select(a =>
            {
                var first = Child(a, "firstHeight");
                var condition = Text(first, "condition");
                return new TsunamiArea(Text(a, "name"), Text(a, "grade") switch
                {
                    "MajorWarning" => TsunamiGrade.MajorWarning,
                    "Warning" => TsunamiGrade.Warning,
                    // 種類が分からないものも、見逃さないよう注意報として扱う
                    _ => TsunamiGrade.Watch,
                }, TsunamiHeight(Text(Child(a, "maxHeight"), "description")), Time(first, "arrivalTime"),
                    condition.Length == 0 && Flag(a, "immediate") ? "ただちに津波来襲と予測" : condition);
            }),
        ]);
    }

    /// <summary>「１０ｍ超」などの全角の表記を半角にそろえる。</summary>
    internal static string TsunamiHeight(string text) => text.Normalize(System.Text.NormalizationForm.FormKC).Trim();

    /// <summary>P2P地震情報の地域コードの範囲と都道府県 (https://github.com/p2pquake/epsp-specifications の epsp-area.csv)。</summary>
    private static readonly (int From, int To, string Pref)[] FeltAreas =
    [
        (10, 75, "北海道"), (100, 106, "青森"), (110, 115, "岩手"), (120, 125, "宮城"), (130, 135, "秋田"), (140, 143, "山形"),
        (150, 152, "福島"), (200, 205, "茨城"), (210, 215, "栃木"), (220, 225, "群馬"), (230, 232, "埼玉"), (240, 242, "千葉"),
        (250, 265, "東京"), (270, 275, "神奈川"), (300, 305, "新潟"), (310, 315, "富山"), (320, 325, "石川"), (330, 335, "福井"),
        (340, 345, "山梨"), (350, 355, "長野"), (400, 405, "岐阜"), (410, 416, "静岡"), (420, 425, "愛知"), (430, 435, "三重"),
        (440, 445, "滋賀"), (450, 455, "京都"), (460, 465, "大阪"), (470, 475, "兵庫"), (480, 480, "奈良"), (490, 495, "和歌山"),
        (500, 505, "鳥取"), (510, 515, "島根"), (520, 525, "岡山"), (530, 535, "広島"), (540, 545, "山口"), (550, 555, "徳島"),
        (560, 560, "香川"), (570, 576, "愛媛"), (580, 582, "高知"), (600, 605, "福岡"), (610, 615, "佐賀"), (620, 635, "長崎"),
        (640, 646, "熊本"), (650, 656, "大分"), (660, 666, "宮崎"), (670, 685, "鹿児島"), (700, 710, "沖縄"),
    ];

    private static FeltReport? ParseFelt(JsonElement root)
    {
        if (Time(root, "started_at") is not { } startedAt || Time(root, "updated_at") is not { } updatedAt) return null;
        var areas = Child(root, "area_confidences");
        var prefs = areas.ValueKind != JsonValueKind.Object ? [] : areas.EnumerateObject()
            // 信頼度 0.4 以上 (P2P地震情報の表示で A〜C) の地域だけを使う
            .Where(a => Number(a.Value, "confidence") >= 0.4)
            .Select(a => (Pref: int.TryParse(a.Name, out var code) ? FeltAreas.FirstOrDefault(f => code >= f.From && code <= f.To).Pref : null,
                Count: Number(a.Value, "count") ?? 0))
            .Where(a => a.Pref is not null)
            .GroupBy(a => a.Pref!, a => a.Count).OrderByDescending(g => g.Sum()).Select(g => g.Key).ToArray();
        return new FeltReport(MessageId(root), Time(root, "time"), startedAt, updatedAt,
            (int)(Number(root, "count") ?? 0), Number(root, "confidence") ?? 0, prefs);
    }

    private static EewReport ParseEew(JsonElement root)
    {
        var issue = Child(root, "issue");
        var quake = Child(root, "earthquake");
        var id = MessageId(root);
        var eventId = Text(issue, "eventId");
        var isAssumed = Text(quake, "condition") == "仮定震源要素";
        return new EewReport(
            id, Time(root, "time"),
            eventId.Length > 0 ? eventId : id,
            int.TryParse(Text(issue, "serial"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var serial) ? serial : 0,
            Time(issue, "time"), Flag(root, "test"), Flag(root, "cancelled"),
            Time(quake, "originTime"), Trusted(ParseHypocenter(quake), isAssumed),
            [.. Items(root, "areas").Select(ParseArea)]) { IsAssumed = isAssumed };
    }

    private static EewArea ParseArea(JsonElement a)
    {
        var time = Time(a, "arrivalTime");
        var arrival = Text(a, "kindCode") switch
        {
            "11" => EewArrival.Arrived,
            "19" => EewArrival.NoEstimate,
            _ => time is null ? EewArrival.NoEstimate : EewArrival.Expected,
        };
        return new EewArea(Text(a, "pref"), Text(a, "name"),
            (int)(Number(a, "scaleFrom") ?? Intensity.Unknown), (int)(Number(a, "scaleTo") ?? Intensity.Unknown),
            arrival, arrival == EewArrival.Expected ? time : null) { IsWarned = true };
    }

    /// <summary>震源が仮のとき、位置・深さ・規模は形式的な値 (M1.0、深さ10kmなど) なので使わない。</summary>
    internal static Hypocenter Trusted(Hypocenter hypocenter, bool isAssumed) =>
        isAssumed ? Hypocenter.None with { Name = hypocenter.Name } : hypocenter;

    private static Hypocenter ParseHypocenter(JsonElement quake)
    {
        var h = Child(quake, "hypocenter");
        if (h.ValueKind != JsonValueKind.Object) return Hypocenter.None;
        // 不明値は 緯度経度=-200, 深さ=-1, マグニチュード=-1
        var latitude = Number(h, "latitude") is { } lat and >= -90 and <= 90 ? lat : (double?)null;
        var longitude = Number(h, "longitude") is { } lon and >= -180 and <= 180 ? lon : (double?)null;
        var depth = Number(h, "depth") is { } d and >= 0 and < Hypocenter.DepthLimit ? (int)d : (int?)null;
        var magnitude = Number(h, "magnitude") is { } m and >= 0 and < Hypocenter.MagnitudeLimit ? m : (double?)null;
        return new Hypocenter(Text(h, "name"), latitude, longitude, depth, magnitude);
    }

    internal static JsonElement Child(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    internal static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        Child(e, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    internal static string Text(JsonElement e, string name)
    {
        var v = Child(e, name);
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        };
    }

    internal static double? Number(JsonElement e, string name)
    {
        var v = Child(e, name);
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };
    }

    /// <summary>「2026-12-18T22:00:00+09:00」のような時刻。時差が書かれていなければ日本時間とみなす。</summary>
    internal static DateTimeOffset? IsoTime(JsonElement e, string name)
    {
        var text = Text(e, name);
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) || !IsPlausible(t.Year)) return null;
        var hasOffset = text.EndsWith('Z') || (text.IndexOf(':') is > 0 and var colon && text.LastIndexOfAny(['+', '-']) > colon);
        return hasOffset ? t.ToOffset(Jst) : new DateTimeOffset(t.DateTime, Jst);
    }

    /// <summary>不明を表す「0001年」のような値を、時刻として扱わない。</summary>
    private static bool IsPlausible(int year) => year is > 1900 and < 3000;

    internal static bool Flag(JsonElement e, string name) => Child(e, name).ValueKind == JsonValueKind.True;

    /// <summary>時刻はすべてタイムゾーン表記なしの日本時間。</summary>
    internal static DateTimeOffset? Time(JsonElement e, string name) =>
        DateTime.TryParseExact(Text(e, name), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) && IsPlausible(t.Year)
            ? new DateTimeOffset(t, Jst)
            : null;
}
