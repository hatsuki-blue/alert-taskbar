using System.Globalization;
using System.Text.Json;

namespace AlertTaskbar.Core;

public sealed record Hypocenter(string Name, double? Latitude, double? Longitude, int? DepthKm, double? Magnitude)
{
    public static readonly Hypocenter None = new("", null, null, null, null);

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

public enum QuakeReportType { ScalePrompt, Destination, ScaleAndDestination, DetailScale, Foreign, Other }

public sealed record ObservedPoint(string Pref, string Address, bool IsArea, int Scale);

/// <summary>code 551: 気象庁の地震情報。</summary>
public sealed record QuakeReport(
    string Id, DateTimeOffset? ReceivedAt, QuakeReportType Type, DateTimeOffset? IssuedAt, DateTimeOffset OccurredAt,
    Hypocenter Hypocenter, int MaxScale, string DomesticTsunami, IReadOnlyList<ObservedPoint> Points)
    : FeedMessage(Id, ReceivedAt);

public sealed record EewArea(string Pref, string Name, int ScaleFrom, int ScaleTo, string KindCode, DateTimeOffset? ArrivalTime)
{
    public string ScaleText => Intensity.RangeLabel(ScaleFrom, ScaleTo);
    /// <summary>色や比較に使う代表値。「〜程度以上」のときは下限。</summary>
    public int PeakScale => Intensity.IsKnown(ScaleTo) ? ScaleTo : ScaleFrom;
    public bool HasArrived => KindCode == "11";
}

/// <summary>code 556: 緊急地震速報(警報)。</summary>
public sealed record EewReport(
    string Id, DateTimeOffset? ReceivedAt, string EventId, int Serial, DateTimeOffset? IssuedAt, bool IsTest, bool IsCancelled,
    DateTimeOffset? OriginTime, Hypocenter Hypocenter, IReadOnlyList<EewArea> Areas)
    : FeedMessage(Id, ReceivedAt);

public static class MessageParser
{
    private static readonly TimeSpan Jst = TimeSpan.FromHours(9);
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
        556 => ParseEew(root),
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
                Text(p, "pref"), Text(p, "addr"), Flag(p, "isArea"), (int)(Number(p, "scale") ?? Intensity.Unknown)))]);
    }

    private static EewReport ParseEew(JsonElement root)
    {
        var issue = Child(root, "issue");
        var quake = Child(root, "earthquake");
        var id = MessageId(root);
        var eventId = Text(issue, "eventId");
        return new EewReport(
            id, Time(root, "time"),
            eventId.Length > 0 ? eventId : id,
            int.TryParse(Text(issue, "serial"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var serial) ? serial : 0,
            Time(issue, "time"), Flag(root, "test"), Flag(root, "cancelled"),
            Time(quake, "originTime"), ParseHypocenter(quake),
            [.. Items(root, "areas").Select(a => new EewArea(
                Text(a, "pref"), Text(a, "name"),
                (int)(Number(a, "scaleFrom") ?? Intensity.Unknown), (int)(Number(a, "scaleTo") ?? Intensity.Unknown),
                Text(a, "kindCode"), Time(a, "arrivalTime")))]);
    }

    private static Hypocenter ParseHypocenter(JsonElement quake)
    {
        var h = Child(quake, "hypocenter");
        if (h.ValueKind != JsonValueKind.Object) return Hypocenter.None;
        // 不明値は 緯度経度=-200, 深さ=-1, マグニチュード=-1
        var latitude = Number(h, "latitude") is { } lat and >= -90 and <= 90 ? lat : (double?)null;
        var longitude = Number(h, "longitude") is { } lon and >= -180 and <= 180 ? lon : (double?)null;
        var depth = Number(h, "depth") is { } d and >= 0 ? (int)d : (int?)null;
        var magnitude = Number(h, "magnitude") is { } m and >= 0 ? m : (double?)null;
        return new Hypocenter(Text(h, "name"), latitude, longitude, depth, magnitude);
    }

    private static JsonElement Child(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        Child(e, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    private static string Text(JsonElement e, string name)
    {
        var v = Child(e, name);
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        };
    }

    private static double? Number(JsonElement e, string name)
    {
        var v = Child(e, name);
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };
    }

    private static bool Flag(JsonElement e, string name) => Child(e, name).ValueKind == JsonValueKind.True;

    /// <summary>時刻はすべてタイムゾーン表記なしの日本時間。</summary>
    private static DateTimeOffset? Time(JsonElement e, string name) =>
        DateTime.TryParseExact(Text(e, name), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? new DateTimeOffset(t, Jst)
            : null;
}
