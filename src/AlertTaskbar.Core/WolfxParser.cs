using System.Globalization;
using System.Text.Json;

namespace AlertTaskbar.Core;

/// <summary>Wolfx Project の緊急地震速報・津波情報・臨時情報 (https://wolfx.jp/docs/open-api) を解析する。</summary>
public static class WolfxParser
{
    /// <summary>接続の生存確認。サーバーの現在時刻が入っている。</summary>
    public static DateTimeOffset? ParseHeartbeat(JsonElement root) =>
        MessageParser.Text(root, "type") == "heartbeat" && MessageParser.Number(root, "timestamp") is { } ms and > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms)
            : null;

    /// <param name="receivedAt">受信したときのサーバー時刻。電文には発表時刻しか入っていないため、呼び出し側から渡す。</param>
    public static EewReport? ParseEew(JsonElement root, DateTimeOffset? receivedAt)
    {
        // WebSocket では type が付き、HTTP では付かない
        if (MessageParser.Text(root, "type") is not ("" or "jma_eew")) return null;
        var eventId = MessageParser.Text(root, "EventID");
        if (eventId.Length == 0 || MessageParser.Time(root, "AnnouncedTime") is not { } issuedAt) return null;

        var serial = (int)(MessageParser.Number(root, "Serial") ?? 0);
        var isCancelled = MessageParser.Flag(root, "isCancel");
        // 「レベル法」(1点の強い揺れだけで出す速報) も、震源は検知した観測点の位置でしかない
        var isAssumed = MessageParser.Flag(root, "isAssumption") || MessageParser.Text(root, "CodeType").StartsWith("最大予測震度のみ", StringComparison.Ordinal);

        return new EewReport(
            $"wolfx-{eventId}-{serial}{(isCancelled ? "-cancel" : "")}", receivedAt, eventId, serial, issuedAt,
            MessageParser.Flag(root, "isTraining"), isCancelled,
            MessageParser.Time(root, "OriginTime"), MessageParser.Trusted(ParseHypocenter(root), isAssumed),
            [.. MessageParser.Items(root, "WarnArea").Select(a => ParseArea(a, issuedAt))])
        {
            Source = FeedSource.Wolfx,
            IsWarning = MessageParser.Flag(root, "isWarn"),
            IsFinal = MessageParser.Flag(root, "isFinal"),
            IsAssumed = isAssumed,
            ForecastMaxScale = Intensity.Parse(MessageParser.Text(root, "MaxIntensity")),
        };
    }

    /// <summary>津波の発表。配信元が内容を確認できていないときは null。</summary>
    public static TsunamiReport? ParseTsunami(JsonElement root)
    {
        var report = MessageParser.Child(root, "report");
        // 状態が「不明」のものは、解除されたという意味ではないので使わない
        if (!MessageParser.Flag(root, "trusted") || MessageParser.Text(root, "status") is not ("active" or "forecast_only" or "cleared" or "expired" or "none_reported") ||
            (MessageParser.IsoTime(report, "issuedAt") ?? MessageParser.IsoTime(report, "time")) is not { } issuedAt) return null;

        return new TsunamiReport("wolfx-" + MessageParser.Text(report, "id"), issuedAt, issuedAt,
        [
            .. MessageParser.Items(root, "areas").Select(a =>
            {
                var first = MessageParser.Child(a, "firstWave");
                return new TsunamiArea(MessageParser.Text(a, "name"), MessageParser.Text(a, "level") switch
                {
                    "major_warning" => TsunamiGrade.MajorWarning,
                    "warning" => TsunamiGrade.Warning,
                    "advisory" => TsunamiGrade.Watch,
                    "forecast" => TsunamiGrade.Forecast,
                    _ => TsunamiGrade.None,
                }, MessageParser.TsunamiHeight(MessageParser.Text(MessageParser.Child(a, "maxWave"), "text")),
                    MessageParser.IsoTime(first, "time"), MessageParser.Text(first, "condition"));
            }).Where(a => a.Grade > TsunamiGrade.None),
        ]);
    }

    /// <summary>臨時情報など。毎月の定例解説のような、注意を呼びかけるものではない発表は含めない。</summary>
    public static IEnumerable<SpecialReport> ParseSpecials(JsonElement root)
    {
        foreach (var r in MessageParser.Items(root, "reports"))
        {
            if (JmaParser.SpecialKindOf(MessageParser.Text(r, "product")) is not { } kind ||
                (MessageParser.IsoTime(r, "issuedAt") ?? MessageParser.IsoTime(r, "time")) is not { } issuedAt) continue;
            yield return new SpecialReport("wolfx-" + MessageParser.Text(r, "id"), issuedAt, kind, issuedAt,
                MessageParser.Text(r, "title"), MessageParser.Text(r, "label"), MessageParser.Text(r, "text"),
                MessageParser.Text(r, "status") == "cancelled");
        }
    }

    private static Hypocenter ParseHypocenter(JsonElement root)
    {
        double? Within(string key, double limit) =>
            MessageParser.Number(root, key) is { } v && Math.Abs(v) <= limit && v != 0 ? v : null;
        // 規模と深さは、不明のとき 0 になる
        var magnitude = MessageParser.Number(root, "Magnitude") ?? MessageParser.Number(root, "Magunitude");
        return new Hypocenter(MessageParser.Text(root, "Hypocenter"), Within("Latitude", 90), Within("Longitude", 180),
            MessageParser.Number(root, "Depth") is { } d and > 0 ? (int)d : null, magnitude is > 0 ? magnitude : null);
    }

    private static EewArea ParseArea(JsonElement area, DateTimeOffset issuedAt)
    {
        // Shindo1 が上限、Shindo2 が下限。下限が不明なのは PLUM 法で、「〜程度以上」を意味する
        var upper = Intensity.Parse(MessageParser.Text(area, "Shindo1"));
        var lower = Intensity.Parse(MessageParser.Text(area, "Shindo2"));
        var (from, to) = Intensity.IsKnown(lower) ? (lower, upper) : (upper, Intensity.OrMore);

        var note = MessageParser.Text(area, "Arrive");
        var time = ParseTime(MessageParser.Text(area, "Time"), issuedAt);
        // PLUM 法の区域の Time は、到達予想ではなく最初に予想された時刻なので使わない
        var arrival = note.Contains("既に到達") ? EewArrival.Arrived
            : note.Contains("予測なし") || note.Contains("PLUM") || time is null ? EewArrival.NoEstimate
            : EewArrival.Expected;
        return new EewArea("", MessageParser.Text(area, "Chiiki"), from, to, arrival, arrival == EewArrival.Expected ? time : null);
    }

    /// <summary>時分秒だけの時刻 (HHMMSS) に、発表時刻に最も近くなる日付を補う。</summary>
    private static DateTimeOffset? ParseTime(string text, DateTimeOffset issuedAt)
    {
        if (!TimeOnly.TryParseExact(text, "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return null;
        var value = new DateTimeOffset(DateOnly.FromDateTime(issuedAt.DateTime).ToDateTime(time), MessageParser.Jst);
        if (value - issuedAt > TimeSpan.FromHours(12)) return value.AddDays(-1);
        return issuedAt - value > TimeSpan.FromHours(12) ? value.AddDays(1) : value;
    }
}
