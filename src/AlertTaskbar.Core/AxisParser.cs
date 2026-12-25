using System.Text.Json;
using System.Text.RegularExpressions;

namespace AlertTaskbar.Core;

/// <summary>
/// AXIS (https://axis.prioris.jp/) の緊急地震速報。電文の見本は登録した人にしか公開されていないので、
/// 項目が欠けていても、分かる範囲で使えるようにしてある。
/// </summary>
public static partial class AxisParser
{
    /// <summary>地震を見分ける番号は、どの配信元でも気象庁の14桁の数字。前後に別の文字が付いていても、同じ地震としてまとめられるようにする。</summary>
    [GeneratedRegex(@"\d{14}")]
    private static partial Regex EventNumber();

    /// <param name="receivedAt">受信したときのサーバー時刻。</param>
    public static EewReport? ParseEew(JsonElement message, DateTimeOffset receivedAt)
    {
        var eventId = MessageParser.Text(message, "EventID");
        if (eventId.Length == 0) return null;
        if (EventNumber().Match(eventId) is { Success: true } number) eventId = number.Value;
        var title = MessageParser.Text(message, "Title");
        var flag = MessageParser.Child(message, "Flag");
        var serial = (int)(MessageParser.Number(message, "Serial") is { } n and >= 0 and < 1000 ? n : 0);
        var isCancelled = MessageParser.Flag(flag, "is_cancel") || title.Contains("取消") || title.Contains("取り消し") || title.Contains("キャンセル");
        // 受信した時刻より後に発表されることはない。そのまま使うと、ほかの配信元の新しい報を古いものとして捨ててしまう
        var issuedAt = MessageParser.IsoTime(message, "ReportDateTime") is { } reported && reported <= receivedAt.AddSeconds(5) ? reported : receivedAt;
        var isWarning = title.Contains("警報");
        var hypocenter = ParseHypocenter(message);
        // 震源が決まる前の速報には、決まった仮の値 (M1.0、深さ10km) が入る
        var isAssumed = hypocenter is { Magnitude: 1, DepthKm: 10 };

        return new EewReport($"axis-{eventId}-{serial}{(isCancelled ? "-cancel" : "")}", receivedAt, eventId, serial,
            issuedAt, MessageParser.Flag(flag, "is_training") || title.Contains("訓練"), isCancelled,
            MessageParser.IsoTime(message, "OriginDateTime"), MessageParser.Trusted(hypocenter, isAssumed),
            [.. MessageParser.Items(message, "Forecast").Select(a => ParseArea(a, isWarning)).Where(a => a.Name.Length > 0 && a.PeakScale > 0)])
        {
            Source = FeedSource.Axis,
            IsWarning = isWarning,
            IsFinal = MessageParser.Flag(flag, "is_final"),
            IsAssumed = isAssumed,
            ForecastMaxScale = Intensity.Parse(MessageParser.Text(message, "Intensity")),
        };
    }

    private static Hypocenter ParseHypocenter(JsonElement message)
    {
        var h = MessageParser.Child(message, "Hypocenter");
        // [経度, 緯度] の順
        var coordinate = MessageParser.Items(h, "Coordinate").Select(c => c.ValueKind == JsonValueKind.Number ? c.GetDouble() : double.NaN).ToArray();
        var isKnown = coordinate is [>= -180 and <= 180, >= -90 and <= 90, ..] && coordinate is not [0, 0, ..];
        var depth = MessageParser.Text(h, "Depth").Normalize(System.Text.NormalizationForm.FormKC);
        return new Hypocenter(MessageParser.Text(h, "Name"), isKnown ? coordinate[1] : null, isKnown ? coordinate[0] : null,
            depth.Contains("ごく浅い") ? 0 : int.TryParse(depth.Replace("km", "", StringComparison.OrdinalIgnoreCase).Trim(), out var km) && km is >= 0 and < Hypocenter.DepthLimit ? km : null,
            MessageParser.Number(message, "Magnitude") is { } m and > 0 and < Hypocenter.MagnitudeLimit ? m : null);
    }

    private static EewArea ParseArea(JsonElement area, bool isWarning)
    {
        var intensity = MessageParser.Child(area, "Intensity");
        int from = Intensity.Parse(MessageParser.Text(intensity, "From")), to = Intensity.Parse(MessageParser.Text(intensity, "To"));
        // 上限が「over」などのときは「〜程度以上」を表す
        var result = new EewArea("", MessageParser.Text(area, "Name"), Intensity.IsKnown(from) ? from : to, Intensity.IsKnown(to) ? to : Intensity.OrMore,
            EewArrival.Unstated, null);
        // 警報は、震度4以上を予想した区域に出される
        return result with { IsWarned = isWarning && result.PeakScale >= 40 };
    }
}
